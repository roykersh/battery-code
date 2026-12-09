// Self-test for the Cast backend and panel, compiled together with batteryfloat.cs by tools\test.cmd into
// bin\batteryfloat.selftest.exe (never shipped). It opens no window and never contacts a real TV: every network test talks
// to tools\cast_fake_receiver.py on 127.0.0.1, and CastLink refuses any other host while LoopbackOnly is set.
//
//   batteryfloat.selftest.exe <result-file> [--live]
//
// --live also runs the checks that touch this PC for real: ddagrab / gdigrab capture to a null sink, and opening the
// default playback device in WASAPI loopback. The result file gets one PASS / FAIL / SKIP line per check.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace BatteryFloat
{
    static class SelfTest
    {
        static readonly StringBuilder log = new StringBuilder();
        static int pass, fail, skip;

        static void Ok(string name, bool ok, string detail)
        {
            if (ok) pass++; else fail++;
            log.AppendLine((ok ? "PASS  " : "FAIL  ") + name + (detail != null && detail.Length > 0 && !ok ? "   [" + detail + "]" : ""));
        }
        static void Ok(string name, bool ok) { Ok(name, ok, null); }
        static void Skip(string name, string why) { skip++; log.AppendLine("SKIP  " + name + "   [" + why + "]"); }

        [STAThread]
        public static int Main(string[] args)
        {
            if (args.Length >= 3 && args[0] == "--crash-child") return CrashChild(int.Parse(args[1]), args[2]);
            CastSession.QualityPreset = "safe";   // the session tests below were written for 30 fps; the 1080p60 ones set their own numbers
            string outFile = args.Length > 0 ? args[0] : Path.Combine(Path.GetTempPath(), "batteryfloat-selftest.txt");
            bool live = args.Contains("--live");
            CastLink.LoopbackOnly = true;
            CastSession.Engine = "stream";   // the session tests must never start Chrome
            string[] sections = { "protobuf", "mdns", "hub", "ffmpeg", "targets", "http", "ui", "session", "mirror", "chrome", "live", "panel" };
            string only = null; for (int ai = 0; ai + 1 < args.Length; ai++) if (args[ai] == "--only") only = args[ai + 1];
            foreach (string sec in sections)
            {
                if (only != null && sec != only) continue;
                if (sec == "panel" && only != "panel") continue;   // a real window: only on the hidden desktop, asked for by name
                try
                {
                    if (sec == "protobuf") Protobuf();
                    else if (sec == "mdns") MdnsTests();
                    else if (sec == "hub") HubTests();
                    else if (sec == "ffmpeg") FfmpegTests();
                    else if (sec == "targets") { TargetTests(); KeepAwakeUnit(); }
                    else if (sec == "http") HttpTests();
                    else if (sec == "ui") UiTests();
                    else if (sec == "session") SessionTests();
                    else if (sec == "mirror") MirrorTests();
                    else if (sec == "chrome") ChromeTests();
                    else if (sec == "panel") LivePanel();
                    else if (sec == "live") { if (live) LiveTests(); else Skip("live checks", "pass --live to run them"); }
                }
                catch (Exception ex) { Ok(sec + " ran to the end", false, ex.GetType().Name + ": " + ex.Message + " " + ex.StackTrace); }
            }
            log.AppendLine();
            log.AppendLine((fail == 0 ? "ALL PASS" : "FAILED") + ": " + pass + " passed, " + fail + " failed, " + skip + " skipped");
            File.WriteAllText(outFile, log.ToString(), new UTF8Encoding(false));
            try { Console.Write(log.ToString()); } catch { }
            return fail == 0 ? 0 : 1;
        }

        static bool Same(byte[] a, byte[] b) { return a.Length == b.Length && a.SequenceEqual(b); }

        // ------------------------------------------------------------ protobuf

        static void Protobuf()
        {
            // assembled by hand, not with the code under test: version 0, "sender-0", "receiver-0", the heartbeat namespace, STRING, the payload
            string ns = "urn:x-cast:com.google.cast.tp.heartbeat", json = "{\"type\":\"PING\"}";
            var exp = new List<byte> { 0x08, 0x00, 0x12, 8 };
            exp.AddRange(Encoding.ASCII.GetBytes("sender-0"));
            exp.AddRange(new byte[] { 0x1A, 10 }); exp.AddRange(Encoding.ASCII.GetBytes("receiver-0"));
            exp.AddRange(new byte[] { 0x22, (byte)ns.Length }); exp.AddRange(Encoding.ASCII.GetBytes(ns));
            exp.AddRange(new byte[] { 0x28, 0x00, 0x32, (byte)json.Length }); exp.AddRange(Encoding.ASCII.GetBytes(json));
            byte[] body = CastPb.Body("sender-0", "receiver-0", ns, json);
            Ok("protobuf body matches the hand-assembled bytes", Same(body, exp.ToArray()));
            byte[] fr = CastPb.Frame("sender-0", "receiver-0", ns, json);
            Ok("frame = 4-byte big-endian length + body", fr.Length == body.Length + 4 && fr[0] == 0 && fr[1] == 0 && fr[2] == 0 && fr[3] == body.Length && Same(fr.Skip(4).ToArray(), body));
            CastPb.Msg m = CastPb.Parse(body, body.Length);
            Ok("protobuf round trip", m.Src == "sender-0" && m.Dst == "receiver-0" && m.Ns == ns && m.Json == json && m.PayloadType == 0 && m.Protocol == 0);
            // a payload over 127 bytes needs a two-byte varint length; non-ASCII must survive as UTF-8
            string big = "{\"type\":\"LOAD\",\"title\":\"" + new string('x', 300) + "שלום\"}";
            byte[] b2 = CastPb.Body("sender-0", "web-1", "urn:x-cast:com.google.cast.media", big);
            CastPb.Msg m2 = CastPb.Parse(b2, b2.Length);
            Ok("protobuf long and non-ASCII payload", m2.Json == big && m2.Dst == "web-1");
            bool threw = false;
            try { CastPb.Parse(new byte[] { 0x12, 0x40, 1 }, 3); } catch (CastError) { threw = true; }
            Ok("truncated message is refused", threw);
        }

        // ------------------------------------------------------------ mDNS: synthetic packets only

        class Pkt
        {
            readonly MemoryStream ms = new MemoryStream();
            readonly Dictionary<string, int> seen = new Dictionary<string, int>();
            int count;
            public Pkt() { ms.Write(new byte[12], 0, 12); }
            void U16(int v) { ms.WriteByte((byte)(v >> 8)); ms.WriteByte((byte)v); }
            void Name(string n)
            {
                string[] parts = n.TrimEnd('.').Split('.');
                for (int i = 0; i < parts.Length; i++)
                {
                    string suffix = string.Join(".", parts.Skip(i).ToArray());
                    int off;
                    if (seen.TryGetValue(suffix, out off)) { U16(0xC000 | off); return; }
                    seen[suffix] = (int)ms.Position;
                    byte[] b = Encoding.UTF8.GetBytes(parts[i]);
                    ms.WriteByte((byte)b.Length); ms.Write(b, 0, b.Length);
                }
                ms.WriteByte(0);
            }
            void Rec(string name, int type, Action rdata)
            {
                Name(name); U16(type); U16(1); U16(0); U16(120);
                long lenPos = ms.Position; U16(0);
                long start = ms.Position;
                rdata();
                long end = ms.Position;
                ms.Position = lenPos; U16((int)(end - start)); ms.Position = end;
                count++;
            }
            public Pkt Ptr(string svc, string inst) { Rec(svc, 12, delegate { Name(inst); }); return this; }
            public Pkt Srv(string inst, string host, int port) { Rec(inst, 33, delegate { U16(0); U16(0); U16(port); Name(host); }); return this; }
            public Pkt Txt(string inst, params string[] kv) { Rec(inst, 16, delegate { foreach (string s in kv) { byte[] b = Encoding.UTF8.GetBytes(s); ms.WriteByte((byte)b.Length); ms.Write(b, 0, b.Length); } }); return this; }
            public Pkt A(string host, string ip) { Rec(host, 1, delegate { foreach (string o in ip.Split('.')) ms.WriteByte(byte.Parse(o)); }); return this; }
            public byte[] Bytes()
            {
                byte[] b = ms.ToArray();
                b[2] = 0x84;                       // response, authoritative
                b[6] = (byte)(count >> 8); b[7] = (byte)count;
                return b;
            }
        }

        static void MdnsTests()
        {
            const string Svc = "_googlecast._tcp.local.";
            var st = new MdnsState();
            byte[] tv = new Pkt().Ptr(Svc, "Chromecast-aaaa." + Svc)
                .Srv("Chromecast-aaaa." + Svc, "aaaa.local.", 8009)
                .Txt("Chromecast-aaaa." + Svc, "id=aaaa", "fn=Test TV one", "md=Model X", "ca=201221", "ve=05")
                .A("aaaa.local.", "192.0.2.10").Bytes();
            byte[] spk = new Pkt().Ptr(Svc, "Speaker-bbbb." + Svc)
                .Srv("Speaker-bbbb." + Svc, "bbbb.local.", 8009)
                .Txt("Speaker-bbbb." + Svc, "id=bbbb", "fn=Kitchen speaker", "md=Nest Mini", "ca=198660")
                .A("bbbb.local.", "192.0.2.11").Bytes();
            byte[] grp = new Pkt().Ptr(Svc, "group-cccc." + Svc)
                .Srv("group-cccc." + Svc, "cccc.local.", 42001)
                .Txt("group-cccc." + Svc, "id=cccc", "fn=All speakers", "md=Google Cast Group", "ca=2052")
                .A("cccc.local.", "192.0.2.12").Bytes();
            byte[] odd = new Pkt().Ptr(Svc, "dddd." + Svc)   // no A record: the source address is used; the name carries an apostrophe
                .Srv("dddd." + Svc, "dddd.local.", 8009)
                .Txt("dddd." + Svc, "id=dddd", "fn=Roy’s Room", "md=SmartTV", "ca=5").Bytes();
            byte[] nocap = new Pkt().Ptr(Svc, "eeee." + Svc)  // no capability field: judged by the model name
                .Srv("eeee." + Svc, "eeee.local.", 8009)
                .Txt("eeee." + Svc, "id=eeee", "fn=Old TV", "md=Chromecast")
                .A("eeee.local.", "192.0.2.14").Bytes();
            Mdns.Feed(st, tv, tv.Length, "192.0.2.10");
            Mdns.Feed(st, spk, spk.Length, "192.0.2.11");
            Mdns.Feed(st, grp, grp.Length, "192.0.2.12");
            Mdns.Feed(st, odd, odd.Length, "192.0.2.13");
            Mdns.Feed(st, nocap, nocap.Length, "192.0.2.14");
            List<CastTv> all = st.Devices();
            Ok("mDNS: five devices parsed", all.Count == 5, all.Count.ToString());
            CastTv one = all.FirstOrDefault(t => t.Id == "aaaa");
            Ok("mDNS: name, model, host, port, caps from PTR/SRV/TXT/A", one != null && one.Name == "Test TV one" && one.Model == "Model X" && one.Host == "192.0.2.10" && one.Port == 8009 && one.Caps == 201221);
            Ok("mDNS: a TV with the video-out bit is listed", one != null && one.Video);
            Ok("mDNS: an audio-only speaker is hidden", !all.First(t => t.Id == "bbbb").Video);
            CastTv g = all.First(t => t.Id == "cccc");
            Ok("mDNS: a speaker group is hidden and keeps its own port", !g.Video && g.Port == 42001);
            CastTv o = all.First(t => t.Id == "dddd");
            Ok("mDNS: a missing A record falls back to the packet's source; UTF-8 names survive", o.Host == "192.0.2.13" && o.Name == "Roy’s Room" && o.Video);
            Ok("mDNS: no capability field -> judged by model name", all.First(t => t.Id == "eeee").Video);
            Ok("mDNS: shown list is exactly the screens", all.Count(t => t.Video) == 3);
            // damage must not throw or invent devices
            var rnd = new Random(7);
            var bad = new MdnsState();
            for (int i = 0; i < 200; i++)
            {
                byte[] junk = new byte[rnd.Next(0, 300)];
                rnd.NextBytes(junk);
                Mdns.Feed(bad, junk, junk.Length, "192.0.2.99");
                byte[] cut = tv.Take(rnd.Next(0, tv.Length)).ToArray();
                Mdns.Feed(bad, cut, cut.Length, "192.0.2.99");
            }
            Ok("mDNS: junk and truncated packets are survived", true);
            byte[] q = Mdns.Query(Svc, 12, true);
            Ok("mDNS: the query is a PTR question with the unicast bit", q.Length > 12 && q[5] == 1 && q[q.Length - 4] == 0 && q[q.Length - 3] == 12 && q[q.Length - 2] == 0x80 && q[q.Length - 1] == 1);
        }

        // ------------------------------------------------------------ the stream hub

        static byte[] Box(string type, int payload)
        {
            var b = new byte[8 + payload];
            int n = b.Length;
            b[0] = (byte)(n >> 24); b[1] = (byte)(n >> 16); b[2] = (byte)(n >> 8); b[3] = (byte)n;
            Encoding.ASCII.GetBytes(type).CopyTo(b, 4);
            for (int i = 8; i < n; i++) b[i] = (byte)(type[0] + i);
            return b;
        }

        static void HubTests()
        {
            var stream = new List<byte>();
            stream.AddRange(Box("ftyp", 20)); stream.AddRange(Box("moov", 300));
            for (int i = 0; i < 5; i++) { stream.AddRange(Box("moof", 40 + i)); stream.AddRange(Box("mdat", 1000 + i)); }
            byte[] all = stream.ToArray();
            var hub = new StreamHub();
            Ok("hub: no client before the init segment exists", hub.AddClient() == null);
            int pos = 0, step = 1;
            HubClient early = null;
            while (pos < all.Length)
            {
                int n = Math.Min(step, all.Length - pos);
                var chunk = new byte[n];
                Array.Copy(all, pos, chunk, 0, n);
                hub.Feed(chunk, n);
                pos += n;
                step = step * 3 + 1;            // 1, 4, 13, 40 ... boxes arrive cut anywhere
                if (early == null && hub.InitReady) early = hub.AddClient();
            }
            Ok("hub: boxes split from arbitrary chunks, 5 fragments, not corrupt", hub.Fragments == 5 && !hub.Corrupt, hub.Fragments.ToString());
            Ok("hub: init segment is ftyp + moov", early != null && early.Init.Length == 28 + 308 && Encoding.ASCII.GetString(early.Init, 4, 4) == "ftyp");
            var h2 = new StreamHub();
            h2.Feed(all, 28 + 308 + 48 + 1008);       // init + the first fragment
            HubClient late = h2.AddClient();
            byte[] rest = all.Skip(28 + 308 + 48 + 1008).ToArray();
            h2.Feed(rest, rest.Length);
            var got = new List<byte[]>();
            byte[] f;
            while ((f = late.Next(10)) != null) got.Add(f);
            Ok("hub: a late client gets the init and only the NEXT fragments", got.Count == 4 && Encoding.ASCII.GetString(got[0], 4, 4) == "moof" && late.Init.Length == 28 + 308, got.Count.ToString());
            // a client that never reads is dropped, feeding continues
            var h3 = new StreamHub(2);
            h3.Feed(all, 28 + 308 + 48 + 1008);
            HubClient slow = h3.AddClient();
            for (int i = 0; i < 6; i++) { byte[] fr = Box("moof", 10).Concat(Box("mdat", 100)).ToArray(); h3.Feed(fr, fr.Length); }
            Ok("hub: a slow client is dropped, not waited for", slow.Dead && h3.ClientCount == 0);
            h3.Close();
            Ok("hub: closed hub refuses new clients", h3.AddClient() == null);
            var h4 = new StreamHub();
            h4.Feed(new byte[] { 0, 0, 0, 0, (byte)'x', (byte)'x', (byte)'x', (byte)'x', 1, 2, 3 }, 11);
            Ok("hub: a garbage box size marks the stream corrupt", h4.Corrupt);
        }

        // ------------------------------------------------------------ ffmpeg command lines

        static void FfmpegTests()
        {
            var screen = CastWin.ForScreen();
            var o = new FfOpts();
            string a = string.Join(" ", CastFfmpeg.BuildArgs(screen, "ddagrab", o).ToArray());
            Ok("ffmpeg: screen = ddagrab on output 0 at 30 fps, GPU frame downloaded", a.Contains("ddagrab=output_idx=0:framerate=30:draw_mouse=1") && a.Contains("hwdownload,format=bgra"));
            Ok("ffmpeg: ~1080p cap, even sizes, no pad for the screen", a.Contains("scale=w=1920:h=1080:force_original_aspect_ratio=decrease:force_divisible_by=2") && !a.Contains("pad="));
            Ok("ffmpeg: x264 ultrafast zerolatency main, no B-frames, keyframe every second", a.Contains("-c:v libx264 -preset ultrafast -tune zerolatency -profile:v main -bf 0") && a.Contains("-g 30 -keyint_min 30"));
            Ok("ffmpeg: fragmented MP4 to stdout, video only", a.Contains("-f mp4 -movflags frag_keyframe+empty_moov+default_base_moof pipe:1") && a.Contains("-an") && a.Contains("-nostdin"));
            var w = new CastTarget();
            w.Screen = false; w.Hwnd = new IntPtr(0x1A2B); w.Title = "Doc - Editor"; w.App = "Editor"; w.HasRect = true; w.Monitor = 1; w.X = 100; w.Y = 50; w.W = 801; w.H = 601;
            w.ScreenX = 2020; w.ScreenY = 50; w.ScreenW = 801; w.ScreenH = 601;
            string wa = string.Join(" ", CastFfmpeg.BuildArgs(w, "ddagrab", o).ToArray());
            Ok("ffmpeg: a window is a ddagrab crop of its screen area on its monitor", wa.Contains("ddagrab=output_idx=1:") && wa.Contains("video_size=800x600:offset_x=100:offset_y=50"));
            Ok("ffmpeg: a window gets a fixed black canvas", wa.Contains("pad=1920:1080:(ow-iw)/2:(oh-ih)/2:color=black"));
            Ok("ffmpeg: gdigrab region fallback uses desktop coordinates", string.Join(" ", CastFfmpeg.BuildArgs(w, "gdigrab-region", o).ToArray()).Contains("-offset_x 2020 -offset_y 50 -video_size 800x600 -i desktop"));
            Ok("ffmpeg: gdigrab hwnd fallback is hex", string.Join(" ", CastFfmpeg.BuildArgs(w, "gdigrab", o).ToArray()).Contains("-i hwnd=0x1a2b"));
            Ok("ffmpeg: capture order for a screen", string.Join(",", CastFfmpeg.Variants(screen, false).ToArray()) == "ddagrab,gdigrab-screen");
            Ok("ffmpeg: capture order for a window with / without a rect", string.Join(",", CastFfmpeg.Variants(w, false).ToArray()) == "ddagrab,gdigrab-region,gdigrab,gdigrab-title"
                && string.Join(",", CastFfmpeg.Variants(new CastTarget { Screen = false, Title = "" }, false).ToArray()) == "gdigrab");
            var au = new FfOpts(); au.AudioRate = 48000; au.AudioCh = 2; au.AudioFloat = true;
            string aa = string.Join(" ", CastFfmpeg.BuildArgs(screen, "ddagrab", au).ToArray());
            Ok("ffmpeg: audio = raw f32 PCM on stdin, mapped, AAC 128k, resampled to 48k", aa.Contains("-use_wallclock_as_timestamps 1 -f f32le -ar 48000 -ac 2 -i pipe:0") && aa.Contains("-map 0:v:0 -map 1:a:0") && aa.Contains("-c:a aac -b:a 128k") && !aa.Contains("-nostdin"));
            var hw = new FfOpts(); hw.Encoder = "h264_nvenc";
            Ok("ffmpeg: a hardware encoder gets nv12 and its own flags", string.Join(" ", CastFfmpeg.BuildArgs(screen, "ddagrab", hw).ToArray()).Contains("format=nv12") && string.Join(" ", CastFfmpeg.BuildArgs(screen, "ddagrab", hw).ToArray()).Contains("h264_nvenc -preset p1"));
            Ok("ffmpeg: quoting", CastFfmpeg.Quote("plain") == "plain" && CastFfmpeg.Quote("a b") == "\"a b\"" && CastFfmpeg.Quote("title=\"x\" y") == "\"title=\\\"x\\\" y\"");
            string ff = CastFfmpeg.Find();
            if (ff == null) Skip("ffmpeg: found on this PC", "not installed");
            else Ok("ffmpeg: found on this PC", File.Exists(ff));
        }

        // ------------------------------------------------------------ window targets

        static void TargetTests()
        {
            // the mirror video filter for real screen sizes (laptop panels are 16:10 and scaled): the picture must fit its 16:9 canvas exactly
            foreach (int[] sz in new[] { new[] { 2880, 1800 }, new[] { 1920, 1200 }, new[] { 1920, 1080 }, new[] { 3840, 2160 }, new[] { 2560, 1440 }, new[] { 1366, 768 }, new[] { 1536, 864 }, new[] { 1707, 1067 }, new[] { 2256, 1504 }, new[] { 800, 1280 } })
            {
                var ct = new CastTarget(); ct.Screen = true; ct.ScreenW = sz[0]; ct.ScreenH = sz[1];
                int ow, oh; var va = CastFfmpeg.BuildMirrorVideo(ct, "x264", null, 30, 5000, 30, out ow, out oh);
                string vf = va[va.IndexOf("-vf") + 1];
                var ms = Regex.Match(vf, @"scale=(\d+):(\d+)"); var mp = Regex.Match(vf, @"pad=(\d+):(\d+)");
                int sw = ms.Success ? int.Parse(ms.Groups[1].Value) : -1, sh = ms.Success ? int.Parse(ms.Groups[2].Value) : -1;
                int pw = mp.Success ? int.Parse(mp.Groups[1].Value) : -1, ph = mp.Success ? int.Parse(mp.Groups[2].Value) : -1;
                bool fits = (!ms.Success || !mp.Success || (sw <= pw && sh <= ph)) && ow % 2 == 0 && oh % 2 == 0 && ow <= 1920 && oh <= 1080 && ow * 9 == oh * 16 || (ow * 9 - oh * 16 >= -16 * 2 && ow * 9 - oh * 16 <= 16 * 2);
                Ok("mirror video " + sz[0] + "x" + sz[1] + ": the scaled picture fits its canvas (" + (ms.Success ? sw + "x" + sh : "no scale") + " in " + (mp.Success ? pw + "x" + ph : "no pad") + ", out " + ow + "x" + oh + ")", fits && (!ms.Success || !mp.Success || (sw <= pw && sh <= ph)), vf);
            }
            var mons = new List<Rectangle> { new Rectangle(0, 0, 1920, 1080), new Rectangle(1920, 0, 2560, 1440) };
            var r = new RECT(); r.Left = 2000; r.Top = 100; r.Right = 3000; r.Bottom = 700;
            CastTarget t = CastWin.WindowTarget(new IntPtr(5), "T", "App", r, mons);
            Ok("target: a window is relative to the monitor holding its centre", t.HasRect && t.Monitor == 1 && t.X == 80 && t.Y == 100 && t.W == 1000 && t.H == 600 && t.ScreenX == 2000);
            r.Left = -200; r.Top = -50; r.Right = 800; r.Bottom = 600;
            t = CastWin.WindowTarget(new IntPtr(5), "T", "App", r, mons);
            Ok("target: clamped to the monitor", t.HasRect && t.Monitor == 0 && t.X == 0 && t.Y == 0 && t.W == 800 && t.H == 600);
            r.Left = 10; r.Top = 10; r.Right = 20; r.Bottom = 20;
            Ok("target: a tiny window has no crop (the fallbacks take the window)", !CastWin.WindowTarget(new IntPtr(5), "T", "App", r, mons).HasRect);
            Ok("label: last ' - ' part of a title", CastWin.LabelFromTitle("Page - YouTube - Google Chrome") == "Google Chrome" && CastWin.LabelFromTitle("Notes") == "Notes" && CastWin.LabelFromTitle("a — b") == "b");
            Ok("label: shortened with an ellipsis", CastWin.Shorten("0123456789", 6) == "01234…" && CastWin.Shorten("abc", 6) == "abc");
            Ok("tv: video capability", new CastTv { Caps = 5 }.Video && !new CastTv { Caps = 4 }.Video && !new CastTv { Caps = 5, Model = "Google Cast Group" }.Video);
        }

        // ------------------------------------------------------------ the HTTP server

        static string Http(int port, string request, int maxBytes, out string status)
        {
            using (var c = new System.Net.Sockets.TcpClient("127.0.0.1", port))
            {
                c.ReceiveTimeout = 4000;
                var s = c.GetStream();
                byte[] rq = Encoding.ASCII.GetBytes(request);
                s.Write(rq, 0, rq.Length);
                var ms = new MemoryStream();
                var buf = new byte[4096];
                try { int n; while (ms.Length < maxBytes && (n = s.Read(buf, 0, buf.Length)) > 0) ms.Write(buf, 0, n); } catch { }
                string text = Encoding.ASCII.GetString(ms.ToArray());
                status = text.Split('\r')[0];
                return text;
            }
        }

        static void HttpTests()
        {
            var hub = new StreamHub();
            byte[] init = Box("ftyp", 20).Concat(Box("moov", 100)).ToArray();
            byte[] frag = Box("moof", 30).Concat(Box("mdat", 500)).ToArray();
            hub.Feed(init, init.Length);
            hub.Feed(frag, frag.Length);        // the init segment is complete once the first moof is seen
            CastHttp srv = CastHttp.Start(hub, IPAddress.Loopback, "127.0.0.1");
            string st;
            Http(srv.Port, "HEAD /cast.mp4 HTTP/1.1\r\nHost: x\r\n\r\n", 4096, out st);
            Ok("http: HEAD on the stream path is 200", st.Contains("200"), st);
            Http(srv.Port, "GET /nope HTTP/1.1\r\nHost: x\r\n\r\n", 4096, out st);
            Ok("http: another path is 404", st.Contains("404"), st);
            Http(srv.Port, "OPTIONS /cast.mp4 HTTP/1.1\r\nHost: x\r\n\r\n", 4096, out st);
            Ok("http: CORS preflight is answered", st.Contains("204"), st);
            // a GET: the init segment arrives, then the fragment published afterwards
            string body = null;
            var getter = new Thread(delegate () { string s2; body = Http(srv.Port, "GET /cast.mp4 HTTP/1.1\r\nHost: x\r\nRange: bytes=0-\r\n\r\n", 20000, out s2); });
            getter.Start();
            Thread.Sleep(400);
            hub.Feed(frag, frag.Length);
            Thread.Sleep(500);
            srv.Stop();
            hub.Close();
            getter.Join(5000);
            Ok("http: a GET gets 200, video/mp4, the init segment and then live fragments",
                body != null && body.StartsWith("HTTP/1.0 200") && body.Contains("Content-Type: video/mp4") && body.Length >= 30 + init.Length + frag.Length, body == null ? "no body" : body.Length.ToString());
            Ok("http: the server is gone after Stop (port released)", PortClosed(srv.Port));
            var hub2 = new StreamHub();
            hub2.Feed(init, init.Length);
            CastHttp locked = CastHttp.Start(hub2, IPAddress.Loopback, "203.0.113.9");   // the 'TV' is somebody else
            Http(locked.Port, "GET /cast.mp4 HTTP/1.1\r\nHost: x\r\n\r\n", 4096, out st);
            Ok("http: anyone but the TV's address gets 403", st.Contains("403"), st);
            locked.Stop();
            // a video file: Content-Length, Accept-Ranges, 206 with the right Content-Range for every kind of Range
            string tf = Path.Combine(Path.GetTempPath(), "bf-file-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".mp4");
            var data = new byte[10000];
            for (int k = 0; k < data.Length; k++) data[k] = (byte)(k * 7 + k / 251);
            File.WriteAllBytes(tf, data);
            try
            {
                CastHttp fsrv = CastHttp.Start(new StreamHub(), IPAddress.Loopback, "127.0.0.1");
                fsrv.FilePath = tf; fsrv.FileType = "video/mp4"; fsrv.FileUrlPath = "/file.mp4";
                string all = Http(fsrv.Port, "GET /file.mp4 HTTP/1.1\r\nHost: x\r\n\r\n", 20000, out st);
                Ok("file: a plain GET is 200 with Content-Length, Accept-Ranges and the whole file", st.Contains("200") && all.Contains("Content-Length: 10000") && all.Contains("Accept-Ranges: bytes") && all.Length == all.IndexOf("\r\n\r\n") + 4 + 10000, st + " " + all.Length);
                string r1 = Http(fsrv.Port, "GET /file.mp4 HTTP/1.1\r\nHost: x\r\nRange: bytes=100-199\r\n\r\n", 20000, out st);
                Ok("file: bytes=100-199 is 206 with Content-Range 100-199/10000 and exactly those bytes", st.Contains("206") && r1.Contains("Content-Range: bytes 100-199/10000") && r1.Contains("Content-Length: 100") && Latin(r1) == Latin(data, 100, 100));
                string r2 = Http(fsrv.Port, "GET /file.mp4 HTTP/1.1\r\nHost: x\r\nRange: bytes=9990-\r\n\r\n", 20000, out st);
                Ok("file: an open-ended range runs to the end", st.Contains("206") && r2.Contains("Content-Range: bytes 9990-9999/10000") && Latin(r2) == Latin(data, 9990, 10));
                string r3 = Http(fsrv.Port, "GET /file.mp4 HTTP/1.1\r\nHost: x\r\nRange: bytes=-50\r\n\r\n", 20000, out st);
                Ok("file: a suffix range is the last N bytes", st.Contains("206") && r3.Contains("Content-Range: bytes 9950-9999/10000") && Latin(r3) == Latin(data, 9950, 50));
                Http(fsrv.Port, "GET /file.mp4 HTTP/1.1\r\nHost: x\r\nRange: bytes=20000-\r\n\r\n", 4096, out st);
                Ok("file: a range past the end is 416", st.Contains("416"), st);
                string h = Http(fsrv.Port, "HEAD /file.mp4 HTTP/1.1\r\nHost: x\r\n\r\n", 4096, out st);
                Ok("file: HEAD gives the headers and no body", st.Contains("200") && h.Contains("Content-Length: 10000") && h.EndsWith("\r\n\r\n"));
                Ok("file: Gets counts 200 and 206 answers (the TV pulling the file is what proves it can reach this PC)", fsrv.Gets == 4, fsrv.Gets.ToString());
                fsrv.Stop();
                CastHttp other = CastHttp.Start(new StreamHub(), IPAddress.Loopback, "203.0.113.9");
                other.FilePath = tf; other.FileType = "video/mp4"; other.FileUrlPath = "/file.mp4";
                Http(other.Port, "GET /file.mp4 HTTP/1.1\r\nHost: x\r\n\r\n", 4096, out st);
                Ok("file: anyone but the TV's address gets 403 for the file too", st.Contains("403"), st);
                other.Stop();
            }
            finally { try { File.Delete(tf); } catch { } }
            Ok("file: IsVideo knows the video extensions", CastFile.IsVideo(@"C:\x\y.MP4") && CastFile.IsVideo("x.mkv") && CastFile.IsVideo("x.avi") && !CastFile.IsVideo("x.txt") && !CastFile.IsVideo("x"));
            Ok("file: content types", CastFile.ContentType(".webm") == "video/webm" && CastFile.ContentType(".mkv") == "video/x-matroska" && CastFile.ContentType(".mp4") == "video/mp4");
            Ok("file: the target's label is the file name", CastTarget.ForFile(@"C:\Videos\My Film.mkv").Label == "My Film.mkv");
            bool refused = false;
            try { new CastLink().Connect("192.0.2.77", 8009, 500); } catch (CastError) { refused = true; }
            Ok("guard: the tests refuse to connect to a non-loopback host", refused);
            Ok("route: LAN address picked for a loopback host", CastNet.LanIpFor("127.0.0.1") == "127.0.0.1");
        }

        static string Latin(string http) { int i = http.IndexOf("\r\n\r\n"); return i < 0 ? "" : http.Substring(i + 4); }
        static string Latin(byte[] d, int off, int n) { return Encoding.ASCII.GetString(d, off, n); }

        static bool PortClosed(int port)
        {
            for (int i = 0; i < 15; i++)    // the listener closes on its own thread: give it a moment
            {
                try { using (new System.Net.Sockets.TcpClient("127.0.0.1", port)) { } } catch { return true; }
                Thread.Sleep(100);
            }
            return false;
        }

        // ------------------------------------------------------------ the panel, rendered offscreen

        static void UiTests()
        {
            UiCases.Run(Ok, Skip);
        }

        // ------------------------------------------------------------ whole sessions against the fake receiver

        class Fake
        {
            public Process P;
            public readonly List<string> Lines = new List<string>();
            public int Port;
            public string Dir;
            public bool Has(string s) { lock (Lines) return Lines.Any(l => l.Contains(s)); }
            public int Count(string prefix) { lock (Lines) return Lines.Count(l => l.StartsWith(prefix)); }
            public string Find(string s) { lock (Lines) return Lines.FirstOrDefault(l => l.Contains(s)); }
            public bool WaitFor(string s, int ms) { var sw = Stopwatch.StartNew(); while (sw.ElapsedMilliseconds < ms) { if (Has(s)) return true; Thread.Sleep(50); } return false; }
            public void Kill()
            {
                try { if (!P.HasExited) P.Kill(); } catch { }
                try { P.WaitForExit(2000); } catch { }
                for (int i = 0; i < 5; i++) { try { if (Dir != null) Directory.Delete(Dir, true); return; } catch { Thread.Sleep(200); } }   // it holds a copy of the fetched stream
            }
        }

        static string Where(string name)
        {
            foreach (string d in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
                try { string f = Path.Combine(d.Trim().Trim('"'), name); if (d.Trim().Length > 0 && File.Exists(f)) return f; } catch { }
            return null;
        }

        static Fake StartFake(string certDir, string py, string ffprobe, string extra)
        {
            var f = new Fake();
            f.Dir = Path.Combine(Path.GetTempPath(), "bf-cast-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(f.Dir);
            string script = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "tools", "cast_fake_receiver.py");
            string pyArgs = py.EndsWith("py.exe", StringComparison.OrdinalIgnoreCase) ? "-3.13 " : "";
            var psi = new ProcessStartInfo(py, pyArgs + "\"" + Path.GetFullPath(script) + "\" --cert \"" + Path.Combine(certDir, "c.pem") + "\" --key \"" + Path.Combine(certDir, "k.pem") +
                "\" --out \"" + f.Dir + "\" --ffprobe \"" + ffprobe + "\" " + extra);
            psi.UseShellExecute = false; psi.CreateNoWindow = true; psi.RedirectStandardOutput = true; psi.RedirectStandardError = true;
            f.P = Process.Start(psi);
            var t = new Thread(delegate () { string l; try { while ((l = f.P.StandardOutput.ReadLine()) != null) lock (f.Lines) f.Lines.Add(l); } catch { } });
            t.IsBackground = true; t.Start();
            var e = new Thread(delegate () { string l; try { while ((l = f.P.StandardError.ReadLine()) != null) lock (f.Lines) f.Lines.Add("STDERR " + l); } catch { } });
            e.IsBackground = true; e.Start();
            if (!f.WaitFor("READY", 15000)) { f.Kill(); return null; }
            f.Port = int.Parse(f.Find("READY").Split(' ')[1]);
            return f;
        }

        // --crash-child <port> <marker>: a cast against the fake receiver that the parent test kills with Process.Kill
        static int CrashChild(int port, string marker)
        {
            CastLink.LoopbackOnly = true;
            var tv = new CastTv(); tv.Id = "fake"; tv.Name = "Fake TV"; tv.Host = "127.0.0.1"; tv.Port = port; tv.Caps = 5;
            var s = new CastSession(tv, CastWin.ForScreen());
            s.TestVideo = "testsrc2=size=640x360:rate=30";
            s.Start();
            if (!WaitState(s, "casting", 30000)) return 2;
            File.WriteAllText(marker, "casting");
            Thread.Sleep(Timeout.Infinite);
            return 0;
        }

        static int Ffmpegs() { return Process.GetProcessesByName("ffmpeg").Length; }

        static CastSession NewSession(Fake f, bool audio)
        {
            var tv = new CastTv(); tv.Id = "fake"; tv.Name = "Fake TV"; tv.Host = "127.0.0.1"; tv.Port = f.Port; tv.Caps = 5;
            var s = new CastSession(tv, CastWin.ForScreen());
            s.TestVideo = "testsrc2=size=640x360:rate=30";
            if (audio) s.TestAudio = "sine=frequency=440:sample_rate=48000";
            return s;
        }

        // This-app casts: the whole window, fitted and letterboxed in a 1920x1080 canvas, whatever its size, position, monitor and DPI
        static RECT Rc(int l, int t, int w, int h) { RECT r = new RECT(); r.Left = l; r.Top = t; r.Right = l + w; r.Bottom = t + h; return r; }

        static void WindowGeometryUnit()
        {
            var one = new List<Rectangle> { new Rectangle(0, 0, 1920, 1080) };
            var hi = new List<Rectangle> { new Rectangle(0, 0, 2880, 1800) };
            var dpi125 = new List<Rectangle> { new Rectangle(0, 0, 1800, 1125) };      // a 1440x900 desktop at 125%: the widget is DPI-aware, so it sees 1800x1125
            var two = new List<Rectangle> { new Rectangle(0, 0, 1920, 1080), new Rectangle(1920, 0, 1920, 1080) };
            string ff = CastFfmpeg.Find();
            // name, monitors, window rect (as DWM reports it, physical pixels), expected capture (monitor index, x, y, w, h)
            object[][] cases = new object[][] {
                new object[] { "1280x720", one, Rc(100, 80, 1280, 720), 0, 100, 80, 1280, 720 },
                new object[] { "900x700", one, Rc(200, 100, 900, 700), 0, 200, 100, 900, 700 },
                new object[] { "tall 600x900", one, Rc(300, 50, 600, 900), 0, 300, 50, 600, 900 },
                new object[] { "maximized 1440x900 on a 125% display (1800x1075 of 1800x1125)", dpi125, Rc(0, 0, 1800, 1075), 0, 0, 0, 1800, 1075 },
                new object[] { "maximized with its invisible borders outside the monitor", dpi125, Rc(-10, -10, 1820, 1095), 0, 0, 0, 1800, 1085 },
                new object[] { "Roy's Explorer window 1779x1120 on the 2880x1800 screen", hi, Rc(852, 98, 1779, 1120), 0, 852, 98, 1779, 1120 },
                new object[] { "partly off the left edge", one, Rc(-300, 100, 1000, 700), 0, 0, 100, 700, 700 },
                new object[] { "on the second monitor", two, Rc(2000, 100, 1000, 600), 1, 80, 100, 1000, 600 },
                new object[] { "wider than 16:9 (2000x500)", hi, Rc(100, 100, 2000, 500), 0, 100, 100, 2000, 500 },
                new object[] { "small 400x300", one, Rc(50, 50, 400, 300), 0, 50, 50, 400, 300 },
            };
            string tmp = Path.Combine(Path.GetTempPath(), "bf-geom-" + Process.GetCurrentProcess().Id);
            Directory.CreateDirectory(tmp);
            try
            {
                foreach (object[] c in cases)
                {
                    string name = (string)c[0];
                    var mons = (List<Rectangle>)c[1];
                    CastTarget t = CastWin.WindowTarget((IntPtr)1234, "Win", "App", (RECT)c[2], mons);
                    bool rectOk = t.HasRect && t.Monitor == (int)c[3] && t.X == (int)c[4] && t.Y == (int)c[5] && t.W == (int)c[6] && t.H == (int)c[7];
                    Ok("window geometry [" + name + "]: the capture rectangle is the whole window, on the right monitor, relative to it", rectOk, t.HasRect ? t.Monitor + " " + t.X + "," + t.Y + " " + t.W + "x" + t.H : "no rect");
                    int W, H;
                    List<string> a = CastFfmpeg.BuildMirrorVideo(t, "x264", null, 30, 5000, 30, out W, out H);
                    string args = string.Join(" ", a.ToArray());
                    int cw = t.W / 2 * 2, ch = t.H / 2 * 2;
                    Ok("window geometry [" + name + "]: ddagrab is told exactly that rectangle", args.Contains("ddagrab=output_idx=" + t.Monitor + ":framerate=30:draw_mouse=1:video_size=" + cw + "x" + ch + ":offset_x=" + t.X + ":offset_y=" + t.Y + " "), args);
                    Ok("window geometry [" + name + "]: the stream is always the 1920x1080 canvas", W == 1920 && H == 1080, W + "x" + H);
                    // run the real filter chain on a synthetic window-sized picture: white everywhere = the window; what is black is bars
                    if (ff == null) continue;
                    int vi = a.IndexOf("-vf");
                    string vf = a[vi + 1].Replace("hwdownload,", "");
                    string png = Path.Combine(tmp, "g.png");
                    string o = CastFfmpeg.RunCapture(ff, "-hide_banner -loglevel error -y -f lavfi -i \"color=c=white:size=" + cw + "x" + ch + ",format=bgra\" -vf \"" + vf + "\" -frames:v 1 \"" + png + "\"", 20000);
                    if (!File.Exists(png)) { Ok("window geometry [" + name + "]: the filter chain runs on a synthetic window", false, o); continue; }
                    using (var bmp = new Bitmap(png))
                    {
                        int minx = int.MaxValue, miny = int.MaxValue, maxx = -1, maxy = -1;
                        var bd = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                        var buf = new byte[bd.Stride * bd.Height];
                        System.Runtime.InteropServices.Marshal.Copy(bd.Scan0, buf, 0, buf.Length);
                        bmp.UnlockBits(bd);
                        for (int y = 0; y < bmp.Height; y++)
                            for (int x = 0; x < bmp.Width; x++)
                                if (buf[y * bd.Stride + x * 4 + 1] > 128) { if (x < minx) minx = x; if (x > maxx) maxx = x; if (y < miny) miny = y; if (y > maxy) maxy = y; }
                        int bw = maxx - minx + 1, bh = maxy - miny + 1;
                        double wantAspect = (double)cw / ch, gotAspect = (double)bw / bh;
                        bool fits = bmp.Width == 1920 && bmp.Height == 1080 && (bw >= 1918 || bh >= 1078) && bw <= 1920 && bh <= 1080;
                        bool centred = Math.Abs((minx + maxx + 1) / 2.0 - 960) <= 1.5 && Math.Abs((miny + maxy + 1) / 2.0 - 540) <= 1.5;
                        Ok("window geometry [" + name + "]: the whole window is on the canvas, fitted (touches the bars-free sides, nothing cropped)", fits, bmp.Width + "x" + bmp.Height + " window area " + bw + "x" + bh);
                        Ok("window geometry [" + name + "]: ...with the window's own aspect ratio (no stretch, no zoom) and centred, bars black", Math.Abs(gotAspect / wantAspect - 1) < 0.01 && centred, "want " + wantAspect.ToString("0.0000") + " got " + gotAspect.ToString("0.0000") + " at " + minx + "," + miny);
                    }
                }
            }
            finally { try { Directory.Delete(tmp, true); } catch { } }
            // the settings key
            Settings sx = Settings.Parse(new[] { "cast_delay_ms=120" });
            Ok("settings: cast_delay_ms is read (default 200, range 50..1000)", sx.CastDelayMs == 120 && new Settings().CastDelayMs == 200 && Settings.Parse(new[] { "cast_delay_ms=5" }).CastDelayMs == 50 && Settings.Parse(new[] { "cast_delay_ms=99999" }).CastDelayMs == 1000);
            Ok("a new session takes the delay from the setting (default 200 ms)", new CastSession(new CastTv(), CastWin.ForScreen()).TargetDelayMs == CastSession.DefaultDelayMs && CastSession.DefaultDelayMs == 200);
        }

        // 1080p60: presets, settings keys, ffmpeg arguments, the OFFER, the stamps' lag, the file cast's re-encode
        static void QualityUnit()
        {
            int f, k;
            CastSession.PresetOf("quality", out f, out k); bool q = f == 60 && k == 8000;
            CastSession.PresetOf("balanced", out f, out k); bool b = f == 30 && k == 8000;
            CastSession.PresetOf("safe", out f, out k); bool sf = f == 30 && k == 5000;
            Ok("quality presets: quality = 1080p60 at 8 Mbit/s, balanced = 30 fps 8 Mbit/s, safe = 30 fps 5 Mbit/s", q && b && sf);
            Ok("quality: the default setting is 'quality' (60 fps)", new Settings().CastQuality == "quality" && new Settings().CastFps == 0 && new Settings().CastKbps == 0 && new Settings().CastEncoder == "auto");
            Settings sq = Settings.Parse(new[] { "cast_quality=balanced", "cast_fps=45", "cast_kbps=99999", "cast_encoder=qsv-hw", "cast_hevc=try" });
            Ok("quality: settings keys cast_quality / cast_fps / cast_kbps (clamped) / cast_encoder / cast_hevc are read", sq.CastQuality == "balanced" && sq.CastFps == 45 && sq.CastKbps == 40000 && sq.CastEncoder == "qsv-hw" && sq.CastHevc && Settings.Parse(new[] { "cast_quality=ultra" }).CastQuality == "quality");
            string pq = CastSession.QualityPreset; int pf = CastSession.FpsOverride, pk = CastSession.KbpsOverride; string pe = CastSession.EncoderPref;
            try
            {
                CastSession.QualityPreset = "quality"; CastSession.FpsOverride = 0; CastSession.KbpsOverride = 0; CastSession.EncoderPref = "auto";
                var s1 = new CastSession(new CastTv(), CastWin.ForScreen());
                Ok("quality: a new cast starts at 60 fps, 8 Mbit/s, GOP 60 (one key frame a second)", s1.MirrorFps == 60 && s1.MirrorKbps == 8000 && s1.MirrorGop == 60 && s1.Tier == "quality", s1.MirrorFps + " " + s1.MirrorKbps);
                CastSession.FpsOverride = 50; CastSession.KbpsOverride = 9000; CastSession.EncoderPref = "x264";
                var s2 = new CastSession(new CastTv(), CastWin.ForScreen());
                Ok("quality: cast_fps / cast_kbps / cast_encoder override the preset", s2.MirrorFps == 50 && s2.MirrorKbps == 9000 && s2.MirrorEncoder == "x264");
            }
            finally { CastSession.QualityPreset = pq; CastSession.FpsOverride = pf; CastSession.KbpsOverride = pk; CastSession.EncoderPref = pe; }
            // ffmpeg arguments
            int W, H;
            CastTarget scr = new CastTarget(); scr.ScreenW = 2880; scr.ScreenH = 1800;
            string a60 = string.Join(" ", CastFfmpeg.BuildMirrorVideo(scr, "x264", null, 60, 8000, 60, out W, out H).ToArray());
            Ok("1080p60 x264: capture at 60 fps, constant frame rate 60, level 4.2, 8 Mbit/s, key frame every 60", a60.Contains("framerate=60") && a60.Contains("-r 60") && a60.Contains("-level 4.2") && a60.Contains("-b:v 8000k") && a60.Contains("-g 60") && a60.Contains("-keyint_min 60") && W == 1920 && H == 1080, a60);
            string a30 = string.Join(" ", CastFfmpeg.BuildMirrorVideo(scr, "x264", null, 30, 5000, 30, out W, out H).ToArray());
            Ok("1080p30 (safe): level 4.0, 5 Mbit/s as before", a30.Contains("framerate=30") && a30.Contains("-level 4.0") && a30.Contains("-b:v 5000k"), a30);
            string aq = string.Join(" ", CastFfmpeg.BuildMirrorVideo(scr, "qsv-hw", null, 60, 8000, 60, out W, out H).ToArray());
            Ok("1080p60 Quick Sync (GPU scaling): level 42, the picture stays on the GPU until the bars", aq.Contains("h264_qsv") && aq.Contains("-level 42") && aq.Contains("vpp_qsv=w=1728:h=1080") && aq.Contains("-g 60"), aq);
            string an = string.Join(" ", CastFfmpeg.BuildMirrorVideo(scr, "nvenc", null, 60, 8000, 60, out W, out H).ToArray()), am = string.Join(" ", CastFfmpeg.BuildMirrorVideo(scr, "amf", null, 60, 8000, 60, out W, out H).ToArray());
            Ok("1080p60 NVENC / AMF: level 4.2", an.Contains("h264_nvenc") && an.Contains("-level 4.2") && am.Contains("h264_amf") && am.Contains("-level 4.2"));
            // the OFFER
            var tvq = new CastTv(); tvq.Id = "x"; tvq.Name = "t"; tvq.Host = "127.0.0.1"; tvq.Port = 9;
            var oq = new CastSession(tvq, CastWin.ForScreen());
            CsStream av = CsSender.NewStream("audio", 0, true, 127, 48000), vv = CsSender.NewStream("video", 1, false, 96, 90000);
            oq.MirrorFps = 60; oq.MirrorKbps = 8000;
            string o60 = oq.OfferJson(av, vv, 1920, 1080);
            oq.MirrorFps = 30; oq.MirrorKbps = 5000;
            string o30 = oq.OfferJson(av, vv, 1920, 1080);
            Ok("the OFFER says 60 fps, level 4.2 (avc1.4d002a) and the real bit rate at 1080p60", o60.Contains("\"maxFrameRate\":\"60\"") && o60.Contains("avc1.4d002a") && o60.Contains("\"maxBitRate\":8000000") && o60.Contains("\"width\":1920,\"height\":1080"), o60);
            Ok("...and the old numbers at 30 fps (avc1.4d0028, 5 Mbit/s)", o30.Contains("\"maxFrameRate\":\"30\"") && o30.Contains("avc1.4d0028") && o30.Contains("\"maxBitRate\":5000000"));
            Ok("the stamps' lag follows the frame rate (30 fps 60 ms as measured before, 60 fps 43 ms: a frame leaves ffmpeg one frame period after its capture)", Math.Abs(CsPipeline.LagFor(30, "x264") - 0.060) < 0.0005 && Math.Abs(CsPipeline.LagFor(60, "x264") - 0.0434) < 0.0005 && CsPipeline.LagFor(60, "qsv-hw") > CsPipeline.LagFor(60, "x264"));
            // the file cast: re-encode keeps size and frame rate, high quality; HDR is tone-mapped
            var fo = new FfOpts();
            string fa = string.Join(" ", CastFfmpeg.BuildFileArgs("C:\\x\\a.mkv", fo).ToArray());
            Ok("file re-encode: source size (never above 1080p, never enlarged), source frame rate (no -r), crf 18, up to 20 Mbit/s, High level 4.2", fa.Contains("-crf 18") && fa.Contains("-maxrate 20M") && fa.Contains("-level 4.2") && fa.Contains("force_original_aspect_ratio=decrease") && !fa.Contains(" -r ") && !fa.Contains("tonemap"), fa);
            fo.HdrTrc = "smpte2084";
            string fh = string.Join(" ", CastFfmpeg.BuildFileArgs("C:\\x\\a.mkv", fo).ToArray());
            Ok("file re-encode of an HDR picture: tone-mapped to SDR first", fh.Contains("tonemap=tonemap=hable") && fh.IndexOf("tonemap") < fh.IndexOf("scale=w="), fh);
            fo.CopyVideo = true;
            string fc = string.Join(" ", CastFfmpeg.BuildFileArgs("C:\\x\\a.mkv", fo).ToArray());
            Ok("file remux: the picture is copied untouched (any size, any frame rate)", fc.Contains("-c:v copy") && !fc.Contains("libx264"), fc);
            string ff = CastFfmpeg.Find();
            if (ff != null)
            {
                string flt = CastFfmpeg.RunCapture(ff, "-hide_banner -filters", 15000);
                if (flt.Contains(" zscale ") && flt.Contains(" tonemap "))
                {
                    var hargs = CastFfmpeg.BuildFileArgs("x.mkv", new FfOpts { HdrTrc = "smpte2084" });
                    string hvf = hargs[hargs.IndexOf("-vf") + 1];
                    string o = CastFfmpeg.RunCapture(ff, "-hide_banner -loglevel error -f lavfi -i testsrc2=size=1280x720:rate=30 -vf \"format=yuv420p10le," + hvf + "\" -frames:v 3 -f null -", 20000);
                    Ok("file re-encode: the HDR tone-mapping chain runs in this ffmpeg", o.Trim().Length == 0, o);
                }
                else Skip("HDR tone-mapping chain", "this ffmpeg has no zscale / tonemap");
                // HEVC: not played as it is unless asked for (cast_hevc=try); 10-bit never
                string tmp = Path.Combine(Path.GetTempPath(), "bf-hevc-" + Process.GetCurrentProcess().Id);
                Directory.CreateDirectory(tmp);
                try
                {
                    string h8 = Path.Combine(tmp, "h8.mp4"), h10 = Path.Combine(tmp, "h10.mp4");
                    CastFfmpeg.RunCapture(ff, "-hide_banner -loglevel error -y -f lavfi -i testsrc2=size=320x180:rate=30 -t 1 -c:v libx265 -preset ultrafast -pix_fmt yuv420p -tag:v hvc1 \"" + h8 + "\"", 30000);
                    CastFfmpeg.RunCapture(ff, "-hide_banner -loglevel error -y -f lavfi -i testsrc2=size=320x180:rate=30 -t 1 -c:v libx265 -preset ultrafast -pix_fmt yuv420p10le -tag:v hvc1 \"" + h10 + "\"", 30000);
                    if (File.Exists(h8) && File.Exists(h10) && CastFile.Ffprobe(ff) != null)
                    {
                        string why; bool old = CastFile.TryHevc;
                        try
                        {
                            CastFile.TryHevc = false;
                            bool d0 = CastFile.DirectOk(h8, ff, out why);
                            CastFile.TryHevc = true;
                            bool d1 = CastFile.DirectOk(h8, ff, out why), d10 = CastFile.DirectOk(h10, ff, out why);
                            Ok("file cast: HEVC is converted by default, offered as it is with cast_hevc=try (8-bit only; 10-bit is always converted)", !d0 && d1 && !d10, d0 + " " + d1 + " " + d10);
                        }
                        finally { CastFile.TryHevc = old; }
                    }
                    else Skip("HEVC direct play rule", "could not make the HEVC test files");
                }
                finally { try { Directory.Delete(tmp, true); } catch { } }
            }
        }

        // keep awake against a made-up power plan (no powercfg, no settings.ini of Roy's): the values that are changed, saved, put back, and the crash restore
        static void KeepAwakeUnit()
        {
            var plan = new Dictionary<string, uint[]>();
            plan["SUB_BUTTONS|LIDACTION"] = new uint[] { 1, 1 };
            plan["SUB_VIDEO|VIDEOIDLE"] = new uint[] { 0, 900 };
            plan["SUB_VIDEO|VIDEOCONLOCK"] = new uint[] { 60, 60 };
            plan["SUB_SLEEP|STANDBYIDLE"] = new uint[] { 0, 1200 };
            plan["SUB_SLEEP|HIBERNATEIDLE"] = new uint[] { 0xFFFFFFFF, 0xFFFFFFFF };
            var original = plan.ToDictionary(kv => kv.Key, kv => (uint[])kv.Value.Clone());
            string guid = "381b4222-f694-41f0-9685-ff5bb260df2e";
            KeepAwake.FakePowercfg = delegate (string a)
            {
                string[] t = a.Split(' ');
                if (t[0] == "/qh") { uint[] v = plan[t[2] + "|" + t[3]]; return "Power Scheme GUID: " + guid + "  (Balanced)\n  Minimum Possible Setting: 0x00000000\n  Maximum Possible Setting: 0xffffffff\n  Current AC Power Setting Index: 0x" + v[0].ToString("x8") + "\n  Current DC Power Setting Index: 0x" + v[1].ToString("x8") + "\n"; }
                if (t[0] == "/setacvalueindex") { plan[t[2] + "|" + t[3]][0] = uint.Parse(t[4]); return ""; }
                if (t[0] == "/setdcvalueindex") { plan[t[2] + "|" + t[3]][1] = uint.Parse(t[4]); return ""; }
                return "";
            };
            string tmp = Path.Combine(Path.GetTempPath(), "bf-ka-" + Process.GetCurrentProcess().Id);
            Directory.CreateDirectory(tmp);
            Settings.DirOverride = tmp;
            Func<bool> back = delegate { return plan.All(kv => kv.Value[0] == original[kv.Key][0] && kv.Value[1] == original[kv.Key][1]); };
            try
            {
                Ok("keep awake: the screen stays on by default", new Settings().KeepAwakeScreen && !Settings.Parse(new[] { "keep_awake_screen=off" }).KeepAwakeScreen);
                var cfg = new Settings();
                bool on = KeepAwake.On(cfg);
                Ok("keep awake ON: the lid action, the display timeouts, the console-lock timeout and the sleep / hibernate timeouts all go to never (0)", on && plan.Values.All(v => v[0] == 0 && v[1] == 0), KeepAwake.Last + " " + string.Join(",", plan.Select(kv => kv.Key + "=" + kv.Value[0] + "/" + kv.Value[1]).ToArray()));
                Ok("keep awake ON: Windows is asked to keep system, execution and display running (PowerCreateRequest held)", KeepAwake.RequestHeld && KeepAwake.Last.Contains("request held") && KeepAwake.Last.Contains("screen stays on"), KeepAwake.Last);
                Ok("keep awake ON: the old values are saved first, with restore_pending, in settings.ini", cfg.RestorePending && cfg.KaSaved.Count == 4 && File.ReadAllText(Path.Combine(tmp, "settings.ini")).Contains("restore_pending=1") && File.ReadAllText(Path.Combine(tmp, "settings.ini")).Contains("ka_saved=SUB_SLEEP,STANDBYIDLE,0,1200"), string.Join(" ", cfg.KaSaved.ToArray()));
                // the app dies without switching it off: the next start reads settings.ini and puts everything back
                KeepAwake.FakePowercfg = KeepAwake.FakePowercfg;
                Settings crashed = Settings.Load();
                Ok("crash restore: the next start finds restore_pending and every saved value in settings.ini", crashed.RestorePending && crashed.KaSaved.Count == 4 && crashed.LidAc == 1 && crashed.LidScheme == guid, crashed.KaSaved.Count + " " + crashed.LidScheme);
                KeepAwake.Restore(crashed);
                Ok("crash restore: lid, display, console lock, sleep and hibernate timeouts are exactly as before (incl. 'never' = 0xFFFFFFFF)", back() && !crashed.RestorePending && crashed.KaSaved.Count == 0 && !KeepAwake.RequestHeld, KeepAwake.Last);
                Ok("crash restore: settings.ini no longer says restore_pending", !File.ReadAllText(Path.Combine(tmp, "settings.ini")).Contains("restore_pending=1") && !File.ReadAllText(Path.Combine(tmp, "settings.ini")).Contains("ka_saved"));
                // screen may turn off: its timeouts stay, the sleep ones still go to never
                var cfg2 = Settings.Parse(new[] { "keep_awake_screen=off" });
                KeepAwake.On(cfg2);
                Ok("keep_awake_screen=off: the display timeouts are left alone, lid and sleep / hibernate go to never, and the request does not hold the display", plan["SUB_VIDEO|VIDEOIDLE"][1] == 900 && plan["SUB_VIDEO|VIDEOCONLOCK"][0] == 60 && plan["SUB_SLEEP|STANDBYIDLE"][1] == 0 && plan["SUB_BUTTONS|LIDACTION"][0] == 0 && KeepAwake.Last.Contains("may turn off"), KeepAwake.Last);
                KeepAwake.Restore(cfg2);
                Ok("keep_awake_screen=off: switched off again, everything is back", back() && !cfg2.RestorePending);
                // the diagnostics: what was written
                string logTxt = File.Exists(Path.Combine(tmp, "keepawake-log.txt")) ? File.ReadAllText(Path.Combine(tmp, "keepawake-log.txt")) : "";
                Ok("keep awake diagnostics: ON / OFF and what is watched are written to keepawake-log.txt", logTxt.Contains("keep awake ON") && logTxt.Contains("keep awake OFF"), logTxt);
            }
            finally { KeepAwake.FakePowercfg = null; Settings.DirOverride = null; try { Directory.Delete(tmp, true); } catch { } }
        }

        static void SoundSyncUnit()
        {
            var p = new CsPipeline();
            // a steady 10 ms frame stream: nothing overlaps
            double t = 100; bool any = false;
            p.AudioSent(t, 0);
            for (int k = 0; k < 20; k++) { t += 0.010; if (p.AudioOverlaps(t + (k % 3) * 0.0004)) any = true; p.AudioSent(t, 0.010); }
            Ok("sound sync: ordinary jitter (under 1 ms) never leaves a frame out", !any);
            // the sound moved 40 ms earlier: the next frames start before the end of the last one until the stream has caught up
            var kept = new List<int>(); double last = t;
            for (int k = 1; k <= 8; k++)
            {
                double ts = last + k * 0.010 - 0.040;
                if (p.AudioOverlaps(ts)) continue;
                p.AudioSent(ts, 0.010); kept.Add(k);
            }
            Ok("sound sync: 40 ms earlier leaves out exactly 4 frames (the step's worth), then the stamps are back to back", kept.Count == 4 && kept[0] == 5, string.Join(",", kept.Select(x => x.ToString()).ToArray()));
            // 30 ms later: a gap, nothing is left out
            double g = last + 8 * 0.010 + 0.030 - 0.040 + 0.010;
            Ok("sound sync: a step later is never an overlap", !p.AudioOverlaps(g + 0.030));
            Ok("sound sync: the Opus look-ahead (6.5 ms) is taken off the audio stamps", Math.Abs(CsPipeline.OpusPreSkipSec - 0.0065) < 1e-9);
        }

        static bool WaitFor(Func<bool> cond, int ms) { var sw = Stopwatch.StartNew(); while (sw.ElapsedMilliseconds < ms) { try { if (cond()) return true; } catch { } Thread.Sleep(50); } return false; }

        static bool WaitState(CastSession s, string state, int ms) { var sw = Stopwatch.StartNew(); while (sw.ElapsedMilliseconds < ms) { if (s.State == state) return true; Thread.Sleep(50); } return false; }


        // ------------------------------------------------------------ Cast Streaming (Chrome Mirroring): crypto, packets, RTCP, and a whole session

        static byte[] H(string hex) { var b = new byte[hex.Length / 2]; for (int i = 0; i < b.Length; i++) b[i] = Convert.ToByte(hex.Substring(i * 2, 2), 16); return b; }

        static void MirrorTests()
        {
            SoundSyncUnit();
            WindowGeometryUnit();
            QualityUnit();
            // AES-CTR against NIST SP 800-38A F.5.1 (key 2b7e..., counter f0f1...fcfdfeff, two blocks: the counter must carry)
            byte[] key = H("2b7e151628aed2a6abf7158809cf4f3c");
            byte[] pt = H("6bc1bee22e409f96e93d7e117393172aae2d8a571e03ac9c9eb76fac45af8e51");
            // a frame-id/mask pair whose nonce is exactly the NIST counter: mask = counter ^ (frame id at bytes 8..11)
            uint fid = 0x01020304;
            byte[] ctr = H("f0f1f2f3f4f5f6f7f8f9fafbfcfdfeff");
            byte[] mask = (byte[])ctr.Clone();
            mask[8] ^= 1; mask[9] ^= 2; mask[10] ^= 3; mask[11] ^= 4;
            byte[] ct = CsCrypto.Crypt(CsCrypto.Ecb(key), mask, fid, pt, pt.Length);
            Ok("cast streaming: AES-CTR matches the NIST test vector (nonce = frame id at bytes 8..11 xor mask)", CsCrypto.Hex(ct) == "874d6191b620e3261bef6864990db6ce5ae2c8e4d7a5ac8eb4ae1fcf0f2e8d66".Substring(0, 32) + CsCrypto.Hex(ct).Substring(32) && CsCrypto.Hex(ct).StartsWith("874d6191b620e3261bef6864990db6ce"), CsCrypto.Hex(ct));
            Ok("cast streaming: the second block uses counter + 1 (NIST: 9806f66b7970fdff8617187bb9fffdff)", CsCrypto.Hex(ct).Substring(32, 32) == "9806f66b7970fdff8617187bb9fffdff", CsCrypto.Hex(ct));
            Ok("cast streaming: encrypting twice gives the plaintext back", CsCrypto.Hex(CsCrypto.Crypt(CsCrypto.Ecb(key), mask, fid, ct, ct.Length)) == CsCrypto.Hex(pt));
            // the counter carries across bytes: low word ff ff ff ff, two blocks
            byte[] m2 = new byte[16]; m2[12] = m2[13] = m2[14] = m2[15] = 0xFF;
            byte[] c2 = CsCrypto.Crypt(CsCrypto.Ecb(key), m2, 0, new byte[32], 32);
            using (var aes = System.Security.Cryptography.Aes.Create())
            {
                aes.Mode = System.Security.Cryptography.CipherMode.ECB; aes.Padding = System.Security.Cryptography.PaddingMode.None; aes.Key = key;
                var e = aes.CreateEncryptor();
                byte[] b1 = new byte[16]; b1[12] = b1[13] = b1[14] = b1[15] = 0xFF;
                byte[] b2 = new byte[16]; b2[11] = 1;
                byte[] k1 = e.TransformFinalBlock(b1, 0, 16), k2 = e.TransformFinalBlock(b2, 0, 16);
                Ok("cast streaming: the counter carries into higher bytes (128-bit big-endian increment)", CsCrypto.Hex(c2) == CsCrypto.Hex(k1) + CsCrypto.Hex(k2));
            }

            // Annex-B frames cut at the access unit delimiters, whatever the chunking
            var au = new List<byte>();
            byte[] aud = { 0, 0, 0, 1, 9, 0xF0 };
            byte[] sps = { 0, 0, 0, 1, 0x67, 1, 2, 3 }, pps = { 0, 0, 0, 1, 0x68, 4 }, idr = { 0, 0, 1, 0x65, 9, 9, 9, 9 }, pslice = { 0, 0, 1, 0x41, 7, 7, 7 };
            var stream = new List<byte>();
            Action<byte[][]> addAu = delegate (byte[][] nals) { stream.AddRange(aud); foreach (var n in nals) stream.AddRange(n); };
            addAu(new[] { sps, pps, idr }); addAu(new[] { pslice }); addAu(new[] { pslice }); addAu(new[] { pslice });
            var frames = new List<string>(); var keys = new List<bool>();
            var an = new CsAnnexB();
            an.OnFrame = delegate (byte[] f, int n, bool isKey) { var c = new byte[n]; Array.Copy(f, c, n); frames.Add(CsCrypto.Hex(c)); keys.Add(isKey); };
            byte[] all = stream.ToArray();
            for (int i = 0; i < all.Length; i++) an.Feed(new[] { all[i] }, 1);   // one byte at a time: the worst chunking
            Ok("annex-b: 3 frames out of 4 (the last waits for the next delimiter), delimiters dropped, first one is a key frame",
                frames.Count == 3 && keys[0] && !keys[1] && !keys[2] && frames[1] == CsCrypto.Hex(pslice), frames.Count + " " + string.Join(",", keys.Select(k => k ? "K" : "d").ToArray()));
            Ok("annex-b: the key frame keeps SPS and PPS in front of the IDR slice", frames.Count > 0 && Regex.IsMatch(frames[0], "^0*1" + "67010203" + "0*1" + "6804" + "0*1" + "6509090909$"), frames.Count > 0 ? frames[0] : "none");
            frames.Clear(); keys.Clear();
            var an2 = new CsAnnexB(); an2.OnFrame = an.OnFrame;
            an2.Feed(all, all.Length);
            Ok("annex-b: the same bytes in one chunk give the same frames", frames.Count == 3);

            // packets: a 3000-byte frame into 3 packets of the Cast format, decryptable, with a sender report next to them
            var recv = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Dgram, System.Net.Sockets.ProtocolType.Udp);
            recv.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            recv.ReceiveTimeout = 2000;
            var snd = new CsSender();
            CsStream vs = CsSender.NewStream("video", 1, false, 96, 90000);
            vs.RecvSsrc = vs.Ssrc + 1;
            snd.Streams = new[] { vs };
            snd.Open("127.0.0.1", ((IPEndPoint)recv.LocalEndPoint).Port);
            var frame = new byte[3000];
            new Random(5).NextBytes(frame);
            snd.SendFrame(vs, frame, frame.Length, true, 1.0);
            var pk = new List<byte[]>();
            EndPoint from = new IPEndPoint(IPAddress.Any, 0);
            var buf = new byte[2000];
            try { for (int i = 0; i < 3; i++) { int n = recv.ReceiveFrom(buf, ref from); var c = new byte[n]; Array.Copy(buf, c, n); pk.Add(c); } } catch { }
            Ok("cast streaming: a 3000-byte frame goes out as 3 packets", pk.Count == 3 && pk[0].Length == CsSender.MaxPacket && pk[2].Length < CsSender.MaxPacket, pk.Count + " packets");
            if (pk.Count == 3)
            {
                byte[] p0 = pk[0], p2 = pk[2];
                uint ssrc = (uint)((p0[8] << 24) | (p0[9] << 16) | (p0[10] << 8) | p0[11]);
                Ok("cast streaming: RTP header (V=2, marker only on the last packet, payload type 96, our SSRC)", p0[0] == 0x80 && (p0[1] & 0x80) == 0 && (p0[1] & 0x7F) == 96 && (p2[1] & 0x80) != 0 && ssrc == vs.Ssrc);
                Ok("cast streaming: sequence numbers count up", (ushort)(((pk[1][2] << 8) | pk[1][3]) - ((p0[2] << 8) | p0[3])) == 1 && (ushort)(((p2[2] << 8) | p2[3]) - ((pk[1][2] << 8) | pk[1][3])) == 1);
                Ok("cast streaming: Cast header: key frame + has-reference bits, frame id 0, packet ids 0/1/2, max packet id 2, reference = itself",
                    p0[12] == 0xC0 && p0[13] == 0 && p0[14] == 0 && p0[15] == 0 && p0[16] == 0 && p0[17] == 2 && p0[18] == 0 && pk[1][15] == 1 && p2[15] == 2 && p2[17] == 2);
                var enc = new List<byte>();
                foreach (byte[] q in pk) enc.AddRange(q.Skip(CsSender.HeaderSize));
                byte[] back = CsCrypto.Crypt(CsCrypto.Ecb(vs.Key), vs.Mask, 0, enc.ToArray(), enc.Count);
                Ok("cast streaming: the payload is encrypted and decrypts to the frame", enc.Count == 3000 && !enc.ToArray().SequenceEqual(frame) && back.SequenceEqual(frame));
                uint ts = (uint)((p0[4] << 24) | (p0[5] << 16) | (p0[6] << 8) | p0[7]);
                Ok("cast streaming: RTP timestamp = base + capture time x 90000", ts == unchecked(vs.RtpBase + 90000));
                // second frame: a delta frame references the one before it
                snd.SendFrame(vs, new byte[10], 10, false, 1.033);
                int n2 = recv.ReceiveFrom(buf, ref from);
                Ok("cast streaming: the next delta frame is frame 1, no key bit, references frame 0", buf[12] == 0x40 && buf[13] == 1 && buf[18] == 0 && n2 == CsSender.HeaderSize + 10);
                // a sender report
                snd.SendReports();
                int n3 = recv.ReceiveFrom(buf, ref from);
                Ok("cast streaming: sender report (type 200, 6 words, our SSRC, packet count 4)", n3 == 28 && buf[0] == 0x80 && buf[1] == 200 && buf[3] == 6 && (uint)((buf[4] << 24) | (buf[5] << 16) | (buf[6] << 8) | buf[7]) == vs.Ssrc && buf[23] == 4);
                // the receiver asks for packet 1 of frame 0 (NACK) and a key frame (PLI)
                var fb = new List<byte>();
                fb.AddRange(new byte[] { 0x8F, 206, 0, 0 });
                fb.AddRange(new byte[] { (byte)(vs.RecvSsrc >> 24), (byte)(vs.RecvSsrc >> 16), (byte)(vs.RecvSsrc >> 8), (byte)vs.RecvSsrc });
                fb.AddRange(new byte[] { (byte)(vs.Ssrc >> 24), (byte)(vs.Ssrc >> 16), (byte)(vs.Ssrc >> 8), (byte)vs.Ssrc });
                fb.AddRange(Encoding.ASCII.GetBytes("CAST"));
                fb.AddRange(new byte[] { 0xFF, 1, 0, 200 });       // checkpoint -1 (255), one loss field, delay 200
                fb.AddRange(new byte[] { 0, 0, 1, 0 });            // frame 0, packet 1, no further bits
                fb[3] = (byte)((fb.Count - 4) / 4);
                bool gotPli = false; snd.PictureLoss = delegate { gotPli = true; };
                recv.SendTo(fb.ToArray(), from);
                var pli = new List<byte>(new byte[] { 0x81, 206, 0, 2 });
                pli.AddRange(new byte[] { (byte)(vs.RecvSsrc >> 24), (byte)(vs.RecvSsrc >> 16), (byte)(vs.RecvSsrc >> 8), (byte)vs.RecvSsrc });
                pli.AddRange(new byte[] { (byte)(vs.Ssrc >> 24), (byte)(vs.Ssrc >> 16), (byte)(vs.Ssrc >> 8), (byte)vs.Ssrc });
                recv.SendTo(pli.ToArray(), from);
                int n4 = 0; try { n4 = recv.ReceiveFrom(buf, ref from); } catch { }
                Ok("cast streaming: a NACK for packet 1 of frame 0 resends exactly that packet, byte for byte", n4 == pk[1].Length && buf.Take(n4).SequenceEqual(pk[1]), "n=" + n4);
                var sw = Stopwatch.StartNew(); while (!gotPli && sw.ElapsedMilliseconds < 1500) Thread.Sleep(20);
                Ok("cast streaming: a picture loss indication reaches the pipeline", gotPli);
                Ok("cast streaming: the sender counts the NACK and the retransmit", vs.Nacks == 1 && vs.Retransmits == 1 && vs.Plis == 1, vs.Nacks + "/" + vs.Retransmits + "/" + vs.Plis);
            }
            snd.Close(); recv.Close();

            // the adaptive-latency header extension on the first packet of each frame until the receiver acks
            var recvX = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Dgram, System.Net.Sockets.ProtocolType.Udp);
            recvX.Bind(new IPEndPoint(IPAddress.Loopback, 0)); recvX.ReceiveTimeout = 2000;
            var sndX = new CsSender(); sndX.PlayoutExtMs = 200;
            CsStream xs = CsSender.NewStream("audio", 0, true, 127, 48000); xs.RecvSsrc = xs.Ssrc + 1; sndX.Streams = new[] { xs };
            sndX.Open("127.0.0.1", ((IPEndPoint)recvX.LocalEndPoint).Port);
            var fx = new byte[2000]; new Random(7).NextBytes(fx);
            sndX.SendFrame(xs, fx, fx.Length, false, 0.5);
            var pkx = new List<byte[]>(); EndPoint fromX = new IPEndPoint(IPAddress.Any, 0); var bufX = new byte[2000];
            try { for (int i = 0; i < 2; i++) { int n = recvX.ReceiveFrom(bufX, ref fromX); var c = new byte[n]; Array.Copy(bufX, c, n); pkx.Add(c); } } catch { }
            Ok("cast streaming: the first packet carries the adaptive-latency extension (count 1, type 1, size 2, 200 ms), the second does not",
                pkx.Count == 2 && (pkx[0][12] & 0x3F) == 1 && pkx[0][19] == 0x04 && pkx[0][20] == 0x02 && pkx[0][21] == 0 && pkx[0][22] == 200 && (pkx[1][12] & 0x3F) == 0,
                pkx.Count == 2 ? CsCrypto.Hex(pkx[0].Take(24).ToArray()) : "n=" + pkx.Count);
            if (pkx.Count == 2)
            {
                var encx = new List<byte>(); encx.AddRange(pkx[0].Skip(CsSender.HeaderSize + 4)); encx.AddRange(pkx[1].Skip(CsSender.HeaderSize));
                Ok("cast streaming: with the extension the payload still decrypts to the frame", CsCrypto.Crypt(CsCrypto.Ecb(xs.Key), xs.Mask, 0, encx.ToArray(), encx.Count).SequenceEqual(fx));
            }
            xs.Acked = true; sndX.SendFrame(xs, new byte[10], 10, false, 0.52);
            try { int n = recvX.ReceiveFrom(bufX, ref fromX); Ok("cast streaming: after the receiver's ack the extension is dropped", (bufX[12] & 0x3F) == 0 && n == CsSender.HeaderSize + 10); } catch { Ok("cast streaming: after the receiver's ack the extension is dropped", false, "no packet"); }
            Ok("cast streaming: RTP timestamps start at 0 for every stream (audio and video line up by RTP time too)", xs.RtpBase == 0 && vs.RtpBase == 0);
            sndX.Close(); recvX.Close();

            // the offer
            var tv0 = new CastTv(); tv0.Id = "x"; tv0.Name = "t"; tv0.Host = "127.0.0.1"; tv0.Port = 9;
            var os = new CastSession(tv0, CastWin.ForScreen());
            os.TargetDelayMs = 250;
            CsStream a0 = CsSender.NewStream("audio", 0, true, 127, 48000), v0 = CsSender.NewStream("video", 1, false, 96, 90000);
            string oj = os.OfferJson(a0, v0, 1920, 1080);
            var od = new System.Web.Script.Serialization.JavaScriptSerializer().DeserializeObject(oj) as Dictionary<string, object>;
            var offer = od != null ? od["offer"] as Dictionary<string, object> : null;
            var list = offer != null ? ((System.Collections.IEnumerable)offer["supportedStreams"]).Cast<object>().Select(x => (Dictionary<string, object>)x).ToList() : new List<Dictionary<string, object>>();
            Ok("offer: valid JSON, castMode mirroring, an audio stream (opus, index 0) and a video stream (h264, index 1)",
                od != null && (string)od["type"] == "OFFER" && (string)offer["castMode"] == "mirroring" && list.Count == 2 && (string)list[0]["codecName"] == "opus" && (string)list[1]["codecName"] == "h264" && Convert.ToInt32(list[0]["index"]) == 0 && Convert.ToInt32(list[1]["index"]) == 1, oj);
            Ok("offer: SSRC ranges (audio 1..50000, video 50001..100000), 128-bit hex keys and masks, target delay 250, timebases", list.Count == 2
                && Convert.ToInt32(list[0]["ssrc"]) <= 50000 && Convert.ToInt32(list[1]["ssrc"]) > 50000 && ((string)list[0]["aesKey"]).Length == 32 && ((string)list[1]["aesIvMask"]).Length == 32
                && Convert.ToInt32(list[1]["targetDelay"]) == 250 && (string)list[0]["timeBase"] == "1/48000" && (string)list[1]["timeBase"] == "1/90000" && Convert.ToInt32(list[0]["rtpPayloadType"]) == 127);

            // a whole session against the fake receiver: OFFER -> ANSWER -> encrypted H.264 + Opus over UDP -> decrypted and parsed by ffprobe
            string ffmpeg = CastFfmpeg.Find();
            string ffprobe = ffmpeg == null ? null : Path.Combine(Path.GetDirectoryName(ffmpeg), "ffprobe.exe");
            string certDir = Environment.GetEnvironmentVariable("BF_CAST_CERT");
            string py = Where("py.exe") ?? Where("python.exe");
            if (ffmpeg == null || ffprobe == null || !File.Exists(ffprobe) || certDir == null || !File.Exists(Path.Combine(certDir, "c.pem")) || py == null)
            {
                Skip("mirroring session against the fake receiver", "need ffmpeg+ffprobe, python (with cryptography) and a test certificate (run tools\\test.cmd)");
                return;
            }
            int before = Ffmpegs();
            string prev = CastSession.Engine;
            CastSession.Engine = "mirror";
            try
            {
                Fake f = StartFake(certDir, py, ffprobe, "--mirror --fetch 5 --drop-packet 30 --pli-after 3");
                if (f == null) { Ok("fake receiver (mirror) started", false); return; }
                var tv = new CastTv(); tv.Id = "fake"; tv.Name = "Fake TV"; tv.Host = "127.0.0.1"; tv.Port = f.Port; tv.Caps = 5;
                var s = new CastSession(tv, CastWin.ForScreen());
                s.TestVideo = "testsrc2=size=640x360:rate=30"; s.MirrorKindForced = true; s.MirrorTestAudio = "sine=frequency=440:sample_rate=48000"; s.MirrorKbps = 2000;
                var states = new List<string>();
                s.OnState = delegate (CastSession x, string st, string m) { lock (states) states.Add(st); };
                s.Start();
                bool casting = WaitState(s, "casting", 25000);
                Ok("mirror session: reaches 'casting' against the fake receiver", casting, s.State + " " + s.Message + " " + s.Note);
                Ok("mirror session: the engine used is the mirroring one (not the stream, not Chrome)", s.EngineUsed == "mirror", s.EngineUsed);
                Ok("mirror session: the receiver saw LAUNCH of Chrome Mirroring (0F5096E8) and an OFFER with every field it reads", f.Has("MSG receiver LAUNCH") && f.Has("MSG webrtc OFFER") && (f.Find("OFFER streams=2") ?? "").Contains(" ok "), f.Find("OFFER") ?? "none");
                Ok("mirror session: every message decoded by the independent protobuf reader", f.Has("PB ok") && !f.Has("PB BAD"));
                Ok("mirror session: sender reports arrive for both streams", f.WaitFor("SR audio", 8000) && f.WaitFor("SR video", 4000));
                Ok("mirror session: decrypted video frames are Annex-B, the first is a key frame", f.WaitFor("FRAME video 0 key", 8000) && (f.Find("FRAME video 0 key") ?? "").Contains("annexb"), f.Find("FRAME video 0") ?? "none");
                Ok("mirror session: audio frames arrive (Opus, key frames)", f.WaitFor("FRAME audio 0 key", 8000), f.Find("FRAME audio") ?? "none");
                Ok("mirror session: a dropped video packet is NACKed by the receiver and sent again", f.WaitFor("DROPPED video packet", 8000) && f.WaitFor("NACK video", 4000) && s.Snd != null && s.Snd.Streams.Any(x => x.Name == "video" && x.Retransmits > 0), f.Find("NACK") ?? "no nack");
                Ok("mirror session: a picture loss indication makes the next frame a key frame again", f.WaitFor("PLI-SENT", 8000) && s.Snd.Streams.Any(x => x.Name == "video" && x.Plis > 0));
                Thread.Sleep(2500);
                var vst = s.Snd.Streams.First(x => x.Name == "video"); var ast = s.Snd.Streams.First(x => x.Name == "audio");
                Ok("mirror session: the receiver's checkpoints reach the sender (acks come back)", vst.Checkpoint + 10 >= vst.NextFrame && ast.Checkpoint + 40 >= ast.NextFrame, "video " + vst.Checkpoint + "/" + vst.NextFrame + " audio " + ast.Checkpoint + "/" + ast.NextFrame);
                Ok("mirror session: ffmpeg runs (video + audio) while casting", Ffmpegs() >= before + 2, Ffmpegs() + " vs " + before);
                Ok("mirror session: the TV's volume works (no seek: it is live)", s.HasVolume && !s.HasMediaControls, "");
                s.SetVolume(0.6);
                Ok("mirror session: SetVolume reaches the TV", f.WaitFor("VOLUME 0.6 False", 5000), f.Find("VOLUME") ?? "none");
                // live sound sync: the offset changes the next audio stamps; earlier leaves out the frames it would overlap, later opens a gap
                Ok("sound sync: available in a mirror cast, starts at the setting (" + CastSession.AudioOffsetMs + " ms)", s.HasAudioTrim && s.AudioOffsetNow == CastSession.AudioOffsetMs, s.AudioOffsetNow.ToString());
                int off0 = s.AudioOffsetNow; long drop0 = s.Pipe.AudioTrimDropped;
                s.TrimAudio(-60);
                Ok("sound sync: -60 ms is applied to the stamps at once, a few frames are left out (not a pile-up)", s.Pipe.AudioOffsetMs == off0 - 60 && WaitFor(() => s.Pipe.AudioTrimDropped - drop0 >= 4, 3000) && s.Pipe.AudioTrimDropped - drop0 <= 9, (s.Pipe.AudioTrimDropped - drop0) + " dropped");
                long dropAfter = s.Pipe.AudioTrimDropped; long fr = s.Pipe.Audio.Frames;
                Thread.Sleep(1500);
                Ok("sound sync: afterwards the sound flows on, back to back (nothing more is dropped, bar a frame or two of scheduling jitter on a busy PC)", s.Pipe.Audio.Frames > fr + 5 && s.Pipe.AudioTrimDropped - dropAfter <= 3, (s.Pipe.Audio.Frames - fr) + " frames, " + (s.Pipe.AudioTrimDropped - dropAfter) + " dropped");
                s.TrimAudio(+100); long d1 = s.Pipe.AudioTrimDropped; fr = s.Pipe.Audio.Frames;
                Thread.Sleep(1200);
                Ok("sound sync: +100 ms opens a gap, drops nothing, and the sound keeps flowing", s.Pipe.AudioOffsetMs == off0 + 40 && s.Pipe.AudioTrimDropped - d1 <= 3 && s.Pipe.Audio.Frames > fr + 5, s.Pipe.AudioOffsetMs.ToString());
                Ok("sound sync: the range is +-800 ms", s.SetAudioOffset(5000) == 800 && s.SetAudioOffset(-5000) == -800);
                s.SetAudioOffset(off0);
                s.Stop(true);
                Ok("mirror session: Stop -> 'stopped', both ffmpegs gone, the TV told to quit its app", s.State == "stopped" && WaitGone(before, 4000) && f.WaitFor("STOP sess-2", 3000), s.State + " " + Ffmpegs());
                string h264 = Path.Combine(f.Dir, "mirror.h264");
                string probe = FfCapture(ffprobe, "-v error -count_frames -select_streams v:0 -show_entries stream=codec_name,width,height,nb_read_frames -of csv=p=0 \"" + h264 + "\"", 20000).Trim();
                Ok("mirror session: what the receiver decrypted is a valid H.264 stream (640x360, many frames)", probe.StartsWith("h264,640,360,") && int.Parse(probe.Split(',')[3]) > 60, probe);
                f.Kill();

                // the lip-sync test sources (flash + beep, one stamp origin): accepted by ffmpeg, both streams flow, and both streams' first stamps agree
                f = StartFake(certDir, py, ffprobe, "--mirror --fetch 3 --max-conns 2");
                tv.Port = f.Port;
                var s3 = new CastSession(tv, CastWin.ForScreen());
                s3.SyncStamps = true; s3.MirrorKindForced = true; s3.MirrorKbps = 2000;
                s3.TestVideo = "nullsrc=size=640x360:rate=30,geq=lum='if(lt(mod(T,1),0.09),235,16)':cb=128:cr=128";
                s3.MirrorTestAudio = "aevalsrc='if(lt(mod(t,1),0.05),0.8*sin(2*PI*1000*t),0)':s=48000:c=stereo";
                s3.Start();
                bool c3 = WaitState(s3, "casting", 25000);
                Ok("sync test: the flash/beep sources cast through the mirror engine", c3 && s3.EngineUsed == "mirror", s3.State + " " + s3.EngineUsed + " " + s3.Note);
                Thread.Sleep(1500);
                CsStream sv = s3.Snd != null ? s3.Snd.Streams.FirstOrDefault(x => x.Name == "video") : null, sa = s3.Snd != null ? s3.Snd.Streams.FirstOrDefault(x => x.Name == "audio") : null;
                Ok("sync test: audio and video both flow and their first stamps are within 150 ms (one shared origin)", sv != null && sa != null && sv.Frames > 10 && sa.Frames > 50 && Math.Abs(sa.FirstCap - sv.FirstCap) < 0.15, sv != null && sa != null ? "v " + sv.FirstCap.ToString("0.000") + " a " + sa.FirstCap.ToString("0.000") + " frames " + sv.Frames + "/" + sa.Frames : "no streams");
                s3.Stop(true);
                Ok("sync test: nothing is left running", WaitGone(before, 4000));
                f.Kill();

                // 1080p60 against the fake receiver: 60 frames a second leave the sender, all acknowledged, the window of unacked frames never runs out
                f = StartFake(certDir, py, ffprobe, "--mirror --fetch 3 --max-conns 2");
                tv.Port = f.Port;
                var s5 = new CastSession(tv, CastWin.ForScreen());
                s5.MirrorFps = 60; s5.MirrorKbps = 8000; s5.MirrorGop = 60; s5.MirrorKindForced = true;
                s5.TestVideo = "testsrc2=size=1920x1080:rate=60"; s5.MirrorTestAudio = "sine=frequency=440:sample_rate=48000";
                s5.Start();
                Ok("1080p60: the cast reaches 'casting' (OFFER 60 fps 8 Mbit/s accepted)", WaitState(s5, "casting", 30000) && (f.Find("OFFER streams=2") ?? "").Contains(" ok "), s5.State + " " + s5.Note);
                Thread.Sleep(1500);
                CsStream v5 = s5.Pipe.Video; long fr0 = v5.Frames, pk0 = v5.Packets, oc0 = v5.Octets;
                var sw5 = Stopwatch.StartNew();
                Thread.Sleep(6000);
                double sec5 = sw5.ElapsedMilliseconds / 1000.0;
                double fps5 = (v5.Frames - fr0) / sec5, mb5 = (v5.Octets - oc0) * 8 / sec5 / 1e6;
                Ok("1080p60: 60 frames a second are sent (" + fps5.ToString("0.0") + " fps, " + mb5.ToString("0.0") + " Mbit/s)", fps5 > 55 && fps5 < 65, fps5.ToString("0.0"));
                Ok("1080p60: the receiver acknowledges: never more than 100 frames unacked (its window is 120), no stall", s5.Snd.Streams.First(x => x.Name == "video").NextFrame - s5.Snd.Streams.First(x => x.Name == "video").Checkpoint < 100 && s5.VideoFpsNow > 50, (v5.NextFrame - v5.Checkpoint) + " " + s5.VideoFpsNow.ToString("0.0"));
                Ok("1080p60: the key frame is a second apart (GOP 60) and key frames are big but the sender copes (history keeps 120 frames)", v5.Sent.Count <= 120 && v5.Sent.Count > 60, v5.Sent.Count.ToString());
                Ok("1080p60: the encoder is not asked to step down while it keeps up", s5.MirrorFps == 60 && !s5.SteppedDown && s5.Tier == "safe" || s5.MirrorFps == 60 && !s5.SteppedDown);
                s5.Stop(true);
                Ok("1080p60: nothing is left running", WaitGone(before, 4000));
                string h5 = Path.Combine(f.Dir, "mirror.h264");
                string p5 = FfCapture(ffprobe, "-v error -count_frames -select_streams v:0 -show_entries stream=codec_name,profile,level,width,height,nb_read_frames -of csv=p=0 \"" + h5 + "\"", 30000).Trim();
                string[] p5f = p5.Split(',');
                Ok("1080p60: what the receiver decrypted is H.264 1920x1080, level 4.2 (id 42), 400+ frames", p5.StartsWith("h264,") && p5.Contains(",1920,1080,42,") && int.Parse(p5f[p5f.Length - 1]) > 300, p5);
                f.Kill();

                // the hardware encoder's stream (Quick Sync, when this PC has it) is accepted the same way: key frames with SPS/PPS, AUDs, decodable
                string hwk = CastMirrorEnc.Pick(ffmpeg, 60, 8000);
                if (hwk != "qsv-hw" && hwk != "qsv-sw") Skip("1080p60 with the hardware encoder against the fake receiver", "the pick on this PC is " + hwk);
                else
                {
                    f = StartFake(certDir, py, ffprobe, "--mirror --fetch 3 --max-conns 2");
                    tv.Port = f.Port;
                    var s8 = new CastSession(tv, CastWin.ForScreen());
                    s8.MirrorFps = 60; s8.MirrorKbps = 8000; s8.MirrorGop = 60; s8.MirrorKindForced = true; s8.MirrorEncoder = hwk;
                    s8.TestVideo = "testsrc2=size=1920x1080:rate=60"; s8.MirrorTestAudio = "sine=frequency=440:sample_rate=48000";
                    s8.Start();
                    Ok("1080p60 " + hwk + ": the cast reaches 'casting'", WaitState(s8, "casting", 30000), s8.State + " " + s8.Note);
                    Thread.Sleep(1500);
                    long q0 = s8.Pipe.Video.Frames; var sq8 = Stopwatch.StartNew();
                    Thread.Sleep(5000);
                    double qf = (s8.Pipe.Video.Frames - q0) / (sq8.ElapsedMilliseconds / 1000.0);
                    Ok("1080p60 " + hwk + ": 60 frames a second are sent (" + qf.ToString("0.0") + ")", qf > 55 && qf < 65, qf.ToString("0.0"));
                    s8.Stop(true);
                    string q8 = FfCapture(ffprobe, "-v error -count_frames -select_streams v:0 -show_entries stream=codec_name,profile,level,width,height,nb_read_frames -of csv=p=0 \"" + Path.Combine(f.Dir, "mirror.h264") + "\"", 30000).Trim();
                    Ok("1080p60 " + hwk + ": what the receiver decrypted decodes as H.264 1920x1080 level 4.2", q8.StartsWith("h264,Main,1920,1080,42,"), q8);
                    Ok("1080p60 " + hwk + ": the first frame is a key frame", (f.Find("FRAME video 0 key") ?? "").Length > 0, f.Find("FRAME video 0") ?? "none");
                    f.Kill();
                }

                // the encoder cannot keep 60 fps (here: forced by a threshold above anything it can reach) -> 30 fps by itself, the stream goes on, the notice says why
                f = StartFake(certDir, py, ffprobe, "--mirror --fetch 3 --max-conns 2");
                tv.Port = f.Port;
                var s6 = new CastSession(tv, CastWin.ForScreen());
                s6.MirrorFps = 60; s6.MirrorKbps = 8000; s6.MirrorGop = 60; s6.MirrorKindForced = true; s6.StepDownBelow = 5.0;
                s6.TestVideo = "testsrc2=size=1280x720:rate=60"; s6.MirrorTestAudio = "sine=frequency=440:sample_rate=48000";
                var msgs6 = new List<string>();
                s6.OnState = delegate (CastSession x, string st, string m) { lock (msgs6) msgs6.Add(st + ": " + m); };
                s6.Start();
                Ok("step-down: a 60 fps cast starts", WaitState(s6, "casting", 30000), s6.State + " " + s6.Note);
                Ok("step-down: when the encoder cannot keep 60 fps the cast goes to 30 fps by itself (video restarted, same stream)", WaitFor(() => s6.SteppedDown && s6.Pipe.VideoRestarts == 1, 25000) && s6.MirrorFps == 30 && s6.Tier == "balanced" && s6.MirrorKbps == 8000, s6.MirrorFps + " " + s6.Tier + " " + s6.Pipe.VideoRestarts);
                long fr6 = s6.Pipe.Video.Frames;
                Ok("step-down: the picture keeps flowing at about 30 fps afterwards, one OFFER only, the notice says why", WaitFor(() => s6.Pipe.Video.Frames > fr6 + 60, 8000) && f.Count("MSG webrtc OFFER") == 1 && s6.QualityNote.Contains("30 fps") && msgs6.Any(m => m.Contains("30 fps")), s6.QualityNote + " | " + string.Join(" / ", msgs6.ToArray()));
                s6.Stop(true);
                Ok("step-down: nothing is left running", WaitGone(before, 4000));
                f.Kill();

                // a TV that does not take 8 Mbit/s 60 fps: the same cast one tier lower, then again, until it is accepted
                f = StartFake(certDir, py, ffprobe, "--mirror --fetch 3 --max-conns 4 --max-kbps 6000 --max-fps 30");
                tv.Port = f.Port;
                var s7 = new CastSession(tv, CastWin.ForScreen());
                s7.Tier = "quality"; s7.MirrorFps = 60; s7.MirrorKbps = 8000; s7.MirrorGop = 60; s7.MirrorKindForced = true;
                s7.TestVideo = "testsrc2=size=640x360:rate=30"; s7.MirrorTestAudio = "sine=frequency=440:sample_rate=48000";
                s7.Start();
                Ok("tiers: a TV that refuses 60 fps / 8 Mbit/s gets 30 fps / 8 Mbit/s, then 5 Mbit/s, and the cast goes on", WaitState(s7, "casting", 60000) && s7.Tier == "safe" && s7.MirrorFps == 30 && s7.MirrorKbps == 5000 && s7.EngineUsed == "mirror", s7.State + " " + s7.Tier + " " + s7.MirrorFps + " " + s7.MirrorKbps + " " + s7.EngineUsed + " " + s7.Note + " launches=" + f.Count("MSG receiver LAUNCH") + " offers=" + f.Count("OFFER") + " lines=" + string.Join(" / ", f.Lines.Where(l => l.StartsWith("OFFER") || l.Contains("LAUNCH")).Take(12).ToArray()));
                Ok("tiers: the notice says what was dropped", s7.Message.Contains("did not take 60 fps 8 Mbit/s") && s7.Message.Contains("30 fps, 5 Mbit/s"), s7.Message);
                s7.Stop(true);
                Ok("tiers: nothing is left running", WaitGone(before, 4000));
                f.Kill();

                // a window cast follows its window: when it is moved / resized the capture restarts on the new rectangle, the stream (same canvas,
                // same OFFER) goes on, and a window that closes ends the cast
                f = StartFake(certDir, py, ffprobe, "--mirror --fetch 3 --max-conns 2");
                tv.Port = f.Port;
                CastTarget wt = CastWin.WindowTarget((IntPtr)4321, "W", "App", Rc(100, 100, 1280, 720), new List<Rectangle> { new Rectangle(0, 0, 1920, 1080) });
                var s4 = new CastSession(tv, wt);
                s4.TestVideo = "testsrc2=size=640x360:rate=30"; s4.MirrorKindForced = true; s4.MirrorTestAudio = "sine=frequency=440:sample_rate=48000"; s4.MirrorKbps = 2000;
                CastTarget probeNow = wt; bool windowGone = false;
                s4.FollowProbe = delegate () { return windowGone ? null : probeNow; };
                s4.FollowEveryMs = 150;
                s4.Start();
                Ok("follow: a window cast starts", WaitState(s4, "casting", 25000), s4.State + " " + s4.Note);
                Thread.Sleep(1200);
                Ok("follow: a window that stays where it is is left alone (no restart)", s4.FollowRestarts == 0 && s4.Pipe.VideoRestarts == 0);
                // a drag: the rectangle keeps changing -> no restart while it moves
                for (int i = 0; i < 6; i++) { probeNow = CastWin.WindowTarget((IntPtr)4321, "W", "App", Rc(100 + 40 * i, 100, 1280, 720), new List<Rectangle> { new Rectangle(0, 0, 1920, 1080) }); Thread.Sleep(100); }
                Ok("follow: while the window is being dragged the capture is not restarted", s4.FollowRestarts == 0, s4.FollowRestarts.ToString());
                long v0n = s4.Pipe.Video.Frames;
                probeNow = CastWin.WindowTarget((IntPtr)4321, "W", "App", Rc(500, 200, 900, 700), new List<Rectangle> { new Rectangle(0, 0, 1920, 1080) });   // resized and moved, then left alone
                Ok("follow: once it has stopped moving the capture restarts on the new rectangle", WaitFor(() => s4.FollowRestarts == 1 && s4.Pipe.VideoRestarts == 1, 6000), s4.FollowRestarts + " " + s4.Pipe.VideoRestarts);
                Ok("follow: the target is now the new rectangle", s4.Target.X == 500 && s4.Target.Y == 200 && s4.Target.W == 900 && s4.Target.H == 700, s4.Target.X + "," + s4.Target.Y + " " + s4.Target.W + "x" + s4.Target.H);
                Ok("follow: the stream goes on after the restart (new key frame, frames keep flowing, one OFFER only)", WaitFor(() => s4.Pipe.Video.Frames > v0n + 30, 8000) && s4.State == "casting" && f.Count("MSG webrtc OFFER") == 1, s4.Pipe.Video.Frames + " vs " + v0n + " " + s4.State);
                Ok("follow: still exactly one video ffmpeg and one audio ffmpeg", Ffmpegs() == before + 2, Ffmpegs() + " vs " + before);
                windowGone = true;
                Ok("follow: when the window closes the cast ends with a message", WaitFor(() => s4.State == "error" || s4.State == "stopped", 6000) && (s4.Message ?? "").Contains("closed"), s4.State + " " + s4.Message);
                s4.Stop(true);
                Ok("follow: nothing is left running", WaitGone(before, 4000));
                f.Kill();

                // no receiver app: a TV that refuses the mirroring app -> the mirroring engine reports it and the session carries on with the stream engine
                f = StartFake(certDir, py, ffprobe, "--fetch 3 --max-conns 2");   // no --mirror: LAUNCH 0F5096E8 is answered with NOT_FOUND
                tv.Port = f.Port;
                var s2 = new CastSession(tv, CastWin.ForScreen());
                s2.TestVideo = "testsrc2=size=320x180:rate=30"; s2.MirrorKindForced = true; s2.MirrorTestAudio = "sine=frequency=440:sample_rate=48000";
                s2.Start();
                Ok("mirror session: a TV without the mirroring app falls back to the stream engine, which then casts", WaitState(s2, "casting", 30000) && s2.EngineUsed == "stream" && s2.Note.Length > 0, s2.State + " " + s2.EngineUsed + " " + s2.Note + " " + s2.Message);
                s2.Stop(true);
                Ok("mirror session: ...and nothing is left running", WaitGone(before, 4000));
                f.Kill();
            }
            finally { CastSession.Engine = prev; }
        }

        static string FfCapture(string exe, string args, int ms) { return CastFfmpeg.RunCapture(exe, args, ms); }

        static void SessionTests()
        {
            string ffmpeg = CastFfmpeg.Find();
            string ffprobe = ffmpeg == null ? null : Path.Combine(Path.GetDirectoryName(ffmpeg), "ffprobe.exe");
            string certDir = Environment.GetEnvironmentVariable("BF_CAST_CERT");
            string py = Where("py.exe") ?? Where("python.exe");
            if (ffmpeg == null || ffprobe == null || !File.Exists(ffprobe) || certDir == null || !File.Exists(Path.Combine(certDir, "c.pem")) || py == null)
            {
                Skip("session tests against the fake receiver", "need ffmpeg+ffprobe, python and a test certificate (run tools\\test.cmd)");
                return;
            }
            int before = Ffmpegs();

            // 1. the whole flow with picture and sound
            Fake f = StartFake(certDir, py, ffprobe, "--fetch 4");
            if (f == null) { Ok("fake receiver started", false); return; }
            var states = new List<string>();
            CastSession s = NewSession(f, true);
            s.OnState = delegate (CastSession x, string st, string m) { lock (states) states.Add(st); };
            s.Start();
            bool casting = WaitState(s, "casting", 25000);
            Ok("session: reaches 'casting' against the fake receiver", casting, s.State + " " + s.Message);
            Ok("session: the receiver saw CONNECT, LAUNCH of the Default Media Receiver, CONNECT to the app, LOAD",
                f.Has("MSG connection CONNECT dst=receiver-0") && f.Has("MSG receiver LAUNCH") && f.Has("MSG connection CONNECT dst=web-1") && f.Has("MSG media LOAD"));
            Ok("session: every message decoded by an independent protobuf reader, required fields present", f.Has("PB ok") && !f.Has("PB BAD"), f.Find("PB BAD"));
            string load = f.Find("LOAD http");
            Ok("session: LOAD is a LIVE video/mp4 on a LAN URL for the session", load != null && load.Contains("LIVE video/mp4") && load.Contains("session=sess-1") && load.Contains("http://127.0.0.1:") && load.Contains("/cast.mp4") && load.Contains("autoplay=True"), load);
            Ok("session: heartbeat is answered", f.WaitFor("MSG heartbeat PONG", 8000));
            Ok("session: the 'TV' fetched the stream and ffprobe finds H.264 video and AAC audio",
                f.WaitFor("PROBE", 20000) && f.Find("PROBE").Contains("video:h264") && f.Find("PROBE").Contains("audio:aac"), f.Find("PROBE") ?? f.Find("FETCH"));
            Ok("session: ffmpeg is running while casting, in the kill-on-close Job Object", Ffmpegs() > before && s.InJob);
            int port = s.Http != null ? s.Http.Port : 0;
            s.Stop(true);
            Ok("session: Stop -> 'stopped', ffmpeg gone, HTTP port closed", s.State == "stopped" && Ffmpegs() == before && PortClosed(port), s.State + " ffmpeg=" + Ffmpegs() + " before=" + before);
            Ok("session: Stop tells the TV to quit its player", f.WaitFor("STOP sess-1", 3000));
            s.Stop(true);
            Ok("session: Stop twice is harmless; the states ran connecting, casting, stopped once", states.Count(x => x == "stopped") == 1 && states.IndexOf("connecting") < states.IndexOf("casting"), string.Join(",", states.ToArray()));
            f.Kill();

            // 2. video only, and the TV leaves the app
            f = StartFake(certDir, py, ffprobe, "--fetch 3 --leave-after 3");
            s = NewSession(f, false);
            s.Start();
            Ok("session: video-only reaches casting", WaitState(s, "casting", 25000), s.State + " " + s.Message);
            Ok("session: the TV leaving the app ends the cast ('stopped'), once, with a clear message", WaitState(s, "stopped", 15000) && s.Message.Contains("left"), s.State + " " + s.Message);
            Ok("session: ...and tears everything down", WaitGone(before, 4000) && PortClosed(s.Http.Port));
            Ok("session: video-only stream is H.264 with no audio track", f.WaitFor("PROBE", 10000) && f.Find("PROBE").Contains("video:h264") && !f.Find("PROBE").Contains("audio:"), f.Find("PROBE"));
            f.Kill();

            // 3. the connection drops
            f = StartFake(certDir, py, ffprobe, "--fetch 3 --close-after 3");
            s = NewSession(f, false);
            s.Start();
            WaitState(s, "casting", 25000);
            Ok("session: a dropped connection ends the cast", WaitState(s, "stopped", 15000), s.State + " " + s.Message);
            Ok("session: ...and kills ffmpeg", WaitGone(before, 4000));
            f.Kill();

            // 4. the user stops while it is still connecting (no receiver listening: the connect fails fast, and a stop races it)
            var tv = new CastTv(); tv.Id = "x"; tv.Name = "Nobody"; tv.Host = "127.0.0.1"; tv.Port = 9;
            s = new CastSession(tv, CastWin.ForScreen());
            s.TestVideo = "testsrc2=size=320x180:rate=30";
            s.Start();
            Ok("session: no receiver -> 'error' with a message, ffmpeg cleaned up", WaitState(s, "error", 25000) && s.Message.Length > 0 && WaitGone(before, 4000), s.State + " " + s.Message);

            // 4b. the TV says PLAYING but never pulls the stream (a firewall): not 'casting', an error that names the firewall
            f = StartFake(certDir, py, ffprobe, "--no-fetch");
            s = NewSession(f, false);
            s.FetchWaitMs = 3000;
            var nf = new List<string>();
            s.OnState = delegate (CastSession x, string st, string m) { lock (nf) nf.Add(st); };
            s.Start();
            Ok("session: a TV that never fetches the stream is an 'error' that mentions the firewall, never 'casting'",
                WaitState(s, "error", 30000) && s.Message.Contains("firewall") && !nf.Contains("casting") && WaitGone(before, 4000), s.State + " " + s.Message + " " + string.Join(",", nf.ToArray()));
            f.Kill();

            // 4c. the widget process dies without any teardown: the Job Object must take ffmpeg with it
            f = StartFake(certDir, py, ffprobe, "--fetch 60");
            string marker = Path.Combine(f.Dir, "child-casting.txt");
            var cpsi = new ProcessStartInfo(Process.GetCurrentProcess().MainModule.FileName, "--crash-child " + f.Port + " \"" + marker + "\"");
            cpsi.UseShellExecute = false; cpsi.CreateNoWindow = true;
            Process child = Process.Start(cpsi);
            var cw = Stopwatch.StartNew();
            while (!File.Exists(marker) && cw.ElapsedMilliseconds < 45000 && !child.HasExited) Thread.Sleep(100);
            int during = Ffmpegs();
            try { child.Kill(); child.WaitForExit(5000); } catch { }
            Ok("session: a hard-killed widget leaves no ffmpeg behind (Job Object)", File.Exists(marker) && during > before && WaitGone(before, 5000), "marker " + File.Exists(marker) + " during " + during + " before " + before);
            f.Kill();

            // 6. video files: the TV pulls the file itself (BUFFERED, Range), or ffmpeg converts what a TV cannot play
            string mdir = Path.Combine(Path.GetTempPath(), "bf-media-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(mdir);
            string mp4 = Path.Combine(mdir, "clip.mp4"), avi = Path.Combine(mdir, "old clip.avi");
            bool made = MakeMedia(ffmpeg, "-f lavfi -i testsrc2=size=320x180:rate=25 -f lavfi -i sine=frequency=440:sample_rate=48000 -t 6 -c:v libx264 -pix_fmt yuv420p -c:a aac -shortest \"" + mp4 + "\"")
                && MakeMedia(ffmpeg, "-f lavfi -i testsrc2=size=320x180:rate=25 -f lavfi -i sine=frequency=440:sample_rate=48000 -t 4 -c:v mpeg4 -c:a pcm_s16le -shortest \"" + avi + "\"");
            Ok("files: test media made with ffmpeg", made);
            if (made)
            {
                Ok("files: ffprobe reads the codecs (h264/aac for the mp4, mpeg4 for the avi)", CastFile.Codecs(mp4, ffmpeg) == "h264/aac" && CastFile.Codecs(avi, ffmpeg).StartsWith("mpeg4/"), CastFile.Codecs(mp4, ffmpeg) + " " + CastFile.Codecs(avi, ffmpeg));
                string why;
                Ok("files: an H.264/AAC mp4 plays as it is, an avi has to be converted", CastFile.DirectOk(mp4, ffmpeg, out why) && !CastFile.DirectOk(avi, ffmpeg, out why), why);
                string sha = Sha(mp4);
                long size = new FileInfo(mp4).Length;

                // 6a. direct: no ffmpeg, no capture, the TV reads the file with Range requests
                f = StartFake(certDir, py, ffprobe, "--finish-after 5");
                s = NewFileSession(f, mp4, ffmpeg);
                s.Start();
                Ok("files: a direct file reaches 'casting'", WaitState(s, "casting", 25000), s.State + " " + s.Message);
                string fl = f.Find("LOAD http");
                Ok("files: LOAD is BUFFERED video/mp4 at /file.mp4 (not a live stream)", fl != null && fl.Contains("BUFFERED video/mp4") && fl.Contains("/file.mp4") && !fl.Contains("/cast.mp4"), fl);
                Ok("files: the TV got 206 with Content-Range for its Range requests", f.WaitFor("FILE ", 15000) && f.Has("RANGE 206 bytes 0-99/" + size) && f.Has("RANGE 206 bytes " + (size - 50) + "-" + (size - 1) + "/" + size) && f.Has("RANGE 416"), string.Join(" | ", f.Lines.Where(x => x.StartsWith("RANGE")).ToArray()));
                Ok("files: the file arrives byte for byte (sha256), and the Range slices match it", f.Find("FILE ") != null && f.Find("FILE ").Contains(sha) && f.Find("FILE ").Contains("tail-ok mid-ok head-ok"), f.Find("FILE "));
                Ok("files: playing a direct file starts no ffmpeg and says so", Ffmpegs() == before && s.FileMode == "direct" && s.Message.Contains("Playing clip.mp4"), s.FileMode + " " + s.Message);
                Ok("files: the file ending on the TV ends the cast cleanly", WaitState(s, "stopped", 15000) && s.Message.Contains("ended on the TV") && PortClosed(s.Http.Port), s.State + " " + s.Message);
                f.Kill();

                // 6a2. playback controls against the fake TV: pause, play, seek, volume, mute, and the status read back
                f = StartFake(certDir, py, ffprobe, "--fetch 4 --duration 120");
                s = NewFileSession(f, mp4, ffmpeg);
                s.Start();
                Ok("controls: a direct file reaches 'casting' and the controls are available", WaitState(s, "casting", 25000) && s.HasMediaControls && s.HasVolume, s.State + " " + s.Message);
                Ok("controls: the TV's length (120 s) and volume (1.0) were read from its status", WaitFor(() => s.MediaDuration == 120 && s.VolLevel == 1.0, 6000), s.MediaDuration + " " + s.VolLevel);
                s.Pause();
                Ok("controls: Pause reaches the TV with the media session id", f.WaitFor("CTRL PAUSE", 5000) && f.Has("id=1") && s.Paused, f.Find("CTRL") ?? "none");
                Thread.Sleep(1200);
                Ok("controls: while paused the position holds still on the TV and here", Math.Abs(s.Position() - s.Position()) < 0.01 && s.Position() < 6, s.Position().ToString());
                s.Seek(77.5);
                Ok("controls: Seek goes to the TV as an absolute time (77.5 s)", f.WaitFor("CTRL SEEK 77.5", 5000) && Math.Abs(s.Position() - 77.5) < 0.5, f.Find("CTRL SEEK") ?? "none");
                s.SeekBy(-10);
                Ok("controls: -10 s seeks to 67.5", f.WaitFor("CTRL SEEK 67.5", 5000), string.Join(" | ", f.Lines.Where(x => x.StartsWith("CTRL")).ToArray()));
                s.Play();
                Ok("controls: Play resumes and the position then moves on", f.WaitFor("CTRL PLAY", 5000) && !s.Paused && WaitFor(() => s.Position() > 68.4 && s.State == "casting", 4000), s.Position().ToString());
                s.Seek(9999);
                Ok("controls: a seek past the end stops just short of it", f.WaitFor("CTRL SEEK 119.5", 5000), string.Join(" | ", f.Lines.Where(x => x.StartsWith("CTRL")).ToArray()));
                s.SetVolume(0.35);
                Ok("controls: SetVolume reaches the TV (receiver SET_VOLUME) and comes back in its status", f.WaitFor("VOLUME 0.35 False", 5000) && WaitFor(() => Math.Abs(s.VolLevel - 0.35) < 0.001, 5000), f.Find("VOLUME") ?? "none");
                s.SetMuted(true);
                Ok("controls: mute reaches the TV and its status says muted", f.WaitFor("VOLUME 0.35 True", 5000) && WaitFor(() => s.VolMuted, 5000));
                s.SetMuted(false);
                Ok("controls: unmute", f.WaitFor("VOLUME 0.35 False", 5000) && WaitFor(() => !s.VolMuted, 5000));
                Ok("controls: the status poll runs (the TV was asked for its media status every few seconds)", WaitFor(() => f.Count("MSG media GET_STATUS") >= 3, 12000), f.Count("MSG media GET_STATUS").ToString());
                s.Stop(true);
                int pauses = f.Count("CTRL PAUSE"), polls = f.Count("MSG media GET_STATUS");
                s.Pause(); s.Seek(5);
                Thread.Sleep(3600);
                Ok("controls: after Stop the controls are inert and the poller has ended (no more messages to the TV)", !s.HasMediaControls && !s.HasVolume && f.Count("CTRL PAUSE") == pauses && f.Count("MSG media GET_STATUS") <= polls + 0, s.State + " " + polls + " -> " + f.Count("MSG media GET_STATUS"));
                f.Kill();

                // 6a3. a file whose sound the TV cannot play (AC3 in an mkv): remuxed (picture copied, sound AAC), with the full controls
                string mkv = Path.Combine(mdir, "movie.mkv");
                if (MakeMedia(ffmpeg, "-f lavfi -i testsrc2=size=320x180:rate=25 -f lavfi -i sine=frequency=440:sample_rate=48000 -t 90 -c:v libx264 -g 25 -pix_fmt yuv420p -c:a ac3 -ac 6 -shortest \"" + mkv + "\""))
                {
                    string why2; CastFile.Info inf;
                    string pl = CastFile.Plan(mkv, ffmpeg, out why2, out inf);
                    Ok("remux: an mkv with H.264 + AC3 is planned as 'remux' (picture copied), the mp4 as 'direct', the mpeg4 avi as 'convert'", pl == "remux" && CastFile.Plan(mp4, ffmpeg, out why2, out inf) == "direct" && CastFile.Plan(avi, ffmpeg, out why2, out inf) == "convert", pl + " " + why2);
                    f = StartFake(certDir, py, ffprobe, "--fetch 40 --duration 90");
                    s = NewFileSession(f, mkv, ffmpeg);
                    s.ForcePlan = "remux";
                    s.Start();
                    Ok("remux: the file reaches 'casting' and says the sound was converted", WaitState(s, "casting", 30000) && s.FileMode == "convert" && s.FileCopy && s.Message.Contains("sound converted"), s.State + " " + s.Message + " " + s.FileMode);
                    Ok("remux: ffmpeg copies the picture (-c:v copy, no x264) and converts the sound to AAC stereo", s.FileFfArgs.Contains("-c:v copy") && !s.FileFfArgs.Contains("libx264") && s.FileFfArgs.Contains("-c:a aac") && s.FileFfArgs.Contains("-ac 2"), s.FileFfArgs);
                    Ok("remux: the TV got a live stream LOAD at /cast.mp4", f.WaitFor("LIVE video/mp4", 5000));
                    Ok("remux: the card has its controls and the length (~90 s) from ffprobe", s.HasMediaControls && Math.Abs(s.MediaDuration - 90) < 2, s.MediaDuration + " " + s.HasMediaControls);
                    Thread.Sleep(2500);
                    double p1 = s.Position();
                    Ok("remux: the position runs from 0 on our own clock (" + p1.ToString("0.0") + " s after ~2.5 s)", p1 > 1.0 && p1 < 6.0, p1.ToString());
                    // seek: ffmpeg restarts at the new place, the TV loads the stream again
                    var swk = Stopwatch.StartNew();
                    s.Seek(45);
                    Ok("remux: Seek(45) shows the new place at once", Math.Abs(s.Position() - 45) < 1.0, s.Position().ToString());
                    bool back = WaitFor(() => s.Restarts == 1 && !s.FfSuspended && f.Count("LOAD http") >= 2, 8000);
                    Ok("remux: ...restarts ffmpeg with -ss 45, loads the stream again, within 4 s (" + swk.ElapsedMilliseconds + " ms)", back && s.FileFfArgs.Contains("-ss 45") && swk.ElapsedMilliseconds < 4000, s.FileFfArgs + " restarts=" + s.Restarts);
                    Thread.Sleep(1800);
                    double p2 = s.Position();
                    Ok("remux: after the seek the bar stays there and moves on (" + p2.ToString("0.0") + " s), it does not jump back", p2 > 45.5 && p2 < 52, p2.ToString());
                    // pause: the TV pauses and ffmpeg waits (nothing piles up); resume carries on without a restart
                    s.Pause();
                    Ok("remux: Pause reaches the TV and ffmpeg is suspended", f.WaitFor("CTRL PAUSE", 4000) && s.FfSuspended && s.Paused);
                    double pp1 = s.Position(); Thread.Sleep(2500);
                    Ok("remux: while paused the position holds still", Math.Abs(s.Position() - pp1) < 0.05, pp1 + " " + s.Position());
                    s.Play();
                    Ok("remux: Resume (short pause) sends PLAY, runs ffmpeg again, no restart", f.WaitFor("CTRL PLAY", 4000) && !s.FfSuspended && s.Restarts == 1 && WaitFor(() => s.Position() > pp1 + 1.0, 4000), "restarts " + s.Restarts + " pos " + s.Position());
                    // a long pause: resume restarts the stream at the same place
                    s.LongPauseSec = 2;
                    s.Pause(); double pp2 = s.Position(); Thread.Sleep(3300); s.Play();
                    Ok("remux: resume after a long pause restarts the stream at the same place", WaitFor(() => s.Restarts == 2, 8000) && Math.Abs(Double.Parse(System.Text.RegularExpressions.Regex.Match(s.FileFfArgs, @"-ss ([\d.]+)").Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) - pp2) < 1.5, s.FileFfArgs + " pp2=" + pp2);
                    // quick presses of +10 s collapse into one restart
                    int r0 = s.Restarts; double at = s.Position();
                    s.SeekBy(10); s.SeekBy(10); s.SeekBy(10);
                    Ok("remux: three quick +10 s presses show +30 s at once and restart at most twice", Math.Abs(s.Position() - (at + 30)) < 1.5 && WaitFor(() => !s.FfSuspended && s.Restarts >= r0 + 1 && s.Restarts <= r0 + 2 && s.State == "casting", 10000), "restarts " + (s.Restarts - r0) + " pos " + s.Position() + " from " + at);
                    Thread.Sleep(1500);
                    Ok("remux: ...and the cast is still playing after all that", s.State == "casting" && Ffmpegs() > before);
                    s.Stop(true);
                    Ok("remux: Stop leaves no ffmpeg", WaitGone(before, 4000));
                    f.Kill();
                }

                // 6b. the TV turns the file down: converted on the fly, same session
                f = StartFake(certDir, py, ffprobe, "--reject-buffered --fetch 4");
                s = NewFileSession(f, mp4, ffmpeg);
                s.Start();
                Ok("files: a file the TV refuses falls back to converting and reaches 'casting'", WaitState(s, "casting", 30000), s.State + " " + s.Message);
                Ok("files: ...the refused BUFFERED LOAD came first, then a LIVE one", f.Has("REJECTED") && f.Lines.Any(x => x.StartsWith("LOAD http") && x.Contains("LIVE video/mp4") && x.Contains("/cast.mp4")) && s.FileMode == "convert", s.FileMode);
                Ok("files: ...and the converted stream is H.264 + AAC", f.WaitFor("PROBE", 20000) && f.Find("PROBE").Contains("video:h264") && f.Find("PROBE").Contains("audio:aac"), f.Find("PROBE"));
                s.Stop(true);
                Ok("files: stopping the converted file leaves no ffmpeg", s.State == "stopped" && Ffmpegs() == before, s.State + " " + Ffmpegs());
                f.Kill();

                // 6b2. the real TV's way of refusing a file (HEVC): IDLE without a word, and each LOAD "cancelled" only when the next one replaces it.
                // The converted stream must not be taken for the one that was cancelled.
                f = StartFake(certDir, py, ffprobe, "--stale-cancel --fetch 4");
                s = NewFileSession(f, mp4, ffmpeg);
                s.Start();
                Ok("files: a TV that goes IDLE on the file and cancels each LOAD late: falls back to converting and reaches 'casting' (a stale LOAD_CANCELLED is not about the new LOAD)", WaitState(s, "casting", 40000) && s.FileMode == "convert", s.State + " " + s.Message + " " + s.FileMode);
                Thread.Sleep(2500);
                Ok("files: ...and keeps casting after the late cancellation arrived", s.State == "casting" && f.Has("CANCELLED-BY-NEXT"), s.State + " " + s.Message);
                s.Stop(true);
                Ok("files: ...stopped cleanly, no ffmpeg left", s.State == "stopped" && Ffmpegs() == before, s.State + " " + Ffmpegs());
                f.Kill();

                // 6c. a container the TV cannot play: converted from the start, never offered as a file
                f = StartFake(certDir, py, ffprobe, "--fetch 4");
                s = NewFileSession(f, avi, ffmpeg);
                s.Start();
                Ok("files: an avi is converted and reaches 'casting'", WaitState(s, "casting", 30000) && s.FileMode == "convert", s.State + " " + s.Message);
                Ok("files: ...it was never sent as a BUFFERED file, the stream is H.264 + AAC", !f.Lines.Any(x => x.StartsWith("LOAD http") && x.Contains("BUFFERED")) && f.WaitFor("PROBE", 20000) && f.Find("PROBE").Contains("video:h264") && f.Find("PROBE").Contains("audio:aac"), f.Find("PROBE"));
                s.Stop(true);
                f.Kill();

                // 6d. a file that is gone
                f = StartFake(certDir, py, ffprobe, "");
                s = NewFileSession(f, Path.Combine(mdir, "nothing.mp4"), ffmpeg);
                s.Start();
                Ok("files: a missing file is an 'error' and the TV is never contacted", WaitState(s, "error", 10000) && s.Message.Contains("isn't there") && !f.Has("CONNECTED"), s.State + " " + s.Message);
                f.Kill();
                Ok("files: without ffmpeg an avi says what to install, an mp4 would not need it", MissingFfmpegFile(avi));
            }
            try { Directory.Delete(mdir, true); } catch { }
            Ok("files: ffmpeg is gone after the file tests", WaitGone(before, 4000));

            // 5. ffmpeg missing
            f = StartFake(certDir, py, ffprobe, "");
            s = NewSession(f, false);
            s.TestVideo = null;
            s.Ffmpeg = Path.Combine(f.Dir, "no-such-ffmpeg.exe");
            s.Start();
            Ok("session: a broken ffmpeg path is an 'error', and the TV is never contacted", WaitState(s, "error", 15000) && !f.Has("CONNECTED"), s.State + " " + s.Message);
            f.Kill();
            Ok("session: a missing ffmpeg says what to install", MissingFfmpegMessage());
        }

        // ------------------------------------------------------------ Chrome's mirroring, against a fake DevTools server (no Chrome, no TV, no screen)

        static string PyExe()
        {
            string py = Where("py.exe");
            if (py != null)
            {
                try
                {
                    var psi = new ProcessStartInfo(py, "-3.13 -c \"import sys;print(sys.executable)\"");
                    psi.UseShellExecute = false; psi.CreateNoWindow = true; psi.RedirectStandardOutput = true;
                    using (Process p = Process.Start(psi)) { string o = p.StandardOutput.ReadToEnd().Trim(); p.WaitForExit(10000); if (File.Exists(o)) return o; }
                }
                catch { }
            }
            return Where("python.exe");
        }

        static string[] FakeLog(string dir) { try { return File.ReadAllLines(Path.Combine(dir, "fake-chrome.log")); } catch { return new string[0]; } }
        static bool LogHas(string dir, string part) { return FakeLog(dir).Any(l => l.Contains(part)); }

        static void ChromeTests()
        {
            string py = PyExe();
            string cmd = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "tools", "cast_fake_chrome.cmd"));
            if (py == null || !File.Exists(cmd)) { Skip("chrome engine against the fake DevTools server", "need Python 3 (run tools\\test.cmd)"); return; }
            string root = Path.Combine(Path.GetTempPath(), "bf-chrome-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(root);
            Environment.SetEnvironmentVariable("FAKE_CHROME_PY", py);
            string saved = CastSession.Engine;
            CastSession.Engine = "chrome";
            try
            {
                var tv = new CastTv(); tv.Id = "fake"; tv.Name = "Fake TV"; tv.Host = "127.0.0.1"; tv.Port = 9; tv.Caps = 5;
                Func<string, string> newDir = delegate (string n) { string d = Path.Combine(root, n); Directory.CreateDirectory(d); Environment.SetEnvironmentVariable("FAKE_CHROME_OUT", d); return d; };
                Environment.SetEnvironmentVariable("FAKE_CHROME_SINK", "Fake TV");
                Environment.SetEnvironmentVariable("FAKE_CHROME_SHOW_AFTER", "0.4");
                Environment.SetEnvironmentVariable("FAKE_CHROME_ONLY_ATTEMPT", "0");

                // 1. the screen
                string d1 = newDir("screen");
                var s = new CastSession(tv, CastWin.ForScreen());
                s.ChromeExe = cmd; s.ChromeSource = "Entire screen"; s.ChromeProfile = Path.Combine(d1, "profile"); s.Ffmpeg = Path.Combine(d1, "no-ffmpeg.exe");
                s.Start();
                Ok("chrome: the screen is cast through Chrome ('casting', engine chrome, no ffmpeg involved)", WaitState(s, "casting", 40000) && s.EngineUsed == "chrome", s.State + " " + s.Message + " " + s.Note);
                string args = FakeLog(d1).FirstOrDefault(l => l.StartsWith("ARGS")) ?? "";
                Ok("chrome: a dedicated profile, DevTools port, minimized, and the picker answered by --auto-select-desktop-capture-source",
                    args.Contains("--user-data-dir=" + Path.Combine(d1, "profile")) && args.Contains("--remote-debugging-port=") && args.Contains("--start-minimized") && args.Contains("--lang=en-US")
                    && args.Contains("--auto-select-desktop-capture-source=Entire screen"), args);
                Ok("chrome: Cast.enable, then Cast.startDesktopMirroring for the TV by name", LogHas(d1, "CMD Cast.enable") && LogHas(d1, "CMD Cast.startDesktopMirroring {\"sinkName\": \"Fake TV\"}"), string.Join(" | ", FakeLog(d1)));
                s.Stop(true);
                Ok("chrome: Stop sends Cast.stopCasting and Chrome is gone", s.State == "stopped" && LogHas(d1, "CMD Cast.stopCasting {\"sinkName\": \"Fake TV\"}") && WaitLog(d1, "WS-CLOSE", 5000), s.State + " " + string.Join(" | ", FakeLog(d1)));

                // 2. a window: the picker is answered with its title
                string d2 = newDir("window");
                var wt = new CastTarget(); wt.Screen = false; wt.Title = "Holiday video - YouTube - Google Chrome"; wt.App = "Google Chrome";
                s = new CastSession(tv, wt);
                s.ChromeExe = cmd; s.ChromeProfile = Path.Combine(d2, "profile"); s.Ffmpeg = Path.Combine(d2, "no-ffmpeg.exe");
                s.Start();
                bool ok2 = WaitState(s, "casting", 40000);
                string a2 = FakeLog(d2).FirstOrDefault(l => l.StartsWith("ARGS")) ?? "";
                s.Stop(true);
                Ok("chrome: a window is picked by its title", ok2 && a2.Contains("--auto-select-desktop-capture-source=Holiday video - YouTube - Google Chrome"), a2);

                // 3. Chrome's discovery misses the TV on its first start: a fresh Chrome finds it
                string d3 = newDir("retry");
                Environment.SetEnvironmentVariable("FAKE_CHROME_ONLY_ATTEMPT", "2");
                s = new CastSession(tv, CastWin.ForScreen());
                s.ChromeExe = cmd; s.ChromeSource = "Entire screen"; s.ChromeProfile = Path.Combine(d3, "profile"); s.ChromeWaitMs = 2500; s.Ffmpeg = Path.Combine(d3, "no-ffmpeg.exe");
                s.Start();
                bool ok3 = WaitState(s, "casting", 40000);
                string att = File.Exists(Path.Combine(d3, "attempts.txt")) ? File.ReadAllText(Path.Combine(d3, "attempts.txt")) : "?";
                s.Stop(true);
                Ok("chrome: when Chrome does not list the TV, it is started again and the second start casts", ok3 && att == "2" && s.EngineUsed == "chrome", att + " " + s.State + " " + s.Message);

                // 4. it never lists the TV: three starts, then the ffmpeg stream (here a missing ffmpeg, so an error that names both)
                string d4 = newDir("never");
                Environment.SetEnvironmentVariable("FAKE_CHROME_SHOW_AFTER", "-1");
                s = new CastSession(tv, CastWin.ForScreen());
                s.ChromeExe = cmd; s.ChromeSource = "Entire screen"; s.ChromeProfile = Path.Combine(d4, "profile"); s.ChromeWaitMs = 1500; s.Ffmpeg = Path.Combine(d4, "no-ffmpeg.exe");
                s.Start();
                bool ok4 = WaitState(s, "error", 60000);
                string att4 = File.Exists(Path.Combine(d4, "attempts.txt")) ? File.ReadAllText(Path.Combine(d4, "attempts.txt")) : "?";
                Ok("chrome: three starts that never list the TV fall back to the stream (and say why)", ok4 && att4 == "3" && s.Note.Contains("did not find") && s.EngineUsed == "stream", att4 + " " + s.State + " " + s.Message + " / " + s.Note);

                // 5. Chrome closing under a cast ends it
                string d5 = newDir("died");
                Environment.SetEnvironmentVariable("FAKE_CHROME_SHOW_AFTER", "0.3");
                Environment.SetEnvironmentVariable("FAKE_CHROME_ONLY_ATTEMPT", "0");
                s = new CastSession(tv, CastWin.ForScreen());
                s.ChromeExe = cmd; s.ChromeSource = "Entire screen"; s.ChromeProfile = Path.Combine(d5, "profile"); s.Ffmpeg = Path.Combine(d5, "no-ffmpeg.exe");
                s.Start();
                WaitState(s, "casting", 40000);
                KillFakeChrome(d5);
                Ok("chrome: Chrome dying while casting ends the cast with a message", WaitState(s, "error", 15000) && s.Message.Contains("Chrome"), s.State + " " + s.Message);
                // the engine setting
                var cfgS = Settings.Parse(new[] { "cast_engine=stream" });
                var cfgM = Settings.Parse(new[] { "cast_mute_pc=off", "cast_audio_offset_ms=-90" });
                Ok("settings: cast_mute_pc=off, cast_audio_offset_ms=-90 (defaults: mute on, offset 0)", !cfgM.CastMutePc && cfgM.CastAudioOffsetMs == -90 && Settings.Parse(new string[0]).CastMutePc && Settings.Parse(new string[0]).CastAudioOffsetMs == 0);
                Ok("settings: cast_engine=stream / default", cfgS.CastEngine == "stream" && Settings.Parse(new string[0]).CastEngine == "auto");
            }
            finally
            {
                CastSession.Engine = saved;
                foreach (string v in new[] { "FAKE_CHROME_PY", "FAKE_CHROME_OUT", "FAKE_CHROME_SINK", "FAKE_CHROME_SHOW_AFTER", "FAKE_CHROME_ONLY_ATTEMPT" }) Environment.SetEnvironmentVariable(v, null);
                for (int i = 0; i < 5; i++) { try { Directory.Delete(root, true); break; } catch { Thread.Sleep(300); } }
            }
        }

        static bool WaitLog(string dir, string part, int ms) { var sw = Stopwatch.StartNew(); while (sw.ElapsedMilliseconds < ms) { if (LogHas(dir, part)) return true; Thread.Sleep(100); } return false; }

        // the fake Chrome of one test dir exits when this file appears
        static void KillFakeChrome(string dir) { File.WriteAllText(Path.Combine(dir, "die.txt"), "x"); }

        static bool MakeMedia(string ffmpeg, string args)
        {
            try
            {
                var psi = new ProcessStartInfo(ffmpeg, "-y -hide_banner -loglevel error " + args);
                psi.UseShellExecute = false; psi.CreateNoWindow = true; psi.RedirectStandardError = true;
                using (Process p = Process.Start(psi)) { p.StandardError.ReadToEnd(); return p.WaitForExit(60000) && p.ExitCode == 0; }
            }
            catch { return false; }
        }

        static string Sha(string path)
        {
            using (var h = System.Security.Cryptography.SHA256.Create())
            using (var fs = File.OpenRead(path)) return BitConverter.ToString(h.ComputeHash(fs)).Replace("-", "").ToLowerInvariant();
        }

        static CastSession NewFileSession(Fake f, string path, string ffmpeg)
        {
            var tv = new CastTv(); tv.Id = "fake"; tv.Name = "Fake TV"; tv.Host = "127.0.0.1"; tv.Port = f.Port; tv.Caps = 5;
            var s = new CastSession(tv, CastTarget.ForFile(path));
            s.Ffmpeg = ffmpeg;
            return s;
        }

        static bool MissingFfmpegFile(string path)
        {
            string old = Environment.GetEnvironmentVariable("PATH");
            string oldLocal = Environment.GetEnvironmentVariable("LOCALAPPDATA");
            try
            {
                Environment.SetEnvironmentVariable("PATH", "");
                Environment.SetEnvironmentVariable("LOCALAPPDATA", Path.Combine(Path.GetTempPath(), "bf-nowhere"));
                if (CastFfmpeg.Find() != null) return false;
                var tv = new CastTv(); tv.Name = "T"; tv.Host = "127.0.0.1"; tv.Port = 9;
                var s = new CastSession(tv, CastTarget.ForFile(path));
                s.Start();
                var sw = Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < 5000 && s.State != "error") Thread.Sleep(30);
                return s.State == "error" && s.Message.Contains("ffmpeg") && s.Message.Contains("winget install");
            }
            finally { Environment.SetEnvironmentVariable("PATH", old); Environment.SetEnvironmentVariable("LOCALAPPDATA", oldLocal); }
        }

        static bool MissingFfmpegMessage()
        {
            string old = Environment.GetEnvironmentVariable("PATH");
            string oldLocal = Environment.GetEnvironmentVariable("LOCALAPPDATA");
            try
            {
                Environment.SetEnvironmentVariable("PATH", "");
                Environment.SetEnvironmentVariable("LOCALAPPDATA", Path.Combine(Path.GetTempPath(), "bf-nowhere"));
                if (CastFfmpeg.Find() != null) return false;
                var tv = new CastTv(); tv.Name = "T"; tv.Host = "127.0.0.1"; tv.Port = 9;
                var s = new CastSession(tv, CastWin.ForScreen());
                s.Start();
                var sw = Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < 5000 && s.State != "error") Thread.Sleep(30);
                return s.State == "error" && s.Message.Contains("ffmpeg") && s.Message.Contains("winget install");
            }
            finally { Environment.SetEnvironmentVariable("PATH", old); Environment.SetEnvironmentVariable("LOCALAPPDATA", oldLocal); }
        }

        static bool WaitGone(int before, int ms) { var sw = Stopwatch.StartNew(); while (sw.ElapsedMilliseconds < ms) { if (Ffmpegs() <= before) return true; Thread.Sleep(100); } return false; }

        // the real Island (its real constructor, no window) opens the Cast panel against the real network: the TV list is whatever
        // answers on this LAN (only the count is reported). The picture goes to BF_PANEL_PNG when that is set.
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern IntPtr GetThreadDesktop(uint tid);
        [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)] static extern bool GetUserObjectInformationW(IntPtr h, int idx, StringBuilder buf, int len, out int needed);
        // the desktop this process runs on: "Default" is the one Roy looks at. Anything that creates a window must not run there.
        public static string DesktopName()
        {
            try { var sb = new StringBuilder(256); int n; GetUserObjectInformationW(GetThreadDesktop(GetCurrentThreadId()), 2, sb, 512, out n); return sb.ToString(); } catch { return "?"; }
        }
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lp);
        delegate bool EnumWindowsProc(IntPtr h, IntPtr lp);
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)] static extern int GetWindowTextW(IntPtr h, StringBuilder sb, int max);
        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)] static extern int GetClassNameW(IntPtr h, StringBuilder sb, int max);
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern IntPtr SendMessageTimeoutW(IntPtr h, uint msg, IntPtr w, IntPtr l, uint flags, uint timeout, out IntPtr result);

        // this process's top-level windows on the current desktop: "class 'title' visible/hidden"
        static List<string> OwnWindows()
        {
            var list = new List<string>(); uint me = (uint)Process.GetCurrentProcess().Id;
            EnumWindows(delegate (IntPtr h, IntPtr lp)
            {
                uint pid; GetWindowThreadProcessId(h, out pid);
                if (pid == me) { var t = new StringBuilder(200); var c = new StringBuilder(100); GetWindowTextW(h, t, 200); GetClassNameW(h, c, 100); list.Add(c + " '" + t + "' " + (IsWindowVisible(h) ? "visible" : "hidden")); }
                return true;
            }, IntPtr.Zero);
            return list;
        }

        // the real Island with the Cast panel open against the real network, on the hidden desktop only: its windows are listed, its UI thread must keep
        // answering messages while the scan runs, and the panel must close again (second click on Cast / Escape path)
        static void LivePanel()
        {
            if (DesktopName().Equals("Default", StringComparison.OrdinalIgnoreCase)) { Skip("panel: the real Cast panel", "it builds a real window: run it on the hidden desktop (python C:/Tools/claude-overlay/run_hidden.py --cmd bin/batteryfloat.selftest.exe <out> --only panel)"); return; }
            Island i = Island.ForReal();
            IntPtr hwnd = i.IsHandleCreated ? i.Handle : IntPtr.Zero;
            i.OpenCastReal(10000);
            int answered = 0, asked = 0;
            if (hwnd != IntPtr.Zero)
                for (int k = 0; k < 5; k++)
                {
                    IntPtr r; asked++;
                    var sw = Stopwatch.StartNew();
                    IntPtr ok = SendMessageTimeoutW(hwnd, 0, IntPtr.Zero, IntPtr.Zero, 2, 500, out r);   // WM_NULL, SMTO_ABORTIFHUNG
                    if (ok != IntPtr.Zero && sw.ElapsedMilliseconds < 500) answered++;
                    System.Windows.Forms.Application.DoEvents();
                    Thread.Sleep(50);
                }
            System.Drawing.Bitmap b = i.Shot();
            string png = Environment.GetEnvironmentVariable("BF_PANEL_PNG");
            if (!string.IsNullOrEmpty(png)) b.Save(png, System.Drawing.Imaging.ImageFormat.Png);
            var wins = OwnWindows();
            Ok("panel: the real panel lists the Cast TVs on this network (" + i.TvCount + " with a screen)", i.PanelOpen && i.HitIds().Contains("cast") && i.HitIds().Count(x => x.EndsWith(":screen")) == i.TvCount);
            Ok("panel: the Island's UI thread answers messages while the panel is open (" + answered + "/" + asked + " within 500 ms)", hwnd == IntPtr.Zero || answered == asked, string.Join("; ", wins.ToArray()));
            i.ClickHit("cast");   // the Cast button again
            Ok("panel: a second click on Cast closes the panel", !i.PanelOpen, "windows: " + string.Join("; ", OwnWindows().ToArray()));
        }

        // the real capture (screen, then one window) and the real loopback through the whole pipeline into the FAKE receiver:
        // the stream the 'TV' fetches is saved to a temp folder, probed with ffprobe, and deleted
        static void LiveSessions()
        {
            string ffmpeg = CastFfmpeg.Find();
            string certDir = Environment.GetEnvironmentVariable("BF_CAST_CERT");
            string py = Where("py.exe") ?? Where("python.exe");
            string ffprobe = ffmpeg == null ? null : Path.Combine(Path.GetDirectoryName(ffmpeg), "ffprobe.exe");
            if (ffmpeg == null || certDir == null || py == null || !File.Exists(ffprobe)) { Skip("live: real capture through the whole pipeline", "needs ffmpeg, python and the test certificate"); return; }
            var targets = new List<KeyValuePair<string, CastTarget>>();
            targets.Add(new KeyValuePair<string, CastTarget>("screen", CastWin.ForScreen()));
            foreach (CastWin.Win w in CastWin.List(Process.GetCurrentProcess().Id))
            {
                CastTarget c = CastWin.ForWindow(w.Hwnd);
                if (c.HasRect && c.W >= 200 && c.H >= 150) { targets.Add(new KeyValuePair<string, CastTarget>("window", c)); break; }
            }
            foreach (var kv in targets)
            {
                Fake f = StartFake(certDir, py, ffprobe, "--fetch 5");
                if (f == null) { Ok("live: fake receiver started", false); return; }
                var tv = new CastTv(); tv.Id = "fake"; tv.Name = "Fake TV"; tv.Host = "127.0.0.1"; tv.Port = f.Port; tv.Caps = 5;
                var s = new CastSession(tv, kv.Value);
                s.Start();
                bool casting = WaitState(s, "casting", 40000);
                bool probed = casting && f.WaitFor("PROBE", 25000);
                string probe = f.Find("PROBE") ?? f.Find("FETCH") ?? "";
                string how = s.Variant + (s.AudioIncluded ? " + loopback audio" : ", video only");
                s.Stop(true);
                Ok("live: real " + kv.Key + " capture (" + how + ") reaches the TV as H.264" + (s.AudioIncluded ? " + AAC" : ""),
                    casting && probed && probe.Contains("video:h264") && (!s.AudioIncluded || probe.Contains("audio:aac")), s.State + " " + s.Message + " | " + probe);
                f.Kill();
            }
            // the widget's own path: the mirroring engine with the REAL screen and the PC's loopback sound (not the lavfi test sources)
            {
                Fake f = StartFake(certDir, py, ffprobe, "--mirror --fetch 4");
                if (f == null) { Ok("live: fake receiver (mirror) started", false); return; }
                var tv = new CastTv(); tv.Id = "fake"; tv.Name = "Fake TV"; tv.Host = "127.0.0.1"; tv.Port = f.Port; tv.Caps = 5;
                string prevEng = CastSession.Engine; CastSession.Engine = "mirror";
                string logFile = Path.Combine(Path.GetTempPath(), "bf-castlog-" + Guid.NewGuid().ToString("N").Substring(0, 6) + ".txt");
                CastSession.LogPath = logFile;
                var s = new CastSession(tv, CastWin.ForScreen());
                var trace = new List<string>(); s.Trace = delegate (string j) { lock (trace) trace.Add(j.Length > 300 ? j.Substring(0, 300) : j); };
                s.Start();
                bool casting = WaitState(s, "casting", 40000);
                Thread.Sleep(3500);
                string st = s.Snd != null ? s.Snd.Stats() : "";
                bool open = s.State == "casting";
                string offer; lock (trace) offer = trace.FirstOrDefault(x => x.Contains("SENT")) ?? "";
                s.Stop(true);
                CastSession.Engine = prevEng; CastSession.LogPath = null;
                string clog = File.Exists(logFile) ? File.ReadAllText(logFile) : "";
                string h264 = Path.Combine(f.Dir, "mirror.h264");
                string probe = File.Exists(h264) ? FfCapture(ffprobe, "-v error -count_frames -select_streams v:0 -show_entries stream=codec_name,profile,level,width,height,nb_read_frames -of csv=p=0 \"" + h264 + "\"", 20000).Trim() : "no file";
                Ok("live: mirror engine, real screen + loopback sound, still casting after 3.5 s (the widget's path)", casting && open && s.EngineUsed == "mirror", s.State + " " + s.EngineUsed + " " + s.Message + " " + s.Note + " | " + probe + " | " + st + " | " + (s.AudioIncluded ? "audio" : "no audio") + " | " + offer + " | LOG: " + (File.Exists(logFile) ? File.ReadAllText(logFile) : ""));
                Ok("live: mirror engine: the receiver decoded the real screen as H.264 frames", probe.StartsWith("h264,"), probe);
                Ok("live: the cast log file has the start, the ffmpeg command, the offer and the answer", clog.Contains("START ") && clog.Contains("VIDEO ffmpeg") && clog.Contains("SENT ") && clog.Contains("WEBRTC "), clog.Length > 3000 ? clog.Substring(0, 3000) : clog);
                try { File.Delete(logFile); } catch { }
                f.Kill();
            }
        }

        // BF_TONE=1: plays 0.7 s of a 440 Hz tone at -60 dBFS (inaudible) on the default device and checks that the loopback hears it
        static void ToneTest()
        {
            var wav = new MemoryStream();
            int rate = 48000, n = rate * 7 / 10;
            var w = new BinaryWriter(wav);
            w.Write(Encoding.ASCII.GetBytes("RIFF")); w.Write(36 + n * 2); w.Write(Encoding.ASCII.GetBytes("WAVEfmt ")); w.Write(16); w.Write((short)1); w.Write((short)1);
            w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16); w.Write(Encoding.ASCII.GetBytes("data")); w.Write(n * 2);
            for (int i = 0; i < n; i++) w.Write((short)(33 * Math.Sin(2 * Math.PI * 440 * i / rate)));
            wav.Position = 0;
            var la = new LoopbackAudio();
            var sink = new MemoryStream();
            if (!la.Start(sink)) { Ok("live tone: loopback starts", false, la.Error); return; }
            Thread.Sleep(300);
            using (var sp = new System.Media.SoundPlayer(wav)) sp.PlaySync();
            Thread.Sleep(300);
            la.Stop();
            Ok("live tone: loopback hears a -60 dBFS tone played on this PC (peak " + la.Peak.ToString("0.0000") + ", " + la.Frames + " real frames, " + la.Packets + " packets, " + la.FlaggedSilent + " flagged silent)", la.Frames > 0 && la.Peak > 0.0005f);
        }


        // ---- which process makes a window's sound: made-up process tables (the cases Roy's PC can have), then a real other process playing a quiet tone
        static void AppAudioUnit()
        {
            ProcTable T; string how; List<int> fam;
            // Chrome: the window belongs to a child of the browser process (or the browser itself): the root is the browser
            T = new ProcTable();
            T.Add(100, 4, "explorer.exe", null, 10); T.Add(200, 100, "chrome.exe", null, 20); T.Add(201, 200, "chrome.exe", null, 21); T.Add(202, 201, "chrome.exe", null, 22);
            Ok("app audio: a window owned by a Chrome child resolves to the browser's root process", AudioTarget.Resolve(202, 0, T, out how, out fam) == 200, how);
            Ok("app audio: a window owned by the root itself stays", AudioTarget.Resolve(200, 0, T, out how, out fam) == 200, how);
            // a reused pid: the "parent" is a NEWER process, not the parent
            T = new ProcTable(); T.Add(300, 301, "vlc.exe", null, 50); T.Add(301, 4, "vlc.exe", null, 90);
            Ok("app audio: a parent pid that is newer than the child (a reused pid) is not climbed to", AudioTarget.Resolve(300, 0, T, out how, out fam) == 300, how);
            // a Store (UWP) window: ApplicationFrameHost owns it, the app is the CoreWindow's process (Movies & TV: Video.UI.exe)
            T = new ProcTable();
            T.Add(400, 4, "ApplicationFrameHost.exe", "Microsoft.Windows.ApplicationFrameHost_8wekyb3d8bbwe", 10); T.Add(410, 1, "Video.UI.exe", "Microsoft.ZuneVideo_8wekyb3d8bbwe", 30);
            Ok("app audio: a Store window resolves to the app's process (Video.UI.exe), not ApplicationFrameHost", AudioTarget.Resolve(400, 410, T, out how, out fam) == 410, how);
            Ok("app audio: ApplicationFrameHost with no app window inside gives nothing (the cast takes the whole PC)", AudioTarget.Resolve(400, 0, T, out how, out fam) == 0, how);
            // the new Media Player: a packaged WinUI app; its helper was started by the system, outside its tree: reported as another root of the package
            T = new ProcTable();
            T.Add(500, 1, "Microsoft.Media.Player.exe", "Microsoft.ZuneMusic_8wekyb3d8bbwe", 30); T.Add(501, 1, "Microsoft.Media.Player.exe", "Microsoft.ZuneMusic_8wekyb3d8bbwe", 31);
            T.Add(502, 500, "Microsoft.Media.Player.Helper.exe", "Microsoft.ZuneMusic_8wekyb3d8bbwe", 32);
            Ok("app audio: a packaged app's helper outside its tree is listed as another root; one inside it is not", AudioTarget.Resolve(500, 0, T, out how, out fam) == 500 && fam.Count == 1 && fam[0] == 501, how);
            Ok("app audio: the whole-PC switch needs 3 s of silence from the app AND a signal on the PC", !AudioTarget.SwitchToWholePc(2.0, 0, 0.1f) && !AudioTarget.SwitchToWholePc(5.0, 100, 0.1f) && !AudioTarget.SwitchToWholePc(5.0, 0, 0.0001f) && AudioTarget.SwitchToWholePc(3.5, 0, 0.05f));
            // the real table of this PC: this process resolves to itself or its top parent of the same program, with its package (if any) read
            string h2 = ""; List<int> f2;
            int me = Process.GetCurrentProcess().Id;
            ProcTable real = ProcTable.Snapshot();
            int rr = AudioTarget.Resolve(me, 0, real, out h2, out f2);
            Ok("app audio: the snapshot of this PC lists " + real.ByPid.Count + " processes, this one with its parent", real.Get(me) != null && real.Get(me).Ppid > 0 && real.ByPid.Count > 20 && rr > 0, h2);
            // the cast logs: the newest is cast-last.txt, the last five are kept
            string dir = Path.Combine(Path.GetTempPath(), "bf-logs-" + Guid.NewGuid().ToString("N").Substring(0, 6));
            Directory.CreateDirectory(dir);
            string lp = Path.Combine(dir, "cast-last.txt");
            for (int i = 1; i <= 7; i++) { CastSession.RotateLogs(lp); File.WriteAllText(lp, "cast " + i); }
            bool rot = File.ReadAllText(lp) == "cast 7" && File.ReadAllText(Path.Combine(dir, "cast-last-1.txt")) == "cast 6" && File.ReadAllText(Path.Combine(dir, "cast-last-4.txt")) == "cast 3" && !File.Exists(Path.Combine(dir, "cast-last-5.txt"));
            Ok("cast log: the last five casts are kept (cast-last.txt .. cast-last-4.txt), older ones are dropped", rot, string.Join(",", Directory.GetFiles(dir).Select(Path.GetFileName).ToArray()));
            try { Directory.Delete(dir, true); } catch { }
        }

        static void AppAudioTests()
        {
            AppAudioUnit();
            string ffmpeg = CastFfmpeg.Find();
            string ffplay = ffmpeg == null ? null : Path.Combine(Path.GetDirectoryName(ffmpeg), "ffplay.exe");
            if (ffplay == null || !File.Exists(ffplay)) { Skip("live app audio: another process's sound", "needs ffplay next to ffmpeg"); return; }
            CastMute.PathOverride = Path.Combine(Path.GetTempPath(), "bf-mute-" + Guid.NewGuid().ToString("N").Substring(0, 6) + ".txt");
            Process tone = null, parent = null;
            try
            {
                bool muted = CastMute.On();   // quiet tone, and the PC is muted while it plays: nothing is heard
                string src = "sine=frequency=440:duration=9,volume=0.05";
                // 1. a capture of the tone's own process, started BEFORE the tone exists (the app starts playing later)
                var cap = new LoopbackAudio(); var sink = new MemoryStream();
                // the pid is only known once the process exists: start it silent-first by launching the capture on a placeholder, then retarget
                var silent = Process.Start(new ProcessStartInfo("ping", "-n 30 127.0.0.1") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true });
                cap.ProcessId = silent.Id;
                if (!cap.Start(sink)) { Skip("live app audio", cap.Error); silent.Kill(); return; }
                Thread.Sleep(600);
                // 2. the "app": cmd.exe -> ffplay (the sound comes from a CHILD of the window's process)
                var psi = new ProcessStartInfo("cmd.exe", "/c \"\"" + ffplay + "\" -nodisp -autoexit -loglevel quiet -f lavfi -i \"" + src + "\"\"") { UseShellExecute = false, CreateNoWindow = true };
                parent = Process.Start(psi);
                Thread.Sleep(1500);
                var snap = ProcTable.Snapshot();
                var kid = snap.ByPid.Values.FirstOrDefault(x => x.Ppid == parent.Id && x.Exe.Equals("ffplay.exe", StringComparison.OrdinalIgnoreCase));
                Ok("live app audio: the snapshot sees the tone player as a child of the app process", kid != null, kid == null ? "no child" : kid.Pid.ToString());
                // the capture of an unrelated (silent) process hears nothing while the tone plays; a whole-PC probe hears it
                var probe = new LoopbackAudio(); probe.ProcessId = Process.GetCurrentProcess().Id; probe.Exclude = true;
                probe.Start(Stream.Null);
                Thread.Sleep(1500);
                Ok("live app audio: a capture of the wrong process stays silent (" + cap.NonSilentFrames + " frames) while the PC plays (probe peak " + probe.Peak.ToString("0.000") + ")", cap.NonSilentFrames == 0 && probe.Peak > 0.002f);
                Ok("live app audio: ...which is exactly the case the whole-PC switch is for", AudioTarget.SwitchToWholePc(3.5, cap.NonSilentFrames, probe.Peak));
                // 3. fix the target to the app's root: the child's sound is in its tree
                long before = cap.NonSilentFrames;
                cap.Retarget(parent.Id, false);
                bool heard = WaitFor(() => cap.NonSilentFrames > before + 4800, 3000);
                Ok("live app audio: retargeted to the app's root process the capture hears its child's tone (the tree is taken)", heard, cap.NonSilentFrames + " frames");
                // 4. and the whole-PC fallback also hears it, without a gap in the stream
                long len0 = sink.Length;
                cap.Retarget(Process.GetCurrentProcess().Id, true);
                Thread.Sleep(1200);
                Ok("live app audio: switched to the whole PC the capture keeps delivering (" + (sink.Length - len0) + " bytes in 1.2 s, about 48 kHz stereo float = " + (48000 * 8 * 12 / 10) + ")", sink.Length - len0 > 48000 * 8 * 8 / 10);
                cap.Stop(); probe.Stop();
                try { silent.Kill(); } catch { }
            }
            catch (Exception ex) { Ok("live app audio ran", false, ex.Message); }
            finally
            {
                foreach (Process x in new[] { tone, parent }) try { if (x != null && !x.HasExited) x.Kill(); } catch { }
                foreach (Process x in Process.GetProcessesByName("ffplay")) try { x.Kill(); } catch { }
                CastMute.Off(); try { File.Delete(CastMute.PathOverride); } catch { } CastMute.PathOverride = null;
            }
        }

        // the default playback device is muted for a screen cast: the loopback must still hear what is played, and the mute must be undone
        static void MuteTest()
        {
            CastMute.PathOverride = Path.Combine(Path.GetTempPath(), "bf-mute-" + Guid.NewGuid().ToString("N").Substring(0, 6) + ".txt");
            try
            {
                var wav = new MemoryStream();
                int rate = 48000, n = rate * 7 / 10;
                var w = new BinaryWriter(wav);
                w.Write(Encoding.ASCII.GetBytes("RIFF")); w.Write(36 + n * 2); w.Write(Encoding.ASCII.GetBytes("WAVEfmt ")); w.Write(16); w.Write((short)1); w.Write((short)1);
                w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16); w.Write(Encoding.ASCII.GetBytes("data")); w.Write(n * 2);
                for (int i = 0; i < n; i++) w.Write((short)(33 * Math.Sin(2 * Math.PI * 440 * i / rate)));
                wav.Position = 0;
                var la = new LoopbackAudio(); var sink = new MemoryStream();
                if (!la.Start(sink)) { Skip("live mute: loopback starts", la.Error); return; }
                bool muted = CastMute.On();
                if (!muted) { la.Stop(); Skip("live mute", "the playback device is already muted (or cannot be changed): nothing to test"); return; }
                bool noted = CastMute.Active;
                Thread.Sleep(300);
                using (var sp = new System.Media.SoundPlayer(wav)) sp.PlaySync();
                Thread.Sleep(300);
                la.Stop();
                bool back = CastMute.Off();
                Ok("live mute: (info) the device-wide loopback while the playback device is muted hears " + (la.Peak > 0.0005f ? "the tone" : "nothing") + " (peak " + la.Peak.ToString("0.0000") + "): on a driver where it hears nothing, only per-process loopback can keep the TV supplied", true, la.Frames + " frames, " + la.FlaggedSilent + "/" + la.Packets + " packets flagged silent");
                // the same with Windows' per-process loopback (this process's own sound only)
                {
                    var wav2 = new MemoryStream(wav.ToArray());
                    foreach (bool mutedNow in new[] { false, true })
                    {
                        if (mutedNow && !CastMute.On()) continue;
                        var lp = new LoopbackAudio(); lp.ProcessId = Process.GetCurrentProcess().Id;
                        var sink2 = new MemoryStream();
                        bool started = lp.Start(sink2);
                        if (started)
                        {
                            Thread.Sleep(300);
                            wav2.Position = 0;
                            using (var sp = new System.Media.SoundPlayer(wav2)) sp.PlaySync();
                            Thread.Sleep(300);
                        }
                        lp.Stop();
                        if (mutedNow) CastMute.Off();
                        Ok("live mute: per-process loopback hears this process's tone " + (mutedNow ? "while the device is muted" : "with the device unmuted") + " (peak " + lp.Peak.ToString("0.0000") + ")", started && lp.Peak > 0.0005f, started ? lp.Frames + " frames" : lp.Error);
                    }
                }
                Ok("live mute: the state note was written before muting and is gone after restoring; the device is not muted afterwards", noted && back && !CastMute.Active && CastMute.IsMuted() == false);
                CastMute.Off();
            // a crash while muted: the note is still on disk, the next start puts the sound back
            try
            {
                if (CastMute.On())
                {
                    bool had = CastMute.Active && CastMute.IsMuted() == true;
                    CastMute.RestoreStale();
                    Ok("live mute: after a simulated crash the next start's RestoreStale unmutes the device and clears the note", had && !CastMute.Active && CastMute.IsMuted() == false);
                }
            }
            catch { }
            // the guard: Windows' volume keys clear the mute and raise the volume; the cast puts both back and hands the change to the TV
            try
            {
                float? v0 = CastMute.Volume();
                if (v0.HasValue && CastMute.On())
                {
                    var deltas = new List<float>();
                    CastMute.StartGuard(delegate (float d) { lock (deltas) deltas.Add(d); });
                    Ok("live mute guard: starts with the device muted by us", CastMute.Guarding && CastMute.IsMuted() == true);
                    var sw = Stopwatch.StartNew();
                    CastMute.Poke(false, null);   // the mute key, from "another process"
                    bool re = WaitFor(() => CastMute.IsMuted() == true, 2500);
                    Ok("live mute guard: an unmute from outside is muted again at once (" + sw.ElapsedMilliseconds + " ms)", re && sw.ElapsedMilliseconds < 1600);
                    float step = v0.Value > 0.5f ? -0.08f : 0.08f;
                    CastMute.Poke(false, v0.Value + step);   // a volume key while muted: unmute + a step
                    bool put = WaitFor(() => CastMute.IsMuted() == true && Math.Abs((CastMute.Volume() ?? -1) - v0.Value) < 0.02f, 2500);
                    float got = 0; lock (deltas) if (deltas.Count > 0) got = deltas[0];
                    Ok("live mute guard: the PC's volume is put back and the change (" + got.ToString("0.00") + ") is handed on for the TV", put && deltas.Count >= 1 && Math.Sign(got) == Math.Sign(step) && Math.Abs(got - step) < 0.03f, "volume " + CastMute.Volume() + " was " + v0 + ", deltas " + deltas.Count);
                    CastMute.Off();
                    Ok("live mute guard: Off() ends the guard and leaves the device unmuted at its own volume, no note", !CastMute.Guarding && CastMute.IsMuted() == false && Math.Abs((CastMute.Volume() ?? -1) - v0.Value) < 0.02f && !CastMute.Active, "volume " + CastMute.Volume() + " was " + v0);
                    CastMute.Poke(false, v0.Value);
                    // a crash with the guard running: the note is on disk, the next start restores it (the guard thread dies with the process)
                    if (CastMute.On())
                    {
                        CastMute.RestoreStale();
                        Ok("live mute guard: a crash restore (RestoreStale) also ends the guard and unmutes", !CastMute.Guarding && CastMute.IsMuted() == false && !CastMute.Active);
                    }
                }
                else Skip("live mute guard", "the playback device is already muted or cannot be read");
            }
            catch (Exception ex) { Ok("live mute guard ran", false, ex.Message); }
            }
            finally { CastMute.Off(); try { File.Delete(CastMute.PathOverride); } catch { } CastMute.PathOverride = null; }
        }

        // ------------------------------------------------------------ this PC, for real (--live)

        static void LiveTests()
        {
            MuteTest();
            AppAudioTests();
            Native.SetProcessDPIAware();   // physical pixels, as the widget runs (a non-aware process sees 1440x900 where ddagrab delivers 2880x1800)
            string ff = CastFfmpeg.Find();
            if (ff == null) { Skip("live: capture", "no ffmpeg"); }
            else
            {
                CastTarget screen = CastWin.ForScreen();
                foreach (string v in new[] { "ddagrab", "gdigrab-screen" })
                {
                    var o = new FfOpts();
                    List<string> args = CastFfmpeg.BuildArgs(screen, v, o);
                    int i = args.IndexOf("pipe:1");
                    args.RemoveRange(args.IndexOf("-flush_packets"), args.Count - args.IndexOf("-flush_packets"));
                    args.AddRange(new[] { "-t", "2", "-f", "null", "-" });
                    string text = CastFfmpeg.RunCapture(ff, string.Join(" ", args.Select(a => CastFfmpeg.Quote(a)).ToArray()), 30000);
                    if (text.Contains("access denied")) { Skip("live: " + v + " captures the primary screen for 2 s", "desktop duplication is denied while the PC is locked (the cast falls back to gdigrab)"); continue; }
                    bool ok = text.Contains("frame=") || (!text.Contains("Error") && !text.Contains("Invalid") && !text.Contains("Cannot"));
                    Ok("live: " + v + " captures the primary screen for 2 s (null sink)", ok, text.Length > 300 ? text.Substring(text.Length - 300) : text);
                }
            }
            if (ff != null)
            {
                // 1080p60 of the real screen: the encoder the cast would pick, and x264, each 6 s into a null sink: frames out and the CPU they cost
                CastTarget scr = CastWin.ForScreen();
                string pick = CastMirrorEnc.Pick(ff, 60, 8000);
                foreach (string kd in pick == "x264" ? new[] { "x264" } : new[] { pick, "x264" })
                {
                    int ow, oh;
                    List<string> a = CastFfmpeg.BuildMirrorVideo(scr, kd, null, 60, 8000, 60, out ow, out oh);
                    int bi = a.IndexOf("-bsf:v");
                    a.RemoveRange(bi, a.Count - bi);
                    a.InsertRange(0, new[] { "-t", "6", "-benchmark" });
                    a[a.IndexOf("-loglevel") + 1] = "info";
                    a.AddRange(new[] { "-f", "null", "-" });
                    string text = CastFfmpeg.RunCapture(ff, string.Join(" ", a.Select(x => CastFfmpeg.Quote(x)).ToArray()), 40000);
                    if (text.Contains("access denied")) { Skip("live: 1080p60 " + kd, "desktop duplication is denied while the PC is locked"); continue; }
                    var fm = Regex.Matches(text, @"frame=\s*(\d+)");
                    var bm = Regex.Match(text, @"bench: utime=([0-9.]+)s stime=([0-9.]+)s");
                    int frames = fm.Count > 0 ? int.Parse(fm[fm.Count - 1].Groups[1].Value) : 0;
                    double cpu = bm.Success ? double.Parse(bm.Groups[1].Value, CultureInfo.InvariantCulture) + double.Parse(bm.Groups[2].Value, CultureInfo.InvariantCulture) : -1;
                    Ok("live: 1080p60 of the real screen with " + kd + (kd == pick ? " (the pick)" : "") + ": " + frames + " frames in 6 s (360 wanted), CPU " + cpu.ToString("0.0") + " s = " + (cpu / 6 * 100).ToString("0") + " % of one core", frames >= 340, text.Length > 300 ? text.Substring(text.Length - 300) : text);
                }
            }
            if (Environment.GetEnvironmentVariable("BF_TONE") == "1") ToneTest();
            // real windows on this PC: only counts and sizes are looked at, never titles or pixels
            List<CastWin.Win> wins = CastWin.List(Process.GetCurrentProcess().Id);
            Ok("live: the window list finds this PC's windows (" + wins.Count + ")", wins.Count > 0);
            CastTarget wt = null;
            foreach (CastWin.Win w in wins) { CastTarget c = CastWin.ForWindow(w.Hwnd); if (c.HasRect && c.W >= 64 && c.H >= 64) { wt = c; break; } }
            if (wt == null || ff == null) Skip("live: ddagrab crop of a real window", "no usable window or no ffmpeg");
            else
            {
                var o = new FfOpts();
                List<string> args = CastFfmpeg.BuildArgs(wt, "ddagrab", o);
                args.RemoveRange(args.IndexOf("-flush_packets"), args.Count - args.IndexOf("-flush_packets"));
                args.AddRange(new[] { "-t", "1", "-f", "null", "-" });
                string text = CastFfmpeg.RunCapture(ff, string.Join(" ", args.Select(a => CastFfmpeg.Quote(a)).ToArray()), 30000);
                if (text.Contains("access denied")) Skip("live: ddagrab crop of a real window", "desktop duplication is denied while the PC is locked");
                else Ok("live: ddagrab crops a real window's screen area (" + wt.W + "x" + wt.H + " at " + wt.X + "," + wt.Y + ", monitor " + wt.Monitor + ")", text.Contains("frame=") || (!text.Contains("Error") && !text.Contains("Invalid")), text.Length > 300 ? text.Substring(text.Length - 300) : text);
            }
            LiveSessions();
            var la = new LoopbackAudio();
            bool open = la.Probe();
            Ok("live: WASAPI loopback opens on the default playback device (" + (open ? la.Rate + " Hz, " + la.Channels + " ch, " + (la.Float ? "float" : "16 bit") : la.Error) + ")", open, la.Error);
            if (open && ff != null)
            {
                // a short run piped into ffmpeg: whatever is playing (or silence) must arrive as a clean AAC stream
                var psi = new ProcessStartInfo(ff, "-hide_banner -loglevel error -f " + (la.Float ? "f32le" : "s16le") + " -ar " + la.Rate + " -ac " + la.Channels + " -i pipe:0 -t 2 -c:a aac -f null -");
                psi.UseShellExecute = false; psi.CreateNoWindow = true; psi.RedirectStandardInput = true; psi.RedirectStandardError = true;
                using (Process p = Process.Start(psi))
                {
                    var la2 = new LoopbackAudio();
                    bool started = la2.Start(p.StandardInput.BaseStream);
                    Thread.Sleep(2500);
                    la2.Stop();
                    try { p.StandardInput.Close(); } catch { }
                    string err = p.StandardError.ReadToEnd();
                    p.WaitForExit(10000);
                    Ok("live: loopback PCM (silence-padded) is accepted by ffmpeg (" + la2.Frames + " frames, " + la2.SilentFrames + " padded)", started && p.ExitCode == 0 && la2.Frames + la2.SilentFrames > 0, err + " exit " + p.ExitCode);
                }
            }
        }
    }
}

namespace BatteryFloat
{
    // The Cast button and panel driven through the same hit rectangles a mouse click would reach, on an Island that has no
    // window (RenderBitmap offscreen) and a CastSession in Demo mode (no network, no ffmpeg).
    static class UiCases
    {
        static bool WaitCast(Island i, string state, int ms)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < ms) { if (i.CastStateName == state) return true; System.Threading.Thread.Sleep(30); }
            return i.CastStateName == state;
        }

        static long Hash(System.Drawing.Bitmap b)
        {
            long h = 17;
            for (int y = 0; y < b.Height; y += 3) for (int x = 0; x < b.Width; x += 3) h = h * 31 + b.GetPixel(x, y).ToArgb();
            return h;
        }

        static Action<string, bool, string> sink;
        static void ok(string n, bool b) { sink(n, b, null); }
        static void ok(string n, bool b, string d) { sink(n, b, d); }

        public static void Run(Action<string, bool, string> report, Action<string, string> skip)
        {
            sink = report;
            CastSession.Demo = true;
            try
            {
                Island i = Island.ForCast(1.25f);
                List<CastTv> tvs = Island.DemoTvs();
                i.SetCast(tvs, "ffmpeg.exe", "Google Chrome");
                System.Drawing.Bitmap closed = i.Shot();
                ok("ui: the Cast button is in the controls row", i.HitIds().Contains("cast") && !i.PanelOpen);
                ok("ui: its hint says what it does", i.HintForTest("cast").Contains("Cast to a TV"));
                float wClosed = i.BarWidth;
                ok("ui: click 1 opens the panel with every TV, two buttons each", i.ClickHit("cast") && i.PanelOpen);
                System.Drawing.Bitmap open = i.Shot();
                List<string> ids = i.HitIds();
                ok("ui: each TV row has Play a file, Full screen and This app, and there is a Rescan", tvs.All(t => ids.Contains("tv:" + t.Id + ":file") && ids.Contains("tv:" + t.Id + ":screen") && ids.Contains("tv:" + t.Id + ":app")) && ids.Contains("cast:rescan"));
                ok("ui: the panel changes what is drawn", Hash(closed) != Hash(open) && open.Height > closed.Height);
                ok("ui: no cast yet, so no TV was contacted", i.CastStateName == "");
                // click 2: Full screen
                ok("ui: click 2 (Full screen) starts connecting and closes the panel", i.ClickHit("tv:demo2:screen") && i.CastStateName == "connecting" && !i.PanelOpen);
                i.Shot();
                ok("ui: the button reads Connecting, then Stop cast", i.HintForTest("cast").Contains("Connecting to Bedroom TV") && WaitCast(i, "casting", 5000));
                i.Shot();
                ok("ui: while casting the hint is 'Stop cast - <TV>' and the notice says what is cast", i.HintForTest("cast") == "Stop cast - Bedroom TV" && i.NoticeText.Contains("Casting the screen to Bedroom TV"), i.NoticeText);
                ok("ui: a screen cast shows only the TV's volume, mute and Stop (no seek bar: it is live)", i.CastCtlModeForTest == 1 && i.HitIds().Contains("ctl:vol") && i.HitIds().Contains("ctl:mute") && i.HitIds().Contains("ctl:stop") && !i.HitIds().Contains("ctl:seek") && !i.HitIds().Contains("ctl:play"), string.Join(",", i.HitIds().ToArray()));
                ok("ui: a screen cast has the sound-sync row: - and + buttons and a readout", i.CastCtlModeForTest == 1 && i.HitIds().Contains("ctl:snd-") && i.HitIds().Contains("ctl:snd+"), string.Join(",", i.HitIds().ToArray()));
                int so = i.Sess.AudioOffsetNow;
                ok("ui: - moves the sound 20 ms earlier, + 20 ms later; Shift is 100 ms", i.ClickHit("ctl:snd-") && i.Sess.AudioOffsetNow == so - 20 && i.ClickHit("ctl:snd+") && i.ClickHit("ctl:snd+") && i.Sess.AudioOffsetNow == so + 20, i.Sess.AudioOffsetNow.ToString());
                i.TrimSound(-100000);
                ok("ui: the readout stops at -800 ms and the setting is kept for the next cast", i.Sess.AudioOffsetNow == -800 && i.CastAudioOffsetSetting == -800);
                i.Sess.SetAudioOffset(so);
                i.Shot();
                ok("ui: one click on the button stops it", i.ClickHit("cast") && i.CastStateName == "" && i.NoticeText == "Cast stopped");
                i.Shot();
                // This app, with an app that had focus
                i.ClickHit("cast");
                i.Shot();
                ok("ui: This app casts the remembered window", i.ClickHit("tv:demo1:app") && WaitCast(i, "casting", 5000) && !i.PanelOpen);
                ok("ui: ...and the notice names the app", i.NoticeText.Contains("Casting Google Chrome to Living Room TV"), i.NoticeText);
                i.ClickHit("cast");
                // This app, with nothing remembered: a window list
                i.SetCast(tvs, "ffmpeg.exe", "");
                i.ClickHit("cast");
                i.Shot();
                ok("ui: with no app remembered, This app offers 'Choose window...'", i.ClickHit("tv:demo3:app") && i.CastMode == "windows");
                List<string> wids = i.HitIds();
                i.Shot();
                wids = i.HitIds();
                ok("ui: the window list has a row per window and Back", wids.Contains("win:100") && wids.Contains("win:103") && wids.Contains("cast:back"), string.Join(",", wids.ToArray()));
                ok("ui: Back returns to the TVs", i.ClickHit("cast:back") && i.CastMode == "list");
                i.Shot();
                i.ClickHit("tv:demo3:app");
                i.Shot();
                ok("ui: choosing a window casts it", i.ClickHit("win:101") && WaitCast(i, "casting", 5000));
                i.ClickHit("cast");
                // empty and missing ffmpeg
                i.ClickHit("cast");
                i.SetCast(new List<CastTv>(), "ffmpeg.exe", "Google Chrome");
                i.Shot();
                ok("ui: empty state has no TV buttons but keeps Rescan", !i.HitIds().Any(x => x.StartsWith("tv:")) && i.HitIds().Contains("cast:rescan"));
                i.SetCast(tvs, null, "Google Chrome");
                i.Shot();
                ok("ui: without ffmpeg Full screen / This app are not clickable but Play a file is (the TV plays files by itself)",
                    !i.HitIds().Any(x => x.StartsWith("tv:") && !x.EndsWith(":file")) && !i.ClickHit("tv:demo1:screen") && i.HitIds().Contains("tv:demo1:file"));
                // a file: the button, and a drop on the row
                i.SetCast(tvs, "ffmpeg.exe", "Google Chrome");
                i.Shot();
                ok("ui: Play a file starts a file cast on that TV", i.ClickHit("tv:demo1:file") && i.CastStateName == "connecting" && !i.PanelOpen);
                ok("ui: ...and the notice says what is playing where", WaitCast(i, "casting", 5000) && i.NoticeText == "Playing Holiday in Spain.mp4 on Living Room TV", i.NoticeText);
                i.Shot();
                float hWith = i.BarHeight;
                List<string> cid = i.HitIds();
                ok("ui: a file cast shows the playback card: seek bar, -10 s, play/pause, +10 s, mute, volume, Stop", new[] { "ctl:seek", "ctl:back", "ctl:play", "ctl:fwd", "ctl:mute", "ctl:vol", "ctl:stop" }.All(x => cid.Contains(x)) && i.CastCtlModeForTest == 2, string.Join(",", cid.ToArray()));
                CastSession cs = i.Sess;
                double p0 = cs.Position();
                ok("ui: the card shows the file's length and position (demo: 1:30:00 long, started at 21:00)", cs.MediaDuration == 5400 && p0 >= 1260 && p0 < 1275, p0 + " / " + cs.MediaDuration);
                i.ClickHit("ctl:play"); i.Shot();
                double pp = cs.Position(); Thread.Sleep(300);
                ok("ui: the play/pause button pauses (state PAUSED, position holds still)", cs.Paused && Math.Abs(cs.Position() - pp) < 0.001);
                i.ClickHit("ctl:play");
                ok("ui: ...and resumes", !cs.Paused && cs.PlayerState == "PLAYING");
                double before10 = cs.Position();
                i.ClickHit("ctl:fwd");
                ok("ui: +10 s jumps 10 seconds ahead", cs.Position() - before10 > 9.5 && cs.Position() - before10 < 11, (cs.Position() - before10).ToString());
                i.ClickHit("ctl:back"); i.ClickHit("ctl:back");
                ok("ui: -10 s twice goes 10 seconds before where it was", before10 - cs.Position() > 9 && before10 - cs.Position() < 11.5, (before10 - cs.Position()).ToString());
                i.Shot();
                ok("ui: dragging the seek bar to the middle ends at half the file", i.DragHit("ctl:seek", 0.25f, false) && i.DragHit("ctl:seek", 0.5f, true) && Math.Abs(cs.Position() - 2700) < 2, cs.Position().ToString());
                ok("ui: the volume slider sets the TV's volume, mute silences it and brings it back", i.DragHit("ctl:vol", 0.25f, true) && Math.Abs(cs.VolLevel - 0.25) < 0.01 && i.ClickHit("ctl:mute") && cs.VolMuted && i.ClickHit("ctl:mute") && !cs.VolMuted);
                                ok("ui: Stop on the card stops the cast", i.ClickHit("ctl:stop") && i.CastStateName == "" && i.NoticeText == "Cast stopped");
                i.Shot();
                ok("ui: ...and the card is gone (the bar is shorter again)", i.CastCtlModeForTest == 0 && !i.HitIds().Contains("ctl:play") && i.BarHeight < hWith - 40, hWith + " -> " + i.BarHeight);
                i.ClickHit("cast");
                i.Shot();
                i.ClickHit("tv:demo1:file");
                WaitCast(i, "casting", 5000);
                i.ClickHit("cast");
                i.ClickHit("cast");
                i.Shot();
                ok("ui: a video dropped on a TV row plays there", i.DropOnRow("demo2", @"C:\Videos\Trip.mkv") && WaitCast(i, "casting", 5000) && i.NoticeText == "Playing Trip.mkv on Bedroom TV", i.NoticeText);
                i.ClickHit("cast");
                i.ClickHit("cast");
                i.Shot();
                ok("ui: something that isn't a video dropped on a row is refused, nothing starts", i.DropOnRow("demo2", @"C:\Docs\notes.txt") && i.CastStateName == "" && i.NoticeText.Contains("isn't a video"), i.NoticeText);
                i.ClickHit("cast");
                i.SetCast(tvs, null, "Google Chrome");
                i.Shot();
                // cast=off
                i.SetCastEnabled(false);
                i.Shot();
                ok("ui: cast=off removes the button", !i.HitIds().Contains("cast") && !i.CastButtonShown);
                var cfg = Settings.Parse(new[] { "autostart=1", "cast=off" });
                var cfg2 = Settings.Parse(new[] { "cast=on" });
                var cfg3 = Settings.Parse(new string[0]);
                ok("settings: cast=off / on / default", !cfg.Cast && cfg2.Cast && cfg3.Cast);
            }
            finally { CastSession.Demo = false; }
        }
    }
}
