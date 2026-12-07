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
  - Chrome Mirroring (app 0F5096E8): accepts the Cast Streaming OFFER on urn:x-cast:com.google.cast.webrtc, checks every field a real receiver
    reads, answers with a UDP port, then receives the RTP-like packets, reassembles frames, AES-CTR decrypts them with the offered key and
    prints FRAME <audio|video> <id> <key|delta> <bytes> <sha1> (video frames go to mirror.h264 for ffprobe; PROBE-H264 at the end of --fetch
    seconds), sends RTCP feedback (checkpoint, NACKs for packets missing for 60 ms) and prints SR <name> for every sender report.
    --drop-packet N drops the Nth video packet once (the sender must answer the NACK); --pli-after S sends a picture loss indication.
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
import hashlib as _h

APP_ID = "CC1AD845"
MIRROR_APP_ID = "0F5096E8"
NS_WEBRTC = "urn:x-cast:com.google.cast.webrtc"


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
        self.mirror = False
        self.mirror_rx = None
        self.vol = {"level": 1, "muted": False}
        self.mstate, self.mpos, self.mt, self.mmedia = "IDLE", 0.0, time.time(), {}

    def send(self, src, dst, ns, payload):
        with self.lock:
            try:
                self.sock.sendall(encode(src, dst, ns, payload))
            except OSError:
                self.alive = False

    def status(self):
        if self.app and self.mirror:
            apps = [{"appId": MIRROR_APP_ID, "displayName": "Chrome Mirroring", "sessionId": "sess-2",
                     "transportId": "web-2", "namespaces": [{"name": NS_WEBRTC}]}]
        else:
            apps = [{"appId": APP_ID, "displayName": "Default Media Receiver", "sessionId": "sess-1",
                     "transportId": "web-1", "namespaces": [{"name": "urn:x-cast:com.google.cast.media"}]}] if self.app else []
        return {"type": "RECEIVER_STATUS", "requestId": 0, "status": {"applications": apps, "volume": dict(self.vol)}}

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
                if p.get("appId") == MIRROR_APP_ID and self.args.mirror:
                    self.app = True
                    self.mirror = True
                    st = self.status(); st["requestId"] = rid
                    self.send("receiver-0", src, ns, st)
                    return
                if p.get("appId") != APP_ID:
                    self.send("receiver-0", src, ns, {"type": "LAUNCH_ERROR", "requestId": rid, "reason": "NOT_FOUND"})
                    return
                self.app = True
                st = self.status(); st["requestId"] = rid
                self.send("receiver-0", src, ns, st)
            elif typ == "SET_VOLUME":
                v = p.get("volume", {})
                if "level" in v: self.vol["level"] = v["level"]
                if "muted" in v: self.vol["muted"] = v["muted"]
                say("VOLUME", self.vol["level"], self.vol["muted"])
                st = self.status(); st["requestId"] = rid
                self.send("receiver-0", src, ns, st)
            elif typ == "STOP":
                say("STOP", p.get("sessionId"))
                self.app = False
                st = self.status(); st["requestId"] = rid
                self.send("receiver-0", src, ns, st)
            return
        if ns.endswith("media") and typ in ("GET_STATUS", "PLAY", "PAUSE", "SEEK"):
            pos = self.position()
            if typ == "PAUSE": self.mstate = "PAUSED"; self.mpos = pos
            elif typ == "PLAY": self.mstate = "PLAYING"; self.mpos = pos
            elif typ == "SEEK": self.mpos = float(p.get("currentTime", 0)); self.mstate = p.get("resumeState") == "PLAYBACK_PAUSE" and "PAUSED" or self.mstate
            self.mt = time.time()
            if typ != "GET_STATUS": say("CTRL", typ, round(self.mpos, 2), self.mstate, "id=" + str(p.get("mediaSessionId")))
            self.send(dst, src, ns, self.media_status(rid))
            return
        if ns == NS_WEBRTC and typ == "OFFER":
            self.on_offer(src, dst, p)
            return
        if ns.endswith("media") and typ == "LOAD":
            media = p.get("media", {})
            buffered = media.get("streamType") == "BUFFERED"
            if self.args.stale_cancel:
                # a TV that cannot decode the file: it goes IDLE without a word, and tells (LOAD_CANCELLED) about each LOAD only when the next one replaces it
                prev = getattr(self, "pending_load", None)
                if prev is not None:
                    say("LOAD", "CANCELLED-BY-NEXT", "id=" + str(prev))
                    self.send(dst, src, ns, {"type": "LOAD_CANCELLED", "requestId": prev, "itemId": 1})
                    self.pending_load = None
                if buffered:
                    say("LOAD", media.get("contentId"), media.get("streamType"), media.get("contentType"), "STALE-IDLE")
                    self.pending_load = rid
                    self.send(dst, src, ns, {"type": "MEDIA_STATUS", "requestId": rid, "status": [{"mediaSessionId": 1, "playbackRate": 1, "playerState": "IDLE", "currentTime": 0, "media": media}]})
                    threading.Thread(target=self.fetch_file, args=(media.get("contentId"),), daemon=True).start()
                    return
                self.pending_load = rid
            if buffered and self.args.reject_buffered:
                say("LOAD", media.get("contentId"), media.get("streamType"), media.get("contentType"), "REJECTED")
                self.send(dst, src, ns, {"type": "LOAD_FAILED", "requestId": rid, "detailedErrorCode": 104})
                return
            self.mmedia = dict(media); self.mmedia["duration"] = self.args.duration
            self.mstate, self.mpos, self.mt = "PLAYING", 0.0, time.time()
            say("LOAD", media.get("contentId"), media.get("streamType"), media.get("contentType"), "session=" + str(p.get("sessionId")),
                "dst=" + dst, "autoplay=" + str(p.get("autoplay")))
            self.send(dst, src, ns, self.media_status(rid))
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


    def position(self):
        return self.mpos + (time.time() - self.mt if self.mstate == "PLAYING" else 0)

    def media_status(self, rid):
        return {"type": "MEDIA_STATUS", "requestId": rid, "status": [
            {"mediaSessionId": 1, "playerState": self.mstate, "currentTime": round(self.position(), 3), "media": self.mmedia,
             "volume": dict(self.vol), "supportedMediaCommands": 15}]}

    def on_offer(self, src, dst, p):
        offer = p.get("offer", {})
        streams = offer.get("supportedStreams", [])
        problems = []
        if offer.get("castMode") != "mirroring":
            problems.append("castMode")
        for st in streams:
            for k in ("index", "type", "rtpPayloadType", "ssrc", "targetDelay", "aesKey", "aesIvMask", "timeBase", "rtpProfile"):
                if k not in st:
                    problems.append("%s.%s" % (st.get("type"), k))
            try:
                if len(bytes.fromhex(st["aesKey"])) != 16 or len(bytes.fromhex(st["aesIvMask"])) != 16:
                    problems.append("key length")
            except Exception:
                problems.append("hex")
            if st.get("type") == "video_source":
                for k in ("codecName", "maxFrameRate", "maxBitRate", "resolutions"):
                    if k not in st:
                        problems.append("video.%s" % k)
            if st.get("type") == "audio_source":
                for k in ("codecName", "channels", "bitRate"):
                    if k not in st:
                        problems.append("audio.%s" % k)
        say("OFFER", "streams=%d" % len(streams), "BAD " + ",".join(problems) if problems else "ok",
            " ".join("%s/%s/pt%s/delay%s" % (s_.get("type"), s_.get("codecName"), s_.get("rtpPayloadType"), s_.get("targetDelay")) for s_ in streams))
        for st in streams:
            if st.get("type") == "video_source" and ((self.args.max_kbps and int(st.get("maxBitRate", 0)) > self.args.max_kbps * 1000) or (self.args.max_fps and int(str(st.get("maxFrameRate", "0")).split("/")[0]) > self.args.max_fps)):
                say("OFFER", "REFUSED", "maxBitRate %s maxFrameRate %s" % (st.get("maxBitRate"), st.get("maxFrameRate")))
                self.send(dst, src, NS_WEBRTC, {"type": "ANSWER", "seqNum": p.get("seqNum"), "result": "error", "error": {"description": "unsupported offer"}})
                return
        rx = MirrorRx(self, streams, self.args)
        self.mirror_rx = rx
        self.send(dst, src, NS_WEBRTC, {"type": "ANSWER", "seqNum": p.get("seqNum"), "result": "ok", "answer": {
            "castMode": "mirroring", "udpPort": rx.port, "sendIndexes": [s_["index"] for s_ in streams],
            "ssrcs": [(s_["ssrc"] + 1) for s_ in streams],
            "display": {"dimensions": {"width": 1920, "height": 1080, "frameRate": "60"}, "scaling": "sender"}}})
        rx.start()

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


class MirrorRx:
    """The UDP side of a fake Chrome Mirroring receiver."""

    def __init__(self, conn, streams, args):
        from cryptography.hazmat.primitives.ciphers import Cipher, algorithms, modes
        self._C, self._A, self._M = Cipher, algorithms, modes
        self.args = args
        self.sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.sock.bind(("127.0.0.1", 0))
        self.port = self.sock.getsockname()[1]
        self.sock.settimeout(0.05)
        self.streams = {}
        for st in streams:
            self.streams[st["ssrc"]] = {"name": "video" if st["type"] == "video_source" else "audio", "key": bytes.fromhex(st["aesKey"]),
                                        "mask": bytes.fromhex(st["aesIvMask"]), "recv_ssrc": st["ssrc"] + 1, "frames": {}, "done": set(),
                                        "ckpt": -1, "highest": -1, "first_seen": {}, "sr": 0, "dropped": False, "vpk": 0, "nacked": {}, "n": 0}
        self.peer = None
        self.alive = True
        self.vout = open(os.path.join(args.out, "mirror.h264"), "wb")

    def start(self):
        threading.Thread(target=self.loop, daemon=True).start()

    def expand(self, st, low):
        base = st["highest"] if st["highest"] >= 0 else 0
        cand = (base & ~0xFF) | low
        if cand > base + 128:
            cand -= 256
        elif cand < base - 128:
            cand += 256
        return max(cand, 0)

    def loop(self):
        last_fb = time.time()
        pli_sent = False
        t0 = time.time()
        while self.alive:
            try:
                data, addr = self.sock.recvfrom(4096)
                self.peer = addr
                self.on_packet(data)
            except socket.timeout:
                pass
            except OSError:
                return
            now = time.time()
            if self.peer and now - last_fb > 0.1:
                last_fb = now
                for ssrc, st in self.streams.items():
                    self.feedback(ssrc, st)
            if self.args.pli_after and not pli_sent and now - t0 > self.args.pli_after and self.peer:
                pli_sent = True
                for ssrc, st in self.streams.items():
                    if st["name"] == "video":
                        self.sock.sendto(struct.pack(">BBHII", 0x81, 206, 2, st["recv_ssrc"], ssrc), self.peer)
                        say("PLI-SENT")

    def on_packet(self, d):
        if len(d) < 8:
            return
        pt = d[1]
        if 200 <= pt <= 207:
            if pt == 200:
                ssrc = struct.unpack(">I", d[4:8])[0]
                st = self.streams.get(ssrc)
                if st:
                    st["sr"] += 1
                    if st["sr"] == 1:
                        say("SR", st["name"], "ntp=%d" % struct.unpack(">I", d[8:12])[0], "rtp=%d" % struct.unpack(">I", d[16:20])[0])
            return
        if len(d) < 19 or d[0] != 0x80:
            say("RTP-BAD short/version")
            return
        ssrc = struct.unpack(">I", d[8:12])[0]
        st = self.streams.get(ssrc)
        if not st:
            return
        flags, fid8, pid, maxpid, ref8 = d[12], d[13], struct.unpack(">H", d[14:16])[0], struct.unpack(">H", d[16:18])[0], d[18]
        if not flags & 0x40:
            say("RTP-BAD no reference flag")
        hdr = 19 + (4 if flags & 0x3F else 0)
        if st["name"] == "video":
            st["vpk"] += 1
            if self.args.drop_packet and st["vpk"] == self.args.drop_packet and not st["dropped"]:
                st["dropped"] = True
                say("DROPPED video packet", st["vpk"])
                return
        fid = self.expand(st, fid8)
        if fid in st["done"] or fid <= st["ckpt"]:
            return
        if fid > st["highest"]:
            st["highest"] = fid
        fr = st["frames"].setdefault(fid, {"pk": {}, "max": maxpid, "key": bool(flags & 0x80), "marker": 0, "t": time.time()})
        fr["pk"][pid] = d[hdr:]
        if d[1] & 0x80:
            fr["marker"] = 1
        if len(fr["pk"]) == fr["max"] + 1:
            self.complete(ssrc, st, fid, fr)

    def complete(self, ssrc, st, fid, fr):
        data = b"".join(fr["pk"][i] for i in range(fr["max"] + 1))
        nonce = bytearray(16)
        struct.pack_into(">I", nonce, 8, fid & 0xFFFFFFFF)
        nonce = bytes(a ^ b for a, b in zip(nonce, st["mask"]))
        dec = self._C(self._A.AES(st["key"]), self._M.CTR(nonce)).decryptor()
        plain = dec.update(data) + dec.finalize()
        st["done"].add(fid)
        del st["frames"][fid]
        while st["ckpt"] + 1 in st["done"]:
            st["ckpt"] += 1
            st["done"].discard(st["ckpt"])
        st["n"] += 1
        if st["name"] == "video":
            self.vout.write(plain)
            self.vout.flush()
        if st["n"] <= 3 or st["n"] % 100 == 0:
            say("FRAME", st["name"], fid, "key" if fr["key"] else "delta", len(plain), _h.sha1(plain).hexdigest()[:12],
                "annexb" if plain[:3] == b"\x00\x00\x01" or plain[:4] == b"\x00\x00\x00\x01" else "raw")

    def feedback(self, ssrc, st):
        now = time.time()
        losses = []
        for fid, fr in list(st["frames"].items()):
            if now - fr["t"] > 0.06 and len(fr["pk"]) < fr["max"] + 1 and len(losses) < 8:
                for pid in range(fr["max"] + 1):
                    if pid not in fr["pk"] and len(losses) < 8:
                        losses.append((fid, pid))
        # frames that never started at all (every packet lost) between the checkpoint and the highest one
        for fid in range(st["ckpt"] + 1, st["highest"]):
            if fid not in st["done"] and fid not in st["frames"] and len(losses) < 8:
                losses.append((fid, 0xFFFF))
        body = struct.pack(">II", st["recv_ssrc"], ssrc) + b"CAST" + bytes([st["ckpt"] & 0xFF, len(losses)]) + struct.pack(">H", 200)
        for fid, pid in losses:
            body += bytes([fid & 0xFF]) + struct.pack(">H", pid) + b"\x00"
            if pid != 0xFFFF:
                say("NACK", st["name"], fid, pid)
        body += b"CST2" + bytes([0, 2, 0, 0])
        pkt = bytes([0x8F, 206]) + struct.pack(">H", len(body) // 4) + body
        try:
            self.sock.sendto(pkt, self.peer)
            rr = struct.pack(">BBHI", 0x80, 201, 1, st["recv_ssrc"])
            self.sock.sendto(rr, self.peer)
        except OSError:
            pass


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
    ap.add_argument("--stale-cancel", action="store_true", help="a BUFFERED LOAD goes IDLE silently; every LOAD is answered with LOAD_CANCELLED only when the next LOAD arrives (the real TV's way of refusing HEVC)")
    ap.add_argument("--reject-buffered", action="store_true", help="answer a BUFFERED LOAD (a file) with LOAD_FAILED")
    ap.add_argument("--finish-after", type=float, default=0, help="seconds after a BUFFERED LOAD to report IDLE/FINISHED")
    ap.add_argument("--duration", type=float, default=120.0, help="the duration the fake TV reports for a LOADed file (seconds)")
    ap.add_argument("--no-fetch", action="store_true", help="answer PLAYING but never pull the stream (a firewall in the way)")
    ap.add_argument("--mirror", action="store_true", help="accept Chrome Mirroring (0F5096E8): OFFER / ANSWER and the UDP stream")
    ap.add_argument("--max-kbps", type=int, default=0, help="refuse a mirroring OFFER whose video maxBitRate is above this (kbit/s)")
    ap.add_argument("--max-fps", type=int, default=0, help="refuse a mirroring OFFER whose video maxFrameRate is above this")
    ap.add_argument("--drop-packet", type=int, default=0, help="drop the Nth video packet once")
    ap.add_argument("--pli-after", type=float, default=0, help="seconds after the OFFER to send a picture loss indication")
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
