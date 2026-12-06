"""A fake Chrome for tools\test.cmd: just enough of Chrome's DevTools (HTTP /json and a hand-rolled WebSocket) to run the widget's
Chrome-mirroring engine without Chrome, a TV or a screen.

    cast_fake_chrome.cmd --user-data-dir=... --remote-debugging-port=N --auto-select-desktop-capture-source=SRC ... about:blank
    environment: FAKE_CHROME_OUT = folder for the log file, FAKE_CHROME_SINK = the TV name it lists, FAKE_CHROME_SHOW_AFTER = seconds
    before the TV is listed (-1: never), FAKE_CHROME_ONLY_ATTEMPT = the TV only shows on this start (1, 2, ...; counted in a file)

Exits when <out>\die.txt appears (a Chrome crash). Prints nothing: it appends one line per event to <out>\fake-chrome.log: ARGS <argv>, CMD <method> <params>, WS-OPEN, WS-CLOSE.
Stdlib only (the widget's tests must not need pip).
"""
import base64
import hashlib
import json
import os
import socket
import struct
import sys
import threading
import time

OUT = os.environ.get("FAKE_CHROME_OUT", ".")
SINK = os.environ.get("FAKE_CHROME_SINK", "Fake TV")
SHOW_AFTER = float(os.environ.get("FAKE_CHROME_SHOW_AFTER", "0.5"))
ONLY = int(os.environ.get("FAKE_CHROME_ONLY_ATTEMPT", "0"))
PORT = 0
for a in sys.argv[1:]:
    if a.startswith("--remote-debugging-port="):
        PORT = int(a.split("=", 1)[1])


def log(*a):
    with open(os.path.join(OUT, "fake-chrome.log"), "a", encoding="utf-8") as f:
        f.write(" ".join(str(x) for x in a) + "\n")


def attempt_number():
    p = os.path.join(OUT, "attempts.txt")
    n = 1
    try:
        n = int(open(p).read()) + 1
    except Exception:
        pass
    open(p, "w").write(str(n))
    return n


def recv_exact(c, n):
    b = b""
    while len(b) < n:
        d = c.recv(n - len(b))
        if not d:
            raise EOFError
        b += d
    return b


def read_frame(c):
    h = recv_exact(c, 2)
    op, ln = h[0] & 0x0F, h[1] & 0x7F
    if ln == 126:
        ln = struct.unpack(">H", recv_exact(c, 2))[0]
    elif ln == 127:
        ln = struct.unpack(">Q", recv_exact(c, 8))[0]
    mask = recv_exact(c, 4) if h[1] & 0x80 else b"\0\0\0\0"
    data = bytearray(recv_exact(c, ln))
    for i in range(len(data)):
        data[i] ^= mask[i % 4]
    return op, bytes(data)


def send_text(c, lock, text):
    b = text.encode()
    n = len(b)
    hdr = bytes([0x81]) + (bytes([n]) if n < 126 else bytes([126]) + struct.pack(">H", n) if n < 65536 else bytes([127]) + struct.pack(">Q", n))
    with lock:
        c.sendall(hdr + b)


NOTIFY = []   # one callable per open WebSocket: pushes the current sink list (what Chrome does when its discovery finds something)


def serve_ws(c, visible):
    lock = threading.Lock()
    session = [None]
    enabled = [False]

    def sinks_event():
        sinks = [{"name": "Some speaker", "id": "s1"}]
        if visible[0]:
            sinks.append({"name": SINK, "id": "tv", "session": session[0]} if session[0] else {"name": SINK, "id": "tv"})
        send_text(c, lock, json.dumps({"method": "Cast.sinksUpdated", "params": {"sinks": sinks}}))

    log("WS-OPEN")
    NOTIFY.append(lambda: sinks_event() if enabled[0] else None)
    try:
        while True:
            op, data = read_frame(c)
            if op == 8:
                break
            if op != 1:
                continue
            m = json.loads(data.decode())
            method, params = m.get("method"), m.get("params", {})
            log("CMD", method, json.dumps(params, sort_keys=True))
            if method == "Cast.enable":
                enabled[0] = True
            if method == "Cast.startDesktopMirroring":
                if params.get("sinkName") != SINK or not visible[0]:
                    send_text(c, lock, json.dumps({"id": m["id"], "error": {"code": -32000, "message": "No sink found with name " + str(params.get("sinkName"))}}))
                    continue
                session[0] = "Casting screen"
            elif method == "Cast.stopCasting":
                session[0] = None
            send_text(c, lock, json.dumps({"id": m["id"], "result": {}}))
            if method in ("Cast.enable", "Cast.startDesktopMirroring", "Cast.stopCasting"):
                sinks_event()
    except (EOFError, OSError):
        pass
    log("WS-CLOSE")


def main():
    log("ARGS", " ".join(sys.argv[1:]))
    attempt = attempt_number()
    srv = socket.socket()
    srv.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    srv.bind(("127.0.0.1", PORT))
    srv.listen(5)
    visible = [False]

    def reveal():
        if SHOW_AFTER >= 0 and (ONLY == 0 or ONLY == attempt):
            time.sleep(SHOW_AFTER)
            visible[0] = True
            for n in list(NOTIFY):
                try:
                    n()
                except OSError:
                    pass

    threading.Thread(target=reveal, daemon=True).start()

    def reaper():
        while True:
            time.sleep(0.2)
            if os.path.exists(os.path.join(OUT, "die.txt")):
                os._exit(1)

    threading.Thread(target=reaper, daemon=True).start()
    while True:
        c, _ = srv.accept()
        req = b""
        while b"\r\n\r\n" not in req:
            d = c.recv(4096)
            if not d:
                break
            req += d
        text = req.decode(errors="replace")
        if text.startswith("GET /json"):
            body = json.dumps([{"type": "page", "title": "", "url": "about:blank", "webSocketDebuggerUrl": "ws://127.0.0.1:%d/devtools/page/1" % PORT}]).encode()
            c.sendall(b"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: %d\r\nConnection: close\r\n\r\n" % len(body) + body)
            c.close()
        elif "Upgrade: websocket" in text or "upgrade: websocket" in text.lower():
            key = [l.split(":", 1)[1].strip() for l in text.split("\r\n") if l.lower().startswith("sec-websocket-key")][0]
            acc = base64.b64encode(hashlib.sha1((key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11").encode()).digest()).decode()
            c.sendall(("HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: " + acc + "\r\n\r\n").encode())
            threading.Thread(target=serve_ws, args=(c, visible), daemon=True).start()
        else:
            c.close()


if __name__ == "__main__":
    main()
