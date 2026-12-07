"""Offline latency probe for the cast sender's two ffmpeg chains (no TV, no screen, no sound is played).

  python lag_probe.py video [seconds] [x264|qsv] [fps] [kbps]   frames written at fps (30) -> the widget's x264 chain -> Annex-B on a pipe
  python lag_probe.py audio [seconds]              10 ms PCM chunks at real time -> the widget's Opus chain -> RTP on loopback UDP

Prints, per chain, how long after a sample / frame was handed to ffmpeg (= its "capture time") the widget sees it: the minimum is the
chain's fixed delay, the rest is jitter. These are the numbers behind CsPipeline.VideoLagSec / AudioLagSec (the capture time of a frame
is taken as its arrival time minus that fixed delay)."""
import os, socket, subprocess, sys, threading, time
import numpy as np

FF = os.environ.get("FFMPEG") or r"C:\Users\Roy\AppData\Local\Microsoft\WinGet\Packages\Gyan.FFmpeg_Microsoft.Winget.Source_8wekyb3d8bbwe\ffmpeg-8.1.2-full_build\bin\ffmpeg.exe"


def stats(name, xs):
    xs = sorted(xs)
    if not xs:
        print(name, "no data"); return
    q = lambda p: xs[min(len(xs) - 1, int(len(xs) * p))]
    print("%-34s n=%d  min %.1f ms  median %.1f  p90 %.1f  max %.1f" % (name, len(xs), xs[0] * 1000, q(0.5) * 1000, q(0.9) * 1000, xs[-1] * 1000))


def spin(t):
    while True:
        d = t - time.perf_counter()
        if d <= 0: return
        time.sleep(d - 0.002 if d > 0.004 else 0)


def video(secs, enc, FPS=30, KB=5000):
    W, H = 1920, 1080
    args = [FF, "-hide_banner", "-loglevel", "warning", "-nostdin", "-fflags", "+nobuffer", "-flags", "+low_delay",
            "-f", "rawvideo", "-pix_fmt", "bgra", "-video_size", "%dx%d" % (W, H), "-framerate", str(FPS), "-i", "-",
            "-vf", "format=" + ("nv12" if enc == "qsv" else "yuv420p"), "-fps_mode", "cfr", "-r", str(FPS)]
    K = "%dk" % KB; B = "%dk" % (KB // 3); G = str(FPS)
    if enc == "qsv":
        args += ["-c:v", "h264_qsv", "-preset", "veryfast", "-profile:v", "main", "-level", "42" if FPS > 30 else "40", "-bf", "0", "-look_ahead", "0", "-async_depth", "1",
                 "-b:v", K, "-maxrate", K, "-bufsize", B, "-g", G]
    else:
        args += ["-c:v", "libx264", "-preset", "ultrafast", "-tune", "zerolatency", "-profile:v", "main", "-level", "4.2" if FPS > 30 else "4.0", "-bf", "0", "-sc_threshold", "0",
                 "-b:v", K, "-maxrate", K, "-bufsize", B, "-g", G, "-keyint_min", G, "-x264-params", "repeat-headers=1"]
    args += ["-bsf:v", "dump_extra=freq=keyframe,h264_metadata=aud=insert", "-flush_packets", "1", "-f", "h264", "pipe:1"]
    p = subprocess.Popen(args, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, bufsize=0)
    frames = []
    yy, xx = np.mgrid[0:H, 0:W]
    for k in range(30):   # 30 distinct synthetic frames
        f = np.zeros((H, W, 4), np.uint8)
        f[..., 0] = (xx + k * 24) % 256; f[..., 1] = (yy * 2 + k * 9) % 256; f[..., 2] = ((xx + yy) // 3 + k * 5) % 256; f[..., 3] = 255
        frames.append(f.tobytes())
    chunks = []   # (time, data)
    def rd():
        while True:
            b = p.stdout.read(65536)
            if not b: return
            chunks.append((time.perf_counter(), b))
    t = threading.Thread(target=rd, daemon=True); t.start()
    t0 = time.perf_counter() + 0.3
    n = int(secs * FPS)
    for k in range(n):
        spin(t0 + k / FPS)
        p.stdin.write(frames[k % 30])
    p.stdin.close()
    time.sleep(1.0)
    p.kill()
    # find the AUDs (00 00 01 09) and the time of the chunk that held each one's first byte
    data = b""; marks = []   # (offset, time)
    for tm, b in chunks:
        marks.append((len(data), tm)); data += b
    import bisect
    offs = [m[0] for m in marks]
    auds = []; i = 0
    while True:
        i = data.find(b"\x00\x00\x01\x09", i)
        if i < 0: break
        auds.append(i); i += 4
    def tof(o):  # time the byte at o was read
        j = bisect.bisect_right(offs, o) - 1
        return marks[j][1]
    first = [tof(a) for a in auds]
    skip = 40 if FPS <= 30 else 80
    lag_first = [first[k] - (t0 + k / FPS) for k in range(skip, len(auds))]
    lag_emit = [first[k + 1] - (t0 + k / FPS) for k in range(skip, len(auds) - 1)]
    print("video %s 1080p, input pace %d fps, %d kbps, %d frames out" % (enc, FPS, KB, len(auds)))
    stats("frame handed in -> first byte seen", lag_first)
    stats("frame handed in -> emitted (next AUD)", lag_emit)


def audio(secs):
    sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM); sock.bind(("127.0.0.1", 0)); port = sock.getsockname()[1]
    args = [FF, "-hide_banner", "-loglevel", "warning", "-fflags", "+nobuffer", "-flags", "+low_delay", "-probesize", "32", "-analyzeduration", "0",
            "-f", "f32le", "-ar", "48000", "-ac", "2", "-i", "pipe:0",
            "-af", "aresample=48000", "-ac", "2", "-c:a", "libopus", "-b:a", "128k", "-application", "audio", "-frame_duration", os.environ.get("AFD", "10"), "-vbr", "on",
            "-flush_packets", "1", "-f", "rtp", "-rtpflags", "skip_rtcp", "-payload_type", "97", "rtp://127.0.0.1:%d" % port]
    p = subprocess.Popen(args, stdin=subprocess.PIPE, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, bufsize=0)
    pk = []
    def rd():
        sock.settimeout(1.0)
        while True:
            try: b = sock.recv(4096)
            except socket.timeout: return
            pk.append((time.perf_counter(), int.from_bytes(b[4:8], "big"), len(b)))
    t = threading.Thread(target=rd, daemon=True); t.start()
    CH = 480
    tt = np.arange(CH * 4000) / 48000.0
    sig = (0.3 * np.sin(2 * np.pi * 440 * tt)).astype(np.float32)
    stereo = np.repeat(sig[:, None], 2, axis=1)
    t0 = time.perf_counter() + 0.3
    n = int(secs * 100)
    for k in range(n):
        spin(t0 + (k + 1) * 0.010)          # a 10 ms chunk is delivered once it is complete
        p.stdin.write(stereo[(k % 4000) * CH:(k % 4000 + 1) * CH].tobytes())
    p.stdin.close(); time.sleep(1.0); p.kill()
    r0 = pk[0][1]
    lag = [tm - (t0 + ((r - r0) & 0xFFFFFFFF) / 48000.0) for tm, r, _ in pk[100:]]
    print("audio opus %s ms frames, 10 ms chunks fed in real time, %d packets" % (os.environ.get("AFD", "10"), len(pk)))
    stats("sample captured -> packet seen", lag)
    gaps = [pk[i + 1][0] - pk[i][0] for i in range(100, len(pk) - 1)]
    stats("packet spacing", gaps)
    print("first packet seen %.1f ms after the first chunk was complete, rtp ts step %d" % ((pk[0][0] - (t0 + 0.010)) * 1000, pk[1][1] - pk[0][1]))


if __name__ == "__main__":
    mode = sys.argv[1] if len(sys.argv) > 1 else "video"
    secs = float(sys.argv[2]) if len(sys.argv) > 2 else 8
    video(secs, sys.argv[3] if len(sys.argv) > 3 else "x264", int(sys.argv[4]) if len(sys.argv) > 4 else 30, int(sys.argv[5]) if len(sys.argv) > 5 else 5000) if mode == "video" else audio(secs)
