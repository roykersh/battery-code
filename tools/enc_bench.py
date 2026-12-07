"""Offline encoder bench for the cast's video chains: the real screen (ddagrab) at the given fps through each chain into a pipe, 20 s.
  python enc_bench.py [fps] [kbps] [seconds] [kinds...]      kinds: x264 qsv-hw qsv-sw (default all three)
Prints, per chain: frames out, achieved fps, inter-frame gap p50/p99/max (a stall shows as a big max), and the ffmpeg process's CPU seconds."""
import os, subprocess, sys, time, re, threading

FF = os.environ.get("FFMPEG") or r"C:\Users\Roy\AppData\Local\Microsoft\WinGet\Packages\Gyan.FFmpeg_Microsoft.Winget.Source_8wekyb3d8bbwe\ffmpeg-8.1.2-full_build\bin\ffmpeg.exe"
fps = int(sys.argv[1]) if len(sys.argv) > 1 else 60
kb = int(sys.argv[2]) if len(sys.argv) > 2 else 14000
secs = float(sys.argv[3]) if len(sys.argv) > 3 else 20
kinds = sys.argv[4:] or ["x264", "qsv-hw", "qsv-sw"]
K = "%dk" % kb; B = "%dk" % (kb // 3); G = str(fps)
lvl4 = "4.2" if fps > 30 else "4.0"; lq = "42" if fps > 30 else "40"
CHAINS = {
 "x264": ("hwdownload,format=bgra,scale=1728:1080:flags=fast_bilinear,pad=1920:1080:(ow-iw)/2:(oh-ih)/2:color=black,format=yuv420p",
          ["-c:v", "libx264", "-preset", "ultrafast", "-tune", "zerolatency", "-profile:v", "main", "-level", lvl4, "-bf", "0", "-sc_threshold", "0", "-b:v", K, "-maxrate", K, "-bufsize", B, "-g", G, "-keyint_min", G, "-x264-params", "repeat-headers=1"]),
 "qsv-hw": ("hwmap=derive_device=qsv,vpp_qsv=w=1728:h=1080:format=nv12,hwdownload,format=nv12,pad=1920:1080:(ow-iw)/2:(oh-ih)/2:color=black",
          ["-c:v", "h264_qsv", "-preset", "veryfast", "-profile:v", "main", "-level", lq, "-bf", "0", "-look_ahead", "0", "-async_depth", "1", "-b:v", K, "-maxrate", K, "-bufsize", B, "-g", G]),
 "qsv-sw": ("hwdownload,format=bgra,scale=1728:1080:flags=fast_bilinear,pad=1920:1080:(ow-iw)/2:(oh-ih)/2:color=black,format=nv12",
          ["-c:v", "h264_qsv", "-preset", "veryfast", "-profile:v", "main", "-level", lq, "-bf", "0", "-look_ahead", "0", "-async_depth", "1", "-b:v", K, "-maxrate", K, "-bufsize", B, "-g", G]),
}
for kind in kinds:
    vf, enc = CHAINS[kind]
    a = [FF, "-hide_banner", "-loglevel", "warning", "-nostdin", "-fflags", "+nobuffer", "-flags", "+low_delay", "-f", "lavfi", "-i", "ddagrab=output_idx=0:framerate=%d:draw_mouse=1" % fps,
         "-vf", vf, "-fps_mode", "cfr", "-r", str(fps)] + enc + ["-bsf:v", "dump_extra=freq=keyframe,h264_metadata=aud=insert", "-flush_packets", "1", "-f", "h264", "pipe:1"]
    t0 = time.perf_counter()
    p = subprocess.Popen(a, stdout=subprocess.PIPE, stderr=subprocess.PIPE, bufsize=0)
    errs = []
    threading.Thread(target=lambda: errs.append(p.stderr.read()), daemon=True).start()
    buf = b""; times = []; total = 0
    while time.perf_counter() - t0 < secs:
        b = p.stdout.read(65536)
        if not b: break
        now = time.perf_counter(); total += len(b)
        start = max(0, len(buf) - 3); buf = buf[start:] + b
        n = buf.count(b"\x00\x00\x01\x09")
        times += [now] * n
        buf = buf[-3:]
    p.kill(); p.wait()
    import ctypes
    gaps = sorted(times[i + 1] - times[i] for i in range(len(times) - 1) if times[i + 1] > times[i])   # chunks that carried several AUDs share a time: only real gaps
    nfr = len(times)
    el = times[-1] - times[0] if nfr > 1 else 1
    q = lambda f: gaps[min(len(gaps) - 1, int(len(gaps) * f))] * 1000 if gaps else 0
    print("%-7s %dfps %dk: %d frames in %.1fs = %.1f fps, %.1f Mbit/s, gap p50 %.1f p99 %.1f max %.1f ms%s" % (kind, fps, kb, nfr, el, nfr / el, total * 8 / el / 1e6, q(0.5), q(0.99), gaps[-1] * 1000 if gaps else 0,
          "  ERR: " + errs[0].decode(errors="ignore")[-200:].strip() if errs and errs[0].strip() else ""))
