"""A fake Google Cast receiver for tools\\test.cmd: a local TLS server that speaks just enough Cast v2 to accept a sender.

    py -3.13 cast_fake_receiver.py --cert c.pem --key k.pem [--leave-after SECS] [--fetch SECS] [--out DIR] [--close-after SECS]

It never touches a real TV and a real TV never talks to it. It:
  - decodes every CastMessage with its OWN protobuf reader (so a bug in the C# encoder cannot be hidden by a matching bug in
    the C# decoder) and insists that the two proto2 "required" fields (protocol_version, payload_type) are present;
  - answers CONNECT (silently), PING (PONG), GET_STATUS and LAUNCH (a RECEIVER_STATUS with the Default Media Receiver running),
    LOAD (a MEDIA_STATUS that is PLAYING) and STOP (a RECEIVER_STATUS with no app);
  - on LOAD behaves like a TV: fetches the stream URL for --fetch seconds, saves the bytes, runs ffprobe on them;
  - --leave-after: that many seconds after LOAD it reports that another app took over (the "TV left" case);
  - --close-after: that many seconds after LOAD it drops the connection (the "TV unplugged" case).
  - --no-fetch: says PLAYING but never fetches the URL (a firewall between the TV and the PC).
  - a BUFFERED LOAD (a video file) is fetched like a media player does: HEAD-less, Range requests (the start, the end, a middle slice,
    then the whole file); prints RANGE <status> <Content-Range> <bytes> per request and FILE <sha256> <bytes> for the whole file;
  - --reject-buffered: answers a BUFFERED LOAD with LOAD_FAILED (a TV that cannot decode the file);
  - --finish-after: that many seconds after a BUFFERED LOAD it reports IDLE / FINISHED (the file played to its end).
It prints one line per event on stdout: READY <port>, MSG <ns> <type>, PB ok|BAD, LOAD <url>, FETCH <bytes>, PROBE <codecs w x h>, STOP.
"""
import argparse
import json
import os
import socket
import hashlib
import ssl
import struct
import subprocess
import sys
import threading
import time
import urllib.error
import urllib.request

APP_ID = "CC1AD845"


def say(*a):
    print(*a, flush=True)


def read_varint(b, i):
    v = shift = 0
    while True:
        c = b[i]
        i += 1
        v |= (c & 0x7F) << shift
        if not c & 0x80:
            return v, i
        shift += 7


def decode(b):
    """CastMessage -> dict(field number -> value); strings stay bytes until the caller decodes them."""
    out, i = {}, 0
    while i < len(b):
        tag, i = read_varint(b, i)
        f, w = tag >> 3, tag & 7
        if w == 0:
            out[f], i = read_varint(b, i)
        elif w == 2:
            n, i = read_varint(b, i)
            out[f] = b[i:i + n]
            i += n
        else:
            raise ValueError("unexpected wire type %d" % w)
    return out


def encode(src, dst, ns, payload):
    def s(f, v):
        v = v.encode()
        return bytes([f << 3 | 2]) + varint(len(v)) + v
    body = bytes([0x08, 0]) + s(2, src) + s(3, dst) + s(4, ns) + bytes([0x28, 0]) + s(6, json.dumps(payload))
    return struct.pack(">I", len(body)) + body


def varint(n):
    out = bytearray()
    while n >= 0x80:
        out.append(n & 0x7F | 0x80)
        n >>= 7
    out.append(n)
    return bytes(out)


class Conn:
    def __init__(self, sock, args):
        self.sock, self.args = sock, args
        self.lock = threading.Lock()
        self.app = False
        self.alive = True

    def send(self, src, dst, ns, payload):
        with self.lock:
            try:
                self.sock.sendall(encode(src, dst, ns, payload))
            except OSError:
                self.alive = False

    def status(self):
        apps = [{"appId": APP_ID, "displayName": "Default Media Receiver", "sessionId": "sess-1",
                 "transportId": "web-1", "namespaces": [{"name": "urn:x-cast:com.google.cast.media"}]}] if self.app else []
        return {"type": "RECEIVER_STATUS", "requestId": 0, "status": {"applications": apps, "volume": {"level": 1, "muted": False}}}

    def read_exact(self, n):
        buf = b""
        while len(buf) < n:
            c = self.sock.recv(n - len(buf))
            if not c:
                raise EOFError
            buf += c
        return buf

    def run(self):
        threading.Thread(target=self.ping_loop, daemon=True).start()
        try:
            while True:
                n = struct.unpack(">I", self.read_exact(4))[0]
                m = decode(self.read_exact(n))
                ok = 1 in m and 5 in m and m.get(1) == 0 and m.get(5) == 0
                src, dst, ns = (m.get(k, b"").decode() for k in (2, 3, 4))
                payload = json.loads(m.get(6, b"{}").decode())
                typ = payload.get("type", "")
                say("MSG", ns.split(".")[-1], typ, "dst=" + dst)
                if not ok:
                    say("PB BAD missing required fields", sorted(m))
                else:
                    say("PB ok")
                self.handle(src, dst, ns, typ, payload)
        except (EOFError, OSError, ssl.SSLError, ValueError) as e:
            say("CLOSED", type(e).__name__)
        finally:
            self.alive = False

    def ping_loop(self):
        while self.alive:
            time.sleep(1.0)
            self.send("receiver-0", "sender-0", "urn:x-cast:com.google.cast.tp.heartbeat", {"type": "PING"})

    def handle(self, src, dst, ns, typ, p):
        rid = p.get("requestId", 0)
        if ns.endswith("heartbeat"):
            return
        if ns.endswith("tp.connection"):
            return
        if ns.endswith("receiver"):
            if typ == "GET_STATUS":
                st = self.status(); st["requestId"] = rid
                self.send("receiver-0", src, ns, st)
            elif typ == "LAUNCH":
                if p.get("appId") != APP_ID:
                    self.send("receiver-0", src, ns, {"type": "LAUNCH_ERROR", "requestId": rid, "reason": "NOT_FOUND"})
                    return
                self.app = True
                st = self.status(); st["requestId"] = rid
                self.send("receiver-0", src, ns, st)
            elif typ == "STOP":
                say("STOP", p.get("sessionId"))
                self.app = False
                st = self.status(); st["requestId"] = rid
                self.send("receiver-0", src, ns, st)
            return
        if ns.endswith("media") and typ == "LOAD":
            media = p.get("media", {})
            buffered = media.get("streamType") == "BUFFERED"
            if buffered and self.args.reject_buffered:
                say("LOAD", media.get("contentId"), media.get("streamType"), media.get("contentType"), "REJECTED")
                self.send(dst, src, ns, {"type": "LOAD_FAILED", "requestId": rid, "detailedErrorCode": 104})
                return
            say("LOAD", media.get("contentId"), media.get("streamType"), media.get("contentType"), "session=" + str(p.get("sessionId")),
                "dst=" + dst, "autoplay=" + str(p.get("autoplay")))
            self.send(dst, src, ns, {"type": "MEDIA_STATUS", "requestId": rid, "status": [
                {"mediaSessionId": 1, "playerState": "PLAYING", "currentTime": 0, "media": media}]})
            if buffered:
                threading.Thread(target=self.fetch_file, args=(media.get("contentId"),), daemon=True).start()
                if self.args.finish_after:
                    threading.Timer(self.args.finish_after, self.finish, args=(dst, src, ns, media)).start()
            elif not self.args.no_fetch:
                threading.Thread(target=self.fetch, args=(media.get("contentId"),), daemon=True).start()
            if self.args.leave_after:
                threading.Timer(self.args.leave_after, self.leave).start()
            if self.args.close_after:
                threading.Timer(self.args.close_after, self.drop).start()

    def finish(self, dst, src, ns, media):
        self.send(dst, src, ns, {"type": "MEDIA_STATUS", "requestId": 0, "status": [
            {"mediaSessionId": 1, "playerState": "IDLE", "idleReason": "FINISHED", "currentTime": 1, "media": media}]})

    def fetch_file(self, url):
        def get(rng):
            req = urllib.request.Request(url, headers={"Range": rng} if rng else {})
            with urllib.request.urlopen(req, timeout=15) as r:
                data = r.read()
                say("RANGE", r.status, r.headers.get("Content-Range"), len(data), r.headers.get("Accept-Ranges"), r.headers.get("Content-Type"))
                return data
        try:
            head = get("bytes=0-99")
            tail = get("bytes=-50")
            mid = get("bytes=100-199")
            whole = get(None)
            say("FILE", hashlib.sha256(whole).hexdigest(), len(whole), "tail-ok" if whole[-50:] == tail else "tail-BAD",
                "mid-ok" if whole[100:200] == mid else "mid-BAD", "head-ok" if whole[:100] == head else "head-BAD")
            try:
                get("bytes=999999999-")
            except urllib.error.HTTPError as e:
                say("RANGE", e.code, e.headers.get("Content-Range"), 0)
        except Exception as e:
            say("FETCH-ERROR", type(e).__name__, e)

    def leave(self):
        self.app = False
        self.send("receiver-0", "sender-0", "urn:x-cast:com.google.cast.receiver", self.status())

    def drop(self):
        try:
            self.sock.shutdown(socket.SHUT_RDWR)
        except OSError:
            pass
        self.sock.close()

    def fetch(self, url):
        if not url:
            return
        path = os.path.join(self.args.out, "fetched.mp4")
        total = 0
        t0 = time.time()
        try:
            with urllib.request.urlopen(url, timeout=15) as r, open(path, "wb") as f:
                while time.time() - t0 < self.args.fetch:
                    d = r.read(16384)
                    if not d:
                        break
                    f.write(d)
                    total += len(d)
        except Exception as e:
            say("FETCH-ERROR", type(e).__name__, e)
        say("FETCH", total)
        try:
            out = subprocess.run([self.args.ffprobe, "-v", "error", "-show_entries", "stream=codec_name,codec_type,width,height",
                                  "-of", "json", path], capture_output=True, text=True, timeout=30).stdout
            streams = json.loads(out).get("streams", [])
            say("PROBE", " ".join("%s:%s:%sx%s" % (s.get("codec_type"), s.get("codec_name"), s.get("width", 0), s.get("height", 0)) for s in streams))
        except Exception as e:
            say("PROBE-ERROR", type(e).__name__, e)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--cert", required=True)
    ap.add_argument("--key", required=True)
    ap.add_argument("--out", default=os.environ.get("TEMP", "."))
    ap.add_argument("--fetch", type=float, default=4.0)
    ap.add_argument("--leave-after", type=float, default=0)
    ap.add_argument("--close-after", type=float, default=0)
    ap.add_argument("--ffprobe", default="ffprobe")
    ap.add_argument("--max-conns", type=int, default=1)
    ap.add_argument("--reject-buffered", action="store_true", help="answer a BUFFERED LOAD (a file) with LOAD_FAILED")
    ap.add_argument("--finish-after", type=float, default=0, help="seconds after a BUFFERED LOAD to report IDLE/FINISHED")
    ap.add_argument("--no-fetch", action="store_true", help="answer PLAYING but never pull the stream (a firewall in the way)")
    args = ap.parse_args()
    ctx = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    ctx.load_cert_chain(args.cert, args.key)
    srv = socket.socket()
    srv.bind(("127.0.0.1", 0))        # loopback only: a real TV can never reach this
    srv.listen(5)
    say("READY", srv.getsockname()[1])
    for _ in range(args.max_conns):
        c, _a = srv.accept()
        try:
            conn = Conn(ctx.wrap_socket(c, server_side=True), args)
        except ssl.SSLError as e:
            say("TLS-ERROR", e)
            continue
        say("CONNECTED")
        threading.Thread(target=conn.run, daemon=True).start()
    time.sleep(args.fetch + 40)   # the test kills us when it is done


if __name__ == "__main__":
    main()
