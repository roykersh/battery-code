// Battery Float: a small half circle hanging from the top centre of the screen, under the camera.
// Hover it and it pops open into a rounded panel with a ring for every battery device connected to
// the PC and every external USB drive (space used). Move the mouse away and it closes.
//
// Battery sources:
//  1. Windows' own Bluetooth battery value (the one Settings > Bluetooth & devices shows), read from the
//     device tree with CfgMgr32. Covers most Bluetooth mice, keyboards and headsets.
//  2. Apple AirPods / Beats: Windows does not get their battery, but they broadcast it in a Bluetooth LE
//     "proximity pairing" advert (Apple company id 0x004C, type 0x07, 10% steps). A broadcast is only used
//     when its model id matches AirPods paired with this PC and the signal is strong, so other people's
//     AirPods are ignored.
// Drives: removable drives plus fixed drives whose storage bus is USB / SD (IOCTL_STORAGE_QUERY_PROPERTY).
//
// Built with the C# 5 compiler that ships with Windows (tools\build.cmd): no $"", no ?.
//
// batteryfloat.exe            run (single instance)
// batteryfloat.exe --dump F   write a diagnostic report to file F (12 s of listening) and exit
// batteryfloat.exe --pinned   stay open (for screenshots / testing)
// batteryfloat.exe --demo D   render the showcase GIF frames (made-up devices) into folder D
// batteryfloat.exe --check-login F   read-only check of the Claude login splice (never prints a token)
// batteryfloat.exe --discover F      list the Cast TVs on the network into file F (mDNS question only, no device is contacted)
// batteryfloat.exe --cast-demo D     PNGs of the Cast button and panel with made-up TVs into folder D
// The running app rewrites %LOCALAPPDATA%\BatteryFloat\live-status.txt every 30 s (right-click > Diagnostics opens it).

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Web.Script.Serialization;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Storage.Streams;

namespace BatteryFloat
{
    [StructLayout(LayoutKind.Sequential)]
    struct DEVPROPKEY
    {
        public Guid fmtid;
        public uint pid;
        public DEVPROPKEY(string g, uint p) { fmtid = new Guid(g); pid = p; }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct POINT { public int X, Y; public POINT(int x, int y) { X = x; Y = y; } }

    [StructLayout(LayoutKind.Sequential)]
    struct SIZE { public int CX, CY; public SIZE(int x, int y) { CX = x; CY = y; } }

    [StructLayout(LayoutKind.Sequential)]
    struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    struct GUITHREADINFO
    {
        public int cbSize, flags;
        public IntPtr hwndActive, hwndFocus, hwndCapture, hwndMenuOwner, hwndMoveSize, hwndCaret;
        public RECT rcCaret;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }

    static class Native
    {
        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        public static extern int CM_Get_Device_ID_List_SizeW(out uint len, string filter, uint flags);
        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        public static extern int CM_Get_Device_ID_ListW(string filter, [Out] char[] buffer, uint len, uint flags);
        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        public static extern int CM_Locate_DevNodeW(out uint devInst, string id, uint flags);
        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        public static extern int CM_Get_DevNode_PropertyW(uint devInst, ref DEVPROPKEY key, out uint type, [Out] byte[] buf, ref uint size, uint flags);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr CreateFileW(string name, uint access, uint share, IntPtr sec, uint disposition, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool DeviceIoControl(IntPtr h, uint code, byte[] inBuf, int inSize, byte[] outBuf, int outSize, out int returned, IntPtr overlapped);
        [DllImport("kernel32.dll")] public static extern bool CloseHandle(IntPtr h);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        public static extern int CM_Get_Device_Interface_List_SizeW(out uint len, ref Guid cls, string id, uint flags);
        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        public static extern int CM_Get_Device_Interface_ListW(ref Guid cls, string id, [Out] char[] buffer, uint len, uint flags);
        [DllImport("hid.dll", SetLastError = true)]
        public static extern bool HidD_GetFeature(IntPtr h, byte[] buf, int len);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool ReadFile(IntPtr h, IntPtr buf, int len, IntPtr read, IntPtr overlapped);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool GetOverlappedResult(IntPtr h, IntPtr overlapped, out int read, bool wait);
        [DllImport("kernel32.dll")] public static extern bool CancelIoEx(IntPtr h, IntPtr overlapped);
        [DllImport("kernel32.dll")] public static extern uint WaitForSingleObject(IntPtr h, uint ms);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr CreateEventW(IntPtr sec, bool manualReset, bool initial, string name);

        [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
        [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
        [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT p);
        [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize, IntPtr hdcSrc, ref POINT pptSrc, int crKey, ref BLENDFUNCTION pblend, int dwFlags);
        [DllImport("user32.dll")] public static extern IntPtr GetDC(IntPtr h);
        [DllImport("user32.dll")] public static extern int ReleaseDC(IntPtr h, IntPtr dc);
        [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] public static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")] public static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
        [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr obj);
        [DllImport("shell32.dll")] public static extern int SHQueryUserNotificationState(out int state);
        [DllImport("user32.dll")] public static extern short GetAsyncKeyState(int vk);
        [DllImport("user32.dll")] public static extern int GetWindowLongW(IntPtr h, int index);
        [DllImport("user32.dll")] public static extern int SetWindowLongW(IntPtr h, int index, int value);
        [DllImport("user32.dll")] public static extern bool GetGUIThreadInfo(uint thread, ref GUITHREADINFO info);
        [DllImport("kernel32.dll")] public static extern uint SetThreadExecutionState(uint flags);
        [DllImport("user32.dll")] public static extern bool RegisterHotKey(IntPtr h, int id, uint mods, uint vk);
    }

    // ---------------------------------------------------------------- device tree (CfgMgr32)

    class BtDevice { public string Id, Mac, Name; public bool Ble; public bool? Connected; public Guid Container; }
    class BatteryNode { public string Id, Name; public int Battery; public bool? Connected; public Guid Container; }
    class AppleDev { public string Mac, Name; public int Pid; public bool Connected; public Guid Container; }

    class Snapshot
    {
        public List<BtDevice> Bt = new List<BtDevice>();
        public List<BatteryNode> Batteries = new List<BatteryNode>();
        public List<AppleDev> Apple = new List<AppleDev>();
        public DateTime At;
    }

    static class Pnp
    {
        const uint FILTER_ENUMERATOR = 0x1, FILTER_PRESENT = 0x100;
        const uint T_BYTE = 0x03, T_BOOL = 0x11, T_STRING = 0x12;

        static DEVPROPKEY KBattery = new DEVPROPKEY("104EA319-6EE2-4701-BD47-8DDBF425BBE5", 2);
        static DEVPROPKEY KConnected = new DEVPROPKEY("83DA6326-97A6-4088-9453-A1923F573B29", 15);
        static DEVPROPKEY KFriendly = new DEVPROPKEY("A45C254E-DF1C-4EFD-8020-67D146A850E0", 14);
        static DEVPROPKEY KDesc = new DEVPROPKEY("A45C254E-DF1C-4EFD-8020-67D146A850E0", 2);
        static DEVPROPKEY KContainer = new DEVPROPKEY("8C7ED206-3F8A-4827-B3AB-AE9E1FAEFC6C", 2);

        // BTHENUM\{service}_VID&0001004C_PID&201F\7&1A2B3C4D&0&001122AABBCC_C00000000
        static readonly Regex AppleSvc = new Regex(@"^BTHENUM\\\{[0-9A-F-]+\}(?:_HCIBYPASS)?_VID&0001004C_PID&([0-9A-F]{4})\\[^\\]*?([0-9A-F]{12})_C[0-9A-F]+$", RegexOptions.IgnoreCase);
        // BTHENUM\DEV_001122AABBCC\...   BTHLE\DEV_D0E1...\...
        static readonly Regex DevNode = new Regex(@"^(BTHENUM|BTHLE)\\DEV_([0-9A-F]{12})\\", RegexOptions.IgnoreCase);

        static string[] Ids(string filter, uint flags)
        {
            for (int tries = 0; tries < 4; tries++)
            {
                uint len;
                if (Native.CM_Get_Device_ID_List_SizeW(out len, filter, flags) != 0 || len == 0) return new string[0];
                char[] buf = new char[len];
                int cr = Native.CM_Get_Device_ID_ListW(filter, buf, len, flags);
                if (cr == 0) return new string(buf).Split(new char[] { '\0' }, StringSplitOptions.RemoveEmptyEntries);
                if (cr != 0x1A) return new string[0]; // 0x1A = CR_BUFFER_SMALL: list grew, retry
            }
            return new string[0];
        }

        static uint Locate(string id)
        {
            uint inst;
            if (Native.CM_Locate_DevNodeW(out inst, id, 0) == 0) return inst;
            if (Native.CM_Locate_DevNodeW(out inst, id, 1) == 0) return inst; // phantom (paired, not present)
            return 0;
        }

        static byte[] Raw(uint inst, ref DEVPROPKEY key, out uint type)
        {
            uint size = 0;
            Native.CM_Get_DevNode_PropertyW(inst, ref key, out type, null, ref size, 0);
            if (size == 0) return null;
            byte[] buf = new byte[size];
            if (Native.CM_Get_DevNode_PropertyW(inst, ref key, out type, buf, ref size, 0) != 0) return null;
            return buf;
        }

        static string Str(uint inst, ref DEVPROPKEY key)
        {
            uint t; byte[] b = Raw(inst, ref key, out t);
            if (b == null || t != T_STRING) return null;
            return Encoding.Unicode.GetString(b).TrimEnd('\0');
        }

        static bool? Bool(uint inst, ref DEVPROPKEY key)
        {
            uint t; byte[] b = Raw(inst, ref key, out t);
            if (b == null || b.Length < 1 || t != T_BOOL) return null;
            return b[0] != 0;
        }

        static int Byte(uint inst, ref DEVPROPKEY key)
        {
            uint t; byte[] b = Raw(inst, ref key, out t);
            if (b == null || b.Length < 1 || t != T_BYTE) return -1;
            return b[0];
        }

        static Guid Container(uint inst)
        {
            uint t; byte[] b = Raw(inst, ref KContainer, out t);
            if (b == null || b.Length != 16) return Guid.Empty;
            return new Guid(b);
        }

        static string Name(uint inst)
        {
            string n = Str(inst, ref KFriendly);
            if (string.IsNullOrEmpty(n)) n = Str(inst, ref KDesc);
            return n ?? "";
        }

        public static string Clean(string n)
        {
            if (string.IsNullOrEmpty(n)) return "Bluetooth device";
            string[] suffixes = { " Hands-Free AG", " Hands-Free", " Avrcp Transport", " Stereo" };
            foreach (string suf in suffixes)
                if (n.EndsWith(suf, StringComparison.OrdinalIgnoreCase)) return n.Substring(0, n.Length - suf.Length);
            return n;
        }

        public static Snapshot Scan()
        {
            var s = new Snapshot();
            s.At = DateTime.Now;
            var byContainer = new Dictionary<Guid, BtDevice>();

            // 1. Bluetooth device nodes (classic + LE): name, connected, container
            foreach (string en in new string[] { "BTHENUM", "BTHLE" })
            {
                foreach (string id in Ids(en, FILTER_ENUMERATOR))
                {
                    Match m = DevNode.Match(id);
                    if (!m.Success) continue;
                    uint inst = Locate(id);
                    if (inst == 0) continue;
                    var d = new BtDevice();
                    d.Id = id;
                    d.Mac = m.Groups[2].Value.ToUpperInvariant();
                    d.Ble = en == "BTHLE";
                    d.Name = Clean(Name(inst));
                    d.Connected = Bool(inst, ref KConnected);
                    d.Container = Container(inst);
                    s.Bt.Add(d);
                    if (d.Container != Guid.Empty && !byContainer.ContainsKey(d.Container)) byContainer[d.Container] = d;
                }
            }

            // 2. Paired Apple audio devices: model id (PID) from the service node, joined by MAC
            var seenMac = new HashSet<string>();
            foreach (string id in Ids("BTHENUM", FILTER_ENUMERATOR))
            {
                Match m = AppleSvc.Match(id);
                if (!m.Success) continue;
                string mac = m.Groups[2].Value.ToUpperInvariant();
                if (!seenMac.Add(mac)) continue;
                var a = new AppleDev();
                a.Mac = mac;
                a.Pid = Convert.ToInt32(m.Groups[1].Value, 16);
                BtDevice d = s.Bt.Find(x => !x.Ble && x.Mac == mac);
                a.Name = d != null ? d.Name : Models.Name(a.Pid);
                a.Connected = d != null && d.Connected == true;
                a.Container = d != null ? d.Container : Guid.Empty;
                s.Apple.Add(a);
            }

            // 3. Every present device node that carries Windows' Bluetooth battery value
            string[] all = Ids(null, FILTER_PRESENT);
            if (all.Length == 0) all = Ids(null, 0);
            var seenContainer = new HashSet<Guid>();
            foreach (string id in all)
            {
                uint inst = Locate(id);
                if (inst == 0) continue;
                int b = Byte(inst, ref KBattery);
                if (b < 0 || b > 100) continue;
                var n = new BatteryNode();
                n.Id = id;
                n.Battery = b;
                n.Container = Container(inst);
                if (n.Container != Guid.Empty && !seenContainer.Add(n.Container)) continue;
                BtDevice owner;
                if (n.Container != Guid.Empty && byContainer.TryGetValue(n.Container, out owner))
                {
                    n.Name = owner.Name;
                    n.Connected = owner.Connected;
                }
                else
                {
                    n.Name = Clean(Name(inst));
                    n.Connected = Bool(inst, ref KConnected);
                }
                s.Batteries.Add(n);
            }
            return s;
        }
    }

    // ---------------------------------------------------------------- external drives

    class DriveItem { public string Letter, Label; public long Total, Free; public int Bus; public string Type; }

    static class Drives
    {
        // STORAGE_BUS_TYPE: 7 = USB, 0x0C = SD, 0x0D = MMC
        static int BusType(string letter)
        {
            IntPtr h = Native.CreateFileW(@"\\.\" + letter, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
            if (h == IntPtr.Zero || h == new IntPtr(-1)) return -1;
            try
            {
                byte[] query = new byte[12];       // STORAGE_PROPERTY_QUERY { StorageDeviceProperty, PropertyStandardQuery }
                byte[] outBuf = new byte[1024];    // STORAGE_DEVICE_DESCRIPTOR, BusType at offset 28
                int ret;
                if (!Native.DeviceIoControl(h, 0x2D1400, query, query.Length, outBuf, outBuf.Length, out ret, IntPtr.Zero) || ret < 32) return -1;
                return BitConverter.ToInt32(outBuf, 28);
            }
            finally { Native.CloseHandle(h); }
        }

        public static List<DriveItem> Scan() { return Scan(null); }

        public static List<DriveItem> Scan(List<string> log)
        {
            var list = new List<DriveItem>();
            string sys = (Environment.GetEnvironmentVariable("SystemDrive") ?? "C:").ToUpperInvariant();
            foreach (DriveInfo d in DriveInfo.GetDrives())
            {
                try
                {
                    string letter = d.Name.Substring(0, 2).ToUpperInvariant();
                    if (d.DriveType != DriveType.Removable && d.DriveType != DriveType.Fixed)
                    {
                        if (log != null) log.Add(letter + " " + d.DriveType + " -> excluded (not a disk)");
                        continue;
                    }
                    int bus = BusType(letter);
                    bool external = d.DriveType == DriveType.Removable || bus == 7 || bus == 0x0C || bus == 0x0D;
                    if (log != null)
                        log.Add(string.Format("{0} {1} ready={2} bus=0x{3:X} -> {4}", letter, d.DriveType, d.IsReady, bus,
                            letter == sys ? "excluded (system drive)" : (!d.IsReady ? "excluded (not ready)" : (external ? "INCLUDED" : "excluded (internal/virtual bus)"))));
                    if (letter == sys || !d.IsReady || !external) continue;
                    var it = new DriveItem();
                    it.Letter = letter;
                    it.Label = d.VolumeLabel;
                    it.Total = d.TotalSize;
                    it.Free = d.TotalFreeSpace;
                    it.Bus = bus;
                    it.Type = d.DriveType.ToString();
                    list.Add(it);
                }
                catch { }
            }
            list.Sort(delegate (DriveItem a, DriveItem b) { return string.CompareOrdinal(a.Letter, b.Letter); });
            return list;
        }

        public static string Size(long bytes)
        {
            double gb = bytes / 1073741824.0;
            if (gb >= 1000) return (gb / 1024).ToString("0.0") + " TB";
            if (gb >= 10) return gb.ToString("0") + " GB";
            if (gb >= 1) return gb.ToString("0.0") + " GB";
            return (bytes / 1048576.0).ToString("0") + " MB";
        }
    }

    // ---------------------------------------------------------------- PlayStation controllers

    class PadReading { public string Name; public int Pct; public bool Charging, Full, Usb; public DateTime At; }

    // DualSense / DualSense Edge: Windows has no battery value for them, so the status byte is read from the controller's own
    // HID input report. Read-only: the handle is shared (games keep working) and nothing is written to the controller.
    static class Pads
    {
        static Guid HidClass = new Guid("4D1E55B2-F16F-11CF-88CB-001111000030");
        static readonly Regex PadPath = new Regex(@"054c[&_]pid[&_]0(ce6|df2)", RegexOptions.IgnoreCase);

        static string[] Paths()
        {
            for (int tries = 0; tries < 4; tries++)
            {
                uint len;
                if (Native.CM_Get_Device_Interface_List_SizeW(out len, ref HidClass, null, 0) != 0 || len <= 1) return new string[0];
                char[] buf = new char[len];
                int cr = Native.CM_Get_Device_Interface_ListW(ref HidClass, null, buf, len, 0);
                if (cr == 0) return new string(buf).Split(new char[] { '\0' }, StringSplitOptions.RemoveEmptyEntries);
                if (cr != 0x1A) return new string[0]; // CR_BUFFER_SMALL: list grew, retry
            }
            return new string[0];
        }

        public static List<PadReading> Read(List<string> log)
        {
            var list = new List<PadReading>();
            foreach (string path in Paths())
            {
                Match m = PadPath.Match(path);
                if (!m.Success) continue;
                string name = m.Groups[1].Value.ToLowerInvariant() == "df2" ? "DualSense Edge" : "DualSense";
                bool usb = path.ToLowerInvariant().Contains("vid_054c");
                if (log != null) log.Add("read " + path);
                try
                {
                    PadReading r = ReadOne(path, name, usb, log);
                    if (r != null) list.Add(r);
                }
                catch (Exception e) { if (log != null) log.Add("  error " + e.Message); }
            }
            return list;
        }

        static PadReading ReadOne(string path, string name, bool usb, List<string> log)
        {
            IntPtr h = Native.CreateFileW(path, 0xC0000000u, 3, IntPtr.Zero, 3, 0x40000000u, IntPtr.Zero);
            if (h == IntPtr.Zero || h == new IntPtr(-1))
            {
                if (log != null) log.Add("  open failed, error " + Marshal.GetLastWin32Error());
                return null;
            }
            IntPtr ev = IntPtr.Zero, ov = IntPtr.Zero, buf = IntPtr.Zero;
            try
            {
                // Bluetooth: reading feature report 0x05 switches the pad from short 0x01 reports (no battery) to full 0x31 reports
                if (!usb) { byte[] f = new byte[41]; f[0] = 5; Native.HidD_GetFeature(h, f, f.Length); }

                const int Size = 256;
                byte id = usb ? (byte)0x01 : (byte)0x31;
                int need = usb ? 64 : 78, at = usb ? 53 : 54;
                ev = Native.CreateEventW(IntPtr.Zero, true, false, null);
                if (ev == IntPtr.Zero) return null;
                ov = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(NativeOverlapped)));
                buf = Marshal.AllocHGlobal(Size);
                byte[] rep = new byte[Size];
                for (int tries = 0; tries < 25; tries++)
                {
                    var o = new NativeOverlapped();
                    o.EventHandle = ev;
                    Marshal.StructureToPtr(o, ov, false);
                    int n = 0;
                    if (!Native.ReadFile(h, buf, Size, IntPtr.Zero, ov))
                    {
                        if (Marshal.GetLastWin32Error() != 997) break;      // anything but ERROR_IO_PENDING ends this path
                        if (Native.WaitForSingleObject(ev, 150) != 0)
                        {
                            Native.CancelIoEx(h, ov);
                            Native.GetOverlappedResult(h, ov, out n, true); // let the cancel finish before the buffer is reused
                            continue;
                        }
                    }
                    if (!Native.GetOverlappedResult(h, ov, out n, false)) continue;
                    Marshal.Copy(buf, rep, 0, Size);
                    if (n < need || rep[0] != id) continue;
                    int status = rep[at], level = status & 0x0F, charge = (status >> 4) & 0x0F;
                    if (log != null)
                        log.Add(string.Format("  {0} ({1}): status byte 0x{2:X2} level={3} charge={4}", name, usb ? "USB" : "Bluetooth", status, level, charge));
                    if (level > 10 || charge > 2) continue;
                    var r = new PadReading();
                    r.Name = name;
                    r.Pct = charge == 2 ? 100 : Math.Min(level * 10 + 5, 100);
                    r.Charging = charge == 1;
                    r.Full = charge == 2;
                    r.Usb = usb;
                    r.At = DateTime.Now;
                    return r;
                }
                if (log != null) log.Add("  no usable report");
                return null;
            }
            finally
            {
                Native.CloseHandle(h);                          // no read is pending here: each one completed or was cancelled
                if (ev != IntPtr.Zero) Native.CloseHandle(ev);
                if (ov != IntPtr.Zero) Marshal.FreeHGlobal(ov);
                if (buf != IntPtr.Zero) Marshal.FreeHGlobal(buf);
            }
        }
    }

    // ---------------------------------------------------------------- Apple proximity-pairing adverts

    static class Models
    {
        // Apple Bluetooth product ids (the advert carries them little-endian: 1F 20 = 0x201F)
        static readonly Dictionary<int, string> Names = new Dictionary<int, string> {
            { 0x2002, "AirPods" }, { 0x200F, "AirPods 2" }, { 0x2013, "AirPods 3" },
            { 0x2019, "AirPods 4" }, { 0x201B, "AirPods 4 (ANC)" },
            { 0x200E, "AirPods Pro" }, { 0x2014, "AirPods Pro 2" }, { 0x2024, "AirPods Pro 2 (USB-C)" }, { 0x2027, "AirPods Pro 3" },
            { 0x200A, "AirPods Max" }, { 0x201F, "AirPods Max (USB-C)" },
            { 0x2003, "Powerbeats3" }, { 0x2005, "BeatsX" }, { 0x2006, "Beats Solo3" }, { 0x2009, "Beats Studio3" },
            { 0x200B, "Powerbeats Pro" }, { 0x200C, "Beats Solo Pro" }, { 0x2010, "Beats Flex" },
            { 0x2011, "Beats Studio Buds" }, { 0x2012, "Beats Fit Pro" }, { 0x2016, "Beats Studio Buds+" }, { 0x2017, "Beats Studio Pro" },
        };
        // one battery (over-ear / neckband): no left/right/case
        static readonly HashSet<int> Single = new HashSet<int> { 0x200A, 0x201F, 0x2003, 0x2005, 0x2006, 0x2009, 0x200C, 0x2010, 0x2017 };

        public static string Name(int pid)
        {
            string n;
            return Names.TryGetValue(pid, out n) ? n : "Apple audio 0x" + pid.ToString("X4");
        }
        public static bool IsSingle(int pid) { return Single.Contains(pid); }
    }

    class AppleReading
    {
        public int Pid, Rssi, Left, Right, Case, ChargeBits, Status;
        public bool Flip;
        public DateTime At;
        public string Hex;

        // Layout as decoded by OpenPods / AirPodsDesktop:
        // [0]=07 [1]=19 [2]=01 [3..4]=model [5]=status (bit5 clear = left/right swapped)
        // [6]=two bud nibbles 0..10 (x10%), 15 = unknown  [7]=charging nibble | case nibble
        public static AppleReading Parse(byte[] b, int rssi)
        {
            if (b == null || b.Length != 27 || b[0] != 0x07 || b[1] != 0x19 || b[2] != 0x01) return null;
            var r = new AppleReading();
            r.Pid = b[3] | (b[4] << 8);
            r.Status = b[5];
            r.Flip = (b[5] & 0x20) == 0;
            int hi = b[6] >> 4, lo = b[6] & 0xF;
            r.Left = r.Flip ? hi : lo;
            r.Right = r.Flip ? lo : hi;
            r.ChargeBits = b[7] >> 4;
            r.Case = b[7] & 0xF;
            r.Rssi = rssi;
            r.At = DateTime.Now;
            r.Hex = BitConverter.ToString(b, 0, 9);
            return r;
        }

        public bool ChargingLeft { get { return (ChargeBits & (Flip ? 0x2 : 0x1)) != 0; } }
        public bool ChargingRight { get { return (ChargeBits & (Flip ? 0x1 : 0x2)) != 0; } }
        public bool ChargingCase { get { return (ChargeBits & 0x4) != 0; } }
        public static bool Valid(int v) { return v >= 0 && v <= 10; }
        public AppleReading Clone() { return (AppleReading)MemberwiseClone(); }

        public string Describe()
        {
            return string.Format("model=0x{0:X4} ({1}) L={2} R={3} case={4} chargeBits={5} status=0x{6:X2} rssi={7}",
                Pid, Models.Name(Pid), Valid(Left) ? (Left * 10) + "%" : "n/a", Valid(Right) ? (Right * 10) + "%" : "n/a",
                Valid(Case) ? (Case * 10) + "%" : "n/a", Convert.ToString(ChargeBits, 2).PadLeft(4, '0'), Status, Rssi);
        }
    }

    // Listens to BLE adverts. The watcher dies quietly when the Bluetooth radio or service resets (toggle, sleep/resume,
    // bthserv restart): it goes Stopped/Aborted, or stays Started and delivers nothing. So it is rebuilt when it stops
    // without being asked to, when a scan finds it not Started, and by a watchdog when adverts dry up.
    class AppleScanner
    {
        public const int RssiConnected = -75;  // our own, connected AirPods: close by
        public const double GraceSec = 45;     // a device counts as connected this long after a scan last saw it connected
        const double QuietSec = 25;            // watchdog: no advert for this long -> rebuild (doubles while it stays quiet)

        readonly object gate = new object();
        readonly object wlock = new object();
        readonly Dictionary<int, AppleReading> readings = new Dictionary<int, AppleReading>();
        readonly Dictionary<int, DateTime> connectedAt = new Dictionary<int, DateTime>();   // pid -> last scan that saw it connected (UTC)
        volatile Snapshot snap;
        BluetoothLEAdvertisementWatcher w;
        bool wanted;                // false: we stopped it on purpose (no paired Apple device, exit)
        DateTime startedAt = DateTime.MinValue, retryAt = DateTime.MinValue;
        int failures;
        double deadLimit = QuietSec, quietLimit = QuietSec;
        long lastAnyTicks, lastAppleTicks, lastAcceptedTicks;   // UTC ticks: any advert, any Apple 0x07 frame, an accepted frame
        public volatile string LastError, LastRecreate;
        public int Recreates;
        public Action<AppleReading, bool, string> Trace;

        public void SetSnapshot(Snapshot s)
        {
            DateTime now = DateTime.UtcNow;
            lock (gate)
            {
                foreach (AppleDev a in s.Apple) if (a.Connected) connectedAt[a.Pid] = now;
                // a model that has been disconnected past the grace loses its reading: a reconnect starts fresh
                var drop = new List<int>();
                foreach (int pid in readings.Keys) if (!RecentlyConnected(pid, now)) drop.Add(pid);
                foreach (int pid in drop) readings.Remove(pid);
            }
            snap = s;
        }

        bool RecentlyConnected(int pid, DateTime nowUtc)   // caller holds gate
        {
            DateTime t;
            return connectedAt.TryGetValue(pid, out t) && (nowUtc - t).TotalSeconds < GraceSec;
        }

        public void EnsureRunning(bool want)
        {
            lock (wlock)
            {
                wanted = want;
                if (!want) { Discard(); return; }
                if (w != null && w.Status == BluetoothLEAdvertisementWatcherStatus.Started) return;
                if (w == null && Recreates == 0 && startedAt == DateTime.MinValue) StartNew(null);
                else StartNew("scan found the watcher " + (w == null ? "missing" : w.Status.ToString()));
            }
        }

        // rebuild now (resume from sleep, watchdog); call from a pool thread
        public void Recreate(string reason)
        {
            lock (wlock) { if (wanted) StartNew(reason); }
        }

        void Discard()   // caller holds wlock; unhooks first so our own Stop never looks like a radio reset
        {
            if (w == null) return;
            var old = w;
            w = null;
            try { old.Received -= OnReceived; old.Stopped -= OnStopped; } catch { }
            try { if (old.Status == BluetoothLEAdvertisementWatcherStatus.Started) old.Stop(); } catch { }
        }

        void StartNew(string reason)   // caller holds wlock
        {
            DateTime now = DateTime.UtcNow;
            if (reason != null && now < retryAt) return;   // radio still down: back off
            Discard();
            if (reason != null) { Recreates++; LastRecreate = DateTime.Now.ToString("HH:mm:ss") + " " + reason; }
            try
            {
                var nw = new BluetoothLEAdvertisementWatcher();
                nw.ScanningMode = BluetoothLEScanningMode.Passive;
                nw.Received += OnReceived;
                nw.Stopped += OnStopped;
                w = nw;
                nw.Start();
                if (nw.Status == BluetoothLEAdvertisementWatcherStatus.Aborted) throw new Exception("watcher aborted on start");
                startedAt = now;
                if (nw.Status == BluetoothLEAdvertisementWatcherStatus.Started)
                {
                    failures = 0;
                    retryAt = DateTime.MinValue;
                    LastError = null;
                }
                else
                {
                    // Bluetooth turned off: Start() does not throw, the watcher just sits in Created. Keep it, retry later.
                    failures++;
                    retryAt = now.AddSeconds(Math.Min(60, 2 << Math.Min(failures, 5)));
                    LastError = "watcher " + nw.Status + " after Start (Bluetooth off?)";
                }
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                Discard();
                failures++;
                retryAt = now.AddSeconds(Math.Min(60, 2 << Math.Min(failures, 5)));   // 4, 8 ... 60 s
            }
        }

        void OnStopped(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementWatcherStoppedEventArgs e)
        {
            string why = "watcher stopped by Windows (" + e.Error + ")";
            ThreadPool.QueueUserWorkItem(delegate
            {
                Thread.Sleep(2000);   // let the radio come back
                lock (wlock)
                {
                    if (!wanted || sender != w) return;
                    StartNew(why);   // honours the retry back-off, so Bluetooth off does not spin
                }
            });
        }

        // every ~10 s from a pool thread
        public void Watchdog()
        {
            lock (wlock)
            {
                if (!wanted) return;
                DateTime now = DateTime.UtcNow;
                if (w == null || w.Status != BluetoothLEAdvertisementWatcherStatus.Started)
                {
                    StartNew("watchdog found the watcher " + (w == null ? "missing" : w.Status.ToString()));
                    return;
                }
                double up = (now - startedAt).TotalSeconds;
                if (up < QuietSec) return;
                double sinceAny = Since(lastAnyTicks, now);
                if (sinceAny >= deadLimit && up >= deadLimit)
                {
                    deadLimit = Math.Min(deadLimit * 2, 300);
                    StartNew("no adverts at all for " + (int)Math.Min(sinceAny, up) + " s");
                    return;
                }
                bool connected = false;
                Snapshot s = snap;
                if (s != null) foreach (AppleDev a in s.Apple) if (a.Connected) connected = true;
                double sinceAcc = Since(lastAcceptedTicks, now);
                if (connected && sinceAcc >= quietLimit && up >= quietLimit)
                {
                    quietLimit = Math.Min(quietLimit * 2, 300);
                    StartNew("AirPods connected but no accepted advert for " + (int)Math.Min(sinceAcc, up) + " s");
                }
            }
        }

        static double Since(long ticks, DateTime nowUtc)
        {
            long t = ticks;
            return t == 0 ? double.MaxValue : (nowUtc - new DateTime(t, DateTimeKind.Utc)).TotalSeconds;
        }

        public string Status
        {
            get { lock (wlock) { return w == null ? "none" : w.Status.ToString(); } }
        }

        public string Health()
        {
            DateTime now = DateTime.UtcNow;
            var sb = new StringBuilder();
            // called on the UI thread: never wait long for a Start()/Stop() that is stuck in a radio reset
            if (Monitor.TryEnter(wlock, 250))
            {
                try
                {
                    sb.AppendLine("watcher: " + (w == null ? "none" : w.Status.ToString()) + (wanted ? "" : " (not wanted: no paired Apple device)"));
                    sb.AppendLine("watcher started: " + (startedAt == DateTime.MinValue ? "never" : Age((now - startedAt).TotalSeconds)));
                }
                finally { Monitor.Exit(wlock); }
            }
            else sb.AppendLine("watcher: busy (being rebuilt)");
            sb.AppendLine("watcher recreated: " + Recreates + (LastRecreate != null ? "  (last " + LastRecreate + ")" : ""));
            string err = LastError;
            if (err != null) sb.AppendLine("last error: " + err + "  (failures in a row " + failures + ")");
            sb.AppendLine("last advert (any): " + Age(Since(lastAnyTicks, now)));
            sb.AppendLine("last Apple battery frame: " + Age(Since(lastAppleTicks, now)));
            sb.AppendLine("last accepted frame: " + Age(Since(lastAcceptedTicks, now)));
            lock (gate)
            {
                foreach (var kv in connectedAt)
                    sb.AppendLine(string.Format("model 0x{0:X4} ({1}): last seen connected {2}, reading {3}", kv.Key, Models.Name(kv.Key),
                        Age((now - kv.Value).TotalSeconds), readings.ContainsKey(kv.Key) ? readings[kv.Key].Describe() : "none"));
            }
            return sb.ToString();
        }

        public static string Age(double sec)
        {
            if (sec == double.MaxValue) return "never";
            return ((int)sec) + " s ago";
        }

        void OnReceived(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementReceivedEventArgs e)
        {
            Interlocked.Exchange(ref lastAnyTicks, DateTime.UtcNow.Ticks);
            deadLimit = QuietSec;
            try
            {
                foreach (var m in e.Advertisement.ManufacturerData)
                {
                    if (m.CompanyId != 0x004C || m.Data.Length != 27) continue;
                    byte[] b = new byte[m.Data.Length];
                    DataReader.FromBuffer(m.Data).ReadBytes(b);
                    AppleReading r = AppleReading.Parse(b, e.RawSignalStrengthInDBm);
                    if (r == null) continue;
                    Interlocked.Exchange(ref lastAppleTicks, DateTime.UtcNow.Ticks);
                    Offer(r);
                }
            }
            catch { }
        }

        void Offer(AppleReading r)
        {
            Snapshot s = snap;
            bool paired = false, connected = false;
            if (s != null)
                foreach (AppleDev a in s.Apple)
                    if (a.Pid == r.Pid) { paired = true; if (a.Connected) connected = true; }

            string why;
            lock (gate)
            {
                // a scan taken mid-reconnect can say "not connected": trust a recent connected scan for the grace period
                bool recent = connected || RecentlyConnected(r.Pid, DateTime.UtcNow);
                if (!paired) why = "ignored: no paired device of this model";
                else if (!recent) why = "ignored: not connected to this PC";
                else if (r.Rssi < RssiConnected) why = "ignored: signal too weak (someone else's?)";
                else
                {
                    AppleReading cur;
                    bool have = readings.TryGetValue(r.Pid, out cur);
                    if (have && cur.Hex == r.Hex)
                    {
                        cur.At = r.At;                       // same payload: refresh
                        cur.Rssi = Math.Max(cur.Rssi, r.Rssi);
                        why = "accepted (same)";
                    }
                    else if (have && (r.At - cur.At).TotalSeconds < 15 && r.Rssi < cur.Rssi - 8)
                        why = "ignored: weaker than the current reading";
                    else
                    {
                        readings[r.Pid] = r;
                        why = "accepted";
                    }
                    if (why.StartsWith("accepted"))
                    {
                        Interlocked.Exchange(ref lastAcceptedTicks, DateTime.UtcNow.Ticks);
                        quietLimit = QuietSec;
                    }
                }
                connected = recent;
            }
            var t = Trace;
            if (t != null) t(r, connected, why);
        }

        public Dictionary<int, AppleReading> Copy()
        {
            lock (gate)
            {
                var d = new Dictionary<int, AppleReading>();
                foreach (var kv in readings) d[kv.Key] = kv.Value.Clone();
                return d;
            }
        }
    }

    // ---------------------------------------------------------------- settings, autostart

    class Settings
    {
        public bool Autostart = true, HideFullscreen = true;
        public bool Cast = true;   // cast=off in settings.ini hides the Cast button
        public int CastAudioOffsetMs = 0;   // cast_audio_offset_ms: added to the sound's time stamps in a screen / window cast (negative = sound earlier against the picture)
        public string CastQuality = "quality";   // cast_quality: quality (1080p60, 8 Mbit/s) | balanced (30 fps, 8 Mbit/s) | safe (30 fps, 5 Mbit/s)
        public int CastFps, CastKbps;       // cast_fps / cast_kbps: override the preset's frame rate (15..60) / bit rate (1000..40000); 0 = the preset's
        public bool CastHevc;               // cast_hevc=try: an 8-bit HEVC file is offered to the TV as it is (a refusal falls back to converting)
        public string CastEncoder = "auto"; // cast_encoder: auto | x264 | qsv-hw | qsv-sw | nvenc | amf
        public int CastDelayMs = 200;       // cast_delay_ms: how long the TV holds each frame (its play-out delay and its buffer against Wi-Fi jitter); lower = less delay, less safety. 50..1000
        public bool CastMutePc = true;      // cast_mute_pc=off: the PC keeps playing its own sound during a screen / window cast
        public string CastEngine = "auto";   // cast_engine=stream: never use Chrome's mirroring, always the built-in ffmpeg stream
        // keep awake: the lid-close values saved before it was switched on, restored when it goes off (or on the next start)
        public bool RestorePending;
        public string LidScheme = "";
        public int LidAc = -1, LidDc = -1;
        public List<string> KaSaved = new List<string>();   // ka_saved=SUBGROUP,SETTING,ac,dc : the display / sleep timeouts saved the same way
        public bool KeepAwakeScreen = true;                 // keep_awake_screen=off: let the display turn off (Modern Standby laptops may then sleep anyway)
        public string AccountOrder = "Max,Business,Ultra";   // labels of the Claude account slots, in auto-switch order
        public List<string> Shelf = new List<string>();

        public static string DirOverride;   // the tests
        public static string Dir { get { return DirOverride ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BatteryFloat"); } }
        static string FilePath { get { return Path.Combine(Dir, "settings.ini"); } }

        public static Settings Load()
        {
            try { return File.Exists(FilePath) ? Parse(File.ReadAllLines(FilePath)) : new Settings(); }
            catch { return new Settings(); }
        }

        public static Settings Parse(string[] lines)
        {
            var s = new Settings();
            try
            {
                foreach (string line in lines)
                {
                    int i = line.IndexOf('=');
                    if (i < 0) continue;
                    string k = line.Substring(0, i).Trim(), v = line.Substring(i + 1).Trim();
                    int n;
                    if (k == "autostart") s.Autostart = v != "0";
                    else if (k == "hidefullscreen") s.HideFullscreen = v != "0";
                    else if (k == "cast") s.Cast = !(v == "off" || v == "0" || v == "false" || v == "no");
                    else if (k == "cast_audio_offset_ms" && int.TryParse(v, out n)) s.CastAudioOffsetMs = Math.Max(-1000, Math.Min(1000, n));
                    else if (k == "cast_quality") s.CastQuality = v == "balanced" || v == "safe" ? v : "quality";
                    else if (k == "cast_fps" && int.TryParse(v, out n)) s.CastFps = n <= 0 ? 0 : Math.Max(15, Math.Min(60, n));
                    else if (k == "cast_kbps" && int.TryParse(v, out n)) s.CastKbps = n <= 0 ? 0 : Math.Max(1000, Math.Min(40000, n));
                    else if (k == "cast_hevc") s.CastHevc = v == "try" || v == "on" || v == "1";
                    else if (k == "cast_encoder") s.CastEncoder = v == "x264" || v == "qsv-hw" || v == "qsv-sw" || v == "nvenc" || v == "amf" ? v : "auto";
                    else if (k == "cast_delay_ms" && int.TryParse(v, out n)) s.CastDelayMs = Math.Max(50, Math.Min(1000, n));
                    else if (k == "cast_mute_pc") s.CastMutePc = !(v == "off" || v == "0" || v == "false" || v == "no");
                    else if (k == "cast_engine") s.CastEngine = v == "stream" || v == "ffmpeg" ? "stream" : v == "chrome" ? "chrome" : v == "mirror" ? "mirror" : "auto";
                    else if (k == "restore_pending") s.RestorePending = v == "1";
                    else if (k == "lid_scheme") s.LidScheme = v;
                    else if (k == "ka_saved" && v.Split(',').Length >= 4) s.KaSaved.Add(v);
                    else if (k == "keep_awake_screen") s.KeepAwakeScreen = !(v == "off" || v == "0" || v == "false" || v == "no");
                    else if (k == "lid_ac" && int.TryParse(v, out n)) s.LidAc = n;
                    else if (k == "lid_dc" && int.TryParse(v, out n)) s.LidDc = n;
                    else if (k == "account_order" && v.Length > 0) s.AccountOrder = v;
                    else if (k == "shelf" && v.Length > 0) s.Shelf.Add(v);
                }
            }
            catch { }
            return s;
        }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(Dir);
                var sb = new StringBuilder();
                sb.Append("autostart=").Append(Autostart ? 1 : 0).Append("\r\n");
                sb.Append("hidefullscreen=").Append(HideFullscreen ? 1 : 0).Append("\r\n");
                sb.Append("cast=").Append(Cast ? "on" : "off").Append("\r\n");
                sb.Append("restore_pending=").Append(RestorePending ? 1 : 0).Append("\r\n");
                sb.Append("lid_scheme=").Append(LidScheme).Append("\r\n");
                sb.Append("lid_ac=").Append(LidAc).Append("\r\n");
                sb.Append("lid_dc=").Append(LidDc).Append("\r\n");
                foreach (string ks in KaSaved) sb.Append("ka_saved=").Append(ks).Append("\r\n");
                if (!KeepAwakeScreen) sb.Append("keep_awake_screen=off\r\n");
                sb.Append("account_order=").Append(AccountOrder).Append("\r\n");
                // the cast keys are written only when they differ from the default, so a hand-edited value survives the widget saving the file
                if (CastEngine != "auto") sb.Append("cast_engine=").Append(CastEngine).Append("\r\n");
                if (!CastMutePc) sb.Append("cast_mute_pc=off\r\n");
                if (CastAudioOffsetMs != 0) sb.Append("cast_audio_offset_ms=").Append(CastAudioOffsetMs).Append("\r\n");
                if (CastQuality != "quality") sb.Append("cast_quality=").Append(CastQuality).Append("\r\n");
                if (CastFps != 0) sb.Append("cast_fps=").Append(CastFps).Append("\r\n");
                if (CastKbps != 0) sb.Append("cast_kbps=").Append(CastKbps).Append("\r\n");
                if (CastHevc) sb.Append("cast_hevc=try\r\n");
                if (CastEncoder != "auto") sb.Append("cast_encoder=").Append(CastEncoder).Append("\r\n");
                if (CastDelayMs != 200) sb.Append("cast_delay_ms=").Append(CastDelayMs).Append("\r\n");
                foreach (string f in Shelf) sb.Append("shelf=").Append(f).Append("\r\n");
                File.WriteAllText(Path.Combine(Dir, "settings.ini.tmp"), sb.ToString());
                if (File.Exists(FilePath)) File.Replace(Path.Combine(Dir, "settings.ini.tmp"), FilePath, null, true);
                else File.Move(Path.Combine(Dir, "settings.ini.tmp"), FilePath);
            }
            catch { }
        }
    }

    static class AutoStart
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string ValueName = "BatteryFloat";

        public static void Set(bool on)
        {
            using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (on) k.SetValue(ValueName, "\"" + Application.ExecutablePath + "\"");
                else k.DeleteValue(ValueName, false);
            }
        }
    }

    // ---------------------------------------------------------------- hidden child processes

    static class Proc
    {
        // runs exe hidden (no console window), returns the exit code (-1 = could not start or timed out)
        public static int Run(string exe, string args, int timeoutMs, out string stdout, out string stderr)
        {
            stdout = ""; stderr = "";
            try
            {
                var psi = new ProcessStartInfo(exe, args);
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.WindowStyle = ProcessWindowStyle.Hidden;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                var o = new StringBuilder();
                var e = new StringBuilder();
                using (Process p = new Process())
                {
                    p.StartInfo = psi;
                    p.OutputDataReceived += delegate (object x, DataReceivedEventArgs a) { if (a.Data != null) lock (o) o.AppendLine(a.Data); };
                    p.ErrorDataReceived += delegate (object x, DataReceivedEventArgs a) { if (a.Data != null) lock (e) e.AppendLine(a.Data); };
                    p.Start();
                    p.BeginOutputReadLine();
                    p.BeginErrorReadLine();
                    if (!p.WaitForExit(timeoutMs))
                    {
                        try { p.Kill(); } catch { }
                        stderr = "timed out";
                        return -1;
                    }
                    p.WaitForExit();   // flushes the async readers
                    lock (o) stdout = o.ToString();
                    lock (e) stderr = e.ToString();
                    return p.ExitCode;
                }
            }
            catch (Exception ex) { stderr = ex.Message; return -1; }
        }
    }

    // ---------------------------------------------------------------- keep awake (lid closed keeps running)

    // ON: saves the current lid-close action (AC and DC) to settings.ini with restore_pending=1, sets both to
    // "Do nothing" and asks Windows to keep the system running. OFF (or the next start after a crash): puts the
    // saved values back. LIDACTION is a hidden setting, so it is read with powercfg /qh.
    static class KeepAwake
    {
        const uint ES_CONTINUOUS = 0x80000000, ES_SYSTEM_REQUIRED = 0x1, ES_DISPLAY_REQUIRED = 0x2;
        const string Lid = " SUB_BUTTONS LIDACTION";
        public static string Last = "";   // last result, for live-status

        // What it changes in the active power plan, besides the lid action. This laptop (Core Ultra, Modern Standby) went to standby with
        // "Reason: Idle Timeout" while keep awake was on: SetThreadExecutionState(SYSTEM_REQUIRED) alone does not stop Modern Standby, which
        // starts when the DISPLAY goes off. So with the screen kept on (the default) the display timeouts go to "never" too, the screen is
        // requested (ES_DISPLAY_REQUIRED + PowerRequestDisplayRequired) and the sleep timeouts go to "never". All saved before and put back.
        static readonly string[][] Extra = {
            new[] { "SUB_VIDEO", "VIDEOIDLE" },        // turn off the display after
            new[] { "SUB_VIDEO", "VIDEOCONLOCK" },     // console lock display off timeout
            new[] { "SUB_SLEEP", "STANDBYIDLE" },      // sleep after
            new[] { "SUB_SLEEP", "HIBERNATEIDLE" },    // hibernate after
        };
        static bool ScreenSetting(string name) { return name == "VIDEOIDLE" || name == "VIDEOCONLOCK"; }

        // tests replace powercfg with a made-up power plan
        public static Func<string, string> FakePowercfg;
        static int Pc(string args, out string o, out string e)
        {
            if (FakePowercfg != null) { o = FakePowercfg(args); e = ""; return o != null && o.StartsWith("ERR") ? 1 : 0; }
            return Proc.Run("powercfg.exe", args, 15000, out o, out e);
        }

        static bool QueryOne(string sub, string name, out string scheme, out int ac, out int dc)
        {
            scheme = ""; ac = dc = -1;
            string o, e;
            Pc("/qh SCHEME_CURRENT " + sub + " " + name, out o, out e);
            Match g = Regex.Match(o, @"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}");
            // the last two 0x........ values are the current AC and DC index (works in any display language)
            MatchCollection v = Regex.Matches(o, @"0x([0-9a-fA-F]{8})");
            if (!g.Success || v.Count < 2) return false;
            scheme = g.Value;
            ac = unchecked((int)Convert.ToUInt32(v[v.Count - 2].Groups[1].Value, 16));
            dc = unchecked((int)Convert.ToUInt32(v[v.Count - 1].Groups[1].Value, 16));
            return true;
        }

        public static bool Query(out string scheme, out int ac, out int dc) { return QueryOne("SUB_BUTTONS", "LIDACTION", out scheme, out ac, out dc); }

        static bool SetOne(string scheme, string sub, string name, int ac, int dc, out string err)
        {
            string o, e;
            err = null;
            if (Pc("/setacvalueindex " + scheme + " " + sub + " " + name + " " + unchecked((uint)ac), out o, out e) != 0) err = name + " ac: " + (e + o).Trim();
            if (Pc("/setdcvalueindex " + scheme + " " + sub + " " + name + " " + unchecked((uint)dc), out o, out e) != 0) err = name + " dc: " + (e + o).Trim();
            return err == null;
        }

        static void Activate() { string o, e; Pc("/setactive SCHEME_CURRENT", out o, out e); }

        // one request object for the life of ON: system + execution (+ display) required (PowerCreateRequest, Windows 8 and later)
        [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr PowerCreateRequest(IntPtr context);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool PowerSetRequest(IntPtr req, int type);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool PowerClearRequest(IntPtr req, int type);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
        static IntPtr request; static bool requestDisplay;

        static string StartRequest(bool display)
        {
            StopRequest();
            IntPtr ctx = IntPtr.Zero, str = IntPtr.Zero;
            try
            {
                ctx = Marshal.AllocHGlobal(32);
                for (int i = 0; i < 32; i++) Marshal.WriteByte(ctx, i, 0);
                str = Marshal.StringToHGlobalUni("Battery Float: Keep awake is on");
                Marshal.WriteInt32(ctx, 0, 0);            // POWER_REQUEST_CONTEXT_VERSION
                Marshal.WriteInt32(ctx, 4, 1);            // POWER_REQUEST_CONTEXT_SIMPLE_STRING
                Marshal.WriteIntPtr(ctx, 8, str);
                IntPtr h = PowerCreateRequest(ctx);
                if (h == IntPtr.Zero || h == (IntPtr)(-1)) return "PowerCreateRequest failed (" + Marshal.GetLastWin32Error() + ")";
                request = h; requestDisplay = display;
                bool ok = PowerSetRequest(h, 1) & PowerSetRequest(h, 3);     // PowerRequestSystemRequired, PowerRequestExecutionRequired
                if (display) ok &= PowerSetRequest(h, 0);                    // PowerRequestDisplayRequired
                return ok ? null : "PowerSetRequest failed (" + Marshal.GetLastWin32Error() + ")";
            }
            catch (Exception ex) { return ex.Message; }
            finally { if (ctx != IntPtr.Zero) Marshal.FreeHGlobal(ctx); if (str != IntPtr.Zero) Marshal.FreeHGlobal(str); }
        }

        static void StopRequest()
        {
            IntPtr h = request; request = IntPtr.Zero;
            if (h == IntPtr.Zero) return;
            try { PowerClearRequest(h, 0); PowerClearRequest(h, 1); PowerClearRequest(h, 3); CloseHandle(h); } catch { }
        }

        public static bool RequestHeld { get { return request != IntPtr.Zero; } }

        // call on the UI thread: the execution state belongs to the calling thread
        public static bool On(Settings cfg)
        {
            if (!cfg.RestorePending)
            {
                string scheme; int ac, dc;
                if (!Query(out scheme, out ac, out dc)) { Last = "could not read the lid action"; return false; }
                cfg.LidScheme = scheme; cfg.LidAc = ac; cfg.LidDc = dc;
                cfg.KaSaved.Clear();
                foreach (string[] x in Extra)
                {
                    string sc; int a, d;
                    if (QueryOne(x[0], x[1], out sc, out a, out d)) cfg.KaSaved.Add(x[0] + "," + x[1] + "," + a + "," + d);
                }
                cfg.RestorePending = true;
                cfg.Save();   // saved before anything changes, so a crash can always restore
            }
            string err;
            if (!SetOne("SCHEME_CURRENT", "SUB_BUTTONS", "LIDACTION", 0, 0, out err)) { Last = "ON failed: " + err; Restore(cfg); return false; }
            var notes = new List<string>();
            foreach (string s in cfg.KaSaved)
            {
                string[] f = s.Split(',');
                if (f.Length < 4) continue;
                if (!cfg.KeepAwakeScreen && ScreenSetting(f[1])) continue;   // the screen may turn off: its timeouts stay as they are
                string e2;
                if (!SetOne("SCHEME_CURRENT", f[0], f[1], 0, 0, out e2)) notes.Add(e2);
            }
            Activate();
            uint es = ES_CONTINUOUS | ES_SYSTEM_REQUIRED | (cfg.KeepAwakeScreen ? ES_DISPLAY_REQUIRED : 0);
            Native.SetThreadExecutionState(es);
            string rq = StartRequest(cfg.KeepAwakeScreen);
            if (rq != null) notes.Add(rq);
            OnSince = DateTime.Now;
            PowerWatch.Start(cfg.KeepAwakeScreen);
            Last = string.Format("ON (saved lid AC {0} DC {1}, now 0 / 0; screen {2}; {3} plan timeouts set to never; request {4})", cfg.LidAc, cfg.LidDc,
                cfg.KeepAwakeScreen ? "stays on" : "may turn off", cfg.KaSaved.Count - (cfg.KeepAwakeScreen ? 0 : cfg.KaSaved.Count(x => ScreenSetting(x.Split(',')[1]))), RequestHeld ? "held" : "NOT held")
                + (notes.Count > 0 ? "; problems: " + string.Join(" / ", notes.ToArray()) : "");
            return true;
        }

        public static DateTime OnSince = DateTime.MinValue;

        public static void Restore(Settings cfg)
        {
            Native.SetThreadExecutionState(ES_CONTINUOUS);
            StopRequest();
            PowerWatch.Stop();
            OnSince = DateTime.MinValue;
            if (!cfg.RestorePending) return;
            string err = null;
            string scheme = string.IsNullOrEmpty(cfg.LidScheme) ? "SCHEME_CURRENT" : cfg.LidScheme;
            if (cfg.LidAc >= 0 && cfg.LidDc >= 0)
                if (!SetOne(scheme, "SUB_BUTTONS", "LIDACTION", cfg.LidAc, cfg.LidDc, out err)) { Last = "restore failed: " + err; return; }
            foreach (string s in cfg.KaSaved)
            {
                string[] f = s.Split(',');
                int a, d;
                if (f.Length < 4 || !int.TryParse(f[2], out a) || !int.TryParse(f[3], out d)) continue;
                string e2;
                if (!SetOne(scheme, f[0], f[1], a, d, out e2)) { Last = "restore failed: " + e2; return; }
            }
            Activate();
            Last = string.Format("OFF (lid restored to AC {0} DC {1}, {2} timeouts restored)", cfg.LidAc, cfg.LidDc, cfg.KaSaved.Count);
            cfg.KaSaved.Clear();
            cfg.RestorePending = false;
            cfg.Save();
        }

        // the diagnostics lines (live-status.txt, the log file, the hint under the bar)
        public static string Summary()
        {
            var sb = new StringBuilder();
            if (OnSince != DateTime.MinValue) sb.Append("on since " + OnSince.ToString("HH:mm") + ", request " + (RequestHeld ? "held" : "NOT held"));
            lock (Events) foreach (string e in Events.Skip(Math.Max(0, Events.Count - 6))) sb.Append("; " + e);
            return sb.ToString();
        }
        public static readonly List<string> Events = new List<string>();
        public static string LastStandby = "";     // "13:15" when Windows suspended / the app did not run although keep awake was on
        public static void Note(string what)
        {
            string line = DateTime.Now.ToString("HH:mm:ss") + " " + what;
            lock (Events) { Events.Add(line); if (Events.Count > 60) Events.RemoveAt(0); }
            try
            {
                string path = Path.Combine(Settings.Dir, "keepawake-log.txt");
                Directory.CreateDirectory(Settings.Dir);
                if (File.Exists(path) && new FileInfo(path).Length > 100000) File.Delete(path);
                File.AppendAllText(path, DateTime.Now.ToString("yyyy-MM-dd ") + line + Environment.NewLine, new UTF8Encoding(false));
            }
            catch { }
        }
    }

    // Power broadcasts while keep awake is ON, as proof of what Windows did anyway: suspend / resume (PBT_APM*), the display going off / on and the
    // modern-standby low-power epoch (power setting notifications), and a clock gap (this app was not running for a while: the PC slept).
    // A request cannot stop an explicit sleep (SetSuspendState, the power button, the lid when its action is Sleep): those show here as well.
    sealed class PowerWatch : NativeWindow
    {
        [DllImport("user32.dll")] static extern IntPtr RegisterSuspendResumeNotification(IntPtr h, int flags);
        [DllImport("user32.dll")] static extern bool UnregisterSuspendResumeNotification(IntPtr h);
        [DllImport("user32.dll")] static extern IntPtr RegisterPowerSettingNotification(IntPtr h, ref Guid g, int flags);
        [DllImport("user32.dll")] static extern bool UnregisterPowerSettingNotification(IntPtr h);
        static readonly Guid DisplayState = new Guid("6fe69556-704a-47a0-8f24-c28d936fda47"), LowPowerEpoch = new Guid("4faab71a-92e5-4726-b531-224559672d19");
        static PowerWatch inst;
        IntPtr hSr, hDisp, hEpoch;
        System.Windows.Forms.Timer beat;
        DateTime lastBeat = DateTime.Now;
        bool screenOn;

        public static void Start(bool screen)
        {
            Stop();
            try { inst = new PowerWatch(); inst.Begin(screen); } catch (Exception e) { KeepAwake.Note("power watch not started: " + e.Message); inst = null; }
        }
        public static void Stop() { PowerWatch p = inst; inst = null; if (p != null) try { p.End(); } catch { } }

        void Begin(bool screen)
        {
            screenOn = screen;
            CreateHandle(new CreateParams());
            hSr = RegisterSuspendResumeNotification(Handle, 0);
            Guid g1 = DisplayState, g2 = LowPowerEpoch;
            hDisp = RegisterPowerSettingNotification(Handle, ref g1, 0);
            hEpoch = RegisterPowerSettingNotification(Handle, ref g2, 0);
            beat = new System.Windows.Forms.Timer(); beat.Interval = 5000;
            beat.Tick += delegate { Beat(); };
            beat.Start();
            KeepAwake.Note("keep awake ON (screen " + (screen ? "kept on" : "may turn off") + "); watching suspend / resume, display state and the clock");
        }

        void End()
        {
            if (beat != null) { beat.Stop(); beat.Dispose(); beat = null; }
            try { if (hSr != IntPtr.Zero) UnregisterSuspendResumeNotification(hSr); } catch { }
            try { if (hDisp != IntPtr.Zero) UnregisterPowerSettingNotification(hDisp); } catch { }
            try { if (hEpoch != IntPtr.Zero) UnregisterPowerSettingNotification(hEpoch); } catch { }
            hSr = hDisp = hEpoch = IntPtr.Zero;
            if (Handle != IntPtr.Zero) DestroyHandle();
            KeepAwake.Note("keep awake OFF");
        }

        // a timer that fires every 5 s does not fire while the PC sleeps: a long gap is the sleep, with its start and end
        void Beat()
        {
            DateTime now = DateTime.Now;
            double gap = (now - lastBeat).TotalSeconds;
            if (gap > 45) { KeepAwake.LastStandby = lastBeat.ToString("HH:mm"); KeepAwake.Note("NOT RUNNING from " + lastBeat.ToString("HH:mm:ss") + " to " + now.ToString("HH:mm:ss") + " (" + (int)(gap / 60) + " min): the PC slept although keep awake was on"); }
            lastBeat = now;
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x218)   // WM_POWERBROADCAST
            {
                int w = (int)m.WParam;
                try
                {
                    if (w == 4) { KeepAwake.LastStandby = DateTime.Now.ToString("HH:mm"); KeepAwake.Note("SUSPEND (PBT_APMSUSPEND): the system is going to sleep although keep awake is on"); }
                    else if (w == 7) KeepAwake.Note("resume (PBT_APMRESUMESUSPEND)");
                    else if (w == 0x12) KeepAwake.Note("resume automatic (PBT_APMRESUMEAUTOMATIC)");
                    else if (w == 0x8013)
                    {
                        Guid g = (Guid)Marshal.PtrToStructure(m.LParam, typeof(Guid));
                        int n = Marshal.ReadInt32(m.LParam, 16);
                        int v = n >= 4 ? Marshal.ReadInt32(m.LParam, 20) : (n >= 1 ? Marshal.ReadByte(m.LParam, 20) : -1);
                        if (g == DisplayState) KeepAwake.Note("display " + (v == 0 ? "OFF" : v == 1 ? "on" : v == 2 ? "dimmed" : "state " + v) + (v == 0 && screenOn ? " (the screen was supposed to stay on)" : ""));
                        else if (g == LowPowerEpoch) KeepAwake.Note("modern standby low-power epoch " + (v == 1 ? "ENTERED" : v == 0 ? "left" : "value " + v));
                    }
                }
                catch { }
            }
            base.WndProc(ref m);
        }
    }

    // ---------------------------------------------------------------- JSON splicing (keeps every other byte of a file as it was)

    static class Json
    {
        static int SkipWs(string t, int i) { while (i < t.Length && char.IsWhiteSpace(t[i])) i++; return i; }

        static int SkipString(string t, int i)   // t[i] == '"'; returns the index after the closing quote
        {
            i++;
            while (i < t.Length)
            {
                char c = t[i];
                if (c == '\\') i += 2;
                else if (c == '"') return i + 1;
                else i++;
            }
            return -1;
        }

        static int SkipValue(string t, int i)
        {
            if (i >= t.Length) return -1;
            char c = t[i];
            if (c == '"') return SkipString(t, i);
            if (c == '{' || c == '[')
            {
                int depth = 0;
                while (i < t.Length)
                {
                    c = t[i];
                    if (c == '"') { i = SkipString(t, i); if (i < 0) return -1; continue; }
                    if (c == '{' || c == '[') depth++;
                    else if (c == '}' || c == ']') { depth--; if (depth == 0) return i + 1; }
                    i++;
                }
                return -1;
            }
            while (i < t.Length && ",}] \t\r\n".IndexOf(t[i]) < 0) i++;
            return i;
        }

        // span of the value of a top-level key
        public static bool Find(string t, string key, out int vs, out int ve)
        {
            vs = ve = -1;
            if (t == null) return false;
            int i = SkipWs(t, 0);
            if (i < t.Length && t[i] == '﻿') i = SkipWs(t, i + 1);
            if (i >= t.Length || t[i] != '{') return false;
            i++;
            while (true)
            {
                i = SkipWs(t, i);
                if (i >= t.Length || t[i] == '}') return false;
                if (t[i] == ',') { i++; continue; }
                if (t[i] != '"') return false;
                int ke = SkipString(t, i);
                if (ke < 0) return false;
                string k = t.Substring(i + 1, ke - i - 2);
                i = SkipWs(t, ke);
                if (i >= t.Length || t[i] != ':') return false;
                i = SkipWs(t, i + 1);
                int e = SkipValue(t, i);
                if (e < 0) return false;
                if (k == key) { vs = i; ve = e; return true; }
                i = e;
            }
        }

        public static string Get(string t, string key)
        {
            int a, b;
            return Find(t, key, out a, out b) ? t.Substring(a, b - a) : null;
        }

        // replaces the value of a top-level key; null when the key is not there
        public static string Set(string t, string key, string value)
        {
            int a, b;
            if (!Find(t, key, out a, out b)) return null;
            return t.Substring(0, a) + value + t.Substring(b);
        }

        public static Dictionary<string, object> Parse(string json)
        {
            if (string.IsNullOrEmpty(json)) return null;
            try
            {
                var js = new JavaScriptSerializer();
                js.MaxJsonLength = int.MaxValue;
                return js.DeserializeObject(json) as Dictionary<string, object>;
            }
            catch { return null; }
        }

        public static string Write(object o)
        {
            var js = new JavaScriptSerializer();
            js.MaxJsonLength = int.MaxValue;
            return js.Serialize(o);
        }

        public static string Str(Dictionary<string, object> d, string k)
        {
            object v;
            if (d == null || !d.TryGetValue(k, out v) || v == null) return null;
            return v as string ?? Convert.ToString(v, CultureInfo.InvariantCulture);
        }

        public static long Long(Dictionary<string, object> d, string k)
        {
            object v;
            if (d == null || !d.TryGetValue(k, out v) || v == null) return 0;
            try { return Convert.ToInt64(v, CultureInfo.InvariantCulture); } catch { return 0; }
        }

        public static double Num(Dictionary<string, object> d, string k, double def)
        {
            object v;
            if (d == null || !d.TryGetValue(k, out v) || v == null) return def;
            try { return Convert.ToDouble(v, CultureInfo.InvariantCulture); } catch { return def; }
        }
    }

    // ---------------------------------------------------------------- Taildrop (Tailscale file sending)

    class Target { public string Name, Label, Os, Detail; public bool Online; }

    static class Taildrop
    {
        public static string Exe { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Tailscale", "tailscale.exe"); } }

        // `tailscale file cp --targets` prints "ip<TAB>name[<TAB>offline; last seen ...]"; the OS column of
        // `tailscale status` turns each into "PC" or "Phone"
        public static List<Target> List(out string err)
        {
            var list = new List<Target>();
            err = null;
            if (!File.Exists(Exe)) { err = "Tailscale is not installed"; return list; }
            string o, e;
            int code = Proc.Run(Exe, "file cp --targets", 15000, out o, out e);
            if (code != 0) { err = (e + o).Trim(); if (err.Length == 0) err = "tailscale exit " + code; return list; }
            foreach (string raw in o.Split('\n'))
            {
                string line = raw.TrimEnd('\r');
                string[] p = line.Split('\t');
                if (p.Length < 2 || p[1].Trim().Length == 0) continue;
                var t = new Target();
                t.Name = p[1].Trim();
                t.Detail = p.Length > 2 ? p[2].Trim() : "";
                t.Online = t.Detail.IndexOf("offline", StringComparison.OrdinalIgnoreCase) < 0;
                list.Add(t);
            }
            string so, se;
            if (Proc.Run(Exe, "status", 15000, out so, out se) >= 0)
                foreach (string raw in so.Split('\n'))
                {
                    string[] p = raw.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                    if (p.Length < 4) continue;
                    foreach (Target t in list) if (t.Name == p[1]) t.Os = p[3];
                }
            foreach (Target t in list)
            {
                string os = (t.Os ?? "").ToLowerInvariant();
                t.Label = os == "android" || os == "ios" ? "Phone" : "PC";
            }
            foreach (Target t in list)   // two of a kind: use the device names
                if (list.Count(x => x.Label == t.Label) > 1)
                    foreach (Target u in list.Where(x => x.Label == t.Label).ToList()) u.Label = u.Name;
            return list;
        }

        public static bool Send(string file, string target, out string err)
        {
            string o, e;
            int code = Proc.Run(Exe, "file cp \"" + file + "\" " + target + ":", 3600000, out o, out e);
            err = code == 0 ? null : ((e + o).Trim().Length > 0 ? (e + o).Trim() : "exit " + code);
            return code == 0;
        }
    }

    // ---------------------------------------------------------------- Claude account slots (terminal Claude Code login)

    // The terminal login lives in ~/.claude/.credentials.json (key claudeAiOauth) plus "oauthAccount" in ~/.claude.json.
    // A slot is a copy of both objects (raw JSON text), encrypted with DPAPI (current user) under
    // %LOCALAPPDATA%\BatteryFloat\accounts. Switching writes the outgoing login back to its slot first (refresh tokens
    // rotate), then splices the target's objects into the two files. No token is ever written to a log.
    class Slot
    {
        public string File, Label, Email, OrgName, Acct, Org, Cred, Account;
        public double U5 = -1, U7 = -1;
        public DateTime R5 = DateTime.MinValue, R7 = DateTime.MinValue, UsageAt = DateTime.MinValue;
        public string State = "";   // "" = numbers are good; otherwise shown instead of them ("sign in again", ...)
        public string Note = "";    // transient problem (offline, waiting for Claude), numbers kept
        public bool Same(string acct, string org) { return Acct == acct && Org == org; }
    }

    class LiveLogin
    {
        public string CredText, ConfText, Cred, Account, Acct, Org;
        public bool CredBom, ConfBom, Consistent, CredNamed;
    }

    static class Accounts
    {
        public static readonly object Lock = new object();
        const string TokenUrl = "https://platform.claude.com/v1/oauth/token";     // Claude Code's own refresh endpoint
        const string UsageUrl = "https://api.anthropic.com/api/oauth/usage";
        const string ClientId = "9d1c250a-e61b-44d9-88ed-5944d1962f5e";           // Claude Code's OAuth client id
        const string DefaultScopes = "user:profile user:inference user:sessions:claude_code user:mcp_servers user:file_upload";
        static readonly byte[] Entropy = Encoding.UTF8.GetBytes("BatteryCode.ClaudeSlot.1");

        public static List<Slot> All = new List<Slot>();
        public static string LiveAcct, LiveOrg, LastError = "", Order = "Max,Business,Ultra";
        static bool loaded, backedUp;

        static string homeOverride, dirOverride;   // --test-guard only
        static string Home { get { return homeOverride ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile); } }
        public static string CredPath { get { return Path.Combine(Home, ".claude", ".credentials.json"); } }
        public static string ConfPath { get { return Path.Combine(Home, ".claude.json"); } }
        static string Dir { get { return dirOverride ?? Path.Combine(Settings.Dir, "accounts"); } }

        public static void UseTestFolder(string tmp)
        {
            lock (Lock)
            {
                homeOverride = tmp; dirOverride = Path.Combine(tmp, "slots");
                All = new List<Slot>(); loaded = false; backedUp = false; LiveAcct = LiveOrg = null;
            }
        }

        public static void StopGuard() { Interlocked.Increment(ref guardGen); }

        public static bool IsLive(Slot s) { return s != null && LiveAcct != null && s.Same(LiveAcct, LiveOrg); }

        public static List<Slot> Snapshot() { lock (Lock) return new List<Slot>(All); }

        // ---- files

        static string ReadText(string path, out bool bom)
        {
            byte[] b;
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                b = new byte[fs.Length];
                int n = 0;
                while (n < b.Length) { int r = fs.Read(b, n, b.Length - n); if (r <= 0) break; n += r; }
            }
            bom = b.Length >= 3 && b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF;
            return bom ? Encoding.UTF8.GetString(b, 3, b.Length - 3) : Encoding.UTF8.GetString(b);
        }

        static void WriteText(string path, string text, bool bom)
        {
            byte[] body = Encoding.UTF8.GetBytes(text);
            byte[] b = body;
            if (bom) { b = new byte[body.Length + 3]; b[0] = 0xEF; b[1] = 0xBB; b[2] = 0xBF; System.Buffer.BlockCopy(body, 0, b, 3, body.Length); }
            string tmp = path + ".bc-tmp";
            File.WriteAllBytes(tmp, b);
            try { File.Replace(tmp, path, null, true); }
            catch { File.Copy(tmp, path, true); try { File.Delete(tmp); } catch { } }
            try { File.SetLastWriteTimeUtc(path, DateTime.UtcNow); } catch { }   // running sessions re-read on an mtime change
        }

        public static LiveLogin ReadLive()
        {
            try
            {
                var l = new LiveLogin();
                l.CredText = ReadText(CredPath, out l.CredBom);
                l.ConfText = ReadText(ConfPath, out l.ConfBom);
                l.Cred = Json.Get(l.CredText, "claudeAiOauth");
                l.Account = Json.Get(l.ConfText, "oauthAccount");
                if (l.Cred == null) return null;
                var c = Json.Parse(l.Cred);
                var a = Json.Parse(l.Account);
                string ca = Json.Str(c, "accountUuid"), co = Json.Str(c, "organizationUuid");
                string aa = Json.Str(a, "accountUuid"), ao = Json.Str(a, "organizationUuid");
                l.CredNamed = ca != null && co != null;   // the token object names its own account
                l.Acct = ca ?? aa;
                l.Org = co ?? ao;
                // mid-login the two files can disagree for a moment: only capture when they match
                l.Consistent = l.Acct != null && l.Org != null && a != null && aa == l.Acct && ao == l.Org;
                return l;
            }
            catch (Exception ex) { LastError = "read login: " + ex.GetType().Name; return null; }
        }

        // ---- slots on disk

        static void EnsureLoaded()
        {
            if (loaded) return;
            loaded = true;
            try
            {
                if (!Directory.Exists(Dir)) return;
                foreach (string f in Directory.GetFiles(Dir, "*.bin"))
                {
                    try
                    {
                        byte[] plain = ProtectedData.Unprotect(File.ReadAllBytes(f), Entropy, DataProtectionScope.CurrentUser);
                        var d = Json.Parse(Encoding.UTF8.GetString(plain));
                        if (d == null) continue;
                        var s = new Slot();
                        s.File = f;
                        s.Acct = Json.Str(d, "acct"); s.Org = Json.Str(d, "org");
                        s.Cred = Json.Str(d, "cred"); s.Account = Json.Str(d, "account");
                        Describe(s);
                        if (s.Acct != null && s.Cred != null) All.Add(s);
                    }
                    catch (Exception ex) { LastError = "slot " + Path.GetFileName(f) + ": " + ex.GetType().Name; }
                }
                Sort();
                SeedFromCache();
            }
            catch { }
        }

        static void SeedFromCache()
        {
            if (homeOverride != null || !File.Exists(CachePath)) return;
            foreach (string line in File.ReadAllLines(CachePath))
            {
                string[] p = line.Split('\t');
                if (p.Length < 11 || p[8].Length > 0 || p[10].Length == 0) continue;
                Slot s = All.FirstOrDefault(x => x.Label == p[0] && x.Email == p[1]);
                if (s == null) continue;
                double d; DateTime t;
                if (double.TryParse(p[4], NumberStyles.Float, CultureInfo.InvariantCulture, out d)) s.U5 = d;
                if (double.TryParse(p[5], NumberStyles.Float, CultureInfo.InvariantCulture, out d)) s.U7 = d;
                if (DateTime.TryParse(p[6], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out t)) s.R5 = t.ToLocalTime();
                if (DateTime.TryParse(p[7], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out t)) s.R7 = t.ToLocalTime();
                if (DateTime.TryParse(p[10], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out t)) s.UsageAt = t.ToLocalTime();
            }
        }

        static void SaveSlot(Slot s)
        {
            Directory.CreateDirectory(Dir);
            var d = new Dictionary<string, object>();
            d["acct"] = s.Acct; d["org"] = s.Org; d["label"] = s.Label; d["email"] = s.Email;
            d["cred"] = s.Cred; d["account"] = s.Account;
            d["saved"] = DateTime.UtcNow.ToString("o");
            byte[] enc = ProtectedData.Protect(Encoding.UTF8.GetBytes(Json.Write(d)), Entropy, DataProtectionScope.CurrentUser);
            string tmp = s.File + ".tmp";
            File.WriteAllBytes(tmp, enc);
            if (File.Exists(s.File)) File.Replace(tmp, s.File, null, true);
            else File.Move(tmp, s.File);
        }

        static void Describe(Slot s)
        {
            var a = Json.Parse(s.Account);
            var c = Json.Parse(s.Cred);
            s.Email = Json.Str(a, "emailAddress") ?? "";
            s.OrgName = Json.Str(a, "organizationName") ?? "";
            string orgType = (Json.Str(a, "organizationType") ?? "").ToLowerInvariant();
            string plan = Json.Str(a, "planDisplayName") ?? "";
            string sub = Json.Str(c, "subscriptionType") ?? "";
            if (orgType.Contains("team") || orgType.Contains("enterprise") || orgType.Contains("business")) s.Label = "Business";
            else if (plan.Length > 0) s.Label = plan;
            else if (sub.Length > 0) s.Label = char.ToUpperInvariant(sub[0]) + sub.Substring(1);
            else s.Label = "Claude";
        }

        static int Rank(Slot s)
        {
            string[] order = Order.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < order.Length; i++)
                if (s.Label != null && s.Label.StartsWith(order[i].Trim(), StringComparison.OrdinalIgnoreCase)) return i;
            return order.Length;
        }

        static void Sort()
        {
            All = All.OrderBy(x => Rank(x)).ThenBy(x => x.Label).ThenBy(x => x.Email).ToList();
        }

        static string Short(string id) { id = id ?? "x"; id = Regex.Replace(id, "[^0-9A-Za-z]", ""); return id.Length > 8 ? id.Substring(0, 8) : id; }

        // copies the live login into its slot (a new slot when no slot has this account + org). Caller holds Lock.
        // The token object is saved whenever the token file names its own account, even while ~/.claude.json is being
        // rewritten by a running session; the account object only when both files agree.
        static bool Capture(LiveLogin l)
        {
            if (l == null || l.Cred == null || l.Acct == null || l.Org == null) return false;
            if (!l.CredNamed && !l.Consistent) return false;
            Slot s = All.FirstOrDefault(x => x.Same(l.Acct, l.Org));
            bool created = s == null;
            if (created)
            {
                if (!l.Consistent) return false;
                s = new Slot();
                s.Acct = l.Acct; s.Org = l.Org;
                s.File = Path.Combine(Dir, Short(l.Acct) + "_" + Short(l.Org) + ".bin");
            }
            bool changed = created;
            if (s.Cred != l.Cred) { s.Cred = l.Cred; changed = true; }
            if (l.Consistent && s.Account != l.Account) { s.Account = l.Account; changed = true; }
            if (!changed) return false;
            Describe(s);
            SaveSlot(s);
            if (created) { All.Add(s); Sort(); }
            return created;
        }

        // reads the live login and keeps its slot current. Returns the live login (null when unreadable).
        public static LiveLogin Sync(out bool created)
        {
            created = false;
            lock (Lock)
            {
                EnsureLoaded();
                LiveLogin l = ReadLive();
                if (l == null) return null;
                LiveAcct = l.Acct; LiveOrg = l.Org;
                try { created = Capture(l); } catch (Exception ex) { LastError = "save slot: " + ex.GetType().Name; }
                return l;
            }
        }

        public static void Forget(Slot s)
        {
            lock (Lock)
            {
                All.Remove(s);
                try { File.Delete(s.File); } catch { }
            }
        }

        // "next" (after the live one, in order), a label ("Max", "business"), a label prefix or part of the e-mail
        public static Slot Find(string name)
        {
            lock (Lock)
            {
                EnsureLoaded();
                if (All.Count == 0 || string.IsNullOrEmpty(name)) return null;
                if (name.Equals("next", StringComparison.OrdinalIgnoreCase))
                {
                    if (All.Count < 2) return null;
                    int li = All.FindIndex(x => IsLive(x));
                    return All[(li + 1) % All.Count];
                }
                return All.FirstOrDefault(x => string.Equals(x.Label, name, StringComparison.OrdinalIgnoreCase))
                    ?? All.FirstOrDefault(x => x.Label != null && x.Label.StartsWith(name, StringComparison.OrdinalIgnoreCase))
                    ?? All.FirstOrDefault(x => x.Email != null && x.Email.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0);
            }
        }

        public static string Names()
        {
            lock (Lock) { EnsureLoaded(); return string.Join(", ", All.Select(x => x.Label).ToArray()); }
        }

        // writes the target's objects into the two files, each re-read right before its own write. Caller holds Lock.
        static void Apply(Slot target)
        {
            bool b;
            string cred = ReadText(CredPath, out b);
            string c2 = Json.Set(cred, "claudeAiOauth", target.Cred);
            if (c2 == null) throw new InvalidDataException("claudeAiOauth not found");
            if (c2 != cred) WriteText(CredPath, c2, b);
            ApplyAccount(target);
        }

        static void ApplyAccount(Slot target)
        {
            bool b;
            string conf = ReadText(ConfPath, out b);
            string a2 = Json.Set(conf, "oauthAccount", target.Account);
            if (a2 == null) throw new InvalidDataException("oauthAccount not found");
            if (a2 != conf) WriteText(ConfPath, a2, b);
        }

        // Running sessions on Windows stat ~/.claude/.credentials.json before each request and drop their cached token
        // when its mtime changes, so they move to the new login on their next request. Before any refresh they also
        // re-read the file and adopt a token that differs from theirs, so they do not write the old account back.
        // ~/.claude.json is rewritten very often by running sessions: the switch retries, and verifies each attempt.
        public static bool Switch(Slot target, out string msg)
        {
            msg = null;
            lock (Lock)
            {
                EnsureLoaded();
                string why = "could not read the Claude login files";
                for (int attempt = 0; attempt < 6; attempt++)
                {
                    if (attempt > 0) Thread.Sleep(400 + 200 * attempt);
                    LiveLogin l = ReadLive();
                    if (l == null) continue;
                    LiveAcct = l.Acct; LiveOrg = l.Org;
                    if (target.Same(l.Acct, l.Org) && l.Consistent) { msg = "already on " + target.Label; return true; }
                    if (target.Cred == null || target.Account == null) { msg = "the " + target.Label + " slot is incomplete"; return false; }
                    Slot outgoing = target.Same(l.Acct, l.Org) ? null : All.FirstOrDefault(x => x.Same(l.Acct, l.Org));
                    try
                    {
                        Capture(l);   // the outgoing login goes back into its slot first (refresh tokens rotate)
                        if (!backedUp)
                        {
                            File.Copy(CredPath, CredPath + ".bak", true);
                            File.Copy(ConfPath, ConfPath + ".bak", true);
                            backedUp = true;
                        }
                        Apply(target);
                    }
                    catch (Exception ex) { why = "write failed: " + ex.GetType().Name; continue; }
                    Thread.Sleep(300);
                    LiveLogin after = ReadLive();
                    if (after != null && target.Same(after.Acct, after.Org) && after.Consistent)
                    {
                        LiveAcct = after.Acct; LiveOrg = after.Org;
                        LastOutgoing = outgoing;
                        StartGuard(outgoing, target, 60);
                        WriteCache();
                        return true;
                    }
                    why = "a running Claude rewrote the login files; tried " + (attempt + 1) + " times";
                }
                msg = why;
                return false;
            }
        }

        public static Slot LastOutgoing;
        public static string GuardLog = "";
        static int guardGen;

        public static void StartGuard(Slot outgoing, Slot target, int seconds)
        {
            int gen = Interlocked.Increment(ref guardGen);
            var t = new Thread(delegate () { RunGuard(gen, outgoing, target, seconds); });
            t.IsBackground = true;
            t.Start();
        }

        // For a while after a switch: if a running session on the old account writes its login back, that newer token
        // is saved into the old slot (so the old account stays signed in) and the new login is put back. A token that
        // is right but an ~/.claude.json that names another account gets oauthAccount put back.
        public static void RunGuard(int gen, Slot outgoing, Slot target, int seconds)
        {
            DateTime end = DateTime.UtcNow.AddSeconds(seconds);
            int fixes = 0;
            GuardLog = "watching " + seconds + " s after the switch to " + target.Label;
            while (DateTime.UtcNow < end)
            {
                Thread.Sleep(400);
                lock (Lock)
                {
                    if (gen != guardGen) return;   // a newer switch has its own guard
                    LiveLogin l = ReadLive();
                    if (l == null) continue;
                    try
                    {
                        if (target.Same(l.Acct, l.Org))
                        {
                            Capture(l);   // keeps the target slot current if a session refreshed it
                            if (!l.Consistent && l.Account != null) { ApplyAccount(target); fixes++; GuardLog = "put oauthAccount back (" + fixes + " fixes)"; }
                            continue;
                        }
                        if (outgoing != null && outgoing.Same(l.Acct, l.Org))
                        {
                            Capture(l);   // the newer token of the old account goes into its slot first
                            Apply(target);
                            fixes++;
                            GuardLog = "caught a write-back of " + outgoing.Label + ", saved its token and put " + target.Label + " back (" + fixes + " fixes)";
                            continue;
                        }
                        GuardLog = "stopped: another login appeared (claude /login?)";
                        return;
                    }
                    catch (Exception ex) { GuardLog = "guard error " + ex.GetType().Name; }
                }
            }
            GuardLog = "done: " + fixes + " fix(es) in " + seconds + " s after the switch to " + target.Label;
        }

        // %LOCALAPPDATA%\BatteryFloat\accounts-status.txt: labels and usage for --accounts and tab completion (no tokens)
        public static string CachePath { get { return Path.Combine(Settings.Dir, "accounts-status.txt"); } }

        public static void WriteCache()
        {
            if (homeOverride != null) return;
            try
            {
                var sb = new StringBuilder();
                foreach (Slot s in Snapshot())
                    sb.AppendLine(string.Join("\t", new[] { s.Label, s.Email, s.OrgName, IsLive(s) ? "1" : "0",
                        s.U5.ToString("0.#", CultureInfo.InvariantCulture), s.U7.ToString("0.#", CultureInfo.InvariantCulture),
                        s.R5 == DateTime.MinValue ? "" : s.R5.ToString("o"), s.R7 == DateTime.MinValue ? "" : s.R7.ToString("o"),
                        s.State, s.Note, s.UsageAt == DateTime.MinValue ? "" : s.UsageAt.ToString("o") }));
                Directory.CreateDirectory(Settings.Dir);
                File.WriteAllText(CachePath + ".tmp", sb.ToString(), new UTF8Encoding(false));
                if (File.Exists(CachePath)) File.Replace(CachePath + ".tmp", CachePath, null, true);
                else File.Move(CachePath + ".tmp", CachePath);
            }
            catch { }
        }

        // batteryfloat.exe --check-login F: read-only check that the splice keeps both login files byte-for-byte
        // (Set(text, key, Get(text, key)) == text) and which login is live. Never prints a token.
        public static string Check()
        {
            var sb = new StringBuilder();
            try
            {
                bool b1, b2;
                string cred = ReadText(CredPath, out b1), conf = ReadText(ConfPath, out b2);
                string cv = Json.Get(cred, "claudeAiOauth"), av = Json.Get(conf, "oauthAccount"), mv = Json.Get(cred, "mcpOAuth");
                sb.AppendLine("credentials: " + cred.Length + " chars, bom " + b1 + ", claudeAiOauth found " + (cv != null) + ", mcpOAuth found " + (mv != null));
                sb.AppendLine("  splice round-trip identical: " + (cv != null && Json.Set(cred, "claudeAiOauth", cv) == cred));
                sb.AppendLine(".claude.json: " + conf.Length + " chars, bom " + b2 + ", oauthAccount found " + (av != null));
                sb.AppendLine("  splice round-trip identical: " + (av != null && Json.Set(conf, "oauthAccount", av) == conf));
                string other = cv == null ? null : Json.Set(cred, "claudeAiOauth", "{}");
                sb.AppendLine("  replacing claudeAiOauth leaves mcpOAuth identical: " + (other != null && Json.Get(other, "mcpOAuth") == mv));
                LiveLogin l = ReadLive();
                if (l == null) sb.AppendLine("live login: unreadable");
                else
                {
                    var a = Json.Parse(l.Account);
                    var c = Json.Parse(l.Cred);
                    sb.AppendLine("live login: " + Json.Str(a, "emailAddress") + " / " + Json.Str(a, "organizationName") + "  plan " + Json.Str(a, "planDisplayName") +
                        "  consistent " + l.Consistent + "  access token expires " +
                        new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMilliseconds(Json.Long(c, "expiresAt")).ToLocalTime().ToString("yyyy-MM-dd HH:mm"));
                }
            }
            catch (Exception ex) { sb.AppendLine("error: " + ex.GetType().Name + " " + ex.Message); }
            return sb.ToString();
        }

        // ---- usage (5 h / 7 d), polled off the UI thread

        static string Http(string method, string url, string bearer, string jsonBody, out int status)
        {
            status = 0;
            try
            {
                var req = (HttpWebRequest)WebRequest.Create(url);
                req.Method = method;
                req.Timeout = 15000;
                req.ReadWriteTimeout = 15000;
                req.UserAgent = "battery-code";
                if (bearer != null)
                {
                    req.Headers["Authorization"] = "Bearer " + bearer;
                    req.Headers["anthropic-beta"] = "oauth-2025-04-20";
                }
                if (jsonBody != null)
                {
                    byte[] b = Encoding.UTF8.GetBytes(jsonBody);
                    req.ContentType = "application/json";
                    req.ContentLength = b.Length;
                    using (Stream st = req.GetRequestStream()) st.Write(b, 0, b.Length);
                }
                using (var resp = (HttpWebResponse)req.GetResponse())
                {
                    status = (int)resp.StatusCode;
                    using (var r = new StreamReader(resp.GetResponseStream(), Encoding.UTF8)) return r.ReadToEnd();
                }
            }
            catch (WebException we)
            {
                var resp = we.Response as HttpWebResponse;
                if (resp == null) return null;
                using (resp)
                {
                    status = (int)resp.StatusCode;
                    try { using (var r = new StreamReader(resp.GetResponseStream(), Encoding.UTF8)) return r.ReadToEnd(); }
                    catch { return null; }
                }
            }
            catch { return null; }
        }

        static long NowMs() { return (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds; }

        // Claude Code's refresh, for a slot that is NOT the live login (the live one is refreshed by Claude Code itself):
        // POST TOKEN_URL {grant_type: refresh_token, refresh_token, client_id, scope}. Caller holds Lock.
        static bool Refresh(Slot s, out string why)
        {
            why = null;
            var c = Json.Parse(s.Cred);
            string rt = Json.Str(c, "refreshToken");
            if (rt == null) { why = "sign in again"; return false; }
            string scope = DefaultScopes;
            object sc;
            if (c.TryGetValue("scopes", out sc) && sc is object[] && ((object[])sc).Length > 0)
                scope = string.Join(" ", ((object[])sc).Select(x => Convert.ToString(x)).ToArray());
            var body = new Dictionary<string, object>();
            body["grant_type"] = "refresh_token";
            body["refresh_token"] = rt;
            body["client_id"] = ClientId;
            body["scope"] = scope;
            int st;
            string resp = Http("POST", TokenUrl, null, Json.Write(body), out st);
            if (st != 200)
            {
                why = st == 400 || st == 401 || st == 403 ? "sign in again" : (st == 0 ? "offline" : "refresh error " + st);
                return false;
            }
            var r = Json.Parse(resp);
            string at = Json.Str(r, "access_token");
            if (at == null) { why = "refresh error"; return false; }
            long now = NowMs();
            c["accessToken"] = at;
            string nrt = Json.Str(r, "refresh_token");
            if (nrt != null) c["refreshToken"] = nrt;
            c["expiresAt"] = now + Json.Long(r, "expires_in") * 1000;
            long rte = Json.Long(r, "refresh_token_expires_in");
            if (rte > 0) c["refreshTokenExpiresAt"] = now + rte * 1000;
            string ns = Json.Str(r, "scope");
            if (!string.IsNullOrEmpty(ns)) c["scopes"] = ns.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            s.Cred = Json.Write(c);
            SaveSlot(s);
            return true;
        }

        static void Window(Dictionary<string, object> u, string key, out double pct, out DateTime reset)
        {
            pct = 0; reset = DateTime.MinValue;
            object v;
            var w = u != null && u.TryGetValue(key, out v) ? v as Dictionary<string, object> : null;
            if (w == null) return;   // null = nothing used in this window yet
            pct = Json.Num(w, "utilization", 0);
            string r = Json.Str(w, "resets_at");
            DateTime t;
            if (r != null && DateTime.TryParse(r, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out t)) reset = t.ToLocalTime();
        }

        // Usage calls and token refreshes use no inference, so they do not count against any limit. The Lock is held
        // only around file reads and refreshes, never across a usage call, so the switch guard is never held up.
        public static void PollAll()
        {
            bool created;
            Sync(out created);
            foreach (Slot s in Snapshot())
            {
                try { Poll(s); }
                catch (Exception ex) { s.Note = "error " + ex.GetType().Name; }
            }
            WriteCache();
        }

        static bool LiveNow(Slot s)
        {
            LiveLogin l = ReadLive();
            return l != null && s.Same(l.Acct, l.Org);
        }

        // refreshes a slot that is not live, re-checked under the Lock so the app and Claude Code never refresh the
        // same token: Claude Code owns the live login, the app only ever refreshes the others
        static bool RefreshIfNotLive(Slot s, out string why)
        {
            lock (Lock)
            {
                if (LiveNow(s)) { why = null; return false; }
                return Refresh(s, out why);
            }
        }

        static void Poll(Slot s)
        {
            bool live;
            string credRaw;
            lock (Lock)
            {
                LiveLogin l = ReadLive();
                live = l != null && s.Same(l.Acct, l.Org);
                credRaw = live ? l.Cred : s.Cred;
            }
            var c = Json.Parse(credRaw);
            if (c == null) { s.State = "sign in again"; return; }
            string why;
            long exp = Json.Long(c, "expiresAt");
            if (exp > 0 && exp < NowMs() + 60000)
            {
                if (live)
                {
                    // never refresh the live login here: Claude Code owns it and the refresh token would rotate under it
                    s.Note = "Claude refreshes this login when it next runs";
                    if (s.UsageAt == DateTime.MinValue) s.State = "idle";
                    return;
                }
                if (!RefreshIfNotLive(s, out why)) { if (why != null) SetProblem(s, why); return; }
                c = Json.Parse(s.Cred);
            }
            int st;
            string body = Http("GET", UsageUrl, Json.Str(c, "accessToken"), null, out st);
            if (st == 401 && !live)
            {
                if (!RefreshIfNotLive(s, out why)) { if (why != null) SetProblem(s, why); return; }
                c = Json.Parse(s.Cred);
                body = Http("GET", UsageUrl, Json.Str(c, "accessToken"), null, out st);
            }
            if (st != 200)
            {
                SetProblem(s, st == 401 ? (live ? "waiting for Claude to refresh" : "sign in again") : (st == 0 ? "offline" : (st == 429 ? "rate limited, retrying" : "usage error " + st)));
                return;
            }
            var u = Json.Parse(body);
            double p5, p7; DateTime r5, r7;
            Window(u, "five_hour", out p5, out r5);
            Window(u, "seven_day", out p7, out r7);
            s.U5 = p5; s.R5 = r5; s.U7 = p7; s.R7 = r7;
            s.UsageAt = DateTime.Now;
            s.State = ""; s.Note = "";
        }

        static void SetProblem(Slot s, string why)
        {
            if (why == "sign in again" || s.UsageAt == DateTime.MinValue) s.State = why;
            else s.Note = why;   // keep the last numbers through a network blip
        }
    }

    // ---------------------------------------------------------------- command line: --switch, --accounts (and the guard)

    static class Cli
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct COPYDATASTRUCT { public IntPtr dwData; public int cbData; public IntPtr lpData; }
        public static readonly IntPtr Tag = new IntPtr(0x42435357);   // "BCSW"

        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindowW(string cls, string title);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr SendMessageTimeoutW(IntPtr h, int msg, IntPtr w, ref COPYDATASTRUCT l, int flags, int timeout, out IntPtr result);

        public static string ResultPath { get { return Path.Combine(Settings.Dir, "last-switch.txt"); } }
        public const string RunningNote = "Running claude sessions move to it on their next request.";

        // exit codes: 0 switched (or already there), 1 failed, 2 no such slot
        // A second launch (for example from the desktop shortcut) asks the running copy to show itself.
        public static void Ping()
        {
            IntPtr h = FindWindowW(null, "Battery Float");
            if (h == IntPtr.Zero) return;
            string req = "peek";
            IntPtr buf = Marshal.StringToHGlobalUni(req);
            try
            {
                var cds = new COPYDATASTRUCT();
                cds.dwData = Tag; cds.cbData = (req.Length + 1) * 2; cds.lpData = buf;
                IntPtr res;
                SendMessageTimeoutW(h, 0x004A, IntPtr.Zero, ref cds, 0x0002, 5000, out res);
            }
            finally { Marshal.FreeHGlobal(buf); }
        }

        public static int Switch(string name)
        {
            IntPtr h = FindWindowW(null, "Battery Float");
            if (h != IntPtr.Zero)
            {
                // a running instance owns the files and the bar: hand it the request
                string req = "switch\t" + name;
                IntPtr buf = Marshal.StringToHGlobalUni(req);
                try
                {
                    var cds = new COPYDATASTRUCT();
                    cds.dwData = Tag; cds.cbData = (req.Length + 1) * 2; cds.lpData = buf;
                    IntPtr res;
                    try { File.Delete(ResultPath); } catch { }
                    if (SendMessageTimeoutW(h, 0x004A, IntPtr.Zero, ref cds, 0x0002, 30000, out res) != IntPtr.Zero)
                    {
                        string line = "";
                        try { line = File.ReadAllText(ResultPath).Trim(); } catch { }
                        Console.WriteLine(line.Length > 0 ? line : "Battery Code answered " + res.ToInt32());
                        return res.ToInt32();
                    }
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
            int code;
            Console.WriteLine(DoSwitch(name, out code, true));
            return code;
        }

        public static string DoSwitch(string name, out int code, bool spawnGuard)
        {
            Slot t = Accounts.Find(name);
            if (t == null) { code = 2; return "No Claude slot named '" + name + "' (saved: " + Accounts.Names() + ")"; }
            string msg;
            bool ok = Accounts.Switch(t, out msg);
            code = ok ? 0 : 1;
            if (!ok) return "Could not switch Claude to " + t.Label + ": " + msg;
            if (msg != null) return "Claude is " + msg + " (" + t.Email + " / " + t.OrgName + ")";
            if (spawnGuard)
                try
                {
                    // this process exits now: a hidden copy keeps the guard running for 60 s
                    Slot o = Accounts.LastOutgoing;
                    var psi = new ProcessStartInfo(Application.ExecutablePath,
                        "--guard \"" + (o == null ? "-" : o.File) + "\" \"" + t.File + "\" 60");
                    psi.UseShellExecute = false; psi.CreateNoWindow = true;
                    Process.Start(psi);
                }
                catch { }
            return "Switched Claude to " + t.Label + " (" + t.Email + " / " + t.OrgName + "). " + RunningNote;
        }

        public static int Guard(string outgoingFile, string targetFile, int seconds)
        {
            bool created;
            Accounts.Sync(out created);
            List<Slot> all = Accounts.Snapshot();
            Slot o = all.FirstOrDefault(x => string.Equals(x.File, outgoingFile, StringComparison.OrdinalIgnoreCase));
            Slot t = all.FirstOrDefault(x => string.Equals(x.File, targetFile, StringComparison.OrdinalIgnoreCase));
            if (t == null) return 2;
            Accounts.RunGuard(0, o, t, seconds);
            return 0;
        }

        public static int List()
        {
            bool fresh = File.Exists(Accounts.CachePath) && (DateTime.Now - File.GetLastWriteTime(Accounts.CachePath)).TotalMinutes < 15;
            if (!fresh) Accounts.PollAll();   // no instance has polled lately: ask the usage endpoint here
            else { bool c; Accounts.Sync(out c); }
            string[] lines;
            try { lines = File.ReadAllLines(Accounts.CachePath); } catch { lines = new string[0]; }
            var live = Accounts.Snapshot().FirstOrDefault(x => Accounts.IsLive(x));
            if (lines.Length == 0) { Console.WriteLine("No Claude account saved yet: sign in with claude /login, then Battery Code saves it."); return 2; }
            foreach (string l in lines)
            {
                string[] p = l.Split('\t');
                if (p.Length < 11) continue;
                bool isLive = live != null && p[0] == live.Label && p[1] == live.Email;
                string usage;
                if (p[8].Length > 0) usage = p[8];
                else if (p[10].Length == 0) usage = "no usage yet";
                else usage = "5h " + Pct(p[4]) + Resets(p[6]) + "   7d " + Pct(p[5]) + Resets(p[7]) + (p[9].Length > 0 ? "   (" + p[9] + ")" : "");
                Console.WriteLine(string.Format("{0} {1,-10} {2} / {3}   {4}", isLive ? "*" : " ", p[0], p[1], p[2], usage));
            }
            Console.WriteLine("* = live for terminal claude and headless jobs. " + RunningNote);
            return 0;
        }

        static string Pct(string v)
        {
            double d;
            return double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out d) && d >= 0 ? Math.Round(d) + "%" : "-";
        }

        static string Resets(string iso)
        {
            DateTime t;
            if (string.IsNullOrEmpty(iso) || !DateTime.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out t)) return "";
            TimeSpan d = t.ToLocalTime() - DateTime.Now;
            if (d.TotalMinutes < 1) return " (resets now)";
            if (d.TotalHours < 1) return " (resets in " + (int)d.TotalMinutes + "m)";
            if (d.TotalHours < 24) return " (resets in " + (int)d.TotalHours + "h " + d.Minutes + "m)";
            return " (resets in " + (int)d.TotalDays + "d " + d.Hours + "h)";
        }

        // --test-guard F: the switch + guard on made-up login files in a temp folder (fake tokens, no network, the real
        // login is never touched). Simulates a running session that writes the old account back, and checks the guard.
        public static int TestGuard(string outFile)
        {
            var sb = new StringBuilder();
            string tmp = Path.Combine(Path.GetTempPath(), "bc-guardtest-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            bool pass = true;
            try
            {
                Directory.CreateDirectory(Path.Combine(tmp, ".claude"));
                Accounts.UseTestFolder(tmp);
                string cred = Path.Combine(tmp, ".claude", ".credentials.json"), conf = Path.Combine(tmp, ".claude.json");
                Func<string, string, string> credOf = delegate (string who, string rt)
                {
                    return "{\"mcpOAuth\":{\"plugin:x\":{\"keep\":\"me\"}},\"claudeAiOauth\":{\"accessToken\":\"fake-at-" + rt + "\",\"refreshToken\":\"fake-" + rt +
                        "\",\"expiresAt\":4102444800000,\"scopes\":[\"user:inference\"],\"subscriptionType\":\"max\",\"accountUuid\":\"acct-" + who +
                        "\",\"organizationUuid\":\"org-" + who + "\"}}";
                };
                Func<string, string> confOf = delegate (string who)
                {
                    return "{\n  \"numStartups\": 7,\n  \"oauthAccount\": {\n    \"accountUuid\": \"acct-" + who + "\",\n    \"emailAddress\": \"" + who +
                        "@example.test\",\n    \"organizationUuid\": \"org-" + who + "\",\n    \"organizationName\": \"Org " + who +
                        "\",\n    \"planDisplayName\": \"Plan" + who + "\"\n  },\n  \"projects\": {}\n}\n";
                };
                Func<string, string> rtOf = delegate (string file)
                {
                    var c = Json.Parse(Json.Get(File.ReadAllText(file), "claudeAiOauth"));
                    return Json.Str(c, "refreshToken");
                };
                bool created;
                File.WriteAllText(cred, credOf("A", "A1")); File.WriteAllText(conf, confOf("A"));
                Accounts.Sync(out created);
                File.WriteAllText(cred, credOf("B", "B1")); File.WriteAllText(conf, confOf("B"));
                Accounts.Sync(out created);
                List<Slot> all = Accounts.Snapshot();
                Slot a = all.First(x => x.Acct == "acct-A"), b = all.First(x => x.Acct == "acct-B");
                Check(sb, ref pass, "two slots saved", all.Count == 2);

                // the live session rotated B's token just before the switch: the switch must save it first
                File.WriteAllText(cred, credOf("B", "B2"));
                DateTime m0 = File.GetLastWriteTimeUtc(cred);
                Thread.Sleep(50);
                string msg;
                bool ok = Accounts.Switch(a, out msg);
                Check(sb, ref pass, "switch B -> A", ok && msg == null);
                Check(sb, ref pass, "credentials name A, mcpOAuth kept", rtOf(cred) == "fake-A1" && File.ReadAllText(cred).Contains("\"keep\":\"me\""));
                Check(sb, ref pass, ".claude.json names A, other keys kept", File.ReadAllText(conf).Contains("acct-A") && File.ReadAllText(conf).Contains("\"numStartups\": 7"));
                Check(sb, ref pass, "credentials mtime changed (running sessions re-read)", File.GetLastWriteTimeUtc(cred) > m0);
                Check(sb, ref pass, "outgoing B slot holds the newest token B2", Json.Str(Json.Parse(b.Cred), "refreshToken") == "fake-B2");

                // a running B session refreshes once more and writes B back over the switch
                File.WriteAllText(cred, credOf("B", "B3")); File.WriteAllText(conf, confOf("B"));
                Thread.Sleep(2500);
                Check(sb, ref pass, "guard saved B's newer token B3 into the B slot", Json.Str(Json.Parse(b.Cred), "refreshToken") == "fake-B3");
                Check(sb, ref pass, "guard put A back in both files", rtOf(cred) == "fake-A1" && File.ReadAllText(conf).Contains("acct-A"));

                // a session rewrites ~/.claude.json from a stale copy (old oauthAccount) while the token stays A
                File.WriteAllText(conf, confOf("B"));
                Thread.Sleep(2500);
                Check(sb, ref pass, "guard put oauthAccount A back", File.ReadAllText(conf).Contains("acct-A") && rtOf(cred) == "fake-A1");
                sb.AppendLine("guard: " + Accounts.GuardLog);
            }
            catch (Exception ex) { sb.AppendLine("error " + ex.GetType().Name + ": " + ex.Message); pass = false; }
            finally
            {
                Accounts.StopGuard();
                Thread.Sleep(600);
                try { Directory.Delete(tmp, true); } catch { }
            }
            sb.AppendLine(pass ? "PASS" : "FAIL");
            File.WriteAllText(outFile, sb.ToString());
            return pass ? 0 : 1;
        }

        static void Check(StringBuilder sb, ref bool pass, string what, bool ok)
        {
            sb.AppendLine((ok ? "ok    " : "FAIL  ") + what);
            if (!ok) pass = false;
        }
    }

    // ---------------------------------------------------------------- the island

    class Item
    {
        public string Key, Name, Value, Detail, Glyph;
        public int Pct = -1;
        public bool Charging, Drive;
        public string Sig() { return Key + "|" + Name + "|" + Value + "|" + Detail + "|" + Pct + "|" + Charging; }
    }

    class Island : Form
    {
        const string G_HEADPHONE = "\uE7F6", G_MOUSE = "\uE962", G_KEYBOARD = "\uE765", G_PAD = "pad",   // "pad" = drawn by DrawPad
                     G_SPEAKER = "\uE7F5", G_BT = "\uE702", G_BOLT = "\uE945", G_USB = "\uE88E";

        // logical sizes (x s = physical px)
        const float CollW = 64, CollH = 18, SegW = 224, SegH = 56, PadX = 10, PadTop = 4, PadBottom = 6, Radius = 18;
        const int MaxItems = 4;

        static readonly Color cBg = Color.FromArgb(255, 14, 14, 16);
        static readonly Color cText = Color.FromArgb(242, 242, 245);
        static readonly Color cName = Color.FromArgb(178, 178, 186);
        static readonly Color cDetail = Color.FromArgb(128, 128, 136);
        static readonly Color cGlyph = Color.FromArgb(215, 215, 222);
        static readonly Color cDim = Color.FromArgb(105, 105, 112);
        static readonly Color cTrack = Color.FromArgb(52, 52, 58);
        static readonly Color cGreen = Color.FromArgb(52, 199, 89);
        static readonly Color cAmber = Color.FromArgb(255, 176, 32);
        static readonly Color cRed = Color.FromArgb(255, 69, 58);
        static readonly Color cBlue = Color.FromArgb(64, 156, 255);

        Settings cfg;
        readonly bool pinned;
        readonly AppleScanner apple = new AppleScanner();
        volatile Snapshot snap;
        volatile List<DriveItem> drives = new List<DriveItem>();
        volatile List<PadReading> pads = new List<PadReading>();
        int scanning;
        DateTime lastScan = DateTime.MinValue;
        float s = 1f;
        Font fValue, fName, fDetail, fGlyph, fBolt, fEmpty;
        StringFormat sfCenter, sfName;
        float nameH, itemH;

        List<Item> items = new List<Item>();
        string itemsSig = null;
        int lowest = -1;
        float We, He, Re;          // expanded size (physical px)

        bool open;
        float prog;                 // 0 = half circle, 1 = open
        readonly Stopwatch clock = Stopwatch.StartNew();
        long lastMs;
        long hoverSince = -1, leaveSince = -1;
        bool fullscreen;
        ContextMenuStrip menu;
        NotifyIcon tray;   // icon in the taskbar's notification area, so you can see it is running
        System.Windows.Forms.Timer anim, poll, data, scanTimer, devChange, burst, watchdog, statusTimer;
        DateTime burstUntil = DateTime.MinValue;
        bool statusWritten;
        readonly Dictionary<string, DateTime> appleSeen = new Dictionary<string, DateTime>();   // MAC -> last snapshot that had it connected

        public Island(Settings cfg, bool pinned)
        {
            this.cfg = cfg;
            if (cfg != null) { CastSession.Engine = cfg.CastEngine; CastSession.MutePc = cfg.CastMutePc; CastSession.AudioOffsetMs = cfg.CastAudioOffsetMs; CastSession.DefaultDelayMs = cfg.CastDelayMs; CastSession.ApplyQuality(cfg); }
            this.pinned = pinned;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Text = "Battery Float";
            Size = new Size(1, 1);
            using (Graphics g = Graphics.FromHwnd(IntPtr.Zero)) s = g.DpiX / 96f;
            MakeFonts();
            BuildMenu();
            BuildPicker();
            RefreshItems(true);
            if (pinned) { open = true; prog = 1f; }
            awake = cfg.RestorePending;
            StartFeatures();

            anim = new System.Windows.Forms.Timer();
            anim.Interval = 15;
            anim.Tick += delegate { OnAnim(); };

            poll = new System.Windows.Forms.Timer();
            poll.Interval = 50;
            poll.Tick += delegate { OnPoll(); };
            poll.Start();

            data = new System.Windows.Forms.Timer();
            data.Interval = 2000;
            data.Tick += delegate { OnData(); };
            data.Start();

            scanTimer = new System.Windows.Forms.Timer();
            scanTimer.Interval = 30000;
            scanTimer.Tick += delegate { StartScan(); };
            scanTimer.Start();

            devChange = new System.Windows.Forms.Timer();
            devChange.Interval = 1500;
            devChange.Tick += delegate { devChange.Stop(); StartScan(); };

            // after a device change or resume: rescan every 5 s for 60 s (AirPods service nodes come up one by one)
            burst = new System.Windows.Forms.Timer();
            burst.Interval = 5000;
            burst.Tick += delegate { if (DateTime.UtcNow > burstUntil) burst.Stop(); else StartScan(); };

            watchdog = new System.Windows.Forms.Timer();
            watchdog.Interval = 10000;
            watchdog.Tick += delegate { ThreadPool.QueueUserWorkItem(delegate { try { apple.Watchdog(); } catch { } }); };
            watchdog.Start();

            statusTimer = new System.Windows.Forms.Timer();
            statusTimer.Interval = 30000;
            statusTimer.Tick += delegate { WriteStatus(); };
            statusTimer.Start();

            StartScan();
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                // WS_EX_LAYERED (per-pixel alpha) | WS_EX_TOOLWINDOW (no Alt-Tab) | WS_EX_NOACTIVATE | WS_EX_TOPMOST
                cp.ExStyle |= 0x80000 | 0x80 | 0x08000000 | 0x8;
                return cp;
            }
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            SetClickThrough(!open);
            Render();
        }

        protected override void OnPaintBackground(PaintEventArgs e) { }
        protected override void OnPaint(PaintEventArgs e) { }

        // ---------------- controls row (keep awake, Claude accounts, Taildrop targets), file shelf, hint line

        class Hit { public RectangleF R; public string Id, Tip; public Action Click; public Action<float, bool> Drag; public float X0, X1; }
        class ShelfItem { public string FilePath, Name, Status = "", Error; public Bitmap Thumb; public bool Folder, Removed; }

        const float CtlH = 58, HintH = 20, AwakeW = 112, AccW = 160, TgtW = 82, ChipW = 186, ShelfH = 46;
        const int ShelfMax = 6;
        const string G_AWAKE = "", G_PC = "", G_PHONE = "", G_FILE = "", G_FOLDER = "", G_CLOSE = "";
        const string AwakeHint = "Stays on with the lid closed. Lower the brightness.";
        // what the bar says while keep awake is on: the screen stays on too (default), and if Windows put the PC to sleep anyway, when
        string AwakeText() { return (cfg != null && !cfg.KeepAwakeScreen ? AwakeHint : "Stays on, screen too, lid closed too. Lower the brightness.") + (KeepAwake.LastStandby.Length > 0 ? " Windows slept at " + KeepAwake.LastStandby + " anyway." : ""); }

        readonly List<Hit> hits = new List<Hit>();
        readonly List<ShelfItem> shelf = new List<ShelfItem>();
        readonly object sendLock = new object();
        List<Target> targets = new List<Target>();
        List<Slot> slots = new List<Slot>();
        string hoverId, targetsErr, notice;
        DateTime noticeAt = DateTime.MinValue, autoQuietUntil = DateTime.MinValue, lastAcctPoll = DateTime.MinValue, lastTargets = DateTime.MinValue;
        bool demo, awake, dragOver;
        int targetsBusy, acctBusy;
        long peekUntil = -1;
        int pushX, pushY, pushH;
        System.Windows.Forms.Timer acctTimer;
        System.Threading.Timer syncDebounce;
        FileSystemWatcher credWatch, confWatch;

        // ---- cast
        const float CastW = 96, CastHeadH = 26, CastRowH = 40, CastWinH = 30, CastMsgH = 22, CastFullW = 88, CastAppW = 178, CastFileW = 100, CastMinW = 590;
        static readonly int OwnPid = Process.GetCurrentProcess().Id;
        bool castPanel;
        string castMode = "list";                  // "list" (the TVs) or "windows" (pick the window that goes to castPick)
        CastTv castPick;
        readonly CastScanner castScan = new CastScanner();
        List<CastTv> castTvs = new List<CastTv>();
        List<CastWin.Win> castWins = new List<CastWin.Win>();
        CastSession castSess;
        string castState = "", castTvName = "", castFfmpeg;
        IntPtr castFg, castRawFg;                  // the last real app that had focus, and the raw foreground window last looked at
        string castFgApp = "";
        string dragTvId;                           // while a file is dragged over the open cast panel: the TV row under it
        readonly List<KeyValuePair<CastTv, RectangleF>> castRows = new List<KeyValuePair<CastTv, RectangleF>>();
        bool dialogOpen;                           // a file dialog is up: the bar must not fold away under it
        bool full;                                 // --cast-demo and the self-test: the whole bar drawn offscreen with made-up data
        bool CastOn { get { return cfg == null || cfg.Cast; } }

        void Post(Action a)
        {
            if (full) { lock (hits) a(); return; }   // offscreen: no message loop, so run it here
            try { if (IsHandleCreated && !IsDisposed) BeginInvoke(a); } catch { }
        }

        void Notice(string text)
        {
            notice = text;
            noticeAt = DateTime.Now;
            Render();
        }

        void Peek()
        {
            if (!Visible) return;
            if (!open) SetOpen(true);
            peekUntil = clock.ElapsedMilliseconds + 6000;
        }

        void StartFeatures()
        {
            AllowDrop = true;
            foreach (string f in cfg.Shelf) if (File.Exists(f) || Directory.Exists(f)) AddShelfItem(f);
            Accounts.Order = cfg.AccountOrder;
            Relayout();

            acctTimer = new System.Windows.Forms.Timer();
            acctTimer.Interval = 5 * 60 * 1000;
            acctTimer.Tick += delegate { StartAccountPoll(); };
            acctTimer.Start();

            var first = new System.Windows.Forms.Timer();
            first.Interval = 4000;
            first.Tick += delegate
            {
                first.Stop(); first.Dispose();
                RefreshTargets();
                // the usage endpoint rate-limits hard: skip the start-up poll when one ran in the last few minutes
                if (!File.Exists(Accounts.CachePath) || (DateTime.Now - File.GetLastWriteTime(Accounts.CachePath)).TotalMinutes > 4) StartAccountPoll();
                else
                {
                    lastAcctPoll = DateTime.Now;
                    ThreadPool.QueueUserWorkItem(delegate { bool c; try { Accounts.Sync(out c); } catch { } Post(delegate { OnAccounts(false); }); });
                }
            };
            first.Start();

            // keep the live login's slot current whenever Claude Code rewrites its files (refresh tokens rotate)
            syncDebounce = new System.Threading.Timer(delegate
            {
                bool created = false;
                try { Accounts.Sync(out created); } catch { }
                Post(delegate { OnAccounts(false); if (created) Notice("Saved the new Claude login as a slot"); });
            }, null, Timeout.Infinite, Timeout.Infinite);
            try
            {
                credWatch = new FileSystemWatcher(Path.GetDirectoryName(Accounts.CredPath), Path.GetFileName(Accounts.CredPath));
                confWatch = new FileSystemWatcher(Path.GetDirectoryName(Accounts.ConfPath), Path.GetFileName(Accounts.ConfPath));
                foreach (FileSystemWatcher w in new[] { credWatch, confWatch })
                {
                    w.NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size;
                    w.Changed += delegate { try { syncDebounce.Change(3000, Timeout.Infinite); } catch { } };
                    w.Created += delegate { try { syncDebounce.Change(3000, Timeout.Infinite); } catch { } };
                    w.Renamed += delegate { try { syncDebounce.Change(3000, Timeout.Infinite); } catch { } };
                    w.EnableRaisingEvents = true;
                }
            }
            catch { }
        }

        // ---- keep awake

        void ToggleAwake()
        {
            if (!awake)
            {
                awake = KeepAwake.On(cfg);
                if (!awake) Notice("Keep awake failed: " + KeepAwake.Last);
            }
            else
            {
                KeepAwake.Restore(cfg);
                awake = cfg.RestorePending;
                if (awake) Notice("Could not restore the lid action: " + KeepAwake.Last);
            }
            Render();
        }

        // ---- shelf + Taildrop

        void AddShelfItem(string path)
        {
            if (string.IsNullOrEmpty(path) || shelf.Any(x => string.Equals(x.FilePath, path, StringComparison.OrdinalIgnoreCase))) return;
            var it = new ShelfItem();
            it.FilePath = path;
            it.Name = Path.GetFileName(path.TrimEnd('\\'));
            if (it.Name.Length == 0) it.Name = path;
            it.Folder = Directory.Exists(path);
            try { it.Thumb = MakeThumb(path, it.Folder); } catch { }
            shelf.Add(it);
        }

        Bitmap MakeThumb(string path, bool folder)
        {
            if (folder) return null;
            int px = (int)Math.Round(32 * s);
            string ext = Path.GetExtension(path).ToLowerInvariant();
            if (new[] { ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".tif", ".tiff" }.Contains(ext) && new FileInfo(path).Length < 40L * 1024 * 1024)
            {
                using (Image img = Image.FromFile(path))
                {
                    float k = Math.Min((float)px / img.Width, (float)px / img.Height);
                    int w = Math.Max(1, (int)(img.Width * k)), h = Math.Max(1, (int)(img.Height * k));
                    var b = new Bitmap(w, h, PixelFormat.Format32bppArgb);
                    using (Graphics g = Graphics.FromImage(b))
                    {
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        g.DrawImage(img, 0, 0, w, h);
                    }
                    return b;
                }
            }
            using (Icon ic = Icon.ExtractAssociatedIcon(path))
            {
                if (ic == null) return null;
                using (Bitmap raw = ic.ToBitmap()) return new Bitmap(raw, px, px);
            }
        }

        void AddFiles(string[] files)
        {
            if (files == null || files.Length == 0) return;
            foreach (string f in files) AddShelfItem(f);
            SaveShelf();
            Relayout();
            Render();
        }

        void SaveShelf()
        {
            cfg.Shelf = shelf.Select(x => x.FilePath).ToList();
            cfg.Save();
        }

        void RemoveShelf(ShelfItem it)
        {
            it.Removed = true;
            shelf.Remove(it);
            if (it.Thumb != null) it.Thumb.Dispose();
            SaveShelf();
            hoverId = null;
            Relayout();
            Render();
        }

        void ClearShelf()
        {
            foreach (ShelfItem it in shelf.ToList()) { it.Removed = true; if (it.Thumb != null) it.Thumb.Dispose(); }
            shelf.Clear();
            SaveShelf();
            Relayout();
            Render();
        }

        void RefreshTargets()
        {
            if (demo || Interlocked.Exchange(ref targetsBusy, 1) == 1) return;
            lastTargets = DateTime.Now;
            ThreadPool.QueueUserWorkItem(delegate
            {
                string err = null;
                List<Target> list;
                try { list = Taildrop.List(out err); }
                catch (Exception ex) { list = new List<Target>(); err = ex.Message; }
                Interlocked.Exchange(ref targetsBusy, 0);
                Post(delegate
                {
                    if (list.Count == 0 && err != null && targets.Count > 0)
                        foreach (Target t in targets) t.Online = false;   // keep the buttons, greyed
                    else
                    {
                        bool re = list.Count != targets.Count;
                        targets = list;
                        if (re) Relayout();
                    }
                    targetsErr = err;
                    Render();
                });
            });
        }

        void SendShelf(Target t)
        {
            if (shelf.Count == 0) { Notice("Drop files on the bar first, then click " + t.Label); return; }
            if (!t.Online) { Notice(t.Name + " is offline"); RefreshTargets(); return; }
            List<ShelfItem> todo = shelf.Where(x => x.Status != "sending" && x.Status != "queued").ToList();
            foreach (ShelfItem it in todo) { it.Status = "queued"; it.Error = null; }
            Render();
            ThreadPool.QueueUserWorkItem(delegate
            {
                lock (sendLock)
                    foreach (ShelfItem it in todo)
                    {
                        ShelfItem cur = it;
                        if (cur.Removed) continue;
                        Post(delegate { cur.Status = "sending"; Render(); });
                        string err = null;
                        bool ok;
                        if (cur.Folder) { ok = false; err = "folders can't be sent: zip it first"; }
                        else if (!File.Exists(cur.FilePath)) { ok = false; err = "the file is gone"; }
                        else ok = Taildrop.Send(cur.FilePath, t.Name, out err);
                        Post(delegate { cur.Status = ok ? "sent to " + t.Label : "failed"; cur.Error = err; Render(); });
                    }
            });
        }

        // ---- Claude accounts

        void StartAccountPoll()
        {
            if (demo || Interlocked.Exchange(ref acctBusy, 1) == 1) return;
            lastAcctPoll = DateTime.Now;
            ThreadPool.QueueUserWorkItem(delegate
            {
                try { Accounts.PollAll(); } catch { }
                Interlocked.Exchange(ref acctBusy, 0);
                Post(delegate { OnAccounts(true); });
            });
        }

        void OnAccounts(bool polled)
        {
            List<Slot> n = Accounts.Snapshot();
            bool re = n.Count != slots.Count;
            slots = n;
            if (re) Relayout();
            if (polled) CheckAutoSwitch();
            Render();
        }

        // the live slot at 95% or more of its 5 h or 7 d limit: move to the next slot in order that is under 95%
        void CheckAutoSwitch()
        {
            if (DateTime.Now < autoQuietUntil || slots.Count < 2) return;
            int li = slots.FindIndex(x => Accounts.IsLive(x));
            if (li < 0) return;
            Slot cur = slots[li];
            if (cur.State.Length > 0 || (DateTime.Now - cur.UsageAt).TotalMinutes > 10) return;
            double worst = Math.Max(cur.U5, cur.U7);
            if (worst < 95) return;
            for (int k = 1; k < slots.Count; k++)
            {
                Slot c = slots[(li + k) % slots.Count];
                if (c.State.Length > 0 || (DateTime.Now - c.UsageAt).TotalMinutes > 15) continue;
                if (c.U5 >= 95 || c.U7 >= 95) continue;
                autoQuietUntil = DateTime.Now.AddMinutes(10);
                DoSwitch(c, cur.Label + " at " + Math.Round(worst) + "%", true);
                return;
            }
        }

        void DoSwitch(Slot target, string reason, bool flash)
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                string msg;
                bool ok;
                try { ok = Accounts.Switch(target, out msg); }
                catch (Exception ex) { ok = false; msg = ex.GetType().Name; }
                Post(delegate
                {
                    if (ok && msg == null) Notice("Switched Claude to " + target.Label + (reason != null ? ": " + reason : "") + ". " + Cli.RunningNote);
                    else if (ok) Notice("Claude is " + msg);
                    else Notice("Could not switch Claude to " + target.Label + ": " + msg);
                    OnAccounts(false);
                    if (reason != null || flash) { Peek(); Flash(); }
                });
            });
        }

        void SaveLoginNow()
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                bool created = false;
                LiveLogin l = null;
                try { l = Accounts.Sync(out created); } catch { }
                bool ok = l != null && l.Consistent;
                Post(delegate
                {
                    OnAccounts(false);
                    Notice(!ok ? "Could not read the Claude login" : (created ? "Saved the Claude login as a new slot" : "The Claude login is saved (slot updated)"));
                    StartAccountPoll();
                });
            });
        }

        // ---- drag and drop (files onto the tab / bar)

        protected override void OnDragEnter(DragEventArgs e)
        {
            base.OnDragEnter(e);
            bool files = e.Data != null && e.Data.GetDataPresent(DataFormats.FileDrop);
            e.Effect = files ? DragDropEffects.Copy : DragDropEffects.None;
            dragOver = files;
            if (files && !open) SetOpen(true);
            Render();
        }

        protected override void OnDragOver(DragEventArgs e)
        {
            base.OnDragOver(e);
            e.Effect = e.Data != null && e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
            CastTv over = e.Effect != DragDropEffects.None ? CastRowAt(PointToClient(new Point(e.X, e.Y))) : null;
            string id = over != null ? over.Id : null;
            if (id != dragTvId) { dragTvId = id; Render(); }
        }

        protected override void OnDragLeave(EventArgs e)
        {
            base.OnDragLeave(e);
            dragOver = false;
            Render();
        }

        protected override void OnDragDrop(DragEventArgs e)
        {
            base.OnDragDrop(e);
            dragOver = false;
            string[] files = null;
            try { files = e.Data.GetData(DataFormats.FileDrop) as string[]; } catch { }
            CastTv onTv = CastRowAt(PointToClient(new Point(e.X, e.Y)));
            dragTvId = null;
            HandleDrop(onTv, files);
        }

        // dropped on a TV in the open Cast panel: play it there; anywhere else it goes on the Taildrop shelf as before
        void HandleDrop(CastTv onTv, string[] files)
        {
            if (onTv != null && files != null && files.Length > 0)
            {
                if (CastFile.IsVideo(files[0]) && (full || File.Exists(files[0]))) { StartCast(onTv, CastTarget.ForFile(files[0])); return; }
                Notice("That isn't a video the TV can play");
                Render();
                return;
            }
            AddFiles(files);
        }

        // a window move / resize (title-bar drag, Snap Layouts) runs a modal loop that sets GUI_INMOVESIZE on the
        // foreground thread; a file or text drag does not
        static bool InMoveSize()
        {
            var gi = new GUITHREADINFO();
            gi.cbSize = Marshal.SizeOf(typeof(GUITHREADINFO));
            if (!Native.GetGUIThreadInfo(0, ref gi)) return true;   // unknown: block, as before
            return (gi.flags & 0x2) != 0 || gi.hwndMoveSize != IntPtr.Zero;
        }

        // ---- layout + drawing of the new rows

        float DevW() { return items.Count * SegW * s; }
        float CtlW() { return (AwakeW + (CastOn ? CastW : 0) + (slots.Count > 0 ? AccW : 0) + targets.Count * TgtW) * s; }
        int ShelfShown() { return Math.Min(shelf.Count, ShelfMax); }
        float ShelfW() { return (ShelfShown() * ChipW + (shelf.Count > ShelfMax ? 64 : 0)) * s; }

        Hit HitAt(float x, float y)
        {
            for (int i = hits.Count - 1; i >= 0; i--)
                if (hits[i].R.Contains(x, y)) return hits[i];
            return null;
        }

        // a slider: pressing / dragging inside [x0, x1] calls drag(0..1, false) and releasing calls drag(.., true)
        void AddSlider(RectangleF r, string id, string tip, float x0, float x1, Action<float, bool> drag)
        {
            var h = new Hit();
            h.R = r; h.Id = id; h.Tip = tip; h.Drag = drag; h.X0 = x0; h.X1 = x1;
            hits.Add(h);
        }

        void AddHit(RectangleF r, string id, string tip, Action click)
        {
            var h = new Hit();
            h.R = r; h.Id = id; h.Tip = tip; h.Click = click;
            hits.Add(h);
        }

        static GraphicsPath RoundRect(RectangleF r, float rad)
        {
            var p = new GraphicsPath();
            float d = Math.Min(rad * 2, Math.Min(r.Width, r.Height));
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        void FillRound(Graphics g, RectangleF r, Color c)
        {
            using (GraphicsPath p = RoundRect(r, 8 * s))
            using (var b = new SolidBrush(c)) g.FillPath(b, p);
        }

        void VLine(Graphics g, float x, float y, float h, float a)
        {
            using (var p = new Pen(A(cTrack, a), Math.Max(1f, s))) g.DrawLine(p, x, y + 12 * s, x, y + h - 12 * s);
        }

        void HLine(Graphics g, float x, float y, float w, float a)
        {
            using (var p = new Pen(A(cTrack, a), Math.Max(1f, s))) g.DrawLine(p, x + 8 * s, y, x + w - 8 * s, y);
        }

        StringFormat Near()
        {
            var f = new StringFormat(sfCenter);
            f.Alignment = StringAlignment.Near;
            return f;
        }

        void DrawText(Graphics g, string t, Font f, Color c, float a, RectangleF r, StringFormat sf)
        {
            using (var b = new SolidBrush(A(c, a))) g.DrawString(t ?? "", f, b, r, sf);
        }

        void DrawGlow(Graphics g, GraphicsPath shape, int gm)
        {
            for (int i = gm; i >= 1; i--)
            {
                int alpha = (int)(12 + 40 * (1f - (float)i / gm));
                using (var p = new Pen(Color.FromArgb(alpha, cRed), i * 2f))
                {
                    p.LineJoin = LineJoin.Round;
                    g.DrawPath(p, shape);
                }
            }
        }

        float DrawControls(Graphics g, float ox, float y, float a)
        {
            float inner = We - PadX * s * 2;
            float x = ox + PadX * s + (inner - CtlW()) / 2f;
            if (slots.Count > 0) { DrawPicker(g, x, y, a); x += AccW * s; VLine(g, x, y, CtlH * s, a); }
            DrawAwake(g, x, y, a);
            x += AwakeW * s;
            if (CastOn) { VLine(g, x, y, CtlH * s, a); DrawCast(g, x, y, a); x += CastW * s; }
            foreach (Target t in targets) { VLine(g, x, y, CtlH * s, a); DrawTarget(g, t, x, y, a); x += TgtW * s; }
            y += CtlH * s;
            if (castPanel) y = DrawCastPanel(g, ox, y, a);
            else if (castCtlMode != 0) y = DrawCastCtl(g, ox, y, a);
            if (shelf.Count > 0)
            {
                HLine(g, ox + PadX * s, y, inner, a);
                float sx = ox + PadX * s + (inner - ShelfW()) / 2f;
                for (int i = 0; i < ShelfShown(); i++) { DrawChip(g, shelf[i], sx, y, a); sx += ChipW * s; }
                if (shelf.Count > ShelfMax)
                    DrawText(g, "+" + (shelf.Count - ShelfMax), fName, cName, a, new RectangleF(sx, y, 64 * s, ShelfH * s), sfCenter);
                y += ShelfH * s;
            }
            string hint = HintText();
            DrawText(g, hint, fDetail, hint.StartsWith("Stays on") ? Color.FromArgb(255, 130, 120) : cDetail, a,
                new RectangleF(ox + PadX * s, y, inner, HintH * s), sfCenter);
            return y + HintH * s;
        }

        string HintText()
        {
            if (dragOver)
            {
                CastTv dt = castTvs.FirstOrDefault(v => v.Id == dragTvId);
                return dt != null ? "Drop to play it on " + dt.Name : "Drop to put it on the shelf";
            }
            if (hoverId != null)
            {
                Hit h = hits.FirstOrDefault(x => x.Id == hoverId);
                if (h != null && !string.IsNullOrEmpty(h.Tip)) return h.Tip;
            }
            if (notice != null && (DateTime.Now - noticeAt).TotalMinutes < 30) return notice;
            if (awake) return AwakeText();
            if (targetsErr != null && targets.Count == 0) return "Taildrop: " + targetsErr;
            if (shelf.Count > 0) return "Click PC or Phone to send the shelf";
            return "Drop files here to send them with Taildrop";
        }

        void DrawAwake(Graphics g, float x, float y, float a)
        {
            var r = new RectangleF(x + 4 * s, y + 4 * s, AwakeW * s - 8 * s, CtlH * s - 8 * s);
            if (awake) FillRound(g, r, A(Color.FromArgb(60, cRed), a));
            else if (hoverId == "awake") FillRound(g, r, A(Color.FromArgb(34, 255, 255, 255), a));
            DrawText(g, G_AWAKE, fGlyph, awake ? cRed : cGlyph, a, new RectangleF(x, y + 4 * s, AwakeW * s, 24 * s), sfCenter);
            DrawText(g, "Keep awake", fName, awake ? cText : cName, a, new RectangleF(x, y + 27 * s, AwakeW * s, 17 * s), sfCenter);
            DrawText(g, awake ? "ON" : "off", fDetail, awake ? cRed : cDetail, a, new RectangleF(x, y + 42 * s, AwakeW * s, 14 * s), sfCenter);
            AddHit(r, "awake", awake ? AwakeText() + " Click to turn off." : "Keep awake: keeps running with the lid closed. Click to turn on.",
                delegate { ToggleAwake(); });
        }

        static string Span(TimeSpan t)
        {
            if (t.TotalMinutes < 1) return "now";
            if (t.TotalHours < 1) return (int)t.TotalMinutes + "m";
            if (t.TotalHours < 24) return (int)t.TotalHours + "h " + t.Minutes + "m";
            return (int)t.TotalDays + "d " + t.Hours + "h";
        }

        static string UsageLine(string name, double pct, DateTime reset)
        {
            string l = name + " " + Math.Round(Math.Max(0, pct)) + "%";
            if (reset != DateTime.MinValue) l += " · " + Span(reset - DateTime.Now);
            return l;
        }

        void DrawRing(Graphics g, float cx, float cy, float r, float w, double pct, float a)
        {
            using (var p = new Pen(A(cTrack, a), w)) g.DrawEllipse(p, cx - r, cy - r, 2 * r, 2 * r);
            if (pct <= 0) return;
            Color c = UsageColor(pct);
            using (var p = new Pen(A(c, a), w))
            {
                p.StartCap = LineCap.Round;
                p.EndCap = LineCap.Round;
                g.DrawArc(p, cx - r, cy - r, 2 * r, 2 * r, -90, (float)(360 * Math.Min(100, pct) / 100));
            }
        }

        void DrawTarget(Graphics g, Target t, float x, float y, float a)
        {
            string id = "tgt:" + t.Name;
            var r = new RectangleF(x + 4 * s, y + 4 * s, TgtW * s - 8 * s, CtlH * s - 8 * s);
            if (t.Online && hoverId == id) FillRound(g, r, A(Color.FromArgb(34, 255, 255, 255), a));
            float k = t.Online ? 1f : 0.4f;
            string os = (t.Os ?? "").ToLowerInvariant();
            DrawText(g, os == "android" || os == "ios" ? G_PHONE : G_PC, fGlyph, cGlyph, a * k, new RectangleF(x, y + 4 * s, TgtW * s, 24 * s), sfCenter);
            DrawText(g, t.Label, fName, cName, a * k, new RectangleF(x, y + 27 * s, TgtW * s, 17 * s), sfCenter);
            DrawText(g, t.Online ? "send" : "offline", fDetail, cDetail, a * k, new RectangleF(x, y + 42 * s, TgtW * s, 14 * s), sfCenter);
            string tip = !t.Online ? t.Name + " is offline"
                : (shelf.Count == 0 ? "Drop files on the bar, then click to send them to " + t.Name
                : "Send " + shelf.Count + (shelf.Count == 1 ? " file" : " files") + " to " + t.Name + " with Taildrop");
            AddHit(r, id, tip, delegate { SendShelf(t); });
        }

        void DrawChip(Graphics g, ShelfItem it, float x, float y, float a)
        {
            var r = new RectangleF(x + 4 * s, y + 5 * s, ChipW * s - 8 * s, ShelfH * s - 10 * s);
            FillRound(g, r, A(Color.FromArgb(255, 32, 32, 37), a));
            float th = 28 * s, tx = r.X + 5 * s, ty = r.Y + (r.Height - th) / 2f;
            if (it.Thumb != null)
            {
                float k = Math.Min(th / it.Thumb.Width, th / it.Thumb.Height);
                float w = it.Thumb.Width * k, h = it.Thumb.Height * k;
                using (var ia = new ImageAttributes())
                {
                    var cm = new ColorMatrix();
                    cm.Matrix33 = Clamp01(a);
                    ia.SetColorMatrix(cm);
                    g.DrawImage(it.Thumb, Rectangle.Round(new RectangleF(tx + (th - w) / 2f, ty + (th - h) / 2f, w, h)),
                        0, 0, it.Thumb.Width, it.Thumb.Height, GraphicsUnit.Pixel, ia);
                }
            }
            else DrawText(g, it.Folder ? G_FOLDER : G_FILE, fGlyph, cGlyph, a, new RectangleF(tx, ty, th, th), sfCenter);
            float nx = tx + th + 6 * s, nw = r.Right - nx - 20 * s;
            StringFormat near = Near();
            DrawText(g, it.Name, fDetail, cText, a, new RectangleF(nx, r.Y + 2 * s, nw, 15 * s), near);
            string st = it.Status.Length > 0 ? it.Status : "ready";
            Color sc = it.Status.StartsWith("sent") ? cGreen : (it.Status == "failed" ? cRed : (it.Status.Length > 0 ? cAmber : cDetail));
            DrawText(g, st, fDetail, sc, a, new RectangleF(nx, r.Y + 17 * s, nw, 15 * s), near);
            AddHit(r, "chip:" + it.FilePath, it.FilePath + (it.Error != null ? "  (" + it.Error + ")" : ""), null);
            var xr = new RectangleF(r.Right - 19 * s, r.Y + 2 * s, 16 * s, 16 * s);
            DrawText(g, G_CLOSE, fBolt, hoverId == "x:" + it.FilePath ? cText : cDim, a, xr, sfCenter);
            AddHit(xr, "x:" + it.FilePath, "Remove " + it.Name + " from the shelf", delegate { RemoveShelf(it); });
        }

        // ---- account picker: the bar shows only the live account; a click drops down the others

        sealed class DarkColors : ProfessionalColorTable
        {
            static readonly Color Bg = Color.FromArgb(255, 22, 22, 26), Sel = Color.FromArgb(255, 48, 48, 56), Line = Color.FromArgb(255, 62, 62, 70);
            public override Color ToolStripDropDownBackground { get { return Bg; } }
            public override Color ImageMarginGradientBegin { get { return Bg; } }
            public override Color ImageMarginGradientMiddle { get { return Bg; } }
            public override Color ImageMarginGradientEnd { get { return Bg; } }
            public override Color MenuBorder { get { return Line; } }
            public override Color MenuItemBorder { get { return Sel; } }
            public override Color MenuItemSelected { get { return Sel; } }
            public override Color MenuItemSelectedGradientBegin { get { return Sel; } }
            public override Color MenuItemSelectedGradientEnd { get { return Sel; } }
            public override Color MenuItemPressedGradientBegin { get { return Sel; } }
            public override Color MenuItemPressedGradientEnd { get { return Sel; } }
            public override Color SeparatorDark { get { return Line; } }
            public override Color SeparatorLight { get { return Bg; } }
        }

        ContextMenuStrip picker;
        Font fChevron;
        DateTime flashUntil = DateTime.MinValue;
        System.Windows.Forms.Timer flashTimer;
        bool hotkeyOk;
        public static bool FakeDevices;   // --pinned-demo: made-up devices for screenshots

        void BuildPicker()
        {
            picker = new ContextMenuStrip();
            picker.Renderer = new ToolStripProfessionalRenderer(new DarkColors());
            picker.Font = new Font("Segoe UI", 10f);
            picker.ShowImageMargin = true;
            picker.ImageScalingSize = new Size((int)(22 * s), (int)(22 * s));
            picker.Closed += delegate { Render(); };
        }

        Slot LiveSlot() { return slots.FirstOrDefault(x => Accounts.IsLive(x)); }

        // used % against the batteries' thresholds on what is left: red under 30% left, amber under 50% left
        static Color UsageColor(double used)
        {
            double left = 100 - used;
            if (left < 30) return cRed;
            if (left < 50) return cAmber;
            return cGreen;
        }

        Bitmap RingIcon(Slot t)
        {
            int px = (int)(22 * s);
            var b = new Bitmap(px, px, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(b))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                DrawRing(g, px / 2f, px / 2f, px / 2f - 3 * s, 3 * s, t.State.Length > 0 ? -1 : t.U5, 1f);
            }
            return b;
        }

        static string Brief(Slot t)
        {
            if (t.State.Length > 0) return t.State;
            if (t.UsageAt == DateTime.MinValue) return "no usage yet";
            string r = UsageLine("5h", t.U5, t.R5) + "     7d " + Math.Round(Math.Max(0, t.U7)) + "%";
            if (t.Note.Length > 0) r += "   (" + t.Note + ")";
            return r;
        }

        void OpenPicker(RectangleF r)
        {
            foreach (ToolStripItem old in picker.Items) if (old.Image != null) old.Image.Dispose();
            picker.Items.Clear();
            foreach (Slot sl in slots.Where(x => !Accounts.IsLive(x)))
            {
                Slot t = sl;
                var mi = new ToolStripMenuItem(t.Label + "      " + Brief(t), RingIcon(t), delegate { DoSwitch(t, null, false); });
                mi.ForeColor = t.State.Length > 0 ? cAmber : cText;
                mi.ToolTipText = t.Email + " / " + t.OrgName;
                picker.Items.Add(mi);
            }
            if (picker.Items.Count == 0)
            {
                var none = new ToolStripMenuItem("No other saved account: sign in with claude /login");
                none.Enabled = false;
                picker.Items.Add(none);
            }
            picker.Items.Add(new ToolStripSeparator());
            var save = new ToolStripMenuItem("Save current Claude login as a slot", null, delegate { SaveLoginNow(); });
            save.ForeColor = cName;
            picker.Items.Add(save);
            Native.SetForegroundWindow(Handle);
            picker.Show(new Point(pushX + (int)r.Left, pushY + Math.Max(pushH, (int)r.Bottom) + (int)(4 * s)));
            Render();
        }

        void Flash()
        {
            flashUntil = DateTime.Now.AddSeconds(4);
            if (flashTimer == null)
            {
                flashTimer = new System.Windows.Forms.Timer();
                flashTimer.Interval = 70;
                flashTimer.Tick += delegate { Render(); if (DateTime.Now >= flashUntil) flashTimer.Stop(); };
            }
            flashTimer.Start();
        }

        void HotkeyNext()
        {
            Slot n = null;
            if (slots.Count >= 2)
            {
                int li = slots.FindIndex(x => Accounts.IsLive(x));
                n = slots[(li + 1) % slots.Count];
            }
            if (n == null) { Notice("Only one Claude account is saved"); Peek(); Flash(); return; }
            DoSwitch(n, null, true);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            if (!demo && !pinned) hotkeyOk = Native.RegisterHotKey(Handle, 0xBC01, 0x4000 | 0x1 | 0x2 | 0x4, 0x43);   // Ctrl+Alt+Shift+C
        }

        void DrawPicker(Graphics g, float x, float y, float a)
        {
            Slot sl = LiveSlot();
            const string id = "picker";
            var r = new RectangleF(x + 4 * s, y + 4 * s, AccW * s - 8 * s, CtlH * s - 8 * s);
            if (DateTime.Now < flashUntil)
            {
                float k = 0.5f + 0.5f * (float)Math.Sin(clock.ElapsedMilliseconds / 120.0);
                FillRound(g, r, A(Color.FromArgb((int)(50 + 80 * k), cAmber), a));
            }
            else if (hoverId == id || picker.Visible) FillRound(g, r, A(Color.FromArgb(34, 255, 255, 255), a));
            bool bad = sl == null || sl.State.Length > 0;
            float rcx = x + 29 * s, rcy = y + CtlH * s / 2f;
            DrawRing(g, rcx, rcy, 15 * s, 4f * s, bad ? -1 : sl.U5, a);
            if (sl != null && !bad && sl.UsageAt != DateTime.MinValue)
                DrawText(g, Math.Round(Math.Max(0, sl.U5)).ToString(), fDetail, cName, a, new RectangleF(rcx - 12 * s, rcy - 8 * s, 24 * s, 16 * s), sfCenter);
            float tx = x + 52 * s, tw = AccW * s - 58 * s;
            StringFormat near = Near();
            string label = sl == null ? "Claude" : sl.Label;
            float lw = Math.Min(g.MeasureString(label, fName).Width, tw - 16 * s);
            DrawText(g, label, fName, cText, a, new RectangleF(tx, y + 5 * s, lw + 2 * s, 18 * s), near);
            DrawText(g, "", fChevron, cName, a, new RectangleF(tx + lw, y + 6 * s, 14 * s, 16 * s), sfCenter);
            string l2, l3;
            if (sl == null) { l2 = slots.Count == 0 ? "no saved login" : "no live login"; l3 = "click to pick"; }
            else if (bad) { l2 = sl.State; l3 = sl.Email; }
            else if (sl.UsageAt == DateTime.MinValue) { l2 = "5h …"; l3 = "7d …"; }
            else { l2 = UsageLine("5h", sl.U5, sl.R5); l3 = UsageLine("7d", sl.U7, sl.R7); }
            DrawText(g, l2, fDetail, bad ? cAmber : cName, a, new RectangleF(tx, y + 23 * s, tw, 15 * s), near);
            DrawText(g, l3, fDetail, cDetail, a, new RectangleF(tx, y + 37 * s, tw, 15 * s), near);
            string tip = sl == null ? "Pick the Claude account for terminal claude and headless jobs"
                : "Terminal claude and headless jobs use " + sl.Label + " (" + sl.Email + " / " + sl.OrgName + ")" +
                  (sl.Note.Length > 0 ? ". " + sl.Note : "") + ". Click to switch: " + Cli.RunningNote;
            AddHit(r, id, tip, delegate { OpenPicker(r); });
        }

        // ---- cast: the button in the controls row, and the panel under it

        void TrackForeground()
        {
            if (!CastOn || full) return;
            IntPtr h = CastWin.RawForeground();
            if (h == castRawFg) return;
            castRawFg = h;
            if (CastWin.Usable(h, OwnPid)) castFg = h;   // our own windows and the shell never replace it
        }

        void RefreshFgLabel()
        {
            if (full) return;
            if (castFg != IntPtr.Zero && CastWin.Usable(castFg, OwnPid)) castFgApp = CastWin.AppName(castFg);
            else { castFg = IntPtr.Zero; castFgApp = ""; }
        }

        bool CastNeedsFfmpeg() { return castMode == "list" && castFfmpeg == null; }

        int CastRows() { return castMode == "windows" ? Math.Max(1, Math.Min(castWins.Count, 7)) : Math.Max(1, castTvs.Count); }

        // ---- the playback card: while a cast runs (and the TV list is closed) the bar shows what the TV is doing and lets you steer it.
        // A file the TV plays itself: seek bar with elapsed / total, -10 s, play / pause, +10 s. Any cast the native link carries: the TV's volume + mute.
        // Stop is always there. Everything the TV reports comes back through CastSession (status poll, only while casting).
        const float CtlSeekH = 22, CtlRowH = 34;
        int castCtlMode;                      // 0 none, 1 volume + stop, 2 seek bar + buttons + volume + stop (set by Relayout)
        Hit dragHit; float dragFrac; long dragVolAt, lastCtlRender;

        int CastCtlModeNow()
        {
            CastSession c = castSess;
            if (castPanel || castState != "casting" || c == null) return 0;
            return c.HasMediaControls ? 2 : (c.HasVolume ? 1 : 0);
        }

        const float CtlTrimH = 32;
        bool castCtlTrim;                     // the sound-sync row (a screen / window cast on the built-in Cast Streaming engine)
        // one press of a sound-sync button: applied to the audio stamps at once, remembered in settings.ini (cast_audio_offset_ms) for the next cast
        static int SoundStep { get { return (Control.ModifierKeys & Keys.Shift) != 0 ? 100 : 20; } }
        internal void TrimSound(int deltaMs)
        {
            CastSession c = castSess;
            if (c == null || !c.HasAudioTrim) return;
            int v = c.TrimAudio(deltaMs);
            if (cfg == null) cfg = new Settings();
            cfg.CastAudioOffsetMs = v;
            if (!full) try { cfg.Save(); } catch { }
            Render();
        }

        float CastCtlH() { return castCtlMode == 0 ? 0 : (6 + (castCtlMode == 2 ? CtlSeekH : 0) + CtlRowH + (castCtlTrim ? CtlTrimH : 0) + 4) * s; }

        internal int CastCtlModeForTest { get { return castCtlMode; } }

        static string FmtTime(double sec)
        {
            if (sec < 0 || double.IsNaN(sec)) sec = 0;
            int t = (int)sec, h = t / 3600, m = t / 60 % 60, ss = t % 60;
            return h > 0 ? h + ":" + m.ToString("00") + ":" + ss.ToString("00") : m + ":" + ss.ToString("00");
        }

        void DrawSlider(Graphics g, float x0, float x1, float cy, float frac, bool hot, Color fill, float a)
        {
            frac = Clamp01(frac);
            float th = 4 * s, kx = x0 + (x1 - x0) * frac;
            using (var b = new SolidBrush(A(cTrack, a))) g.FillRectangle(b, x0, cy - th / 2, x1 - x0, th);
            using (var b = new SolidBrush(A(fill, a))) g.FillRectangle(b, x0, cy - th / 2, Math.Max(0, kx - x0), th);
            float kr = (hot ? 7 : 5.5f) * s;
            using (var b = new SolidBrush(A(cText, a))) g.FillEllipse(b, kx - kr, cy - kr, kr * 2, kr * 2);
        }

        void DrawPlayIcon(Graphics g, float cx, float cy, bool playShape, Color c, float a)
        {
            using (var b = new SolidBrush(A(c, a)))
            {
                float u = 7 * s;
                if (playShape) g.FillPolygon(b, new[] { new PointF(cx - u * 0.6f, cy - u), new PointF(cx - u * 0.6f, cy + u), new PointF(cx + u * 0.95f, cy) });
                else { g.FillRectangle(b, cx - u * 0.75f, cy - u, u * 0.55f, u * 2); g.FillRectangle(b, cx + u * 0.2f, cy - u, u * 0.55f, u * 2); }
            }
        }

        void DrawSpeaker(Graphics g, float cx, float cy, bool muted, float level, Color c, float a)
        {
            float u = 6 * s;
            using (var b = new SolidBrush(A(c, a)))
            using (var p = new Pen(A(c, a), Math.Max(1.4f, 1.5f * s)))
            {
                g.FillPolygon(b, new[] { new PointF(cx - u * 1.5f, cy - u * 0.5f), new PointF(cx - u * 0.7f, cy - u * 0.5f), new PointF(cx + u * 0.2f, cy - u * 1.2f),
                    new PointF(cx + u * 0.2f, cy + u * 1.2f), new PointF(cx - u * 0.7f, cy + u * 0.5f), new PointF(cx - u * 1.5f, cy + u * 0.5f) });
                if (muted || level <= 0.001f) { g.DrawLine(p, cx + u * 0.7f, cy - u * 0.6f, cx + u * 1.6f, cy + u * 0.6f); g.DrawLine(p, cx + u * 1.6f, cy - u * 0.6f, cx + u * 0.7f, cy + u * 0.6f); }
                else
                {
                    g.DrawArc(p, cx - u * 0.6f, cy - u * 0.7f, u * 1.6f, u * 1.4f, -50, 100);
                    if (level > 0.5f) g.DrawArc(p, cx - u * 1.1f, cy - u * 1.2f, u * 2.6f, u * 2.4f, -50, 100);
                }
            }
        }

        // a button with a drawn icon (or text) inside
        void CtlButton(Graphics g, RectangleF r, string id, string tip, float a, Action<Graphics, RectangleF> icon, Action click)
        {
            Color fill = hoverId == id ? Color.FromArgb(255, 64, 64, 76) : Color.FromArgb(255, 36, 36, 42);
            FillRound(g, r, A(fill, a));
            icon(g, r);
            AddHit(r, id, tip, click);
        }

        float DrawCastCtl(Graphics g, float ox, float y, float a)
        {
            CastSession c = castSess;
            float inner = We - PadX * s * 2, x0 = ox + PadX * s;
            HLine(g, x0, y, inner, a);
            y += 6 * s;
            if (c == null) return y + CastCtlH() - 6 * s;
            float left = x0 + 12 * s, right = x0 + inner - 12 * s;
            StringFormat near = Near();
            var far = new StringFormat(sfCenter); far.Alignment = StringAlignment.Far;
            if (castCtlMode == 2)
            {
                double dur = c.MediaDuration;
                bool dragging = dragHit != null && dragHit.Id == "ctl:seek";
                double pos = dragging && dur > 0 ? dragFrac * dur : c.Position();
                float bx0 = left + 54 * s, bx1 = right - 54 * s;
                DrawText(g, FmtTime(pos), fDetail, cText, a, new RectangleF(left, y, 48 * s, CtlSeekH * s), far);
                DrawText(g, dur > 0 ? FmtTime(dur) : "--:--", fDetail, cDetail, a, new RectangleF(bx1 + 8 * s, y, 56 * s, CtlSeekH * s), near);
                DrawSlider(g, bx0, bx1, y + CtlSeekH * s / 2f, dur > 0 ? (float)(pos / dur) : 0f, dragging || hoverId == "ctl:seek", cBlue, a);
                if (dur > 0)
                    AddSlider(new RectangleF(bx0 - 8 * s, y, bx1 - bx0 + 16 * s, CtlSeekH * s), "ctl:seek", "Click or drag to jump to a spot", bx0, bx1,
                        delegate (float f, bool fin) { if (fin) c.Seek(f * c.MediaDuration); else dragFrac = f; });
                y += CtlSeekH * s;
            }
            float by = y + 3 * s, bh = 28 * s, x = left;
            if (castCtlMode == 2)
            {
                CtlButton(g, new RectangleF(x, by, 52 * s, bh), "ctl:back", "Back 10 seconds", a, delegate (Graphics gg, RectangleF r) { DrawText(gg, "-10 s", fName, cText, a, r, sfCenter); }, delegate { c.SeekBy(-10); Render(); });
                x += 58 * s;
                bool paused = c.Paused;
                CtlButton(g, new RectangleF(x, by, 46 * s, bh), "ctl:play", paused ? "Resume" : "Pause", a,
                    delegate (Graphics gg, RectangleF r) { DrawPlayIcon(gg, r.X + r.Width / 2f, r.Y + r.Height / 2f, paused, cText, a); }, delegate { c.TogglePause(); Render(); });
                x += 52 * s;
                CtlButton(g, new RectangleF(x, by, 52 * s, bh), "ctl:fwd", "Forward 10 seconds", a, delegate (Graphics gg, RectangleF r) { DrawText(gg, "+10 s", fName, cText, a, r, sfCenter); }, delegate { c.SeekBy(10); Render(); });
                x += 52 * s + 22 * s;
            }
            // the TV's volume
            float lvl = (float)Math.Max(0, c.VolLevel);
            bool muted = c.VolMuted;
            CtlButton(g, new RectangleF(x, by, 34 * s, bh), "ctl:mute", muted ? "Unmute the TV" : "Mute the TV", a,
                delegate (Graphics gg, RectangleF r) { DrawSpeaker(gg, r.X + r.Width / 2f, r.Y + r.Height / 2f, muted, lvl, cText, a); }, delegate { c.ToggleMute(); Render(); });
            x += 40 * s;
            float vx0 = x, vx1 = x + 120 * s;
            bool vdrag = dragHit != null && dragHit.Id == "ctl:vol";
            DrawSlider(g, vx0, vx1, by + bh / 2f, muted ? 0f : lvl, vdrag || hoverId == "ctl:vol", muted ? cDim : cBlue, a);
            AddSlider(new RectangleF(vx0 - 8 * s, by, vx1 - vx0 + 16 * s, bh), "ctl:vol", "TV volume: click or drag", vx0, vx1,
                delegate (float f, bool fin)
                {
                    long now = clock.ElapsedMilliseconds;
                    if (fin || now - dragVolAt > 150) { dragVolAt = now; c.SetVolume(f); } else c.VolLevel = f;
                });
            DrawText(g, c.VolLevel < 0 ? "" : Math.Round((muted ? 0 : lvl) * 100) + "%", fDetail, cDetail, a, new RectangleF(vx1 + 8 * s, by, 44 * s, bh), near);
            DrawBtn(g, new RectangleF(right - 64 * s, by, 64 * s, bh), "Stop", "ctl:stop", "Stop the cast on " + castTvName, true, a, delegate { StopCast(); });
            y += CtlRowH * s;
            if (castCtlTrim)
            {
                // sound sync: the picture is the reference, the buttons move the sound against it from now on (the TV is not asked anything)
                float ty = y + 2 * s, th = 26 * s;
                int off = c.AudioOffsetNow;
                DrawText(g, "Sound sync", fName, cText, a, new RectangleF(left, ty, 90 * s, th), near);
                var minus = new RectangleF(left + 96 * s, ty, 40 * s, th);
                var plus = new RectangleF(left + 96 * s + 40 * s + 148 * s, ty, 40 * s, th);
                CtlButton(g, minus, "ctl:snd-", "Sound earlier by 20 ms (Shift: 100 ms) - press when the sound comes after the picture", a, delegate (Graphics gg, RectangleF r) { DrawText(gg, "-", fValue, cText, a, r, sfCenter); }, delegate { TrimSound(-SoundStep); });
                CtlButton(g, plus, "ctl:snd+", "Sound later by 20 ms (Shift: 100 ms) - press when the sound comes before the picture", a, delegate (Graphics gg, RectangleF r) { DrawText(gg, "+", fValue, cText, a, r, sfCenter); }, delegate { TrimSound(SoundStep); });
                string ro = off == 0 ? "sound in step" : "sound " + (off < 0 ? "-" : "+") + Math.Abs(off) + " ms";
                DrawText(g, ro, fName, off == 0 ? cDetail : cBlue, a, new RectangleF(minus.Right, ty, plus.X - minus.Right, th), sfCenter);
                DrawText(g, off < 0 ? "earlier than the picture" : (off > 0 ? "later than the picture" : "late? press -   early? press +"), fDetail, cDetail, a, new RectangleF(plus.Right + 10 * s, ty, right - plus.Right - 10 * s, th), near);
                y += CtlTrimH * s;
            }
            return y + 4 * s;
        }

        float CastPanelH()
        {
            if (!castPanel) return 0;
            return (CastHeadH + (CastNeedsFfmpeg() ? CastMsgH : 0) + CastRows() * (castMode == "windows" ? CastWinH : CastRowH) + 6) * s;
        }

        void OpenCast()
        {
            castPanel = true; castMode = "list"; castPick = null;
            RefreshFgLabel();
            if (!full)
            {
                // "castFfmpeg" is the capture engine the buttons need: ffmpeg, or Chrome's own mirroring
                castFfmpeg = CastFfmpeg.Find() ?? (CastSession.Engine != "stream" && ChromeMirror.Find() != null ? "chrome" : null);
                castTvs = castScan.Shown();
                castScan.OnChange = delegate { Post(delegate { castTvs = castScan.Shown(); if (castPanel) { Relayout(); Render(); } }); };
                castScan.Start(7000, true);   // looks on a worker thread, and only now: not at start-up
            }
            Relayout(); Render();
        }

        void CloseCast()
        {
            castPanel = false; castMode = "list"; castScan.Stop();
            Relayout(); Render();
        }

        void CastScreen(CastTv tv) { StartCast(tv, CastWin.ForScreen()); }

        // click 2, "This app": the window that had focus before the bar was shown; with none, a list to choose from
        void CastApp(CastTv tv)
        {
            RefreshFgLabel();
            if (castFgApp.Length > 0) { StartCast(tv, full ? DemoWindow() : CastWin.ForWindow(castFg)); return; }
            castPick = tv; castMode = "windows";
            castWins = full ? DemoWindows() : CastWin.List(OwnPid);
            Relayout(); Render();
        }

        // "Play a file...": the TV pulls the file from this PC and plays it itself
        void PlayFile(CastTv tv)
        {
            if (full) { StartCast(tv, CastTarget.ForFile(@"C:\Videos\Holiday in Spain.mp4")); return; }
            string path = null;
            dialogOpen = true;
            try
            {
                using (var dlg = new OpenFileDialog())
                {
                    dlg.Title = "Play on " + tv.Name;
                    dlg.Filter = "Video files|" + string.Join(";", CastFile.VideoExt.Select(e => "*" + e).ToArray()) + "|All files|*.*";
                    dlg.CheckFileExists = true;
                    if (dlg.ShowDialog(this) == DialogResult.OK) path = dlg.FileName;
                }
            }
            catch { }
            finally { dialogOpen = false; }
            if (path != null) StartCast(tv, CastTarget.ForFile(path));
        }

        CastTv CastRowAt(Point client)
        {
            if (!castPanel || castMode != "list") return null;
            foreach (var kv in castRows) if (kv.Value.Contains(client.X, client.Y)) return kv.Key;
            return null;
        }

        void StartCast(CastTv tv, CastTarget target)
        {
            if (castSess != null) castSess.Stop(false);
            if (!CastLink.LoopbackOnly) CastSession.LogPath = Path.Combine(Settings.Dir, "cast-last.txt");   // the cast log: see CastSession.Log
            if (!CastLink.LoopbackOnly) try { Settings fresh = Settings.Load(); CastSession.DefaultDelayMs = fresh.CastDelayMs; CastSession.ApplyQuality(fresh); } catch { }   // cast_delay_ms, cast_quality...: edit settings.ini, the next cast uses it
            var sess = new CastSession(tv, target);
            sess.OnState = delegate (CastSession x, string state, string msg) { Post(delegate { OnCastState(x, state, msg); }); };
            castSess = sess; castState = "connecting"; castTvName = tv.Name;
            CaptureShield();
            castPanel = false; castMode = "list"; castScan.Stop();
            Relayout(); Render();
            sess.Start();
        }

        void OnCastState(CastSession sess, string state, string msg)
        {
            if (sess != castSess) return;   // an old session finishing
            if (state == "casting")
            {
                castState = "casting";
                Notice(sess.Target.File != null ? msg : "Casting " + (sess.Target.Screen ? "the screen" : sess.Target.Label) + " to " + sess.Tv.Name + (sess.AudioScope == "whole PC" && sess.AudioIncluded ? " (sound of the whole PC)" : (sess.AudioIncluded || sess.EngineUsed == "chrome" ? "" : " (no sound)")));
            }
            else if (state == "stopped" || state == "error")
            {
                castState = ""; castSess = null;
                CaptureShield();
                Notice(state == "error" ? "Cast failed: " + msg : msg);
                Peek();   // the bar may be closed: show why the TV went dark
            }
            Relayout();
            Render();
        }

        void StopCast()
        {
            CastSession sess = castSess;
            castSess = null; castState = ""; dragHit = null;
            CaptureShield();
            if (sess != null) sess.Stop(false);
            Notice("Cast stopped");
            Relayout(); Render();
        }

        void CaptureShield() { if (IsHandleCreated && !full) CastWin.HideFromCapture(Handle, castState != ""); }

        void ClickCast()
        {
            if (castState != "") StopCast();
            else if (castPanel) CloseCast();
            else OpenCast();
        }

        static void DrawCastIcon(Graphics g, float cx, float cy, Color c, float a)
        {
            float w = 21, h = 15, x = cx - w / 2f, y = cy - h / 2f;
            using (var p = new Pen(A(c, a), 1.7f))
            {
                p.LineJoin = LineJoin.Round; p.StartCap = LineCap.Round; p.EndCap = LineCap.Round;
                g.DrawLines(p, new[] { new PointF(x, y + 4.5f), new PointF(x, y), new PointF(x + w, y), new PointF(x + w, y + h), new PointF(x + 9, y + h) });
                for (int i = 1; i <= 2; i++) g.DrawArc(p, x - i * 4.6f, y + h - i * 4.6f, i * 9.2f, i * 9.2f, 270, 90);
            }
            using (var b = new SolidBrush(A(c, a))) g.FillEllipse(b, x - 1.6f, y + h - 1.6f, 3.2f, 3.2f);
        }

        static void DrawTvIcon(Graphics g, float x, float y, float w, float h, Color c, float a)
        {
            using (var p = new Pen(A(c, a), 1.5f))
            {
                p.LineJoin = LineJoin.Round; p.StartCap = LineCap.Round; p.EndCap = LineCap.Round;
                g.DrawRectangle(p, x, y, w, h - 3);
                g.DrawLine(p, x + w * 0.3f, y + h - 0.5f, x + w * 0.7f, y + h - 0.5f);
            }
        }

        void DrawCast(Graphics g, float x, float y, float a)
        {
            const string id = "cast";
            bool on = castState == "casting", busy = castState == "connecting";
            var r = new RectangleF(x + 4 * s, y + 4 * s, CastW * s - 8 * s, CtlH * s - 8 * s);
            if (on) FillRound(g, r, A(Color.FromArgb(54, cBlue), a));
            else if (busy) FillRound(g, r, A(Color.FromArgb(48, cAmber), a));
            else if (hoverId == id || castPanel) FillRound(g, r, A(Color.FromArgb(34, 255, 255, 255), a));
            Color ic = on ? cBlue : (busy ? cAmber : cGlyph);
            DrawCastIcon(g, x + CastW * s / 2f, y + 16 * s, ic, a);
            DrawText(g, on ? "Stop cast" : (busy ? "Connecting" : "Cast"), fName, on ? cBlue : (busy ? cAmber : cName), a, new RectangleF(x, y + 27 * s, CastW * s, 17 * s), sfCenter);
            DrawText(g, on || busy ? castTvName : "to a TV", fDetail, on ? cBlue : (busy ? cAmber : cDetail), a, new RectangleF(x + 4 * s, y + 42 * s, CastW * s - 8 * s, 14 * s), sfCenter);
            string tip = on ? "Stop cast - " + castTvName
                : (busy ? "Connecting to " + castTvName + ". Click to cancel."
                : (castPanel ? "Close the TV list" : "Cast to a TV on your Wi-Fi: pick one, then Full screen or one app"));
            AddHit(r, id, tip, delegate { ClickCast(); });
        }

        void DrawBtn(Graphics g, RectangleF r, string text, string id, string tip, bool enabled, float a, Action click)
        {
            Color fill = !enabled ? Color.FromArgb(255, 24, 24, 28) : (hoverId == id ? Color.FromArgb(255, 64, 64, 76) : Color.FromArgb(255, 36, 36, 42));
            FillRound(g, r, A(fill, a));
            DrawText(g, text, fName, enabled ? cText : cDim, a, r, sfCenter);
            if (enabled) AddHit(r, id, tip, click);
        }

        float DrawCastPanel(Graphics g, float ox, float y, float a)
        {
            float inner = We - PadX * s * 2, x0 = ox + PadX * s;
            HLine(g, x0, y, inner, a);
            bool win = castMode == "windows";
            StringFormat near = Near();
            DrawText(g, win ? "Which window goes to " + castPick.Name + "?" : "Cast to a TV", fName, cText, a, new RectangleF(x0 + 12 * s, y, inner - 110 * s, CastHeadH * s), near);
            if (win)
                DrawBtn(g, new RectangleF(x0 + inner - 74 * s, y + 3 * s, 64 * s, 20 * s), "Back", "cast:back", "Back to the list of TVs", true, a, delegate { castMode = "list"; Relayout(); Render(); });
            else
            {
                bool scanning = castScan.Scanning && !full;
                DrawBtn(g, new RectangleF(x0 + inner - 94 * s, y + 3 * s, 84 * s, 20 * s), scanning ? "Looking..." : "Rescan", "cast:rescan", "Ask the network for TVs again", !scanning, a,
                    delegate { if (!full) castScan.Start(7000, true); Relayout(); Render(); });
            }
            y += CastHeadH * s;
            if (CastNeedsFfmpeg())
            {
                DrawText(g, "Screen and app casting need ffmpeg: winget install Gyan.FFmpeg (video files don't)", fDetail, cAmber, a, new RectangleF(x0, y, inner, CastMsgH * s), sfCenter);
                y += CastMsgH * s;
            }
            if (win)
            {
                if (castWins.Count == 0)
                    DrawText(g, "No windows to cast", fDetail, cDetail, a, new RectangleF(x0, y, inner, CastWinH * s), sfCenter);
                for (int i = 0; i < Math.Min(castWins.Count, 7); i++)
                {
                    CastWin.Win w = castWins[i];
                    var row = new RectangleF(x0 + 6 * s, y + 2 * s, inner - 12 * s, CastWinH * s - 4 * s);
                    string id = "win:" + w.Hwnd.ToInt64();
                    if (hoverId == id) FillRound(g, row, A(Color.FromArgb(34, 255, 255, 255), a));
                    DrawText(g, w.App, fName, cText, a, new RectangleF(row.X + 8 * s, row.Y, 150 * s, row.Height), near);
                    DrawText(g, CastWin.Shorten(w.Title, 60), fDetail, cDetail, a, new RectangleF(row.X + 162 * s, row.Y, row.Width - 170 * s, row.Height), near);
                    CastWin.Win wc = w; CastTv tv = castPick;
                    AddHit(row, id, "Cast " + w.App + " to " + castPick.Name, delegate { StartCast(tv, full ? DemoWindow() : CastWin.ForWindow(wc.Hwnd)); });
                    y += CastWinH * s;
                }
                if (castWins.Count == 0) y += CastWinH * s;
            }
            else if (castTvs.Count == 0)
            {
                DrawText(g, castScan.Scanning && !full ? "Looking for TVs..." : "No TVs found - same Wi-Fi?", fName, cDetail, a, new RectangleF(x0, y, inner, CastRowH * s), sfCenter);
                y += CastRowH * s;
            }
            else
            {
                bool ok = castFfmpeg != null;
                castRows.Clear();
                string appText = castFgApp.Length > 0 ? "This app: " + castFgApp : "Choose window...";
                for (int i = 0; i < castTvs.Count; i++)
                {
                    CastTv tv = castTvs[i];
                    float bh = 26 * s, by = y + (CastRowH * s - bh) / 2f;
                    var appR = new RectangleF(x0 + inner - (10 + CastAppW) * s, by, CastAppW * s, bh);
                    var fullR = new RectangleF(appR.X - (8 + CastFullW) * s, by, CastFullW * s, bh);
                    var fileR = new RectangleF(fullR.X - (8 + CastFileW) * s, by, CastFileW * s, bh);
                    if (i > 0) HLine(g, x0 + 10 * s, y, inner - 20 * s, a * 0.5f);
                    var rowR = new RectangleF(x0 + 4 * s, y + 1 * s, inner - 8 * s, CastRowH * s - 2 * s);
                    castRows.Add(new KeyValuePair<CastTv, RectangleF>(tv, rowR));
                    if (dragOver && dragTvId == tv.Id) FillRound(g, rowR, A(Color.FromArgb(70, cBlue), a));
                    DrawTvIcon(g, x0 + 14 * s, y + (CastRowH * s - 14 * s) / 2f, 20 * s, 14 * s, cGlyph, a);
                    float nw = fileR.X - (x0 + 44 * s) - 6 * s;
                    DrawText(g, tv.Name, fName, cText, a, new RectangleF(x0 + 44 * s, y + 4 * s, nw, 18 * s), near);
                    DrawText(g, tv.Model, fDetail, cDetail, a, new RectangleF(x0 + 44 * s, y + 21 * s, nw, 15 * s), near);
                    DrawBtn(g, fileR, "Play a file...", "tv:" + tv.Id + ":file", "Play a video file from this PC on " + tv.Name + " - the TV plays it itself, no delay (or drop a file here)", true, a, delegate { PlayFile(tv); });
                    DrawBtn(g, fullR, "Full screen", "tv:" + tv.Id + ":screen", "Cast the whole screen to " + tv.Name, ok, a, delegate { CastScreen(tv); });
                    DrawBtn(g, appR, appText, "tv:" + tv.Id + ":app", castFgApp.Length > 0 ? "Cast just " + castFgApp + " to " + tv.Name : "Pick a window to cast to " + tv.Name, ok, a, delegate { CastApp(tv); });
                    y += CastRowH * s;
                }
            }
            return y + 6 * s;
        }

        List<Item> DemoDevices()
        {
            return new List<Item> {
                Bat("AirPods Pro", G_HEADPHONE, 70, "L 70  R 80  Case 40", false),
                Bat("MX Master 3S", G_MOUSE, 45, null, true),
                Drv("SanDisk Ultra (E:)", 41, 58) };
        }

        // ---------------- fonts + layout

        void MakeFonts()
        {
            fValue = new Font("Segoe UI Semibold", 13.5f * s, FontStyle.Regular, GraphicsUnit.Pixel);
            fName = new Font("Segoe UI", 12.5f * s, FontStyle.Regular, GraphicsUnit.Pixel);
            fDetail = new Font("Segoe UI", 10.5f * s, FontStyle.Regular, GraphicsUnit.Pixel);
            fEmpty = new Font("Segoe UI", 12.5f * s, FontStyle.Regular, GraphicsUnit.Pixel);
            string ico = FontExists("Segoe Fluent Icons") ? "Segoe Fluent Icons" : "Segoe MDL2 Assets";
            fGlyph = new Font(ico, 18f * s, FontStyle.Regular, GraphicsUnit.Pixel);
            fBolt = new Font(ico, 13f * s, FontStyle.Regular, GraphicsUnit.Pixel);
            fChevron = new Font(ico, 9f * s, FontStyle.Regular, GraphicsUnit.Pixel);

            sfCenter = new StringFormat(StringFormatFlags.NoWrap);
            sfCenter.Alignment = StringAlignment.Center;
            sfCenter.LineAlignment = StringAlignment.Center;
            sfCenter.Trimming = StringTrimming.EllipsisCharacter;

            sfName = new StringFormat(StringFormatFlags.LineLimit);
            sfName.Alignment = StringAlignment.Center;
            sfName.LineAlignment = StringAlignment.Near;
            sfName.Trimming = StringTrimming.EllipsisWord;

            nameH = (float)Math.Ceiling(fName.GetHeight() * 2) + 1;
        }

        static bool FontExists(string n)
        {
            using (var f = new Font(n, 10f)) return string.Equals(f.Name, n, StringComparison.OrdinalIgnoreCase);
        }

        void Relayout()
        {
            Re = Radius * s;
            if (demo && !full)
            {
                int n = Math.Max(1, items.Count);
                We = PadX * s * 2 + n * SegW * s;
                He = PadTop * s + SegH * s + PadBottom * s;
                return;
            }
            // device row (only with devices), controls row, shelf row (only with files), hint line
            float inner = Math.Max(Math.Max(DevW(), CtlW()), Math.Max(ShelfW(), 380 * s));
            if (castPanel) inner = Math.Max(inner, CastMinW * s);
            castCtlMode = CastCtlModeNow();
            castCtlTrim = castCtlMode == 1 && castSess != null && castSess.HasAudioTrim;
            if (castCtlMode != 0) inner = Math.Max(inner, 480 * s);
            We = PadX * s * 2 + inner;
            He = PadTop * s + (items.Count > 0 ? SegH * s : 0) + CtlH * s + CastPanelH() + CastCtlH() + (shelf.Count > 0 ? ShelfH * s : 0) + HintH * s + PadBottom * s;
        }

        // ---------------- data

        void StartScan()
        {
            if (Interlocked.Exchange(ref scanning, 1) == 1) return;
            lastScan = DateTime.Now;
            ThreadPool.QueueUserWorkItem(delegate
            {
                Snapshot sn = null;
                try { sn = Pnp.Scan(); } catch { }
                if (sn != null)
                {
                    snap = sn;
                    apple.SetSnapshot(sn);
                    apple.EnsureRunning(sn.Apple.Count > 0); // on an MTA pool thread, as WinRT likes
                }
                try { drives = Drives.Scan(); } catch { }
                try { pads = Pads.Read(null); } catch { }
                Interlocked.Exchange(ref scanning, 0);
                try { BeginInvoke(new MethodInvoker(delegate { RefreshItems(false); if (!statusWritten) { statusWritten = true; WriteStatus(); } })); } catch { }
            });
        }

        static string GlyphFor(string name)
        {
            string n = (name ?? "").ToLowerInvariant();
            if (n.Contains("mouse") || n.Contains("mx master") || n.Contains("mx anywhere") || n.Contains("trackball")) return G_MOUSE;
            if (n.Contains("keyboard") || n.Contains("keys")) return G_KEYBOARD;
            if (n.Contains("controller") || n.Contains("gamepad") || n.Contains("xbox") || n.Contains("dualsense") || n.Contains("dualshock") || n.Contains("joy-con") ||
                n.Contains("wireless controller") || n.Contains("playstation")) return G_PAD;
            if (n.Contains("speaker") || n.Contains("soundcore") || n.Contains("boom")) return G_SPEAKER;
            if (n.Contains("airpods") || n.Contains("buds") || n.Contains("head") || n.Contains("beats") || n.Contains("wh-") || n.Contains("wf-") ||
                n.Contains("jbl") || n.Contains("bose") || n.Contains("audio") || n.Contains("pods") || n.Contains("earphone")) return G_HEADPHONE;
            return G_BT;
        }

        // GDI+ has no emoji fallback: drop emoji so "My AirPods Max 🎧" does not show a box
        static string Display(string n)
        {
            if (n == null) return "";
            var sb = new StringBuilder();
            foreach (char c in n)
            {
                if (char.IsSurrogate(c) || c == '\uFE0F' || c == '\u200D' || (c >= '\u2600' && c <= '\u27BF')) continue;
                sb.Append(c);
            }
            return Regex.Replace(sb.ToString(), @"\s+", " ").Trim();
        }

        static string N(int v) { return AppleReading.Valid(v) ? (v * 10).ToString() : "–"; }

        // AirPods stop advertising for minutes while connected, so a connected device always shows its last reading in
        // full colour, whatever its age. The reading is dropped once the device has been disconnected past the grace.
        Item AppleItem(string name, string key, int pid, AppleReading r, BatteryNode win)
        {
            var it = new Item();
            it.Key = "apple:" + key;
            it.Name = Display(name);
            it.Glyph = G_HEADPHONE;
            if (r == null)
            {
                if (win != null) { it.Pct = win.Battery; it.Value = win.Battery + "%"; return it; }
                it.Value = "—";
                it.Detail = "waiting for signal";
                return it;
            }
            if (Models.IsSingle(pid))
            {
                int v = Math.Max(AppleReading.Valid(r.Left) ? r.Left : -1, AppleReading.Valid(r.Right) ? r.Right : -1);
                it.Pct = v >= 0 ? v * 10 : -1;
                it.Charging = r.ChargingLeft || r.ChargingRight;
            }
            else
            {
                int l = AppleReading.Valid(r.Left) ? r.Left : 99, rr = AppleReading.Valid(r.Right) ? r.Right : 99;
                int lo = Math.Min(l, rr);
                it.Pct = lo <= 10 ? lo * 10 : (AppleReading.Valid(r.Case) ? r.Case * 10 : -1);
                it.Charging = lo <= 10 && (l == lo ? r.ChargingLeft : r.ChargingRight);
                it.Detail = "L " + N(r.Left) + "  R " + N(r.Right) + "  Case " + N(r.Case);
            }
            it.Value = it.Pct >= 0 ? it.Pct + "%" : "—";
            return it;
        }

        List<Item> BuildItems()
        {
            var list = new List<Item>();
            Snapshot sn = snap;
            if (sn != null)
            {
                Dictionary<int, AppleReading> readings = apple.Copy();
                DateTime now = DateTime.Now;
                var usedPid = new HashSet<int>();
                var covered = new HashSet<Guid>();

                // AirPods / Beats connected to this PC (kept through a short reconnect, then removed).
                // Connected ones first, so a same-model device still in its grace never takes the reading.
                var apples = sn.Apple.FindAll(x => x.Connected);
                apples.AddRange(sn.Apple.FindAll(x => !x.Connected));
                foreach (AppleDev a in apples)
                {
                    DateTime seen;
                    if (a.Connected) appleSeen[a.Mac] = sn.At;
                    else if (!appleSeen.TryGetValue(a.Mac, out seen) || (now - seen).TotalSeconds >= AppleScanner.GraceSec) continue;
                    AppleReading r = null;
                    if (usedPid.Add(a.Pid)) readings.TryGetValue(a.Pid, out r);
                    BatteryNode win = null;
                    foreach (BatteryNode b in sn.Batteries) if (a.Container != Guid.Empty && b.Container == a.Container) win = b;
                    if (a.Container != Guid.Empty) covered.Add(a.Container);
                    list.Add(AppleItem(a.Name, a.Mac, a.Pid, r, win));
                }

                // PlayStation controllers, read from their own HID report. With the cable in, a pad has both a USB and a
                // Bluetooth interface for a while: USB first, one item per name.
                var padNames = new HashSet<string>();
                foreach (PadReading p in pads.OrderBy(x => x.Usb ? 0 : 1))
                {
                    if (!padNames.Add(p.Name)) continue;
                    var it = new Item();
                    it.Key = "pad:" + p.Name + ":" + (p.Usb ? "usb" : "bt");
                    it.Name = p.Name;
                    it.Glyph = G_PAD;
                    it.Pct = p.Pct;
                    it.Value = p.Pct + "%";
                    it.Charging = p.Charging || p.Full;
                    it.Detail = p.Charging ? "charging" : (p.Full ? "fully charged" : (p.Usb ? "on cable, not charging" : "Bluetooth"));
                    list.Add(it);
                }

                // Windows-reported batteries (mice, keyboards, headsets...)
                var winItems = new List<Item>();
                foreach (BatteryNode b in sn.Batteries)
                {
                    if (b.Connected == false) continue;
                    if (b.Container != Guid.Empty && covered.Contains(b.Container)) continue;
                    if (padNames.Count > 0 && (b.Name ?? "").ToLowerInvariant().Contains("dualsense")) continue;
                    var it = new Item();
                    it.Key = "win:" + (b.Container != Guid.Empty ? b.Container.ToString() : b.Id);
                    it.Name = Display(b.Name);
                    it.Pct = b.Battery;
                    it.Value = b.Battery + "%";
                    it.Glyph = GlyphFor(b.Name);
                    winItems.Add(it);
                }
                winItems.Sort(delegate (Item x, Item y) { return string.Compare(x.Name, y.Name, StringComparison.CurrentCultureIgnoreCase); });
                list.AddRange(winItems);
            }

            foreach (DriveItem d in drives)
            {
                var it = new Item();
                it.Key = "drive:" + d.Letter;
                it.Drive = true;
                it.Glyph = G_USB;
                string label = string.IsNullOrEmpty(d.Label) ? "USB drive" : Display(d.Label);
                it.Name = label + " (" + d.Letter + ")";
                it.Pct = d.Total > 0 ? (int)Math.Round(d.Free * 100.0 / d.Total) : -1;   // bar = free space
                it.Value = Drives.Size(d.Free);
                it.Detail = "free of " + Drives.Size(d.Total);
                list.Add(it);
            }
            return list;
        }

        // at most 4: batteries first, but keep room for up to 2 drives when drives are connected
        static List<Item> Cap(List<Item> all)
        {
            var bats = new List<Item>(); var drv = new List<Item>();
            foreach (Item it in all) (it.Drive ? drv : bats).Add(it);
            int nd = Math.Min(drv.Count, Math.Max(2, MaxItems - bats.Count));
            int nb = Math.Min(bats.Count, MaxItems - nd);
            nd = Math.Min(drv.Count, MaxItems - nb);
            var res = bats.GetRange(0, nb);
            res.AddRange(drv.GetRange(0, nd));
            return res;
        }

        void RefreshItems(bool force)
        {
            List<Item> list = FakeDevices ? DemoDevices() : Cap(BuildItems());
            var sb = new StringBuilder();
            int low = -1;
            foreach (Item it in list)
            {
                sb.Append(it.Sig()).Append('\n');
                if (!it.Drive && it.Pct >= 0 && (low < 0 || it.Pct < low)) low = it.Pct;
            }
            string sig = sb.ToString();
            if (!force && sig == itemsSig && low == lowest) return;
            items = list;
            itemsSig = sig;
            lowest = low;
            Relayout();
            UpdateVisibility();
            Render();
        }

        void OnData()
        {
            int st;
            bool fs = false;
            if (Native.SHQueryUserNotificationState(out st) == 0) fs = st == 2 || st == 3 || st == 4; // busy / D3D fullscreen / presentation
            if (fs != fullscreen) fullscreen = fs;
            UpdateVisibility();
            if (Visible)
                Native.SetWindowPos(Handle, new IntPtr(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010 | 0x0200); // stay topmost
            RefreshItems(false);
        }

        void UpdateVisibility()
        {
            // always there (the controls work with nothing connected), except during a fullscreen app if so set
            bool want = !(cfg.HideFullscreen && fullscreen);
            if (pinned) want = true;
            if (want && !Visible) { open = pinned; prog = pinned ? 1f : 0f; Show(); SetClickThrough(!open); Render(); }
            else if (!want && Visible) { open = false; prog = 0f; Hide(); }
        }

        // ---------------- hover + animation

        bool Inside(POINT c, float w, float h, float margin)
        {
            Rectangle scr = Screen.PrimaryScreen.Bounds;
            float cx = scr.Left + scr.Width / 2f;
            return c.X >= cx - w / 2f - margin && c.X <= cx + w / 2f + margin && c.Y >= scr.Top && c.Y <= scr.Top + h + margin;
        }

        void OnPoll()
        {
            if (!Visible) return;
            TrackForeground();
            if (pinned) return;
            POINT c;
            if (!Native.GetCursorPos(out c)) return;
            long now = clock.ElapsedMilliseconds;
            if (!open)
            {
                // a held button is either a window move/resize (Snap Layouts: never pop open over it) or a drag of
                // files, which opens the tab (no longer click-through) so the drop can land on the bar
                bool held = (Native.GetAsyncKeyState(0x01) & 0x8000) != 0 || (Native.GetAsyncKeyState(0x02) & 0x8000) != 0;
                bool blocked = held && InMoveSize();
                if (!blocked && Inside(c, CollW * s, CollH * s, 6 * s))
                {
                    if (hoverSince < 0) hoverSince = now;
                    else if (now - hoverSince >= 120) SetOpen(true);
                }
                else hoverSince = -1;
            }
            else
            {
                if (Inside(c, We, He, 14 * s) || menu.Visible || picker.Visible || dragOver || dialogOpen || dragHit != null || now < peekUntil) leaveSince = -1;
                else if (leaveSince < 0) leaveSince = now;
                else if (now - leaveSince >= 180) { SetOpen(false); return; }
                if (prog >= 1f && !demo)
                {
                    Hit h = HitAt(c.X - pushX, c.Y - pushY);
                    string id = h == null ? null : h.Id;
                    if (id != hoverId) { hoverId = id; Render(); }
                    if (castCtlMode != 0 || castState == "casting")
                    {
                        if (CastCtlModeNow() != castCtlMode || (castCtlMode == 1 && castSess != null && castSess.HasAudioTrim != castCtlTrim)) { Relayout(); Render(); }
                        else if (castCtlMode == 2 && dragHit == null && now - lastCtlRender >= 500) { lastCtlRender = now; Render(); }   // the position moves
                    }
                }
            }
        }

        // closed: clicks fall through to whatever is under the half circle (hover is polled, not hit-tested)
        void SetClickThrough(bool on)
        {
            if (!IsHandleCreated) return;
            int ex = Native.GetWindowLongW(Handle, -20); // GWL_EXSTYLE
            int want = on ? (ex | 0x20) : (ex & ~0x20);  // WS_EX_TRANSPARENT
            if (want != ex) Native.SetWindowLongW(Handle, -20, want);
        }

        void SetOpen(bool o)
        {
            open = o;
            hoverSince = -1;
            leaveSince = -1;
            SetClickThrough(!o);
            if (o)
            {
                RefreshItems(false);
                if ((DateTime.Now - lastScan).TotalSeconds > 5) StartScan();
                if ((DateTime.Now - lastTargets).TotalSeconds > 20) RefreshTargets();
                if ((DateTime.Now - lastAcctPoll).TotalMinutes > 2) StartAccountPoll();
            }
            else
            {
                hoverId = null; peekUntil = -1;
                if (castPanel) { castPanel = false; castMode = "list"; castScan.Stop(); Relayout(); }
            }
            lastMs = clock.ElapsedMilliseconds;
            anim.Start();
        }

        void OnAnim()
        {
            long now = clock.ElapsedMilliseconds;
            float dt = now - lastMs;
            lastMs = now;
            float dur = open ? 220f : 160f;
            if (open) prog = Math.Min(1f, prog + dt / dur);
            else prog = Math.Max(0f, prog - dt / dur);
            Render();
            if ((open && prog >= 1f) || (!open && prog <= 0f)) anim.Stop();
        }

        float Eased()
        {
            // smooth ease-in-out, no overshoot, both ways
            float p = prog;
            return p < 0.5f ? 4f * p * p * p : 1f - (float)Math.Pow(-2f * p + 2f, 3) / 2f;
        }

        static float Lerp(float a, float b, float t) { return a + (b - a) * t; }
        static float Clamp01(float v) { return v < 0 ? 0 : (v > 1 ? 1 : v); }
        static Color A(Color c, float a) { return Color.FromArgb((int)Math.Round(c.A * Clamp01(a)), c.R, c.G, c.B); }

        static Color LevelColor(int pct)
        {
            if (pct < 0) return cDim;
            if (pct < 30) return cRed;
            if (pct < 50) return cAmber;
            return cGreen;
        }

        static Color DriveColor(int freePct)
        {
            if (freePct < 0) return cDim;
            if (freePct < 30) return cRed;
            if (freePct < 50) return cAmber;
            return cBlue;
        }

        // ---------------- painting (per-pixel alpha via UpdateLayeredWindow)

        static GraphicsPath Shape(float w, float h, float r)
        {
            var p = new GraphicsPath();
            r = Math.Min(r, Math.Min(h, w / 2f));
            if (r < 0.5f) { p.AddRectangle(new RectangleF(0, 0, w, h)); return p; }
            p.AddLine(0, 0, w, 0);
            if (h - r > 0) p.AddLine(w, 0, w, h - r);
            p.AddArc(w - 2 * r, h - 2 * r, 2 * r, 2 * r, 0, 90);
            if (w - 2 * r > 0) p.AddLine(w - r, h, r, h);
            p.AddArc(0, h - 2 * r, 2 * r, 2 * r, 90, 90);
            p.CloseFigure();
            return p;
        }

        void Render()
        {
            if (!IsHandleCreated || !Visible) return;
            using (Bitmap bmp = RenderBitmap())
            {
                Rectangle scr = Screen.PrimaryScreen.Bounds;
                Push(bmp, scr.Left + (scr.Width - bmp.Width) / 2, scr.Top);
            }
        }

        Bitmap RenderBitmap()
        {
            float e = Eased();
            float cw = CollW * s, ch = CollH * s;
            float w = Math.Max(cw, Lerp(cw, We, e)), h = Math.Max(ch, Lerp(ch, He, e));
            float rad = Lerp(ch, Re, Clamp01(e));
            int bw = (int)Math.Ceiling(w), bh = (int)Math.Ceiling(h);
            int gm = awake && !demo ? (int)Math.Ceiling(10 * s) : 0;   // red glow margin while keep awake is on
            var bmp = new Bitmap(bw + 2 * gm, bh + gm, PixelFormat.Format32bppArgb);
            {
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                    g.Clear(Color.Transparent);
                    using (GraphicsPath shape = Shape(bw, bh, rad))
                    {
                        if (gm > 0)
                        {
                            using (var m = new Matrix()) { m.Translate(gm, 0); shape.Transform(m); }
                            DrawGlow(g, shape, gm);
                        }
                        using (var b = new SolidBrush(cBg)) g.FillPath(b, shape);
                        float ca = Clamp01(1f - e / 0.25f);
                        if (ca > 0) DrawCollapsed(g, gm, bw, ca);
                        float ia = Clamp01((e - 0.7f) / 0.3f);   // content fades in once the bar is nearly full size
                        if (ia > 0)
                        {
                            g.SetClip(shape);
                            DrawContent(g, gm + (bw - We) / 2f, ia);
                            g.ResetClip();
                        }
                    }
                }
            }
            return bmp;
        }

        void Push(Bitmap bmp, int x, int y)
        {
            IntPtr screenDc = Native.GetDC(IntPtr.Zero);
            IntPtr memDc = Native.CreateCompatibleDC(screenDc);
            IntPtr hBmp = IntPtr.Zero, old = IntPtr.Zero;
            try
            {
                hBmp = bmp.GetHbitmap(Color.FromArgb(0));
                old = Native.SelectObject(memDc, hBmp);
                var size = new SIZE(bmp.Width, bmp.Height);
                var src = new POINT(0, 0);
                var dst = new POINT(x, y);
                var blend = new BLENDFUNCTION();
                blend.BlendOp = 0;              // AC_SRC_OVER
                blend.SourceConstantAlpha = 255;
                blend.AlphaFormat = 1;          // AC_SRC_ALPHA
                Native.UpdateLayeredWindow(Handle, screenDc, ref dst, ref size, memDc, ref src, 0, ref blend, 2); // ULW_ALPHA
                pushX = x; pushY = y; pushH = bmp.Height;
            }
            finally
            {
                if (old != IntPtr.Zero) Native.SelectObject(memDc, old);
                if (hBmp != IntPtr.Zero) Native.DeleteObject(hBmp);
                Native.DeleteDC(memDc);
                Native.ReleaseDC(IntPtr.Zero, screenDc);
            }
        }

        void DrawCollapsed(Graphics g, float ox, int bw, float alpha)
        {
            // a short level bar inside the tab: the lowest battery (or the fullest drive when only drives are connected)
            float bwid = 30 * s, bh = 4 * s;
            float x = ox + (bw - bwid) / 2f, y = (CollH * s - bh) / 2f - 1 * s;
            int pct = lowest;
            bool drive = false;
            if (pct < 0)
                foreach (Item it in items) if (it.Drive && it.Pct >= 0 && (pct < 0 || it.Pct < pct)) { pct = it.Pct; drive = true; }
            FillBar(g, A(cTrack, alpha), x, y, bwid, bh);
            if (pct > 0) FillBar(g, A(drive ? DriveColor(pct) : LevelColor(pct), alpha), x, y, Math.Max(bh, bwid * pct / 100f), bh);
        }

        static void FillBar(Graphics g, Color c, float x, float y, float w, float h)
        {
            if (w <= 0 || h <= 0) return;
            float r = Math.Min(h, w);
            using (var path = new GraphicsPath())
            {
                path.AddArc(x, y, r, h, 90, 180);
                path.AddArc(x + w - r, y, r, h, 270, 180);
                path.CloseFigure();
                using (var b = new SolidBrush(c)) g.FillPath(b, path);
            }
        }

        void DrawContent(Graphics g, float ox, float alpha)
        {
            float sw = SegW * s;
            hits.Clear();
            float dx = demo && !full ? 0 : (We - PadX * s * 2 - DevW()) / 2f;
            float top = PadTop * s;
            if (!demo || full)
            {
                top = DrawControls(g, ox, top, alpha);   // controls on top; devices (only when connected) below
                if (items.Count > 0) HLine(g, ox + PadX * s, top, We - PadX * s * 2, alpha);
            }
            for (int i = 0; i < items.Count; i++)
            {
                float x = ox + dx + PadX * s + i * sw, y = top;
                if (i > 0)
                    using (var p = new Pen(A(cTrack, alpha), Math.Max(1f, s)))
                        g.DrawLine(p, x, y + 12 * s, x, y + SegH * s - 12 * s);
                DrawItem(g, items[i], x, y, alpha);
            }
        }

        // Gamepad in outline art (same thin-line style as the other icons), drawn in a 24 x 16 unit box:
        // one closed outline for body + grips, a touchpad line, a d-pad plus and four face-button dots
        void DrawPad(Graphics g, float x, float y, float w, float h, Color c)
        {
            float k = Math.Min(w / 24f, h / 16f);
            float ox = x + (w - 24 * k) / 2f, oy = y + (h - 16 * k) / 2f;
            SmoothingMode old = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float lw = Math.Max(1.2f, 1.3f * k);
            using (var pen = new Pen(c, lw))
            using (var thin = new Pen(c, Math.Max(1f, 0.95f * k)))
            using (var br = new SolidBrush(c))
            {
                pen.LineJoin = LineJoin.Round; pen.StartCap = LineCap.Round; pen.EndCap = LineCap.Round;
                thin.StartCap = LineCap.Round; thin.EndCap = LineCap.Round;
                float[][] o = {
                    new float[] { 4.6f, 2.3f }, new float[] { 12f, 1.7f }, new float[] { 19.4f, 2.3f }, new float[] { 22.0f, 4.6f },
                    new float[] { 22.8f, 10.0f }, new float[] { 22.0f, 14.0f }, new float[] { 20.0f, 15.3f }, new float[] { 18.0f, 14.4f },
                    new float[] { 16.4f, 11.6f }, new float[] { 12f, 10.8f }, new float[] { 7.6f, 11.6f }, new float[] { 6.0f, 14.4f },
                    new float[] { 4.0f, 15.3f }, new float[] { 2.0f, 14.0f }, new float[] { 1.2f, 10.0f }, new float[] { 2.0f, 4.6f } };
                var pts = new PointF[o.Length];
                for (int i = 0; i < o.Length; i++) pts[i] = new PointF(ox + o[i][0] * k, oy + o[i][1] * k);
                using (var gp = new GraphicsPath()) { gp.AddClosedCurve(pts, 0.4f); g.DrawPath(pen, gp); }
                g.DrawLine(thin, ox + 9.6f * k, oy + 4.2f * k, ox + 14.4f * k, oy + 4.2f * k);
                g.DrawLine(thin, ox + 4.6f * k, oy + 7.0f * k, ox + 8.0f * k, oy + 7.0f * k);
                g.DrawLine(thin, ox + 6.3f * k, oy + 5.3f * k, ox + 6.3f * k, oy + 8.7f * k);
                float d = 1.5f * k;
                foreach (float[] q in new float[][] { new float[] { 17.7f, 5.4f }, new float[] { 17.7f, 8.6f }, new float[] { 16.1f, 7.0f }, new float[] { 19.3f, 7.0f } })
                    g.FillEllipse(br, ox + q[0] * k - d / 2f, oy + q[1] * k - d / 2f, d, d);
            }
            g.SmoothingMode = old;
        }

        void DrawItem(Graphics g, Item it, float x, float y, float a)
        {
            float sw = SegW * s, sh = SegH * s, pad = 12 * s, textX = x + 44 * s;
            Color lvl = it.Drive ? DriveColor(it.Pct) : LevelColor(it.Pct);

            if (it.Glyph == G_PAD) DrawPad(g, x + pad - 1 * s, y + (sh - 18 * s) / 2f, 28 * s, 18 * s, A(cGlyph, a));
            else using (var gb = new SolidBrush(A(cGlyph, a)))
                g.DrawString(it.Glyph, fGlyph, gb, new RectangleF(x + pad, y, 26 * s, sh), sfCenter);

            // value on the right, with a bolt when charging
            string val = it.Value ?? "";
            SizeF vs = g.MeasureString(val, fValue);
            float vw = Math.Min(vs.Width, 80 * s);
            float right = x + sw - pad;
            var nearRight = new StringFormat(sfCenter); nearRight.Alignment = StringAlignment.Far;
            using (var vb = new SolidBrush(A(cText, a)))
                g.DrawString(val, fValue, vb, new RectangleF(right - 80 * s, y + 7 * s, 80 * s, 20 * s), nearRight);
            float nameRight = right - vw - 6 * s;
            if (it.Charging)
            {
                using (var cb = new SolidBrush(A(lvl, a)))
                    g.DrawString(G_BOLT, fBolt, cb, new RectangleF(nameRight - 14 * s, y + 7 * s, 14 * s, 20 * s), sfCenter);
                nameRight -= 16 * s;
            }

            var nameFmt = new StringFormat(sfCenter); nameFmt.Alignment = StringAlignment.Near;
            using (var nb = new SolidBrush(A(cName, a)))
                g.DrawString(it.Name ?? "", fName, nb, new RectangleF(textX, y + 7 * s, Math.Max(10, nameRight - textX), 20 * s), nameFmt);

            float barW = right - textX, bh = 4 * s, by = y + 31 * s;
            FillBar(g, A(cTrack, a), textX, by, barW, bh);
            if (it.Pct > 0) FillBar(g, A(lvl, a), textX, by, Math.Max(bh, barW * Math.Min(100, it.Pct) / 100f), bh);

            if (!string.IsNullOrEmpty(it.Detail))
                using (var db = new SolidBrush(A(cDetail, a)))
                    g.DrawString(it.Detail, fDetail, db, new RectangleF(textX, y + 37 * s, barW, 15 * s), nameFmt);
        }

        // ---------------- demo: renders showcase frames with the real drawing code and made-up devices

        Island(float scale)
        {
            s = scale;
            demo = true;
            MakeFonts();
            BuildMenu();
            BuildPicker();
        }

        // ---- made-up data for --cast-demo and the self-test (nothing here touches the network, ffmpeg or real windows)

        public static List<CastTv> DemoTvs()
        {
            var l = new List<CastTv>();
            string[,] d = { { "demo1", "Living Room TV", "Chromecast with Google TV" }, { "demo2", "Bedroom TV", "BRAVIA 4K" }, { "demo3", "Office Monitor", "Chromecast" } };
            for (int i = 0; i < 3; i++) { var t = new CastTv(); t.Id = d[i, 0]; t.Name = d[i, 1]; t.Model = d[i, 2]; t.Host = "192.0.2." + (10 + i); t.Caps = 5; l.Add(t); }
            return l;
        }

        CastTarget DemoWindow() { var t = new CastTarget(); t.Screen = false; t.App = castFgApp.Length > 0 ? castFgApp : "Notes"; t.Title = "Demo window"; return t; }

        List<CastWin.Win> DemoWindows()
        {
            var l = new List<CastWin.Win>();
            string[,] d = { { "Google Chrome", "Lecture 4 - YouTube - Google Chrome" }, { "Notepad", "notes.txt - Notepad" }, { "Windows Explorer", "Downloads" }, { "Claude", "Claude" } };
            for (int i = 0; i < 4; i++) { var w = new CastWin.Win(); w.Hwnd = new IntPtr(100 + i); w.App = d[i, 0]; w.Title = d[i, 1]; l.Add(w); }
            return l;
        }

        // the whole bar (controls row included) drawn without a window
        Island(float scale, bool fullBar) : this(scale)
        {
            full = fullBar;
            targets = new List<Target> {
                new Target { Name = "office-pc", Label = "Office PC", Os = "windows", Online = true },
                new Target { Name = "pixel", Label = "Phone", Os = "android", Online = true } };
            var sl = new Slot { Label = "Max", Email = "me@example.com", OrgName = "Personal", Acct = "demo-acct", Org = "demo-org", U5 = 38, U7 = 21, UsageAt = DateTime.Now, R5 = DateTime.Now.AddHours(2.2), R7 = DateTime.Now.AddDays(3) };
            Accounts.LiveAcct = "demo-acct"; Accounts.LiveOrg = "demo-org";
            slots = new List<Slot> { sl };
            castFfmpeg = "ffmpeg.exe";
            SetDemoItems(new List<Item> { Bat("AirPods Pro", G_HEADPHONE, 70, "L 70  R 80  Case 40", false), Drv("SanDisk Ultra (E:)", 41, 58) });
        }

        internal static Island ForCast(float scale) { return new Island(scale, true); }
        // the real constructor, never shown: the self-test's --live run opens the real panel against the real network
        internal static Island ForReal()
        {
            var i = new Island(new Settings(), true);
            // the self-test shares the PC with the running widget: no watching of (or writing to) the Claude login files from here
            try { i.credWatch.EnableRaisingEvents = false; i.confWatch.EnableRaisingEvents = false; i.syncDebounce.Dispose(); } catch { }
            return i;
        }
        internal void OpenCastReal(int waitMs)
        {
            OpenCast();
            var sw = Stopwatch.StartNew();
            while (castScan.Scanning && sw.ElapsedMilliseconds < waitMs) { Application.DoEvents(); Thread.Sleep(50); }   // keep pumping: a window that stops answering is shown as 'not responding'
            castTvs = castScan.Shown();
            Relayout();
        }
        internal int TvCount { get { return castTvs.Count; } }
        internal Bitmap Shot() { open = true; prog = 1f; Relayout(); lock (hits) return RenderBitmap(); }
        internal bool ClickHit(string id) { Hit h; lock (hits) h = hits.FirstOrDefault(x => x.Id == id); if (h == null || h.Click == null) return false; h.Click(); return true; }
        internal int CastAudioOffsetSetting { get { return cfg.CastAudioOffsetMs; } }
        internal CastSession Sess { get { return castSess; } }
        internal bool DragHit(string id, float frac, bool fin) { Hit h; lock (hits) h = hits.FirstOrDefault(x => x.Id == id); if (h == null || h.Drag == null) return false; h.Drag(frac, fin); return true; }
        internal List<string> HitIds() { lock (hits) return hits.Select(x => x.Id).ToList(); }
        internal void SetCastEnabled(bool on) { cfg = new Settings(); cfg.Cast = on; Relayout(); }
        internal void SetCast(List<CastTv> tvs, string ffmpeg, string fgApp) { castTvs = tvs; castFfmpeg = ffmpeg; castFgApp = fgApp ?? ""; Relayout(); }
        internal string CastStateName { get { return castState; } }
        internal string CastMode { get { return castMode; } }
        internal bool PanelOpen { get { return castPanel; } }
        internal string NoticeText { get { return notice; } }
        // a file dropped on the middle of a TV's row in the open panel (needs a Shot() first: the rows are laid out while drawing)
        internal bool DropOnRow(string tvId, string path)
        {
            foreach (var kv in castRows)
                if (kv.Key.Id == tvId) { CastTv hit = CastRowAt(new Point((int)(kv.Value.X + kv.Value.Width / 2), (int)(kv.Value.Y + kv.Value.Height / 2))); if (hit == null) return false; HandleDrop(hit, new[] { path }); return true; }
            return false;
        }
        internal string HintForTest(string hover) { hoverId = hover; string h = HintText(); hoverId = null; return h; }
        internal float BarWidth { get { return We; } }
        internal float BarHeight { get { return He; } }
        internal bool CastButtonShown { get { return CastOn; } }

        // batteryfloat.exe --cast-demo <folder>: PNGs of the Cast button and its panel with made-up TVs (no network, no ffmpeg)
        public static int CastDemo(string dir)
        {
            Directory.CreateDirectory(dir);
            foreach (string old in Directory.GetFiles(dir, "cast-*.png")) File.Delete(old);
            CastSession.Demo = true;
            float sc = 1.25f;
            Island isl = ForCast(sc);
            List<CastTv> tvs = DemoTvs();
            Action<string, string> save = delegate (string name, string caption)
            {
                int W = (int)(980 * sc), H = (int)((isl.He / sc + 70) * sc), bezel = (int)(26 * sc);
                using (var canvas = new Bitmap(W, H, PixelFormat.Format32bppArgb))
                using (Graphics g = Graphics.FromImage(canvas))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                    using (var wall = new LinearGradientBrush(new Rectangle(0, bezel, W, H - bezel), Color.FromArgb(38, 52, 92), Color.FromArgb(70, 40, 88), 20f))
                        g.FillRectangle(wall, 0, bezel, W, H - bezel);
                    using (var bz = new SolidBrush(Color.FromArgb(10, 10, 11))) g.FillRectangle(bz, 0, 0, W, bezel);
                    using (Bitmap w = isl.Shot()) g.DrawImage(w, (W - w.Width) / 2, bezel);
                    using (var cb = new SolidBrush(Color.FromArgb(225, 230, 240)))
                    using (var f = new Font("Segoe UI", 13f * sc, FontStyle.Regular, GraphicsUnit.Pixel))
                    {
                        var sf = new StringFormat(); sf.Alignment = StringAlignment.Center; sf.LineAlignment = StringAlignment.Center;
                        g.DrawString(caption, f, cb, new RectangleF(0, H - 34 * sc, W, 30 * sc), sf);
                    }
                    canvas.Save(Path.Combine(dir, name), ImageFormat.Png);
                }
            };
            isl.SetCast(tvs, "ffmpeg.exe", "Google Chrome");
            isl.Shot();
            save("cast-1-button.png", "Click 1: the Cast button sits in the top row, next to Keep awake and the Taildrop devices");
            isl.ClickHit("cast");
            isl.Shot();
            save("cast-2-panel.png", "Click 2: Full screen, or just the app you were in (Google Chrome here) - one button on the TV's row");
            isl.dragOver = true; isl.dragTvId = "demo2";
            isl.Shot();
            save("cast-2b-drop-file.png", "Dragging a video file over a TV's row: drop it and the TV plays it itself");
            isl.dragOver = false; isl.dragTvId = null;
            isl.SetCast(tvs, "ffmpeg.exe", "");
            isl.Shot();
            isl.ClickHit("tv:demo1:app");
            isl.Shot();
            save("cast-3-choose-window.png", "No app was in front: a list of windows to choose from");
            isl.ClickHit("cast:back");
            isl.SetCast(new List<CastTv>(), "ffmpeg.exe", "Google Chrome");
            isl.Shot();
            save("cast-4-empty.png", "Nothing found on the network");
            isl.SetCast(tvs, null, "Google Chrome");
            isl.Shot();
            save("cast-5-no-ffmpeg.png", "ffmpeg is the one optional requirement");
            isl.SetCast(tvs, "ffmpeg.exe", "Google Chrome");
            isl.Shot();
            isl.ClickHit("tv:demo2:file");
            isl.Shot();
            save("cast-6-connecting.png", "Connecting...");
            var sw = Stopwatch.StartNew();
            while (isl.castState != "casting" && sw.ElapsedMilliseconds < 5000) Thread.Sleep(50);
            isl.Shot();
            save("cast-7-casting.png", "Casting a file (played by the TV, or converted/remuxed by the widget: the same card): seek bar, -10 s / play-pause / +10 s, the TV's volume and Stop");
            isl.ClickHit("ctl:play");
            isl.Shot();
            save("cast-8-paused.png", "Paused from the bar (the same button resumes)");
            isl.ClickHit("cast");
            isl.Shot();
            isl.ClickHit("cast");
            isl.Shot();
            isl.ClickHit("tv:demo1:screen");
            sw = Stopwatch.StartNew();
            while (isl.castState != "casting" && sw.ElapsedMilliseconds < 5000) Thread.Sleep(50);
            isl.Shot();
            save("cast-9-screen-volume.png", "Casting the screen or an app: the TV's volume, mute and Stop, and Sound sync (- when the sound is late, + when early)");
            isl.ClickHit("ctl:snd-"); isl.ClickHit("ctl:snd-"); isl.ClickHit("ctl:snd-"); isl.ClickHit("ctl:snd-");
            isl.Shot();
            save("cast-10-sound-sync.png", "Sound sync after four presses of -: the sound is 80 ms earlier than the picture, kept for the next cast");
            isl.ClickHit("cast");
            isl.Shot();
            return 0;
        }

        static Item Bat(string name, string glyph, int pct, string detail, bool charging)
        {
            var it = new Item();
            it.Key = name; it.Name = name; it.Glyph = glyph; it.Pct = pct; it.Value = pct + "%";
            it.Detail = detail; it.Charging = charging;
            return it;
        }

        static Item Drv(string name, double freeGb, double totalGb)
        {
            var it = new Item();
            it.Key = name; it.Name = name; it.Glyph = G_USB; it.Drive = true;
            long free = (long)(freeGb * 1073741824.0), total = (long)(totalGb * 1073741824.0);
            it.Pct = (int)Math.Round(free * 100.0 / total);
            it.Value = Drives.Size(free);
            it.Detail = "free of " + Drives.Size(total);
            return it;
        }

        void SetDemoItems(List<Item> list)
        {
            items = list;
            lowest = -1;
            foreach (Item it in list) if (!it.Drive && it.Pct >= 0 && (lowest < 0 || it.Pct < lowest)) lowest = it.Pct;
            Relayout();
        }

        public static int Demo(string dir)
        {
            Directory.CreateDirectory(dir);
            foreach (string old in Directory.GetFiles(dir, "f*.png")) File.Delete(old);
            var isl = new Island(1.25f);
            float s = isl.s;

            var scenes = new List<KeyValuePair<string, List<Item>>>();
            scenes.Add(new KeyValuePair<string, List<Item>>(
                "Batteries:  green 50%+   ·   amber under 50%   ·   red under 30%   ·   bolt = charging",
                new List<Item> {
                    Bat("AirPods Pro", G_HEADPHONE, 70, "L 70  R 80  Case 40", false),
                    Bat("MX Master 3S", G_MOUSE, 45, null, false),
                    Bat("K380 Keyboard", G_KEYBOARD, 22, null, false),
                    Bat("WH-1000XM5", G_HEADPHONE, 88, null, true) }));
            scenes.Add(new KeyValuePair<string, List<Item>>(
                "External USB drives:  bar = free space   ·   blue 50%+ free   ·   amber under 50%   ·   red under 30%",
                new List<Item> {
                    Drv("SanDisk Ultra (E:)", 41, 58),
                    Drv("Samsung T7 (F:)", 380, 931),
                    Drv("Backup HDD (G:)", 120, 1863) }));
            scenes.Add(new KeyValuePair<string, List<Item>>(
                "Both at once, up to 4 connections   ·   hidden when nothing is connected",
                new List<Item> {
                    Bat("AirPods Max", G_HEADPHONE, 50, null, false),
                    Bat("Xbox Controller", G_PAD, 12, null, false),
                    Drv("SanDisk Ultra (E:)", 41, 58),
                    Drv("Samsung T7 (F:)", 380, 931) }));

            int W = (int)(1120 * s), H = (int)(150 * s), bezel = (int)(26 * s);
            var list = new StringBuilder();
            int n = 0;
            Action<string, bool, int> frame = null;
            string caption = "";
            frame = delegate (string unused, bool cursorOn, int ms)
            {
                using (var canvas = new Bitmap(W, H, PixelFormat.Format32bppArgb))
                using (Graphics g = Graphics.FromImage(canvas))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                    using (var wall = new LinearGradientBrush(new Rectangle(0, bezel, W, H - bezel), Color.FromArgb(38, 52, 92), Color.FromArgb(70, 40, 88), 20f))
                        g.FillRectangle(wall, 0, bezel, W, H - bezel);
                    using (var bz = new SolidBrush(Color.FromArgb(10, 10, 11))) g.FillRectangle(bz, 0, 0, W, bezel);
                    float cam = 9 * s, cx = W / 2f, cy = bezel / 2f;
                    using (var c1 = new SolidBrush(Color.FromArgb(34, 34, 40))) g.FillEllipse(c1, cx - cam / 2, cy - cam / 2, cam, cam);
                    using (var c2 = new SolidBrush(Color.FromArgb(70, 80, 120))) g.FillEllipse(c2, cx - cam / 5, cy - cam / 5, cam / 2.5f, cam / 2.5f);

                    using (Bitmap w = isl.RenderBitmap())
                        g.DrawImage(w, (W - w.Width) / 2, bezel);

                    if (cursorOn) DrawCursor(g, cx + 8 * s, isl.prog >= 1f ? bezel + isl.He + 3 * s : bezel + 8 * s, s);

                    using (var cb = new SolidBrush(Color.FromArgb(225, 230, 240)))
                    using (var f = new Font("Segoe UI", 13f * s, FontStyle.Regular, GraphicsUnit.Pixel))
                    {
                        var sf = new StringFormat(); sf.Alignment = StringAlignment.Center; sf.LineAlignment = StringAlignment.Center;
                        g.DrawString(caption, f, cb, new RectangleF(0, H - 34 * s, W, 30 * s), sf);
                    }
                    string name = "f" + n.ToString("000") + ".png";
                    canvas.Save(Path.Combine(dir, name), ImageFormat.Png);
                    list.AppendLine(name + " " + ms);
                    n++;
                }
            };

            foreach (var sc in scenes)
            {
                caption = sc.Key;
                isl.SetDemoItems(sc.Value);
                isl.open = false; isl.prog = 0f;
                frame(null, false, 1100);                       // closed tab, cursor away
                frame(null, true, 350);                         // hover
                isl.open = true;
                for (int i = 1; i <= 9; i++) { isl.prog = i / 9f; frame(null, true, 28); }
                frame(null, true, 3200);                        // open, read it
                isl.open = false;
                for (int i = 6; i >= 0; i--) { isl.prog = i / 7f; frame(null, false, 28); }
            }
            File.WriteAllText(Path.Combine(dir, "frames.txt"), list.ToString());
            return 0;
        }

        static void DrawCursor(Graphics g, float x, float y, float s)
        {
            float k = 1.15f * s;
            PointF[] p = {
                new PointF(x, y), new PointF(x, y + 17 * k), new PointF(x + 4 * k, y + 13 * k), new PointF(x + 7 * k, y + 20 * k),
                new PointF(x + 9.5f * k, y + 19 * k), new PointF(x + 6.5f * k, y + 12 * k), new PointF(x + 12 * k, y + 12 * k) };
            using (var fill = new SolidBrush(Color.White)) g.FillPolygon(fill, p);
            using (var pen = new Pen(Color.Black, 1.2f * s)) { pen.LineJoin = LineJoin.Round; g.DrawPolygon(pen, p); }
        }

        // ---------------- menu (right-click), device changes

        // The notification-area icon: the Battery Code logo, the same menu as a right-click on the bar,
        // and a left click shows the bar for a moment.
        public void MakeTray()
        {
            tray = new NotifyIcon();
            try
            {
                using (Stream st = typeof(Island).Assembly.GetManifestResourceStream("app.ico"))
                    tray.Icon = new Icon(st, SystemInformation.SmallIconSize);
            }
            catch { try { tray.Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { } }
            tray.Text = "Battery Code";
            tray.ContextMenuStrip = menu;
            tray.MouseClick += delegate (object o, MouseEventArgs e) { if (e.Button == MouseButtons.Left) Peek(); };
            tray.Visible = true;
            Application.ApplicationExit += delegate { try { tray.Visible = false; tray.Dispose(); } catch { } };
        }

        void BuildMenu()
        {
            menu = new ContextMenuStrip();
            var miAuto = new ToolStripMenuItem("Start with Windows", null, delegate (object o, EventArgs e)
            {
                cfg.Autostart = !cfg.Autostart;
                cfg.Save();
                CastMute.RestoreStale();   // an earlier run that died during a cast leaves the PC muted: put the sound back
                try { AutoStart.Set(cfg.Autostart); } catch { }
            });
            var miFull = new ToolStripMenuItem("Hide during fullscreen apps", null, delegate { cfg.HideFullscreen = !cfg.HideFullscreen; cfg.Save(); UpdateVisibility(); });
            var miRefresh = new ToolStripMenuItem("Refresh", null, delegate { StartScan(); RefreshTargets(); StartAccountPoll(); });
            var miDiag = new ToolStripMenuItem("Diagnostics", null, delegate
            {
                WriteStatus();
                try { Process.Start("notepad.exe", "\"" + StatusPath + "\""); } catch { }
            });
            var miExit = new ToolStripMenuItem("Exit", null, delegate { ExitApp(); });
            var miAwake = new ToolStripMenuItem("Keep awake (lid closed keeps running)", null, delegate { ToggleAwake(); });
            var miClaude = new ToolStripMenuItem("Claude accounts");
            var miClear = new ToolStripMenuItem("Clear the shelf", null, delegate { ClearShelf(); });
            var miCast = new ToolStripMenuItem("Cast to a TV...", null, delegate { Peek(); if (castState != "") StopCast(); else if (!castPanel) OpenCast(); });
            var miPause = new ToolStripMenuItem("Pause the cast", null, delegate { CastSession c = castSess; if (c != null) { c.TogglePause(); Render(); } });
            menu.Items.AddRange(new ToolStripItem[] { miAwake, miCast, miPause, miClaude, miClear, new ToolStripSeparator(), miAuto, miFull, miRefresh, miDiag, new ToolStripSeparator(), miExit });
            menu.Opening += delegate
            {
                miAuto.Checked = cfg.Autostart; miFull.Checked = cfg.HideFullscreen;
                miAwake.Checked = awake;
                miCast.Visible = CastOn;
                miCast.Text = castState != "" ? "Stop cast - " + castTvName : "Cast to a TV...";
                miPause.Visible = CastOn && castSess != null && castSess.HasMediaControls;
                miPause.Text = castSess != null && castSess.Paused ? "Resume the cast" : "Pause the cast";
                miClear.Enabled = shelf.Count > 0;
                miClaude.DropDownItems.Clear();
                miClaude.DropDownItems.Add(new ToolStripMenuItem("Save current Claude login as a slot", null, delegate { SaveLoginNow(); }));
                if (slots.Count > 0) miClaude.DropDownItems.Add(new ToolStripSeparator());
                foreach (Slot sl in slots)
                {
                    Slot t = sl;
                    var mi = new ToolStripMenuItem("Switch to " + t.Label + "  (" + t.Email + ")", null, delegate { DoSwitch(t, null, false); });
                    mi.Checked = Accounts.IsLive(t);
                    miClaude.DropDownItems.Add(mi);
                }
                if (slots.Count > 0)
                {
                    var forget = new ToolStripMenuItem("Forget a slot");
                    foreach (Slot sl in slots)
                    {
                        Slot t = sl;
                        forget.DropDownItems.Add(new ToolStripMenuItem(t.Label + "  (" + t.Email + ")", null, delegate { Accounts.Forget(t); OnAccounts(false); }));
                    }
                    miClaude.DropDownItems.Add(forget);
                }
            };
        }

        static float SliderFrac(Hit h, int x) { return h.X1 > h.X0 ? Clamp01((x - h.X0) / (h.X1 - h.X0)) : 0f; }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left && open && prog >= 1f && !demo)
            {
                Hit h = HitAt(e.X, e.Y);
                if (h != null && h.Drag != null)
                {
                    dragHit = h; dragFrac = SliderFrac(h, e.X);
                    Capture = true;
                    try { h.Drag(dragFrac, false); } catch { }
                    Render();
                }
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            Hit h = dragHit;
            if (h != null && (e.Button & MouseButtons.Left) != 0)
            {
                dragFrac = SliderFrac(h, e.X);
                try { h.Drag(dragFrac, false); } catch { }
                Render();
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (dragHit != null && e.Button == MouseButtons.Left)
            {
                Hit h = dragHit; dragHit = null; Capture = false;
                dragFrac = SliderFrac(h, e.X);
                try { h.Drag(dragFrac, true); } catch { }
                Render();
                return;
            }
            if (e.Button == MouseButtons.Left && open && prog >= 1f && !demo)
            {
                Hit h = HitAt(e.X, e.Y);
                if (h != null && h.Click != null) h.Click();
            }
            if (e.Button == MouseButtons.Right)
            {
                Native.SetForegroundWindow(Handle);
                menu.Show(Cursor.Position);
            }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x004A && !demo)   // WM_COPYDATA from batteryfloat.exe --switch
            {
                var cds = (Cli.COPYDATASTRUCT)Marshal.PtrToStructure(m.LParam, typeof(Cli.COPYDATASTRUCT));
                if (cds.dwData == Cli.Tag)
                {
                    string[] req = (Marshal.PtrToStringUni(cds.lpData) ?? "").Split('\t');
                    int code = 1;
                    string line = "bad request";
                    if (req.Length >= 1 && req[0] == "peek")   // a second launch (desktop shortcut): show we are running
                    {
                        Notice("Battery Code is running");
                        Peek();
                        m.Result = IntPtr.Zero;
                        return;
                    }
                    if (req.Length == 2 && req[0] == "switch") line = Cli.DoSwitch(req[1], out code, false);
                    try { File.WriteAllText(Cli.ResultPath, line, new UTF8Encoding(false)); } catch { }
                    Notice(line);
                    OnAccounts(false);
                    if (code == 0 && line.StartsWith("Switched")) { Peek(); Flash(); }
                    m.Result = new IntPtr(code);
                    return;
                }
            }
            if (m.Msg == 0x0312 && m.WParam.ToInt32() == 0xBC01) { HotkeyNext(); return; }   // WM_HOTKEY
            if (m.Msg == 0x0219 && devChange != null) { devChange.Stop(); devChange.Start(); Burst(); } // WM_DEVICECHANGE: drive or device added/removed
            if (m.Msg == 0x0218 && burst != null)   // WM_POWERBROADCAST
            {
                int ev = (int)(long)m.WParam;
                if (ev == 0x12 || ev == 0x07)       // PBT_APMRESUMEAUTOMATIC / PBT_APMRESUMESUSPEND: the radio was reset
                {
                    ThreadPool.QueueUserWorkItem(delegate { Thread.Sleep(3000); try { apple.Recreate("resume from sleep"); } catch { } });
                    devChange.Stop(); devChange.Start();
                    Burst();
                }
            }
            base.WndProc(ref m);
        }

        void Burst()
        {
            burstUntil = DateTime.UtcNow.AddSeconds(60);
            if (!burst.Enabled) burst.Start();
        }

        // ---------------- live status (diagnostics for the running instance)

        static string StatusPath { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BatteryFloat", "live-status.txt"); } }

        void WriteStatus()
        {
            try
            {
                var sb = new StringBuilder();
                sb.AppendLine("Battery Float live status  " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  pid " + Process.GetCurrentProcess().Id +
                    "  (rewritten every 30 s by the running app)");
                sb.Append(apple.Health());
                Snapshot sn = snap;
                if (sn == null) sb.AppendLine("snapshot: none yet");
                else
                {
                    int conn = 0;
                    foreach (AppleDev a in sn.Apple) if (a.Connected) conn++;
                    sb.AppendLine(string.Format("snapshot: {0}, {1} Bluetooth nodes, {2} battery values, {3} paired Apple ({4} connected)",
                        AppleScanner.Age((DateTime.Now - sn.At).TotalSeconds), sn.Bt.Count, sn.Batteries.Count, sn.Apple.Count, conn));
                }
                sb.AppendLine("rescan burst: " + (burst.Enabled ? "on" : "off") + ", window " + (Visible ? "shown" : "hidden"));
                sb.AppendLine("tab: " + (open ? "open" : "closed") + ", click-through " + ((Native.GetWindowLongW(Handle, -20) & 0x20) != 0 ? "on" : "off"));
                sb.AppendLine("keep awake: " + (awake ? "ON" : "off") + (KeepAwake.Last.Length > 0 ? "  (last: " + KeepAwake.Last + ")" : ""));
                if (awake || KeepAwake.Events.Count > 0) sb.AppendLine("keep awake diagnostics: " + KeepAwake.Summary() + "  (full log: " + Path.Combine(Settings.Dir, "keepawake-log.txt") + ")");
                sb.Append("taildrop targets:");
                foreach (Target t in targets) sb.Append("  " + t.Label + "=" + t.Name + (t.Online ? " online" : " offline"));
                sb.AppendLine(targetsErr != null ? "  (error: " + targetsErr + ")" : "");
                sb.AppendLine("cast: " + (!CastOn ? "off (cast=off)" : (castState != "" ? castState + " to " + castTvName + (castSess != null ? " via " + castSess.Variant + (castSess.AudioIncluded ? " with audio" : " video only") : "") : "idle")) +
                    "  ffmpeg " + (CastFfmpeg.FindCached() ?? "not found") + "  TVs " + string.Join(", ", castTvs.Select(x => x.Name).ToArray()));
                sb.AppendLine("shelf (" + shelf.Count + "):");
                foreach (ShelfItem it in shelf) sb.AppendLine("  " + it.Name + "  " + (it.Status.Length > 0 ? it.Status : "ready") + (it.Error != null ? "  " + it.Error : ""));
                sb.AppendLine("claude slots (" + slots.Count + "):" + (Accounts.LastError.Length > 0 ? "  last error: " + Accounts.LastError : ""));
                foreach (Slot sl in slots)
                    sb.AppendLine(string.Format("  {0}{1}  {2} / {3}  5h {4}  7d {5}  {6}{7}  (usage {8})", sl.Label, Accounts.IsLive(sl) ? " [live]" : "",
                        sl.Email, sl.OrgName, sl.U5 < 0 ? "-" : Math.Round(sl.U5) + "%", sl.U7 < 0 ? "-" : Math.Round(sl.U7) + "%",
                        sl.State, sl.Note.Length > 0 ? " note: " + sl.Note : "",
                        sl.UsageAt == DateTime.MinValue ? "never" : AppleScanner.Age((DateTime.Now - sl.UsageAt).TotalSeconds)));
                if (notice != null) sb.AppendLine("notice: " + notice + "  (" + noticeAt.ToString("HH:mm:ss") + ")");
                sb.AppendLine("switch guard: " + (Accounts.GuardLog.Length > 0 ? Accounts.GuardLog : "idle") + ";  hotkey Ctrl+Alt+Shift+C " + (hotkeyOk ? "registered" : "not available"));
                sb.AppendLine("items shown (" + items.Count + "):");
                foreach (Item it in items)
                    sb.AppendLine("  " + it.Name + "  " + it.Value + (string.IsNullOrEmpty(it.Detail) ? "" : "  " + it.Detail));
                Directory.CreateDirectory(Path.GetDirectoryName(StatusPath));
                File.WriteAllText(StatusPath, sb.ToString(), new UTF8Encoding(true));
            }
            catch { }
        }

        void ExitApp()
        {
            try { apple.EnsureRunning(false); } catch { }
            try { castScan.Stop(); if (castSess != null) castSess.Stop(true); } catch { }   // a cast never outlives the app either
            try { if (cfg.RestorePending) KeepAwake.Restore(cfg); } catch { }   // keep awake never outlives the app
            Application.Exit();
        }
    }

    // ---------------------------------------------------------------- Cast: find a TV, cast the screen or one window to it
    //
    // Pure .NET Framework 4.8 plus ffmpeg (the one optional requirement). The pieces:
    //   Mdns / CastScanner   discovery of _googlecast._tcp on the LAN (UDP multicast query, hand-parsed DNS records)
    //   CastPb / CastLink    Cast v2: CastMessage protobuf by hand, 4-byte length framing, TLS to port 8009
    //   CastFfmpeg           finds ffmpeg and builds the capture + encode command line
    //   StreamHub / CastHttp ffmpeg's fragmented MP4 split into boxes, served live over a tiny TCP/HTTP server that is
    //                        bound to the LAN address that reaches the TV and answers only the TV
    //   LoopbackAudio        WASAPI loopback (what the speakers play) by COM P/Invoke, piped to ffmpeg as raw PCM
    //   CastSession          one cast: capture -> HTTP -> Default Media Receiver, and a teardown that runs exactly once
    // Nothing here touches the UI: callbacks come from worker threads and the widget posts them to its own thread.

    class CastError : Exception { public CastError(string m) : base(m) { } }

    class CastTv
    {
        public string Id = "", Name = "", Host = "", Model = "";
        public int Port = 8009, Caps = -1;
        public bool Group;
        // a screen we can play video on: the capability bit says video out; speakers and speaker groups are left out
        public bool Video
        {
            get
            {
                if (Group || string.Equals(Model, "Google Cast Group", StringComparison.OrdinalIgnoreCase)) return false;
                if (Caps >= 0) return (Caps & 1) != 0;
                string m = Model.ToLowerInvariant();   // no capability field: go by the model name
                return !(m.Contains("home") || m.Contains("nest") || m.Contains("speaker") || m.Contains("audio"));
            }
        }
    }

    // ---------------------------------------------------------------- protobuf: CastMessage (extensions/api/cast_channel/cast_channel.proto)

    static class CastPb
    {
        public class Msg { public string Src = "", Dst = "", Ns = "", Json = ""; public int PayloadType; public int Protocol; }

        static void Varint(Stream s, ulong v)
        {
            while (v >= 0x80) { s.WriteByte((byte)(v | 0x80)); v >>= 7; }
            s.WriteByte((byte)v);
        }

        static void Str(Stream s, int field, string v)
        {
            byte[] b = Encoding.UTF8.GetBytes(v ?? "");
            s.WriteByte((byte)((field << 3) | 2));
            Varint(s, (ulong)b.Length);
            s.Write(b, 0, b.Length);
        }

        // protocol_version and payload_type are proto2 "required": written even though they are 0 (CASTV2_1_0, STRING)
        public static byte[] Body(string src, string dst, string ns, string json)
        {
            var ms = new MemoryStream();
            ms.WriteByte(0x08); Varint(ms, 0);
            Str(ms, 2, src); Str(ms, 3, dst); Str(ms, 4, ns);
            ms.WriteByte(0x28); Varint(ms, 0);
            Str(ms, 6, json);
            return ms.ToArray();
        }

        // 4-byte big-endian length, then the message
        public static byte[] Frame(string src, string dst, string ns, string json)
        {
            byte[] b = Body(src, dst, ns, json);
            byte[] f = new byte[4 + b.Length];
            f[0] = (byte)(b.Length >> 24); f[1] = (byte)(b.Length >> 16); f[2] = (byte)(b.Length >> 8); f[3] = (byte)b.Length;
            System.Buffer.BlockCopy(b, 0, f, 4, b.Length);
            return f;
        }

        public static Msg Parse(byte[] p, int n)
        {
            var m = new Msg();
            int i = 0;
            while (i < n)
            {
                ulong tag = ReadVarint(p, ref i, n);
                int field = (int)(tag >> 3), wire = (int)(tag & 7);
                if (wire == 0)
                {
                    ulong v = ReadVarint(p, ref i, n);
                    if (field == 1) m.Protocol = (int)v; else if (field == 5) m.PayloadType = (int)v;
                }
                else if (wire == 2)
                {
                    int len = (int)ReadVarint(p, ref i, n);
                    if (len < 0 || i + len > n) throw new CastError("bad cast message");
                    if (field == 2) m.Src = Encoding.UTF8.GetString(p, i, len);
                    else if (field == 3) m.Dst = Encoding.UTF8.GetString(p, i, len);
                    else if (field == 4) m.Ns = Encoding.UTF8.GetString(p, i, len);
                    else if (field == 6) m.Json = Encoding.UTF8.GetString(p, i, len);
                    i += len;
                }
                else if (wire == 1) i += 8;
                else if (wire == 5) i += 4;
                else throw new CastError("bad cast message");
            }
            return m;
        }

        static ulong ReadVarint(byte[] p, ref int i, int n)
        {
            ulong v = 0; int shift = 0;
            while (true)
            {
                if (i >= n || shift > 63) throw new CastError("bad cast message");
                byte b = p[i++];
                v |= (ulong)(b & 0x7F) << shift;
                if ((b & 0x80) == 0) return v;
                shift += 7;
            }
        }
    }

    // ---------------------------------------------------------------- mDNS

    class MdnsState
    {
        public readonly HashSet<string> Instances = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, string> SrvHost = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, int> SrvPort = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, Dictionary<string, string>> Txt = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, string> Addr = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, string> Source = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public const string Service = "_googlecast._tcp.local.";

        // every Cast device the packets so far describe, hidden ones included (Video says whether it has a screen)
        public List<CastTv> Devices()
        {
            var list = new List<CastTv>();
            foreach (string inst in Instances)
            {
                Dictionary<string, string> t;
                if (!Txt.TryGetValue(inst, out t)) continue;   // no TXT yet: not enough to list it
                var tv = new CastTv();
                string v;
                tv.Id = t.TryGetValue("id", out v) ? v : inst;
                tv.Name = t.TryGetValue("fn", out v) && v.Length > 0 ? v : inst.Substring(0, Math.Max(0, inst.Length - Service.Length - 1));
                tv.Model = t.TryGetValue("md", out v) ? v : "";
                int ca;
                if (t.TryGetValue("ca", out v) && int.TryParse(v, out ca)) { tv.Caps = ca; tv.Group = (ca & 32) != 0; }
                string host;
                string ip = null;
                if (SrvHost.TryGetValue(inst, out host) && Addr.TryGetValue(host, out v)) ip = v;
                if (ip == null && Source.TryGetValue(inst, out v)) ip = v;
                if (ip == null) continue;
                tv.Host = ip;
                int port;
                tv.Port = SrvPort.TryGetValue(inst, out port) && port > 0 ? port : 8009;
                list.Add(tv);
            }
            return list;
        }

        // instances we know of but cannot list yet, for the follow-up questions
        public List<string> NeedSrv() { return Instances.Where(i => !SrvPort.ContainsKey(i) || !Txt.ContainsKey(i)).ToList(); }
        public List<string> NeedAddr() { return SrvHost.Where(kv => !Addr.ContainsKey(kv.Value)).Select(kv => kv.Value).Distinct(StringComparer.OrdinalIgnoreCase).ToList(); }
    }

    static class Mdns
    {
        public static byte[] Query(string name, int qtype, bool unicastResponse)
        {
            var ms = new MemoryStream();
            ms.Write(new byte[] { 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0 }, 0, 12);
            foreach (string label in name.TrimEnd('.').Split('.'))
            {
                byte[] b = Encoding.UTF8.GetBytes(label);
                ms.WriteByte((byte)b.Length);
                ms.Write(b, 0, b.Length);
            }
            ms.WriteByte(0);
            ms.WriteByte((byte)(qtype >> 8)); ms.WriteByte((byte)qtype);
            int cls = unicastResponse ? 0x8001 : 1;   // the top bit asks for a unicast answer (QU)
            ms.WriteByte((byte)(cls >> 8)); ms.WriteByte((byte)cls);
            return ms.ToArray();
        }

        static string ReadName(byte[] p, int n, ref int pos)
        {
            var sb = new StringBuilder();
            int i = pos, hops = 0;
            bool jumped = false;
            while (true)
            {
                if (i >= n) throw new CastError("bad mDNS name");
                int len = p[i];
                if (len == 0) { i++; break; }
                if ((len & 0xC0) == 0xC0)
                {
                    if (i + 1 >= n) throw new CastError("bad mDNS name");
                    int off = ((len & 0x3F) << 8) | p[i + 1];
                    if (!jumped) pos = i + 2;
                    jumped = true;
                    i = off;
                    if (++hops > 32) throw new CastError("mDNS name loop");
                    continue;
                }
                i++;
                if (i + len > n) throw new CastError("bad mDNS name");
                sb.Append(Encoding.UTF8.GetString(p, i, len)).Append('.');
                i += len;
            }
            if (!jumped) pos = i;
            return sb.Length == 0 ? "." : sb.ToString();
        }

        static int U16(byte[] p, int i) { return (p[i] << 8) | p[i + 1]; }

        // Folds one packet into the state. Garbage never throws out of here.
        public static void Feed(MdnsState st, byte[] p, int n, string fromIp)
        {
            try
            {
                if (n < 12 || (p[2] & 0x80) == 0) return;   // not a response
                int qd = U16(p, 4), an = U16(p, 6), ns = U16(p, 8), ar = U16(p, 10);
                int pos = 12;
                for (int q = 0; q < qd; q++) { ReadName(p, n, ref pos); pos += 4; }
                var found = new List<string>();
                for (int r = 0; r < an + ns + ar; r++)
                {
                    string name = ReadName(p, n, ref pos);
                    if (pos + 10 > n) return;
                    int type = U16(p, pos), rdlen = U16(p, pos + 8);
                    int rd = pos + 10;
                    pos = rd + rdlen;
                    if (pos > n) return;
                    if (type == 12)   // PTR
                    {
                        int q = rd;
                        string target = ReadName(p, n, ref q);
                        if (string.Equals(name, MdnsState.Service, StringComparison.OrdinalIgnoreCase) && target.EndsWith(MdnsState.Service, StringComparison.OrdinalIgnoreCase))
                        {
                            st.Instances.Add(target);
                            if (!st.Source.ContainsKey(target)) st.Source[target] = fromIp;
                        }
                    }
                    else if (type == 33 && rdlen >= 7)   // SRV
                    {
                        int q = rd + 6;
                        string host = ReadName(p, n, ref q);
                        st.SrvPort[name] = U16(p, rd + 4);
                        st.SrvHost[name] = host;
                    }
                    else if (type == 16)   // TXT
                    {
                        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        int q = rd;
                        while (q < rd + rdlen)
                        {
                            int l = p[q++];
                            if (l == 0 || q + l > rd + rdlen) break;
                            string kv = Encoding.UTF8.GetString(p, q, l);
                            q += l;
                            int eq = kv.IndexOf('=');
                            if (eq > 0) d[kv.Substring(0, eq)] = kv.Substring(eq + 1);
                        }
                        st.Txt[name] = d;
                    }
                    else if (type == 1 && rdlen == 4)   // A
                        st.Addr[name] = p[rd] + "." + p[rd + 1] + "." + p[rd + 2] + "." + p[rd + 3];
                }
            }
            catch { }
        }
    }

    // Finds Cast TVs without ever blocking the caller. Start() returns at once; a worker thread asks on every network
    // adapter, keeps listening for a few seconds and reports through OnChange (on that thread) when the list changes.
    sealed class CastScanner
    {
        public volatile bool Scanning;
        public string Error = "";
        public Action OnChange;
        readonly object lk = new object();
        MdnsState state = new MdnsState();
        List<CastTv> all = new List<CastTv>();
        int gen;

        public List<CastTv> Shown() { lock (lk) return all.Where(t => t.Video).OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase).ToList(); }
        public List<CastTv> All() { lock (lk) return new List<CastTv>(all); }

        public void Start(int millis) { Start(millis, false); }

        // keep = true: the list found before stays on show until the new scan has an answer (a panel that is reopened is not blank)
        public void Start(int millis, bool keep)
        {
            int g;
            lock (lk) { g = ++gen; state = new MdnsState(); if (!keep) all = new List<CastTv>(); Scanning = true; Error = ""; }
            Fire();
            var t = new Thread(delegate () { try { Run(g, millis); } catch (Exception ex) { Error = ex.Message; } finally { if (g == gen) { Scanning = false; if (keep) lock (lk) { if (state.Instances.Count == 0) all = new List<CastTv>(); } } Fire(); } });
            t.IsBackground = true;
            t.Name = "cast-scan";
            t.Start();
        }

        public void Stop() { lock (lk) { gen++; Scanning = false; } }

        // batteryfloat.exe --discover <file>: asks the network for 8 s and writes what answered (mDNS only: nothing is
        // ever sent to a device, no connection is opened). One line per device, shown or hidden and why.
        public static int Discover(string path)
        {
            var sc = new CastScanner();
            sc.Start(8000);
            var sw = Stopwatch.StartNew();
            while (sc.Scanning && sw.ElapsedMilliseconds < 12000) Thread.Sleep(100);
            var sb = new StringBuilder();
            sb.AppendLine("Cast discovery  " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + (sc.Error.Length > 0 ? "  (error: " + sc.Error + ")" : ""));
            foreach (CastTv t in sc.All().OrderBy(x => x.Name))
                sb.AppendLine((t.Video ? "SHOWN   " : "hidden  ") + t.Name + "  | model " + t.Model + " | ca " + t.Caps + " | " + t.Host + ":" + t.Port
                    + (t.Group ? " | group" : ""));
            sb.AppendLine(sc.All().Count + " device(s), " + sc.Shown().Count + " shown");
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));
            return 0;
        }

        void Fire() { Action a = OnChange; if (a != null) try { a(); } catch { } }

        static List<IPAddress> LocalAddresses()
        {
            var list = new List<IPAddress>();
            try
            {
                foreach (System.Net.NetworkInformation.NetworkInterface ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up || !ni.SupportsMulticast) continue;
                    if (ni.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback || ni.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Tunnel) continue;
                    foreach (System.Net.NetworkInformation.UnicastIPAddressInformation ua in ni.GetIPProperties().UnicastAddresses)
                        if (ua.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !ua.Address.ToString().StartsWith("169.254.")) list.Add(ua.Address);
                }
            }
            catch { }
            return list;
        }

        void Run(int g, int millis)
        {
            var socks = new List<System.Net.Sockets.Socket>();
            var group = new IPEndPoint(IPAddress.Parse("224.0.0.251"), 5353);
            foreach (IPAddress a in LocalAddresses())
            {
                try
                {
                    var s = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Dgram, System.Net.Sockets.ProtocolType.Udp);
                    s.Bind(new IPEndPoint(a, 0));
                    s.SetSocketOption(System.Net.Sockets.SocketOptionLevel.IP, System.Net.Sockets.SocketOptionName.MulticastInterface, a.GetAddressBytes());
                    s.SetSocketOption(System.Net.Sockets.SocketOptionLevel.IP, System.Net.Sockets.SocketOptionName.MulticastTimeToLive, 255);
                    socks.Add(s);
                }
                catch { }
            }
            if (socks.Count == 0) { Error = "no network adapter"; return; }
            try
            {
                var sw = Stopwatch.StartNew();
                int[] when = { 0, 400, 1200, 2600, 4500 };
                int next = 0;
                var buf = new byte[9000];
                var asked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                string lastSig = "";
                while (sw.ElapsedMilliseconds < millis && g == gen)
                {
                    if (next < when.Length && sw.ElapsedMilliseconds >= when[next])
                    {
                        next++;
                        SendAll(socks, group, Mdns.Query(MdnsState.Service, 12, true));
                    }
                    var rd = new List<System.Net.Sockets.Socket>(socks);
                    try { System.Net.Sockets.Socket.Select(rd, null, null, 150000); } catch { break; }
                    foreach (System.Net.Sockets.Socket s in rd)
                    {
                        while (s.Available > 0)
                        {
                            EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                            int n;
                            try { n = s.ReceiveFrom(buf, ref from); } catch { break; }
                            lock (lk) Mdns.Feed(state, buf, n, ((IPEndPoint)from).Address.ToString());
                        }
                    }
                    // follow-up questions for what a response left out (the SRV/TXT and A records usually ride along)
                    List<string> needSrv, needAddr;
                    lock (lk) { needSrv = state.NeedSrv(); needAddr = state.NeedAddr(); }
                    foreach (string i in needSrv) if (asked.Add("s" + i)) SendAll(socks, group, Mdns.Query(i, 255, true));
                    foreach (string h in needAddr) if (asked.Add("a" + h)) SendAll(socks, group, Mdns.Query(h, 1, true));
                    List<CastTv> now;
                    lock (lk) now = state.Devices();
                    string sig = string.Join("|", now.Select(t => t.Id + t.Name + t.Host + t.Caps).OrderBy(x => x).ToArray());
                    if (sig != lastSig)
                    {
                        lastSig = sig;
                        lock (lk) { if (g == gen) all = now; }
                        Fire();
                    }
                }
            }
            finally { foreach (System.Net.Sockets.Socket s in socks) try { s.Close(); } catch { } }
        }

        static void SendAll(List<System.Net.Sockets.Socket> socks, IPEndPoint to, byte[] pkt)
        {
            foreach (System.Net.Sockets.Socket s in socks) try { s.SendTo(pkt, to); } catch { }
        }
    }

    // ---------------------------------------------------------------- windows: which app to cast

    class CastTarget
    {
        public bool Screen = true;
        public IntPtr Hwnd;
        public string Title = "", App = "";
        public string File;                       // not a capture at all: a video file the TV plays itself
        public int Monitor;                       // ddagrab output index of the monitor holding the window
        public bool HasRect;
        public int X, Y, W, H;                    // window: its area on that monitor, physical pixels
        public int ScreenX, ScreenY, ScreenW, ScreenH;   // the same area on the whole desktop (gdigrab fallbacks)
        public string Label { get { return File != null ? Path.GetFileName(File) : (Screen ? "Full screen" : (App.Length > 0 ? App : "window")); } }
        public static CastTarget ForFile(string path) { var t = new CastTarget(); t.Screen = false; t.File = path; t.App = Path.GetFileName(path); return t; }
    }

    // Which processes make the sound of a window? Windows' per-process loopback takes one process and its CHILDREN, so the window's owner is not
    // always right: a Store / UWP window belongs to ApplicationFrameHost.exe and its app is the process of its CoreWindow child; a window can
    // belong to a child of the process the sound comes from; a packaged app may run helpers that are not its children (they share its package).
    // AudioTarget.Resolve turns a window into the root process whose tree the capture should take, from a process table (a snapshot of the PC,
    // or a made-up one in the tests).
    sealed class ProcTable
    {
        public sealed class P { public int Pid, Ppid; public string Exe = "", Pkg; public long Start; }
        public readonly Dictionary<int, P> ByPid = new Dictionary<int, P>();
        public void Add(int pid, int ppid, string exe, string pkg, long start) { ByPid[pid] = new P { Pid = pid, Ppid = ppid, Exe = exe ?? "", Pkg = pkg, Start = start }; }
        public P Get(int pid) { P p; return ByPid.TryGetValue(pid, out p) ? p : null; }
        // the parent, when it is really the parent (a reused pid is a newer process than its "child")
        public P Parent(P c) { P p = Get(c.Ppid); return p != null && p.Pid != c.Pid && p.Start <= c.Start ? p : null; }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct PE { public uint size, usage, pid; public IntPtr heap; public uint module, threads, ppid; public int pri; public uint flags; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string exe; }
        [DllImport("kernel32.dll")] static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool Process32FirstW(IntPtr h, ref PE e);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool Process32NextW(IntPtr h, ref PE e);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern int GetPackageFamilyName(IntPtr h, ref uint len, StringBuilder name);
        [DllImport("kernel32.dll")] static extern bool GetProcessTimes(IntPtr h, out long c, out long e, out long k, out long u);

        public static ProcTable Snapshot()
        {
            var t = new ProcTable();
            IntPtr h = CreateToolhelp32Snapshot(2, 0);   // TH32CS_SNAPPROCESS
            if (h == IntPtr.Zero || h == new IntPtr(-1)) return t;
            try
            {
                var e = new PE(); e.size = (uint)Marshal.SizeOf(typeof(PE));
                for (bool ok = Process32FirstW(h, ref e); ok; ok = Process32NextW(h, ref e))
                {
                    string pkg = null; long start = 0;
                    IntPtr ph = OpenProcess(0x1000, false, e.pid);   // PROCESS_QUERY_LIMITED_INFORMATION
                    if (ph != IntPtr.Zero)
                    {
                        try
                        {
                            uint len = 256; var sb = new StringBuilder(256);
                            if (GetPackageFamilyName(ph, ref len, sb) == 0) pkg = sb.ToString();
                            long c, x, k, u; if (GetProcessTimes(ph, out c, out x, out k, out u)) start = c;
                        }
                        catch { }
                        finally { CloseHandle(ph); }
                    }
                    t.Add((int)e.pid, (int)e.ppid, e.exe, pkg, start);
                }
            }
            finally { CloseHandle(h); }
            return t;
        }
    }

    static class AudioTarget
    {
        // windowPid: who owns the window; corePid: the pid of its Windows.UI.Core.CoreWindow child (0 = none). Returns the root pid to capture (0 = none
        // found: the caller falls back to the whole PC) and says how in `how`; `family` lists the other roots of the same package (helpers outside the tree).
        public static int Resolve(int windowPid, int corePid, ProcTable t, out string how, out List<int> family)
        {
            family = new List<int>();
            ProcTable.P w = t.Get(windowPid);
            if (w == null) { how = "window process " + windowPid + " not found"; return 0; }
            how = w.Exe + " (" + windowPid + ")";
            ProcTable.P cur = w;
            if (w.Exe.Equals("ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase))
            {
                ProcTable.P core = corePid > 0 && corePid != windowPid ? t.Get(corePid) : null;
                if (core == null) { how += ": a Store app's frame with no app window inside it"; return 0; }
                how += " -> app " + core.Exe + " (" + core.Pid + ")";
                cur = core;
            }
            // up to the top of the family of processes with the same program (a window owned by a child of the main process)
            while (true)
            {
                ProcTable.P par = t.Parent(cur);
                if (par == null || !par.Exe.Equals(cur.Exe, StringComparison.OrdinalIgnoreCase)) break;
                how += " -> parent " + par.Pid;
                cur = par;
            }
            // a packaged app: its other processes (helpers started by the system, not by the app) share the package; they are other roots
            if (cur.Pkg != null)
                foreach (ProcTable.P o in t.ByPid.Values)
                {
                    if (o.Pid == cur.Pid || o.Pkg == null || !o.Pkg.Equals(cur.Pkg, StringComparison.OrdinalIgnoreCase)) continue;
                    ProcTable.P par = t.Parent(o);
                    if (par != null && par.Pkg != null && par.Pkg.Equals(cur.Pkg, StringComparison.OrdinalIgnoreCase)) continue;   // inside another root's tree
                    family.Add(o.Pid);
                }
            if (family.Count > 0) how += "; same package, other roots: " + string.Join(",", family.Select(x => x + " " + t.Get(x).Exe).ToArray());
            return cur.Pid;
        }

        // the decision that moves a window cast to the sound of the whole PC: its own process tree gave only silence for a while
        // although something else on the PC is playing (the app's sound comes from a process outside its tree)
        public static bool SwitchToWholePc(double secondsRunning, long scopedNonSilentFrames, float wholePeak)
        {
            return secondsRunning >= 3.0 && scopedNonSilentFrames == 0 && wholePeak > 0.002f;
        }
    }

    static class CastWin
    {
        delegate bool EnumProc(IntPtr h, IntPtr lp);
        [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr lp);
        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern bool IsWindow(IntPtr h);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowTextW(IntPtr h, StringBuilder sb, int max);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassNameW(IntPtr h, StringBuilder sb, int max);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("user32.dll")] static extern int GetWindowLongW(IntPtr h, int index);
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
        [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out RECT r, int size);
        [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int v, int size);

        static readonly string[] ShellClasses = { "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "Progman", "WorkerW", "NotifyIconOverflowWindow",
            "TopLevelWindowForOverflowXamlIsland", "XamlExplorerHostIslandWindow", "Windows.UI.Core.CoreWindow", "#32768" };

        [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr parent, EnumProc cb, IntPtr lp);
        // a Store (UWP) window sits in an ApplicationFrameHost window: the app's own window is a child of class Windows.UI.Core.CoreWindow in another process
        public static int CoreWindowPid(IntPtr top)
        {
            int found = 0; int own = PidOf(top);
            try
            {
                EnumChildWindows(top, delegate (IntPtr c, IntPtr lp)
                {
                    if (Class(c) == "Windows.UI.Core.CoreWindow") { int pid = PidOf(c); if (pid != own && pid > 0) { found = pid; return false; } }
                    return true;
                }, IntPtr.Zero);
            }
            catch { }
            return found;
        }
        public static string ExeOf(int pid) { try { return Process.GetProcessById(pid).ProcessName + ".exe"; } catch { return "?"; } }
        public static int PidOf(IntPtr h) { try { uint pid; GetWindowThreadProcessId(h, out pid); return (int)pid; } catch { return 0; } }
        public static string Title(IntPtr h) { var sb = new StringBuilder(260); GetWindowTextW(h, sb, 260); return sb.ToString().Trim(); }
        static string Class(IntPtr h) { var sb = new StringBuilder(128); GetClassNameW(h, sb, 128); return sb.ToString(); }

        // a window worth casting: visible, titled, not minimized, not a tool window, not cloaked, not ours, not the shell
        public static bool Usable(IntPtr h, int ownPid)
        {
            try
            {
                if (h == IntPtr.Zero || !IsWindow(h) || !IsWindowVisible(h) || IsIconic(h)) return false;
                uint pid;
                GetWindowThreadProcessId(h, out pid);
                if (pid == (uint)ownPid) return false;
                if ((GetWindowLongW(h, -20) & 0x80) != 0) return false;   // WS_EX_TOOLWINDOW
                int cloaked;
                if (DwmGetWindowAttribute(h, 14, out cloaked, 4) == 0 && cloaked != 0) return false;
                string t = Title(h);
                if (t.Length == 0 || t == "Program Manager" || t == "Windows Input Experience") return false;
                string c = Class(h);
                foreach (string s in ShellClasses) if (c == s) return false;
                return true;
            }
            catch { return false; }
        }

        public static IntPtr RawForeground() { return GetForegroundWindow(); }

        [DllImport("user32.dll")] static extern bool SetWindowDisplayAffinity(IntPtr h, uint affinity);

        // while a cast runs, the bar itself is left out of screen capture (WDA_EXCLUDEFROMCAPTURE, Windows 10 2004+), so the tab
        // and the open bar do not show up on the TV. Off again when the cast ends: screenshots of the bar work as before.
        public static bool HideFromCapture(IntPtr h, bool hide)
        {
            try { return SetWindowDisplayAffinity(h, hide ? 0x11u : 0u); } catch { return false; }
        }

        public static IntPtr Foreground(int ownPid)
        {
            IntPtr h = GetForegroundWindow();
            return Usable(h, ownPid) ? h : IntPtr.Zero;
        }

        public class Win { public IntPtr Hwnd; public string Title, App; }

        public static List<Win> List(int ownPid)
        {
            var list = new List<Win>();
            EnumWindows(delegate (IntPtr h, IntPtr lp)
            {
                if (Usable(h, ownPid)) { var w = new Win(); w.Hwnd = h; w.Title = Title(h); w.App = AppName(h); list.Add(w); }
                return true;
            }, IntPtr.Zero);
            return list;
        }

        // 'Google Chrome' from the exe's file description; the last " - " part of the title when that is no use
        public static string AppName(IntPtr h)
        {
            string title = Title(h), name = "";
            try
            {
                uint pid;
                GetWindowThreadProcessId(h, out pid);
                using (Process p = Process.GetProcessById((int)pid))
                {
                    if (!string.Equals(p.ProcessName, "ApplicationFrameHost", StringComparison.OrdinalIgnoreCase))
                    {
                        string d = p.MainModule.FileVersionInfo.FileDescription;
                        if (!string.IsNullOrEmpty(d)) name = d.Trim();
                    }
                }
            }
            catch { }
            if (name.Length == 0) name = LabelFromTitle(title);
            return Shorten(name, 22);
        }

        public static string LabelFromTitle(string title)
        {
            string t = (title ?? "").Trim();
            foreach (string sep in new[] { " — ", " – ", " - " })
            {
                int i = t.LastIndexOf(sep, StringComparison.Ordinal);
                if (i >= 0 && i + sep.Length < t.Length) { t = t.Substring(i + sep.Length).Trim(); break; }
            }
            return t.Length == 0 ? "window" : t;
        }

        public static string Shorten(string t, int max)
        {
            return t.Length <= max ? t : t.Substring(0, max - 1).TrimEnd() + "…";
        }

        // Where the window is on screen, without its invisible resize borders and shadow
        public static bool Bounds(IntPtr h, out RECT r)
        {
            if (DwmGetWindowAttribute(h, 9, out r, Marshal.SizeOf(typeof(RECT))) == 0 && r.Right > r.Left) return true;
            return GetWindowRect(h, out r);
        }

        // monitors in the order ffmpeg's ddagrab numbers them: the primary first, then the rest as Windows lists them
        public static List<Rectangle> Monitors()
        {
            var list = new List<Rectangle>();
            Screen[] all = Screen.AllScreens;
            foreach (Screen sc in all) if (sc.Primary) list.Add(sc.Bounds);
            foreach (Screen sc in all) if (!sc.Primary) list.Add(sc.Bounds);
            if (list.Count == 0) list.Add(new Rectangle(0, 0, 1920, 1080));
            return list;
        }

        public static CastTarget WindowTarget(IntPtr h, string title, string app, RECT r, List<Rectangle> monitors)
        {
            var t = new CastTarget();
            t.Screen = false; t.Hwnd = h; t.Title = title; t.App = app;
            int cx = (r.Left + r.Right) / 2, cy = (r.Top + r.Bottom) / 2, idx = 0;
            for (int i = 0; i < monitors.Count; i++) if (monitors[i].Contains(cx, cy)) { idx = i; break; }
            Rectangle m = monitors[idx];
            int l = Math.Max(r.Left, m.Left), tp = Math.Max(r.Top, m.Top), rr = Math.Min(r.Right, m.Right), b = Math.Min(r.Bottom, m.Bottom);
            if (rr - l < 32 || b - tp < 32) return t;   // too small or off screen: no crop, the fallbacks take the window itself
            t.HasRect = true; t.Monitor = idx;
            t.X = l - m.Left; t.Y = tp - m.Top; t.W = rr - l; t.H = b - tp;
            t.ScreenX = l; t.ScreenY = tp; t.ScreenW = rr - l; t.ScreenH = b - tp;
            return t;
        }

        public static bool Alive(IntPtr h) { return h != IntPtr.Zero && IsWindow(h); }
        public static bool Minimized(IntPtr h) { return IsIconic(h); }

        // the same area (to within a few pixels: a drag or a resize passes through many)
        public static bool SameArea(CastTarget a, CastTarget b, int tol)
        {
            if (a == null || b == null || a.HasRect != b.HasRect) return false;
            return a.Monitor == b.Monitor && Math.Abs(a.X - b.X) <= tol && Math.Abs(a.Y - b.Y) <= tol && Math.Abs(a.W - b.W) <= tol && Math.Abs(a.H - b.H) <= tol;
        }

        // where the window of this target is now (no process lookups: it runs twice a second)
        public static CastTarget Refresh(CastTarget t)
        {
            RECT r;
            if (!Bounds(t.Hwnd, out r)) return null;
            return WindowTarget(t.Hwnd, t.Title, t.App, r, Monitors());
        }

        public static CastTarget ForWindow(IntPtr h)
        {
            RECT r;
            if (!Bounds(h, out r)) { var t = new CastTarget(); t.Screen = false; t.Hwnd = h; t.Title = Title(h); t.App = AppName(h); return t; }
            return WindowTarget(h, Title(h), AppName(h), r, Monitors());
        }

        public static CastTarget ForScreen()
        {
            var t = new CastTarget();
            Rectangle p = Monitors()[0];
            t.ScreenX = p.Left; t.ScreenY = p.Top; t.ScreenW = p.Width; t.ScreenH = p.Height;
            return t;
        }
    }

    // ---------------------------------------------------------------- Cast v2 link (TLS, port 8009)

    sealed class CastLink
    {
        public const string NsConn = "urn:x-cast:com.google.cast.tp.connection", NsBeat = "urn:x-cast:com.google.cast.tp.heartbeat",
            NsRecv = "urn:x-cast:com.google.cast.receiver", NsMedia = "urn:x-cast:com.google.cast.media";
        public const string Sender = "sender-0";

        // the selftest sets this: it must never open a connection to a real device
        public static bool LoopbackOnly;

        public Action<CastPb.Msg> OnMessage;
        public Action<string> OnClosed;
        public DateTime LastRx = DateTime.UtcNow;
        System.Net.Sockets.TcpClient tcp;
        System.Net.Security.SslStream ssl;
        readonly object wlock = new object();
        int reqId = 10;
        volatile bool closed;
        public string Host;

        public int NextId() { return Interlocked.Increment(ref reqId); }

        public void Connect(string host, int port, int timeoutMs)
        {
            if (LoopbackOnly && host != "127.0.0.1" && host != "::1") throw new CastError("selftest: refusing to connect to " + host);
            Host = host;
            tcp = new System.Net.Sockets.TcpClient();
            IAsyncResult ar = tcp.BeginConnect(host, port, null, null);
            if (!ar.AsyncWaitHandle.WaitOne(timeoutMs)) { try { tcp.Close(); } catch { } throw new CastError("The TV didn't answer (" + host + ")."); }
            try { tcp.EndConnect(ar); } catch (Exception ex) { throw new CastError("Couldn't reach the TV: " + ex.Message); }
            tcp.NoDelay = true;
            // a Cast device presents a self-signed certificate: there is nothing to validate it against
            ssl = new System.Net.Security.SslStream(tcp.GetStream(), false, delegate (object o, System.Security.Cryptography.X509Certificates.X509Certificate c, System.Security.Cryptography.X509Certificates.X509Chain ch, System.Net.Security.SslPolicyErrors e) { return true; });
            ssl.AuthenticateAsClient(host, null, System.Security.Authentication.SslProtocols.Tls12, false);
            LastRx = DateTime.UtcNow;
            var rt = new Thread(ReadLoop); rt.IsBackground = true; rt.Name = "cast-read"; rt.Start();
            var ht = new Thread(Beat); ht.IsBackground = true; ht.Name = "cast-beat"; ht.Start();
        }

        public void Send(string dst, string ns, string json)
        {
            byte[] f = CastPb.Frame(Sender, dst, ns, json);
            lock (wlock) { ssl.Write(f, 0, f.Length); ssl.Flush(); }
        }

        static bool ReadFull(Stream s, byte[] b, int n)
        {
            int got = 0;
            while (got < n) { int r = s.Read(b, got, n - got); if (r <= 0) return false; got += r; }
            return true;
        }

        void ReadLoop()
        {
            var head = new byte[4];
            try
            {
                while (!closed)
                {
                    if (!ReadFull(ssl, head, 4)) break;
                    int len = (head[0] << 24) | (head[1] << 16) | (head[2] << 8) | head[3];
                    if (len <= 0 || len > 1 << 20) break;
                    var body = new byte[len];
                    if (!ReadFull(ssl, body, len)) break;
                    LastRx = DateTime.UtcNow;
                    CastPb.Msg m = CastPb.Parse(body, len);
                    if (m.Ns == NsBeat)
                    {
                        if (m.Json.Contains("PING")) try { Send(m.Src, NsBeat, "{\"type\":\"PONG\"}"); } catch { }
                        continue;
                    }
                    Action<CastPb.Msg> cb = OnMessage;
                    if (cb != null) try { cb(m); } catch { }
                }
            }
            catch { }
            Closed("The TV disconnected.");
        }

        // PING every 5 s; a receiver that says nothing for 20 s is gone
        void Beat()
        {
            int tick = 0;
            while (!closed)
            {
                Thread.Sleep(250);
                if (++tick % 20 != 0) continue;
                try { Send("receiver-0", NsBeat, "{\"type\":\"PING\"}"); } catch { break; }
                if ((DateTime.UtcNow - LastRx).TotalSeconds > 20) { Closed("Lost the connection to the TV."); return; }
            }
        }

        void Closed(string why)
        {
            if (closed) return;
            closed = true;
            Action<string> cb = OnClosed;
            if (cb != null) try { cb(why); } catch { }
        }

        public void Close()
        {
            closed = true;
            try { if (ssl != null) ssl.Close(); } catch { }
            try { if (tcp != null) tcp.Close(); } catch { }
        }
    }

    // ---------------------------------------------------------------- ffmpeg

    class FfOpts
    {
        public int Fps = 30, MaxW = 1920, MaxH = 1080, Kbps = 6000;
        public string Encoder = "libx264";
        public int AudioRate, AudioCh = 2;      // AudioRate > 0: raw PCM on stdin
        public bool AudioFloat = true;
        public double StartSec;                 // a file: start this many seconds in (a seek of a converted file restarts ffmpeg here)
        public string HdrTrc;                   // a file: its HDR transfer function (smpte2084 = PQ, arib-std-b67 = HLG): tone-mapped to SDR when it has to be re-encoded
        public bool CopyVideo;                  // a file: the picture is copied as it is (H.264 the TV can play), only the sound is converted
        public string TestVideo, TestAudio;     // selftest: lavfi sources instead of the screen / the loopback
    }

    static class CastFfmpeg
    {
        // PATH first, then where winget puts it (a launcher started before the install does not see the new PATH entry)
        public static string Find()
        {
            try
            {
                string path = Environment.GetEnvironmentVariable("PATH") ?? "";
                foreach (string d in path.Split(';'))
                {
                    string dir = d.Trim().Trim('"');
                    if (dir.Length == 0) continue;
                    string f = Path.Combine(dir, "ffmpeg.exe");
                    if (File.Exists(f)) return f;
                }
                string local = Environment.GetEnvironmentVariable("LOCALAPPDATA");
                if (string.IsNullOrEmpty(local)) return null;
                string link = Path.Combine(local, "Microsoft", "WinGet", "Links", "ffmpeg.exe");
                if (File.Exists(link)) return link;
                string pk = Path.Combine(local, "Microsoft", "WinGet", "Packages");
                if (Directory.Exists(pk))
                {
                    var dirs = Directory.GetDirectories(pk).Where(x => Path.GetFileName(x).ToLowerInvariant().Contains("ffmpeg"))
                        .OrderBy(x => Path.GetFileName(x).StartsWith("Gyan", StringComparison.OrdinalIgnoreCase) ? 0 : 1).ThenBy(x => x).ToList();
                    foreach (string d in dirs)
                    {
                        string[] hit = Directory.GetFiles(d, "ffmpeg.exe", SearchOption.AllDirectories);
                        if (hit.Length > 0) return hit[0];
                    }
                }
            }
            catch { }
            return null;
        }

        static string cachedFind;
        static DateTime cachedAt = DateTime.MinValue;

        // for the diagnostics, which run every 30 s on the UI thread: a miss is a directory search, so remember the answer
        public static string FindCached()
        {
            lock (typeof(CastFfmpeg))
            {
                if ((DateTime.Now - cachedAt).TotalMinutes > 5) { cachedFind = Find(); cachedAt = DateTime.Now; }
                return cachedFind;
            }
        }

        static readonly Dictionary<string, string> encoderCache = new Dictionary<string, string>();

        // libx264 when this ffmpeg has it (it kept 30 fps at 1080p on a laptop CPU where the hardware encoders did not); else a hardware one
        public static string PickEncoder(string ffmpeg)
        {
            lock (encoderCache)
            {
                string c;
                if (encoderCache.TryGetValue(ffmpeg, out c)) return c;
                string pick = "libx264";
                try
                {
                    string list = RunCapture(ffmpeg, "-hide_banner -encoders", 15000);
                    if (list.IndexOf(" libx264 ", StringComparison.Ordinal) < 0)
                        foreach (string e in new[] { "h264_nvenc", "h264_qsv", "h264_amf", "h264_mf" })
                            if (list.IndexOf(" " + e + " ", StringComparison.Ordinal) >= 0) { pick = e; break; }
                }
                catch { }
                encoderCache[ffmpeg] = pick;
                return pick;
            }
        }

        public static string RunCapture(string exe, string args, int timeoutMs)
        {
            var psi = new ProcessStartInfo(exe, args);
            psi.UseShellExecute = false; psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true; psi.RedirectStandardError = true; psi.RedirectStandardInput = true;
            using (Process p = Process.Start(psi))
            {
                p.StandardInput.Close();
                string err = null;
                var et = new Thread(delegate () { try { err = p.StandardError.ReadToEnd(); } catch { } });
                et.IsBackground = true; et.Start();
                string o = p.StandardOutput.ReadToEnd();
                if (!p.WaitForExit(timeoutMs)) { try { p.Kill(); } catch { } }
                et.Join(1000);
                return o + (err ?? "");
            }
        }

        public static string Quote(string a)
        {
            if (a.Length > 0 && a.IndexOfAny(new[] { ' ', '\t', '"' }) < 0) return a;
            return "\"" + a.Replace("\\\"", "\\\\\"").Replace("\"", "\\\"") + "\"";
        }

        static string EvenSize(int v) { return Math.Max(16, v / 2 * 2).ToString(); }

        // The capture kinds: "ddagrab" (GPU desktop duplication: the screen, and a window as its area of the screen),
        // "gdigrab-region" (the same area through GDI), "gdigrab" (the window itself, hwnd=), "gdigrab-title",
        // "gdigrab-screen" and "test". A window is cropped out of the SCREEN rather than captured through the window
        // because gdigrab hwnd= gives black frames for Chrome / Edge / Electron and the window-capture API only emits
        // a frame when the window changes, which stalls a live stream of a still one. Cost: whatever is on top of
        // that area is what the TV shows, and a window moved after the cast started does not take the crop with it.
        // A file the TV cannot play as it is: ffmpeg converts it (H.264 + AAC, 1080p at most) into the same live fragmented MP4, paced
        // to real time (-re) so the TV is not flooded
        public static List<string> BuildFileArgs(string path, FfOpts o)
        {
            string ss = o.StartSec > 0.01 ? o.StartSec.ToString("0.###", CultureInfo.InvariantCulture) : null;
            if (o.CopyVideo)
            {
                // the picture is copied (no quality loss, almost no CPU, starts at once); the sound becomes stereo AAC; a seek starts at the key frame before it
                var c = new List<string> { "-hide_banner", "-loglevel", "warning", "-nostats", "-nostdin" };
                if (ss != null) { c.Add("-ss"); c.Add(ss); }
                c.AddRange(new[] { "-re", "-i", path, "-map", "0:v:0", "-map", "0:a:0?", "-sn", "-dn", "-c:v", "copy", "-c:a", "aac", "-b:a", "192k", "-ac", "2", "-ar", "48000",
                    "-avoid_negative_ts", "make_zero", "-flush_packets", "1", "-f", "mp4", "-movflags", "frag_keyframe+empty_moov+default_base_moof", "pipe:1" });
                return c;
            }
            var a = new List<string> { "-hide_banner", "-loglevel", "warning", "-nostats", "-nostdin" };
            if (ss != null) { a.Add("-ss"); a.Add(ss); }
            // re-encoding keeps the source's size (never above 1080p, never enlarged) and frame rate (no -r: a 60 fps file stays 60 fps), at high
            // quality (crf 18, up to 20 Mbit/s, High profile level 4.2 = 1080p60); an HDR picture is tone-mapped to SDR (8-bit H.264 cannot carry it)
            string tone = o.HdrTrc != null ? "setparams=color_primaries=bt2020:color_trc=" + o.HdrTrc + ":colorspace=bt2020nc,zscale=t=linear:npl=100,format=gbrpf32le,zscale=p=bt709,tonemap=tonemap=hable:desat=0,zscale=t=bt709:m=bt709:r=tv," : "";
            a.AddRange(new[] { "-re", "-i", path, "-map", "0:v:0", "-map", "0:a:0?",
                "-vf", tone + "scale=w=" + o.MaxW + ":h=" + o.MaxH + ":force_original_aspect_ratio=decrease:force_divisible_by=2,format=" + (o.Encoder == "libx264" ? "yuv420p" : "nv12") });
            if (o.Encoder == "libx264") a.AddRange(new[] { "-c:v", "libx264", "-preset", "veryfast", "-crf", "18", "-maxrate", "20M", "-bufsize", "40M", "-profile:v", "high", "-level", "4.2" });
            else { a.AddRange(new[] { "-c:v", o.Encoder, "-b:v", "16000k" }); }
            a.AddRange(new[] { "-force_key_frames", "expr:gte(t,n_forced*2)", "-sc_threshold", "0" });
            a.AddRange(new[] { "-c:a", "aac", "-b:a", "192k", "-ac", "2", "-ar", "48000" });
            a.AddRange(new[] { "-flush_packets", "1", "-f", "mp4", "-movflags", "frag_keyframe+empty_moov+default_base_moof", "pipe:1" });
            return a;
        }

        public static List<string> BuildArgs(CastTarget t, string capture, FfOpts o)
        {
            if (capture == "file") return BuildFileArgs(t.File, o);
            var a = new List<string> { "-hide_banner", "-loglevel", "warning", "-nostats" };
            bool pipeAudio = o.AudioRate > 0 && o.TestAudio == null;
            if (!pipeAudio) a.Add("-nostdin");
            var vf = new List<string>();
            if (capture == "test")
            {
                a.AddRange(new[] { "-re", "-f", "lavfi", "-i", o.TestVideo });
            }
            else if (capture == "ddagrab")
            {
                string src = "ddagrab=output_idx=" + (t.Screen ? 0 : t.Monitor) + ":framerate=" + o.Fps + ":draw_mouse=1";
                if (!t.Screen && t.HasRect)
                    src += ":video_size=" + EvenSize(t.W) + "x" + EvenSize(t.H) + ":offset_x=" + Math.Max(0, t.X) + ":offset_y=" + Math.Max(0, t.Y);
                a.AddRange(new[] { "-f", "lavfi", "-i", src });
                vf.Add("hwdownload"); vf.Add("format=bgra");
            }
            else
            {
                a.AddRange(new[] { "-f", "gdigrab", "-framerate", o.Fps.ToString(), "-draw_mouse", "1" });
                if (capture == "gdigrab-screen" || capture == "gdigrab-region")
                    a.AddRange(new[] { "-offset_x", t.ScreenX.ToString(), "-offset_y", t.ScreenY.ToString(), "-video_size", EvenSize(t.ScreenW) + "x" + EvenSize(t.ScreenH), "-i", "desktop" });
                else if (capture == "gdigrab-title") a.AddRange(new[] { "-i", "title=" + t.Title });
                else a.AddRange(new[] { "-i", "hwnd=0x" + t.Hwnd.ToInt64().ToString("x") });
            }
            vf.Add("setpts=PTS-STARTPTS");
            vf.Add("scale=w=" + o.MaxW + ":h=" + o.MaxH + ":force_original_aspect_ratio=decrease:force_divisible_by=2:flags=fast_bilinear");
            // a window gets a fixed canvas: one resized mid-cast cannot change the stream's geometry (the TV's decoder
            // would not follow), it is just letterboxed
            if (!t.Screen && capture != "test") vf.Add("pad=" + o.MaxW + ":" + o.MaxH + ":(ow-iw)/2:(oh-ih)/2:color=black");
            vf.Add(o.Encoder == "libx264" ? "format=yuv420p" : "format=nv12");
            bool audio = o.AudioRate > 0 || o.TestAudio != null;
            if (pipeAudio)
                a.AddRange(new[] { "-use_wallclock_as_timestamps", "1", "-f", o.AudioFloat ? "f32le" : "s16le", "-ar", o.AudioRate.ToString(), "-ac", o.AudioCh.ToString(), "-i", "pipe:0" });
            else if (o.TestAudio != null) a.AddRange(new[] { "-re", "-f", "lavfi", "-i", o.TestAudio });
            a.AddRange(new[] { "-map", "0:v:0" });
            if (audio) a.AddRange(new[] { "-map", "1:a:0" });
            a.AddRange(new[] { "-vf", string.Join(",", vf.ToArray()), "-r", o.Fps.ToString(), "-fps_mode", "cfr" });
            a.AddRange(EncoderArgs(o));
            if (audio) a.AddRange(new[] { "-af", "asetpts=PTS-STARTPTS,aresample=48000:async=1:first_pts=0", "-c:a", "aac", "-b:a", "128k", "-ar", "48000", "-ac", "2" });
            else a.Add("-an");
            a.AddRange(new[] { "-flush_packets", "1", "-f", "mp4", "-movflags", "frag_keyframe+empty_moov+default_base_moof", "pipe:1" });
            return a;
        }

        // ---- the mirroring engine's video: ddagrab (the screen, or a window as its area of it) -> a hardware or software H.264 encoder
        // -> Annex-B on stdout with an access-unit delimiter in front of every frame (CsAnnexB cuts the stream there).
        static int EvenInt(int v) { return Math.Max(16, v / 2 * 2); }

        // The picture of a window on the TV: the WHOLE window, fitted (never cropped, never stretched) into a 1920x1080 canvas, black bars on
        // the sides it does not fill. The canvas does not depend on the window, so the stream keeps its size when the window is resized or
        // moved to another monitor and the capture can be restarted on the new rectangle without a new OFFER (see CastSession.Follow).
        public const int CanvasW = 1920, CanvasH = 1080;
        public static void WindowCanvas(int w, int h, out int ow, out int oh, out int cw, out int ch)
        {
            cw = CanvasW; ch = CanvasH;
            if (w < 2) w = 2; if (h < 2) h = 2;
            double f = Math.Min((double)CanvasW / w, (double)CanvasH / h);
            ow = Math.Min(CanvasW, Math.Max(2, (int)Math.Round(w * f) / 2 * 2));
            oh = Math.Min(CanvasH, Math.Max(2, (int)Math.Round(h * f) / 2 * 2));
        }

        public static List<string> BuildMirrorVideo(CastTarget t, string kind, string testVideo, int fps, int kbps, int gop, out int outW, out int outH)
        {
            var a = new List<string> { "-hide_banner", "-loglevel", "warning", "-nostdin", "-fflags", "+nobuffer", "-flags", "+low_delay" };
            string src, vf = null;
            int w, h;
            if (testVideo != null)
            {
                a.Add("-re");
                src = testVideo;
                w = 1280; h = 720;
                Match m = Regex.Match(testVideo, @"size=(\d+)x(\d+)");
                if (m.Success) { w = int.Parse(m.Groups[1].Value); h = int.Parse(m.Groups[2].Value); }
                vf = "format=" + (kind == "x264" ? "yuv420p" : "nv12");
            }
            else
            {
                string g = "ddagrab=output_idx=" + (t.Screen ? 0 : t.Monitor) + ":framerate=" + fps + ":draw_mouse=1";
                if (!t.Screen && t.HasRect)
                {
                    g += ":video_size=" + EvenSize(t.W) + "x" + EvenSize(t.H) + ":offset_x=" + Math.Max(0, t.X) + ":offset_y=" + Math.Max(0, t.Y);
                    w = EvenInt(t.W); h = EvenInt(t.H);
                }
                else { w = EvenInt(t.ScreenW > 0 ? t.ScreenW : 1920); h = EvenInt(t.ScreenH > 0 ? t.ScreenH : 1080); }
                // the TV's display is a fixed 16:9 ("scaling":"sender" in its answer): the picture goes onto a 16:9 canvas, black bars where it is not
                int cw, ch, ow, oh;
                bool win = !t.Screen && t.HasRect;
                if (win) WindowCanvas(w, h, out ow, out oh, out cw, out ch);   // a window: always the same 1920x1080 canvas, the whole window fitted in it
                else
                {
                    cw = w; ch = h;
                    if (w * 9 > h * 16) ch = EvenInt((int)Math.Ceiling(w * 9 / 16.0)); else cw = EvenInt((int)Math.Ceiling(h * 16 / 9.0));
                    double f = Math.Min(1.0, Math.Min(1920.0 / cw, 1080.0 / ch));
                    ow = f < 1.0 ? EvenInt((int)(w * f)) : w; oh = f < 1.0 ? EvenInt((int)(h * f)) : h;
                    if (f < 1.0) { cw = EvenInt((int)(cw * f)); ch = EvenInt((int)(ch * f)); }
                }
                bool scaled = ow != w || oh != h, padded = cw != ow || ch != oh;
                string pad = padded ? ",pad=" + cw + ":" + ch + ":(ow-iw)/2:(oh-ih)/2:color=black" : "";
                src = g;
                if (kind == "qsv-hw")
                    // scaling and the colour conversion on the GPU; only when bars are needed does the (small, NV12) picture cross to the CPU and back
                    vf = "hwmap=derive_device=qsv,vpp_qsv=" + (scaled ? "w=" + ow + ":h=" + oh + ":" : "") + "format=nv12" + (padded ? ",hwdownload,format=nv12" + pad : "");
                else
                    vf = "hwdownload,format=bgra" + (scaled ? ",scale=" + ow + ":" + oh + ":flags=fast_bilinear" : "") + pad + ",format=" + (kind == "x264" ? "yuv420p" : "nv12");
                w = cw; h = ch;
            }
            outW = w; outH = h;
            a.AddRange(new[] { "-f", "lavfi", "-i", src });
            if (vf != null) a.AddRange(new[] { "-vf", vf });
            a.AddRange(new[] { "-fps_mode", "cfr", "-r", fps.ToString() });
            string K = kbps + "k", B = Math.Max(500, kbps / 3) + "k", G = gop.ToString();
            string lvl = fps > 30 ? "4.2" : "4.0", lvlq = fps > 30 ? "42" : "40";     // H.264 level: 1080p60 needs 4.2 (the OFFER says avc1.4d002a then)
            if (kind == "nvenc") a.AddRange(new[] { "-c:v", "h264_nvenc", "-preset", "p1", "-tune", "ll", "-profile:v", "main", "-level", lvl, "-bf", "0", "-rc", "cbr", "-b:v", K, "-maxrate", K, "-bufsize", B, "-g", G });
            else if (kind == "amf") a.AddRange(new[] { "-c:v", "h264_amf", "-usage", "ultralowlatency", "-profile:v", "main", "-level", lvl, "-bf", "0", "-rc", "cbr", "-b:v", K, "-maxrate", K, "-bufsize", B, "-g", G });
            else if (kind == "qsv-hw" || kind == "qsv-sw") a.AddRange(new[] { "-c:v", "h264_qsv", "-preset", "veryfast", "-profile:v", "main", "-level", lvlq, "-bf", "0", "-look_ahead", "0", "-async_depth", "1", "-b:v", K, "-maxrate", K, "-bufsize", B, "-g", G });
            else a.AddRange(new[] { "-c:v", "libx264", "-preset", "ultrafast", "-tune", Environment.GetEnvironmentVariable("BF_TUNE") ?? "zerolatency", "-profile:v", Environment.GetEnvironmentVariable("BF_PROFILE") ?? "main", "-level", lvl, "-bf", "0", "-sc_threshold", "0", "-b:v", K, "-maxrate", K, "-bufsize", B, "-g", G, "-keyint_min", G, "-x264-params", Environment.GetEnvironmentVariable("BF_X264") ?? "repeat-headers=1" });
            a.AddRange(new[] { "-bsf:v", "dump_extra=freq=keyframe,h264_metadata=aud=insert", "-flush_packets", "1", "-f", "h264", "pipe:1" });
            return a;
        }

        // PCM from stdin (or a lavfi test tone) -> 20 ms Opus packets, sent as RTP to a loopback port
        public static List<string> BuildMirrorAudio(int rate, int channels, bool isFloat, string testAudio, int port)
        {
            var a = new List<string> { "-hide_banner", "-loglevel", "warning", "-fflags", "+nobuffer", "-flags", "+low_delay", "-probesize", "32", "-analyzeduration", "0" };
            if (testAudio != null) a.AddRange(new[] { "-re", "-f", "lavfi", "-i", testAudio });
            else a.AddRange(new[] { "-f", isFloat ? "f32le" : "s16le", "-ar", rate.ToString(), "-ac", channels.ToString(), "-i", "pipe:0" });
            a.AddRange(new[] { "-af", "aresample=48000", "-ac", "2", "-c:a", "libopus", "-b:a", Environment.GetEnvironmentVariable("BF_ABR") ?? "128k", "-application", CastSession.ChromeLike >= 3 ? "audio" : "lowdelay", "-frame_duration", Environment.GetEnvironmentVariable("BF_AFD") ?? (CastSession.ChromeLike >= 3 ? "10" : "20"), "-vbr", CastSession.ChromeLike >= 3 ? "on" : "off",
                "-flush_packets", "1", "-f", "rtp", "-rtpflags", "skip_rtcp", "-payload_type", "97", "rtp://127.0.0.1:" + port });
            return a;
        }

        static List<string> EncoderArgs(FfOpts o)
        {
            string gop = o.Fps.ToString();
            var common = new List<string> { "-b:v", o.Kbps + "k", "-maxrate", o.Kbps + "k", "-bufsize", (o.Kbps / 2) + "k", "-g", gop, "-keyint_min", gop };
            var a = new List<string>();
            if (o.Encoder == "libx264") a.AddRange(new[] { "-c:v", "libx264", "-preset", "ultrafast", "-tune", "zerolatency", "-profile:v", "main", "-bf", "0", "-sc_threshold", "0" });
            else if (o.Encoder == "h264_qsv") a.AddRange(new[] { "-c:v", "h264_qsv", "-preset", "veryfast", "-profile:v", "main", "-look_ahead", "0", "-bf", "0" });
            else if (o.Encoder == "h264_nvenc") a.AddRange(new[] { "-c:v", "h264_nvenc", "-preset", "p1", "-tune", "ll", "-profile:v", "main", "-bf", "0" });
            else if (o.Encoder == "h264_amf") a.AddRange(new[] { "-c:v", "h264_amf", "-usage", "ultralowlatency", "-profile:v", "main", "-bf", "0" });
            else a.AddRange(new[] { "-c:v", o.Encoder });
            a.AddRange(common);
            return a;
        }

        // the captures to try in order: the first whose ffmpeg writes an init segment wins
        public static List<string> Variants(CastTarget t, bool test)
        {
            if (test) return new List<string> { "test" };
            if (t.File != null) return new List<string> { "file" };
            if (t.Screen) return new List<string> { "ddagrab", "gdigrab-screen" };
            var v = new List<string>();
            if (t.HasRect) { v.Add("ddagrab"); v.Add("gdigrab-region"); }
            v.Add("gdigrab");
            if (t.Title.Length > 0) v.Add("gdigrab-title");
            return v;
        }
    }

    // Which files the TV can take as they are. A Cast receiver plays MP4 / WebM / MKV with H.264 (8 bit), VP8 or VP9 video and
    // AAC / MP3 / Opus / Vorbis / FLAC audio by itself, pulling the file from this PC: no encoding, no delay, full quality.
    // Anything else goes through ffmpeg (CastFfmpeg.BuildFileArgs) when it is installed.
    static class CastFile
    {
        public static readonly string[] VideoExt = { ".mp4", ".m4v", ".mov", ".mkv", ".webm", ".avi", ".wmv", ".flv", ".ts", ".m2ts", ".mts", ".mpg", ".mpeg", ".3gp", ".ogv" };
        static readonly string[] DirectContainers = { ".mp4", ".m4v", ".mov", ".mkv", ".webm" };

        public static bool IsVideo(string path)
        {
            string e = Path.GetExtension(path ?? "").ToLowerInvariant();
            return VideoExt.Contains(e);
        }

        public static string ContentType(string ext)
        {
            if (ext == ".webm") return "video/webm";
            if (ext == ".mkv") return "video/x-matroska";
            return "video/mp4";
        }

        public static string Ffprobe(string ffmpeg)
        {
            if (ffmpeg == null) return null;
            string p = Path.Combine(Path.GetDirectoryName(ffmpeg), "ffprobe.exe");
            return File.Exists(p) ? p : null;
        }

        // "h264/aac", "hevc/ac3", "" when it cannot be told
        public static string Codecs(string path, string ffmpeg)
        {
            string fp = Ffprobe(ffmpeg);
            if (fp == null) return "";
            try
            {
                string o = CastFfmpeg.RunCapture(fp, "-v error -show_entries stream=codec_name,codec_type,pix_fmt -of csv=p=0 " + CastFfmpeg.Quote(path), 20000);
                string v = "", a = "";
                foreach (string line in o.Split('\n'))
                {
                    string[] f = line.Trim().Split(',');
                    if (f.Length < 2) continue;
                    if (f[1] == "video" && v.Length == 0) v = f[0] + (f.Length > 2 && f[2].Contains("10") ? "-10bit" : "");
                    else if (f[1] == "audio" && a.Length == 0) a = f[0];
                }
                return v.Length == 0 ? "" : v + "/" + (a.Length == 0 ? "none" : a);
            }
            catch { return ""; }
        }

        public sealed class Info { public string V = "", A = "", VProfile = "", PixFmt = "", Transfer = "", Fps = ""; public bool Hdr { get { return Transfer == "smpte2084" || Transfer == "arib-std-b67"; } } public int VLevel, W, H, Channels; public double Duration; }

        // one ffprobe: codecs, the video's profile / level / pixel format / size, the sound's channels and the length (null = cannot tell)
        public static Info Probe(string path, string ffmpeg)
        {
            string fp = Ffprobe(ffmpeg);
            if (fp == null) return null;
            try
            {
                string o = CastFfmpeg.RunCapture(fp, "-v error -show_entries stream=codec_name,codec_type,profile,level,pix_fmt,width,height,channels,color_transfer,r_frame_rate:format=duration -of json " + CastFfmpeg.Quote(path), 20000);
                var d = new JavaScriptSerializer().DeserializeObject(o) as Dictionary<string, object>;
                if (d == null) return null;
                var info = new Info();
                object arr;
                if (d.TryGetValue("streams", out arr) && arr is System.Collections.IEnumerable)
                    foreach (object x in (System.Collections.IEnumerable)arr)
                    {
                        var sd = x as Dictionary<string, object>;
                        string type = Sx(sd, "codec_type");
                        if (type == "video" && info.V.Length == 0 && Sx(sd, "codec_name") != "mjpeg" && Sx(sd, "codec_name") != "png")
                        {
                            info.V = Sx(sd, "codec_name"); info.VProfile = Sx(sd, "profile"); info.PixFmt = Sx(sd, "pix_fmt"); info.Transfer = Sx(sd, "color_transfer"); info.Fps = Sx(sd, "r_frame_rate");
                            int.TryParse(Sx(sd, "level"), out info.VLevel); int.TryParse(Sx(sd, "width"), out info.W); int.TryParse(Sx(sd, "height"), out info.H);
                        }
                        else if (type == "audio" && info.A.Length == 0) { info.A = Sx(sd, "codec_name"); int.TryParse(Sx(sd, "channels"), out info.Channels); }
                    }
                object fmt;
                if (d.TryGetValue("format", out fmt) && fmt is Dictionary<string, object>) double.TryParse(Sx((Dictionary<string, object>)fmt, "duration"), NumberStyles.Float, CultureInfo.InvariantCulture, out info.Duration);
                return info.V.Length == 0 ? null : info;
            }
            catch { return null; }
        }
        static string Sx(Dictionary<string, object> d, string k) { object v; return d != null && d.TryGetValue(k, out v) && v != null ? v.ToString() : ""; }

        // what to do with a file: "direct" (the TV plays the file itself), "remux" (H.264 the TV can play: the picture is copied, the sound
        // converted to AAC; fast, no quality loss) or "convert" (the picture is re-encoded)
        public static string Plan(string path, string ffmpeg, out string why, out Info info)
        {
            info = Probe(path, ffmpeg);
            if (DirectOk(path, ffmpeg, out why)) return "direct";
            if (info == null) return "convert";
            bool h264 = info.V == "h264" && !info.PixFmt.Contains("10") && !info.PixFmt.Contains("422") && !info.PixFmt.Contains("444")
                && (info.VLevel == 0 || info.VLevel <= 42) && info.W <= 1920 && info.H <= 1088
                && (info.VProfile.Length == 0 || info.VProfile.StartsWith("High", StringComparison.OrdinalIgnoreCase) && !info.VProfile.Contains("10") && !info.VProfile.Contains("4:") || info.VProfile.StartsWith("Main") || info.VProfile.StartsWith("Baseline") || info.VProfile.StartsWith("Constrained"));
            if (h264) { why += " (the picture is H.264 the TV can play: only the sound is converted)"; return "remux"; }
            return "convert";
        }

        public static bool TryHevc = Environment.GetEnvironmentVariable("BF_HEVC") == "1";   // settings cast_hevc=try: HEVC files are offered to the TV as they are; a refusal still falls back to converting
        public static bool DirectOk(string path, string ffmpeg, out string why)
        {
            string ext = Path.GetExtension(path).ToLowerInvariant();
            why = ext + " file";
            if (!DirectContainers.Contains(ext)) return false;
            string c = Codecs(path, ffmpeg);
            if (c.Length == 0) return true;   // cannot tell (no ffprobe): let the TV try; a refusal falls back to converting
            why = c;
            string[] f = c.Split('/');
            bool vOk = f[0] == "h264" || f[0] == "vp8" || f[0] == "vp9" || TryHevc && f[0] == "hevc";   // 8-bit HEVC only when asked for (cast_hevc=try)
            bool aOk = f[1] == "none" || f[1] == "aac" || f[1] == "mp3" || f[1] == "opus" || f[1] == "vorbis" || f[1] == "flac";
            return vOk && aOk;
        }
    }

    // ffmpeg in a Job Object that kills it when this process goes, however it goes
    static class CastJob
    {
        [StructLayout(LayoutKind.Sequential)]
        struct JBASIC { public long PerProcessUserTimeLimit, PerJobUserTimeLimit; public uint LimitFlags; public UIntPtr MinWs, MaxWs; public uint ActiveProcessLimit; public UIntPtr Affinity; public uint PriorityClass, SchedulingClass; }
        [StructLayout(LayoutKind.Sequential)]
        struct JIO { public ulong a, b, c, d, e, f; }
        [StructLayout(LayoutKind.Sequential)]
        struct JEXT { public JBASIC Basic; public JIO Io; public UIntPtr ProcMem, JobMem, PeakProc, PeakJob; }
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CreateJobObjectW(IntPtr attrs, string name);
        [DllImport("kernel32.dll")] static extern bool SetInformationJobObject(IntPtr job, int cls, ref JEXT info, int size);
        [DllImport("kernel32.dll")] static extern bool AssignProcessToJobObject(IntPtr job, IntPtr proc);

        static IntPtr job;
        static bool tried;

        public static bool Assign(Process p)
        {
            try
            {
                lock (typeof(CastJob))
                {
                    if (!tried)
                    {
                        tried = true;
                        IntPtr h = CreateJobObjectW(IntPtr.Zero, null);
                        if (h != IntPtr.Zero)
                        {
                            var info = new JEXT();
                            info.Basic.LimitFlags = 0x2000;   // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
                            if (SetInformationJobObject(h, 9, ref info, Marshal.SizeOf(typeof(JEXT)))) job = h;
                        }
                    }
                }
                return job != IntPtr.Zero && AssignProcessToJobObject(job, p.Handle);
            }
            catch { return false; }
        }
    }

    // ---------------------------------------------------------------- the stream: fragmented MP4 -> boxes -> clients

    sealed class HubClient
    {
        public byte[] Init;
        public volatile bool Dead;
        public readonly System.Collections.Concurrent.BlockingCollection<byte[]> Q;
        public HubClient(byte[] init, int max) { Init = init; Q = new System.Collections.Concurrent.BlockingCollection<byte[]>(max); }
        public byte[] Next(int ms) { byte[] b; return Q.TryTake(out b, ms) ? b : null; }
    }

    // Splits ffmpeg's fragmented-MP4 byte stream into top-level boxes. Everything before the first moof (ftyp + moov) is the
    // INIT segment; each moof+mdat pair after it is one FRAGMENT (frag_keyframe makes every fragment start at a keyframe).
    // A client that joins late gets the init segment and then the NEXT fragment, so a TV that reconnects (they often probe
    // and retry) always starts on a decodable boundary. Feeding never blocks on a client: one that falls behind is dropped.
    sealed class StreamHub
    {
        readonly object lk = new object();
        byte[] buf = new byte[1 << 16];
        int blen;
        readonly List<byte[]> init = new List<byte[]>();
        bool initDone, closed;
        List<byte[]> pending;
        readonly List<HubClient> clients = new List<HubClient>();
        readonly ManualResetEvent ready = new ManualResetEvent(false);
        readonly int maxQueue;
        public int Fragments;
        public bool Corrupt;
        public long Bytes;

        public StreamHub() : this(32) { }
        public StreamHub(int maxQueue) { this.maxQueue = maxQueue; }

        public bool WaitInit(int ms) { return ready.WaitOne(ms); }
        public bool InitReady { get { return initDone; } }
        public int ClientCount { get { lock (lk) return clients.Count; } }

        public void Feed(byte[] data, int n)
        {
            if (n <= 0 || closed) return;
            Bytes += n;
            if (blen + n > buf.Length) Array.Resize(ref buf, Math.Max(buf.Length * 2, blen + n));
            System.Buffer.BlockCopy(data, 0, buf, blen, n);
            blen += n;
            int pos = 0;
            while (blen - pos >= 8)
            {
                long size = ((long)buf[pos] << 24) | ((long)buf[pos + 1] << 16) | ((long)buf[pos + 2] << 8) | buf[pos + 3];
                int hdr = 8;
                if (size == 1)
                {
                    if (blen - pos < 16) break;
                    size = 0;
                    for (int i = 0; i < 8; i++) size = (size << 8) | buf[pos + 8 + i];
                    hdr = 16;
                }
                if (size < hdr || size > (256L << 20)) { Corrupt = true; blen = 0; return; }   // 0 = "to end of file": never in a live fMP4
                if (blen - pos < size) break;
                string type = Encoding.ASCII.GetString(buf, pos + 4, 4);
                var box = new byte[size];
                System.Buffer.BlockCopy(buf, pos, box, 0, (int)size);
                pos += (int)size;
                OnBox(type, box);
            }
            if (pos > 0) { System.Buffer.BlockCopy(buf, pos, buf, 0, blen - pos); blen -= pos; }
        }

        void OnBox(string type, byte[] box)
        {
            if (!initDone)
            {
                if (type == "moof") { initDone = true; pending = new List<byte[]> { box }; ready.Set(); }
                else lock (lk) init.Add(box);
                return;
            }
            if (type == "moof") pending = new List<byte[]> { box };
            else if (type == "mdat")
            {
                if (pending != null)
                {
                    pending.Add(box);
                    int total = 0;
                    foreach (byte[] b in pending) total += b.Length;
                    var frag = new byte[total];
                    int o = 0;
                    foreach (byte[] b in pending) { System.Buffer.BlockCopy(b, 0, frag, o, b.Length); o += b.Length; }
                    pending = null;
                    Publish(frag);
                }
            }
            else if (pending != null) pending.Add(box);
        }

        void Publish(byte[] frag)
        {
            lock (lk)
            {
                Fragments++;
                foreach (HubClient c in clients.ToArray())
                    if (!c.Q.TryAdd(frag)) { c.Dead = true; clients.Remove(c); }
            }
        }

        public HubClient AddClient()
        {
            lock (lk)
            {
                if (closed || !initDone) return null;
                int total = 0;
                foreach (byte[] b in init) total += b.Length;
                var all = new byte[total];
                int o = 0;
                foreach (byte[] b in init) { System.Buffer.BlockCopy(b, 0, all, o, b.Length); o += b.Length; }
                var c = new HubClient(all, maxQueue);
                clients.Add(c);
                return c;
            }
        }

        public void RemoveClient(HubClient c) { lock (lk) clients.Remove(c); }

        public void Close()
        {
            lock (lk)
            {
                closed = true;
                foreach (HubClient c in clients) c.Dead = true;
                clients.Clear();
            }
            ready.Set();
        }
    }

    // A tiny HTTP server for the TV: TcpListener bound to the LAN address that reaches it (HttpListener would need a urlacl),
    // a random port, and nothing is served to anyone but the TV's own address.
    sealed class CastHttp
    {
        public int Port;
        public string FilePath, FileType, FileUrlPath;   // set: a video file is served (with Range) at FileUrlPath instead of the live stream
        public readonly List<string> Log = new List<string>();   // "ip METHOD path status": for the tests and the diagnostics
        System.Net.Sockets.TcpListener lis;
        StreamHub hub;
        string allowed;
        volatile bool stopping;
        readonly List<System.Net.Sockets.TcpClient> conns = new List<System.Net.Sockets.TcpClient>();

        public static CastHttp Start(StreamHub hub, IPAddress bind, string allowedIp)
        {
            var s = new CastHttp();
            s.hub = hub; s.allowed = allowedIp;
            s.lis = new System.Net.Sockets.TcpListener(bind, 0);
            s.lis.Start();
            s.Port = ((IPEndPoint)s.lis.LocalEndpoint).Port;
            var t = new Thread(s.AcceptLoop); t.IsBackground = true; t.Name = "cast-http"; t.Start();
            return s;
        }

        public void SetHub(StreamHub h) { hub = h; }
        public int Gets { get { lock (Log) return Log.Count(l => l.Contains(" GET ") && (l.EndsWith(" 200") || l.EndsWith(" 206"))); } }

        void AcceptLoop()
        {
            while (!stopping)
            {
                System.Net.Sockets.TcpClient c;
                try { c = lis.AcceptTcpClient(); } catch { break; }
                lock (conns) conns.Add(c);
                var t = new Thread(delegate () { try { Handle(c); } catch { } finally { try { c.Close(); } catch { } lock (conns) conns.Remove(c); } });
                t.IsBackground = true; t.Name = "cast-conn"; t.Start();
            }
        }

        public DateTime FirstGet = DateTime.MaxValue;   // when the TV first pulled something: content time 0 of a live stream is about here
        void Note(string ip, string method, string path, int status)
        {
            lock (Log) { Log.Add(ip + " " + method + " " + path + " " + status); if (method == "GET" && (status == 200 || status == 206) && FirstGet == DateTime.MaxValue) FirstGet = DateTime.Now; }
        }

        static void Write(Stream s, string text) { byte[] b = Encoding.ASCII.GetBytes(text); s.Write(b, 0, b.Length); }

        const string Headers = "HTTP/1.0 200 OK\r\nContent-Type: video/mp4\r\nCache-Control: no-store\r\nAccept-Ranges: none\r\nAccess-Control-Allow-Origin: *\r\nConnection: close\r\n\r\n";

        void Handle(System.Net.Sockets.TcpClient c)
        {
            string ip = ((IPEndPoint)c.Client.RemoteEndPoint).Address.ToString();
            c.ReceiveTimeout = 5000; c.SendTimeout = 15000;
            Stream s = c.GetStream();
            var req = new StringBuilder();
            var one = new byte[1];
            while (req.Length < 8192 && !req.ToString().EndsWith("\r\n\r\n"))
            {
                if (s.Read(one, 0, 1) <= 0) return;
                req.Append((char)one[0]);
            }
            string[] first = req.ToString().Split('\n')[0].Trim().Split(' ');
            string method = first.Length > 0 ? first[0] : "", path = first.Length > 1 ? first[1] : "";
            if (ip != allowed) { Note(ip, method, path, 403); Write(s, "HTTP/1.0 403 Forbidden\r\nConnection: close\r\n\r\n"); return; }
            if (method == "OPTIONS")
            {
                Note(ip, method, path, 204);
                Write(s, "HTTP/1.0 204 No Content\r\nAccess-Control-Allow-Origin: *\r\nAccess-Control-Allow-Methods: GET, HEAD, OPTIONS\r\nAccess-Control-Allow-Headers: *\r\nConnection: close\r\n\r\n");
                return;
            }
            string fp = FilePath;
            if (fp != null && (method == "GET" || method == "HEAD") && path.Split('?')[0] == FileUrlPath) { ServeFile(s, ip, method, path, req.ToString(), fp); return; }
            if ((method != "GET" && method != "HEAD") || path.Split('?')[0] != CastSession.StreamPath) { Note(ip, method, path, 404); Write(s, "HTTP/1.0 404 Not Found\r\nConnection: close\r\n\r\n"); return; }
            if (method == "HEAD") { Note(ip, method, path, 200); Write(s, Headers); return; }
            StreamHub h = hub;
            if (!h.WaitInit(10000)) { Note(ip, method, path, 503); Write(s, "HTTP/1.0 503 Service Unavailable\r\nConnection: close\r\n\r\n"); return; }
            c.SendTimeout = 300000;   // a paused TV stops reading for a while: the connection waits for it (the session restarts the stream after a long pause)
            HubClient cl = h.AddClient();
            if (cl == null) { Note(ip, method, path, 503); Write(s, "HTTP/1.0 503 Service Unavailable\r\nConnection: close\r\n\r\n"); return; }
            Note(ip, method, path, 200);
            try
            {
                Write(s, Headers);
                s.Write(cl.Init, 0, cl.Init.Length);
                while (!stopping && !cl.Dead)
                {
                    byte[] item = cl.Next(500);
                    if (item == null) continue;
                    s.Write(item, 0, item.Length);
                    s.Flush();
                }
            }
            finally { h.RemoveClient(cl); }
        }

        // a plain file the way a media player wants it: Content-Length, Accept-Ranges, 206 for every Range the TV asks for (it seeks and
        // re-reads a lot), nothing buffered in memory
        void ServeFile(Stream s, string ip, string method, string path, string request, string file)
        {
            FileStream fs;
            try { fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); }
            catch { Note(ip, method, path, 404); Write(s, "HTTP/1.0 404 Not Found\r\nConnection: close\r\n\r\n"); return; }
            using (fs)
            {
                long len = fs.Length, start = 0, end = len - 1;
                bool ranged = false;
                Match m = Regex.Match(request, @"(?im)^range:\s*bytes=(\d*)-(\d*)");
                if (m.Success && (m.Groups[1].Value.Length > 0 || m.Groups[2].Value.Length > 0))
                {
                    ranged = true;
                    if (m.Groups[1].Value.Length > 0) { start = long.Parse(m.Groups[1].Value); if (m.Groups[2].Value.Length > 0) end = Math.Min(end, long.Parse(m.Groups[2].Value)); }
                    else { start = Math.Max(0, len - long.Parse(m.Groups[2].Value)); }   // bytes=-N: the last N
                    if (start >= len || start > end) { Note(ip, method, path, 416); Write(s, "HTTP/1.1 416 Range Not Satisfiable\r\nContent-Range: bytes */" + len + "\r\nConnection: close\r\n\r\n"); return; }
                }
                long count = end - start + 1;
                Note(ip, method, path, ranged ? 206 : 200);
                Write(s, (ranged ? "HTTP/1.1 206 Partial Content\r\n" : "HTTP/1.1 200 OK\r\n") + "Content-Type: " + (FileType ?? "video/mp4") + "\r\nContent-Length: " + count + "\r\nAccept-Ranges: bytes\r\n"
                    + (ranged ? "Content-Range: bytes " + start + "-" + end + "/" + len + "\r\n" : "") + "Access-Control-Allow-Origin: *\r\nConnection: close\r\n\r\n");
                if (method == "HEAD") return;
                fs.Seek(start, SeekOrigin.Begin);
                var buf = new byte[128 * 1024];
                while (count > 0 && !stopping)
                {
                    int n = fs.Read(buf, 0, (int)Math.Min(buf.Length, count));
                    if (n <= 0) break;
                    s.Write(buf, 0, n);
                    count -= n;
                }
            }
        }

        public void Stop()
        {
            stopping = true;
            try { lis.Stop(); } catch { }
            lock (conns) foreach (System.Net.Sockets.TcpClient c in conns) try { c.Close(); } catch { }
        }
    }

    static class CastNet
    {
        // the local address the OS would use to reach the host (nothing is sent: a UDP connect only picks a route).
        // Picked per TV, not "the first adapter": a PC with Tailscale / WSL / Hyper-V has several.
        public static string LanIpFor(string host)
        {
            using (var s = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Dgram, System.Net.Sockets.ProtocolType.Udp))
            {
                try { s.Connect(IPAddress.Parse(host), 9); }
                catch (Exception ex) { throw new CastError("No network route to " + host + ": " + ex.Message); }
                string ip = ((IPEndPoint)s.LocalEndPoint).Address.ToString();
                if (ip.StartsWith("0.")) throw new CastError("No network route to " + host);
                return ip;
            }
        }
    }

    // ---------------------------------------------------------------- system audio: WASAPI loopback by COM P/Invoke

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] class MMDeviceEnumeratorCom { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice endpoint);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
        [PreserveSig] int RegisterEndpointNotificationCallback(IntPtr client);
        [PreserveSig] int UnregisterEndpointNotificationCallback(IntPtr client);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
        [PreserveSig] int OpenPropertyStore(int access, out IntPtr props);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetState(out int state);
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioClient
    {
        [PreserveSig] int Initialize(int shareMode, int streamFlags, long bufferDuration, long periodicity, IntPtr format, IntPtr sessionGuid);
        [PreserveSig] int GetBufferSize(out uint frames);
        [PreserveSig] int GetStreamLatency(out long latency);
        [PreserveSig] int GetCurrentPadding(out uint padding);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closest);
        [PreserveSig] int GetMixFormat(out IntPtr format);
        [PreserveSig] int GetDevicePeriod(out long defaultPeriod, out long minPeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr h);
        [PreserveSig] int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
    }

    [ComImport, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioCaptureClient
    {
        [PreserveSig] int GetBuffer(out IntPtr data, out uint frames, out uint flags, out ulong devicePosition, out ulong qpcPosition);
        [PreserveSig] int ReleaseBuffer(uint frames);
        [PreserveSig] int GetNextPacketSize(out uint frames);
    }

    [ComImport, Guid("657804FA-D6AD-4496-8A60-352752AF4F89"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioEndpointVolumeCallback { [PreserveSig] int OnNotify(IntPtr notify); }

    // only wakes the guard thread: nothing is called back into the audio engine from inside the notification
    sealed class VolCallback : IAudioEndpointVolumeCallback
    {
        public readonly AutoResetEvent Wake;
        public VolCallback(AutoResetEvent w) { Wake = w; }
        public int OnNotify(IntPtr notify)
        {
            try { if (notify != IntPtr.Zero && (Guid)Marshal.PtrToStructure(notify, typeof(Guid)) == CastMute.Ctx) return 0; } catch { }   // our own change
            Wake.Set();
            return 0;
        }
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioEndpointVolume
    {
        [PreserveSig] int RegisterControlChangeNotify(IAudioEndpointVolumeCallback n);
        [PreserveSig] int UnregisterControlChangeNotify(IAudioEndpointVolumeCallback n);
        [PreserveSig] int GetChannelCount(out uint c);
        [PreserveSig] int SetMasterVolumeLevel(float db, ref Guid ctx);
        [PreserveSig] int SetMasterVolumeLevelScalar(float level, ref Guid ctx);
        [PreserveSig] int GetMasterVolumeLevel(out float db);
        [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
        [PreserveSig] int SetChannelVolumeLevel(uint ch, float db, ref Guid ctx);
        [PreserveSig] int SetChannelVolumeLevelScalar(uint ch, float level, ref Guid ctx);
        [PreserveSig] int GetChannelVolumeLevel(uint ch, out float db);
        [PreserveSig] int GetChannelVolumeLevelScalar(uint ch, out float level);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid ctx);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }

    // The PC stays silent while a screen / window cast plays its sound on the TV: the default playback device is muted for the length of the
    // cast. WASAPI loopback (what the cast captures) is taken before the endpoint's volume and mute, so the TV still gets the sound (the
    // selftest checks it on the real device). Roy's own state is never lost: what was changed is written to cast-mute.txt BEFORE it is
    // changed, the cast's teardown, the app's exit, an unhandled crash and the next start of the widget all put it back, and a device
    // that was already muted is left alone.
    static class CastMute
    {
        static readonly object lk = new object();
        static string FilePath { get { return Path.Combine(Settings.Dir, "cast-mute.txt"); } }
        public static string PathOverride;                 // the tests keep their own state file
        static string File_() { return PathOverride ?? FilePath; }
        static readonly Guid NoCtx = Guid.Empty;

        static bool Open(string id, out IMMDeviceEnumerator en, out IMMDevice dev, out IAudioEndpointVolume vol)
        {
            en = null; dev = null; vol = null;
            try
            {
                en = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
                int hr = id == null ? en.GetDefaultAudioEndpoint(0, 0, out dev) : en.GetDevice(id, out dev);
                if (hr != 0 || dev == null) return false;
                Guid iid = new Guid("5CDF2C82-841E-4546-9722-0CF74078229A");
                object o;
                if (dev.Activate(ref iid, 23, IntPtr.Zero, out o) != 0) return false;
                vol = (IAudioEndpointVolume)o;
                return true;
            }
            catch { return false; }
        }

        static void Free(object a, object b, object c) { foreach (object o in new[] { a, b, c }) if (o != null) try { Marshal.ReleaseComObject(o); } catch { } }

        // run on an MTA thread (the widget's UI thread is STA; the COM objects are free-threaded)
        static T OnMta<T>(Func<T> f, T dflt)
        {
            T r = dflt;
            var t = new Thread(delegate () { try { r = f(); } catch { } });
            t.SetApartmentState(ApartmentState.MTA); t.IsBackground = true; t.Start();
            if (!t.Join(4000)) return dflt;
            return r;
        }

        // is the default playback device muted right now (null = cannot tell)
        public static bool? IsMuted()
        {
            return OnMta<bool?>(delegate ()
            {
                IMMDeviceEnumerator en; IMMDevice dev; IAudioEndpointVolume vol;
                if (!Open(null, out en, out dev, out vol)) return null;
                try { bool m; return vol.GetMute(out m) == 0 ? (bool?)m : null; } finally { Free(vol, dev, en); }
            }, null);
        }

        public static bool Active { get { try { return File.Exists(File_()); } catch { return false; } } }

        public static readonly Guid Ctx = new Guid("5B1B6F0E-2C0A-4C3B-9D11-BA77E40C0A11");   // marks our own mute / volume changes: the guard ignores them
        static MuteGuard guard;
        static string lastId; static float lastVol = -1;

        // mute the default playback device unless it is muted already; true = it is muted now (by us)
        public static bool On()
        {
            lock (lk)
            {
                return OnMta<bool>(delegate ()
                {
                    IMMDeviceEnumerator en; IMMDevice dev; IAudioEndpointVolume vol;
                    if (!Open(null, out en, out dev, out vol)) return false;
                    try
                    {
                        bool muted; if (vol.GetMute(out muted) != 0) return false;
                        if (muted) return false;                       // Roy's own mute: not ours to undo
                        string id; if (dev.GetId(out id) != 0 || id == null) return false;
                        float v; if (vol.GetMasterVolumeLevelScalar(out v) != 0) v = -1;
                        Directory.CreateDirectory(Path.GetDirectoryName(File_()));
                        File.WriteAllText(File_(), id + "|" + v.ToString("0.####", CultureInfo.InvariantCulture) + Environment.NewLine);   // first the note, then the change
                        Guid g = Ctx;
                        if (vol.SetMute(true, ref g) != 0) { try { File.Delete(File_()); } catch { } return false; }
                        lastId = id; lastVol = v;
                        return true;
                    }
                    finally { Free(vol, dev, en); }
                }, false);
            }
        }

        // While a cast runs: the PC stays muted whatever Windows' volume keys / slider do (they clear the mute), the volume the PC had is put back
        // after every change (the change is handed to onVolume as a fraction, for the TV's volume), and a new default playback device (headphones
        // plugged in...) is muted too and put back at the end like the first. A cast mutes the PC because the sound is on the TV; cast_mute_pc=off
        // keeps the PC's sound. Needs On() to have returned true. The guard is one thread that exists only while the cast does.
        public static void StartGuard(Action<float> onVolume)
        {
            lock (lk) { if (guard != null) return; guard = new MuteGuard(lastId, lastVol, onVolume); guard.Start(); }
        }
        public static bool Guarding { get { return guard != null; } }

        internal static void NoteAdd(string id, float vol)
        {
            lock (lk) { try { File.AppendAllText(File_(), id + "|" + vol.ToString("0.####", CultureInfo.InvariantCulture) + Environment.NewLine); } catch { } }
        }

        // the tests play Roy: a change of mute / volume from "another process" (a different context than ours) on the default device
        internal static bool Poke(bool? mute, float? volume)
        {
            return OnMta<bool>(delegate ()
            {
                IMMDeviceEnumerator en; IMMDevice dev; IAudioEndpointVolume vol;
                if (!Open(null, out en, out dev, out vol)) return false;
                try
                {
                    Guid g = new Guid("11111111-2222-3333-4444-555555555555");
                    if (mute.HasValue && vol.SetMute(mute.Value, ref g) != 0) return false;
                    if (volume.HasValue && vol.SetMasterVolumeLevelScalar(volume.Value, ref g) != 0) return false;
                    return true;
                }
                finally { Free(vol, dev, en); }
            }, false);
        }
        public static float? Volume()
        {
            return OnMta<float?>(delegate ()
            {
                IMMDeviceEnumerator en; IMMDevice dev; IAudioEndpointVolume vol;
                if (!Open(null, out en, out dev, out vol)) return null;
                try { float v; return vol.GetMasterVolumeLevelScalar(out v) == 0 ? (float?)v : null; } finally { Free(vol, dev, en); }
            }, null);
        }

        // put back what On() changed (no-op when it changed nothing); true = the device is not muted by us any more
        public static bool Off()
        {
            MuteGuard g0;
            lock (lk) { g0 = guard; guard = null; }
            if (g0 != null) g0.Stop();
            lock (lk)
            {
                string[] lines;
                try { if (!File.Exists(File_())) return true; lines = File.ReadAllLines(File_()); } catch { return true; }
                bool all = true;
                foreach (string line in lines)
                {
                    string t = line.Trim();
                    if (t.Length == 0) continue;
                    string id = t; float saved = -1;
                    int bar = t.IndexOf('|');
                    if (bar >= 0) { id = t.Substring(0, bar); float.TryParse(t.Substring(bar + 1), NumberStyles.Float, CultureInfo.InvariantCulture, out saved); }
                    bool ok = OnMta<bool>(delegate ()
                    {
                        IMMDeviceEnumerator en; IMMDevice dev; IAudioEndpointVolume vol;
                        if (!Open(id.Length > 0 ? id : null, out en, out dev, out vol)) return true;   // the device is gone: nothing to restore
                        try
                        {
                            Guid g = Ctx;
                            float cur;
                            if (saved >= 0 && vol.GetMasterVolumeLevelScalar(out cur) == 0 && Math.Abs(cur - saved) > 0.0005f) vol.SetMasterVolumeLevelScalar(saved, ref g);
                            return vol.SetMute(false, ref g) == 0;
                        }
                        finally { Free(vol, dev, en); }
                    }, false);
                    if (!ok) all = false;
                }
                if (all) try { File.Delete(File_()); } catch { }
                return all;
            }
        }

        // the widget just started: an earlier run may have died while the PC was muted for a cast
        public static void RestoreStale() { try { if (Active) Off(); } catch { } }
    }

    // the thread behind CastMute.StartGuard: holds the endpoint(s) muted, wakes on Windows' change notifications and once a second to look for a new default device
    sealed class MuteGuard
    {
        sealed class Ep { public string Id; public IMMDevice Dev; public IAudioEndpointVolume Vol; public VolCallback Cb; public float Saved; }
        readonly List<Ep> eps = new List<Ep>();
        readonly AutoResetEvent wake = new AutoResetEvent(false);
        readonly ManualResetEvent stop = new ManualResetEvent(false);
        readonly string firstId; readonly float firstVol; readonly Action<float> onVol;
        Thread th;
        public int Remutes, Followed;

        public MuteGuard(string id, float vol, Action<float> onVolume) { firstId = id; firstVol = vol; onVol = onVolume; }

        public void Start()
        {
            th = new Thread(Run);
            th.SetApartmentState(ApartmentState.MTA); th.IsBackground = true; th.Name = "cast-mute-guard"; th.Start();
        }

        public void Stop()
        {
            stop.Set();
            Thread t = th;
            if (t != null && t != Thread.CurrentThread) t.Join(3000);
        }

        void Attach(IMMDeviceEnumerator en, string id, float saved, bool alreadyMuted)
        {
            IMMDevice dev; IAudioEndpointVolume vol;
            if (en.GetDevice(id, out dev) != 0 || dev == null) return;
            object o; Guid iid = new Guid("5CDF2C82-841E-4546-9722-0CF74078229A");
            if (dev.Activate(ref iid, 23, IntPtr.Zero, out o) != 0) { Marshal.ReleaseComObject(dev); return; }
            vol = (IAudioEndpointVolume)o;
            if (!alreadyMuted)
            {
                bool m; if (vol.GetMute(out m) != 0 || m) { Marshal.ReleaseComObject(vol); Marshal.ReleaseComObject(dev); return; }   // muted by the user: not ours
                float v; if (vol.GetMasterVolumeLevelScalar(out v) != 0) v = -1;
                saved = v;
                CastMute.NoteAdd(id, v);                                  // the note first, then the change
                Guid g = CastMute.Ctx; vol.SetMute(true, ref g);
                Followed++;
            }
            var ep = new Ep { Id = id, Dev = dev, Vol = vol, Saved = saved, Cb = new VolCallback(wake) };
            vol.RegisterControlChangeNotify(ep.Cb);
            eps.Add(ep);
        }

        void Run()
        {
            IMMDeviceEnumerator en = null;
            try
            {
                en = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
                if (firstId != null) Attach(en, firstId, firstVol, true);
                string lastDefault = firstId;
                while (true)
                {
                    int w = WaitHandle.WaitAny(new WaitHandle[] { stop, wake }, 1000);
                    if (w == 0) break;
                    foreach (Ep ep in eps)
                    {
                        bool m;
                        if (ep.Vol.GetMute(out m) == 0 && !m) { Guid g = CastMute.Ctx; ep.Vol.SetMute(true, ref g); Remutes++; }
                        float v;
                        if (ep.Saved >= 0 && ep.Vol.GetMasterVolumeLevelScalar(out v) == 0 && Math.Abs(v - ep.Saved) > 0.0005f)
                        {
                            Guid g = CastMute.Ctx; ep.Vol.SetMasterVolumeLevelScalar(ep.Saved, ref g);
                            Action<float> cb = onVol;
                            if (cb != null) try { cb(v - ep.Saved); } catch { }
                        }
                    }
                    IMMDevice dd;
                    if (en.GetDefaultAudioEndpoint(0, 0, out dd) == 0 && dd != null)
                    {
                        string id; bool got = dd.GetId(out id) == 0 && id != null;
                        Marshal.ReleaseComObject(dd);
                        if (got && id != lastDefault) { lastDefault = id; if (!eps.Any(x => x.Id == id)) Attach(en, id, -1, false); }
                    }
                }
            }
            catch { }
            finally
            {
                foreach (Ep ep in eps) { try { ep.Vol.UnregisterControlChangeNotify(ep.Cb); } catch { } try { Marshal.ReleaseComObject(ep.Vol); Marshal.ReleaseComObject(ep.Dev); } catch { } }
                eps.Clear();
                if (en != null) try { Marshal.ReleaseComObject(en); } catch { }
            }
        }
    }

    // Windows 10 2004+ "process loopback": the sound of one process tree (or of everything except one), taken from the audio engine per stream
    [ComImport, Guid("41D949AB-9862-444A-80F6-C261334DA5EB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IActivateAudioInterfaceCompletionHandler { [PreserveSig] int ActivateCompleted(IActivateAudioInterfaceAsyncOperation op); }

    [ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IActivateAudioInterfaceAsyncOperation { [PreserveSig] int GetActivateResult(out int hr, [MarshalAs(UnmanagedType.IUnknown)] out object iface); }

    [ComImport, Guid("94EA2B94-E9CC-49E0-C0FF-EE64CA8F5B90"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAgileObject { }

    sealed class ActivateHandler : IActivateAudioInterfaceCompletionHandler, IAgileObject
    {
        public readonly ManualResetEvent Done = new ManualResetEvent(false);
        public int Hr = -1; public object Iface;
        public int ActivateCompleted(IActivateAudioInterfaceAsyncOperation op)
        {
            try { op.GetActivateResult(out Hr, out Iface); } catch { Hr = -2; }
            Done.Set();
            return 0;
        }
    }

    static class ProcLoopback
    {
        [DllImport("Mmdevapi.dll", ExactSpelling = true, PreserveSig = false)]
        static extern void ActivateAudioInterfaceAsync([MarshalAs(UnmanagedType.LPWStr)] string path, ref Guid riid, IntPtr activationParams, IActivateAudioInterfaceCompletionHandler handler, out IActivateAudioInterfaceAsyncOperation op);

        // an IAudioClient for the sound of `pid`'s process tree (exclude = of everything but it); null + error text when Windows can't
        public static IAudioClient Open(int pid, bool exclude, out string error)
        {
            error = "";
            IntPtr pv = IntPtr.Zero, prm = IntPtr.Zero, fmt = IntPtr.Zero;
            try
            {
                prm = Marshal.AllocHGlobal(12);
                Marshal.WriteInt32(prm, 0, 1);                    // AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK
                Marshal.WriteInt32(prm, 4, pid);
                Marshal.WriteInt32(prm, 8, exclude ? 1 : 0);      // 0 = include the tree, 1 = exclude it
                pv = Marshal.AllocHGlobal(24);
                for (int i = 0; i < 24; i += 8) Marshal.WriteInt64(pv, i, 0);
                Marshal.WriteInt16(pv, 0, 0x41);                  // VT_BLOB
                Marshal.WriteInt32(pv, 8, 12);
                Marshal.WriteIntPtr(pv, 16, prm);
                Guid iid = new Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
                var h = new ActivateHandler();
                IActivateAudioInterfaceAsyncOperation op;
                ActivateAudioInterfaceAsync("VAD" + (char)92 + "Process_Loopback", ref iid, pv, h, out op);
                if (!h.Done.WaitOne(5000)) { error = "process loopback did not answer"; return null; }
                if (h.Hr != 0 || h.Iface == null) { error = "process loopback refused (0x" + h.Hr.ToString("x") + ")"; return null; }
                var client = (IAudioClient)h.Iface;
                fmt = Marshal.AllocHGlobal(18);
                Marshal.WriteInt16(fmt, 0, 3); Marshal.WriteInt16(fmt, 2, 2); Marshal.WriteInt32(fmt, 4, 48000); Marshal.WriteInt32(fmt, 8, 48000 * 8);
                Marshal.WriteInt16(fmt, 12, 8); Marshal.WriteInt16(fmt, 14, 32); Marshal.WriteInt16(fmt, 16, 0);
                // LOOPBACK | AUTOCONVERTPCM | SRC_DEFAULT_QUALITY, shared mode, a one second buffer
                int hr = client.Initialize(0, unchecked((int)0x88020000), 10000000, 0, fmt, IntPtr.Zero);
                if (hr != 0) { error = "process loopback init failed (0x" + hr.ToString("x") + ")"; Marshal.ReleaseComObject(client); return null; }
                return client;
            }
            catch (Exception ex) { error = "process loopback: " + ex.GetType().Name + " " + ex.Message; return null; }
            finally { if (fmt != IntPtr.Zero) Marshal.FreeHGlobal(fmt); if (pv != IntPtr.Zero) Marshal.FreeHGlobal(pv); if (prm != IntPtr.Zero) Marshal.FreeHGlobal(prm); }
        }
    }

    // What the speakers play, as raw PCM. Loopback delivers NOTHING while the PC is silent, and ffmpeg's muxer waits for its
    // slowest input, so a quiet PC would freeze the picture: silence is padded in against a wall clock whenever no packet
    // is waiting, so the audio timeline never falls behind. Runs on its own MTA thread (the widget's thread is STA).
    sealed class LoopbackAudio
    {
        [DllImport("ole32.dll")] static extern void CoTaskMemFree(IntPtr p);

        public int Rate = 48000, Channels = 2;
        public bool Float = true;
        public long SilentFrames, Frames;
        public float Peak;          // loudest sample seen so far (the selftest uses it)
        public int FlaggedSilent, Packets;
        public long NonSilentFrames;   // frames whose buffer had a real signal (peak above -66 dBFS): 0 after a while = this capture hears nothing
        volatile bool retarget;
        // switch this running capture to another process / the whole PC without a gap in the stream (silence padding goes on): the app's own
        // process tree was silent although the PC is playing something
        public void Retarget(int pid, bool exclude) { ProcessId = pid; Exclude = exclude; retarget = true; }
        public string Error = "";
        public string LatencyInfo = "";   // what the audio engine says about this capture's buffering (logged; the sender's stamps do not use it, see CsPipeline)
        volatile bool stop;
        Thread thread;
        readonly ManualResetEvent opened = new ManualResetEvent(false);
        Stream sink;

        // Opens the default playback device in loopback and starts pumping into `to`. False (Error says why) = go video only.
        public bool Start(Stream to)
        {
            sink = to;
            thread = new Thread(Run);
            thread.IsBackground = true;
            thread.Name = "cast-audio";
            thread.SetApartmentState(ApartmentState.MTA);
            thread.Start();
            opened.WaitOne(5000);
            return Error.Length == 0;
        }

        // Opens only, to read the mix format (the ffmpeg command line needs it before ffmpeg starts)
        public bool Probe()
        {
            bool ok = false;
            var t = new Thread(delegate ()
            {
                IAudioClient c = null; IMMDevice d = null; IMMDeviceEnumerator e = null;
                try { ok = OpenClient(out e, out d, out c); }
                finally { Release(c); Release(d); Release(e); }
            });
            t.SetApartmentState(ApartmentState.MTA);
            t.Start();
            t.Join(8000);
            return ok;
        }

        static void Release(object o) { if (o != null) try { Marshal.ReleaseComObject(o); } catch { } }

        public int ProcessId;          // > 0: only that process tree's sound (Exclude: everything but it) instead of the whole playback device
        public bool Exclude;

        bool OpenClient(out IMMDeviceEnumerator en, out IMMDevice dev, out IAudioClient client)
        {
            en = null; dev = null; client = null;
            if (ProcessId > 0)
            {
                string perr;
                client = ProcLoopback.Open(ProcessId, Exclude, out perr);
                if (client == null) { Error = perr; return false; }
                Rate = 48000; Channels = 2; Float = true;
                return true;
            }
            try
            {
                en = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
                int hr = en.GetDefaultAudioEndpoint(0, 0, out dev);   // eRender, eConsole
                if (hr != 0) { Error = "no playback device (0x" + hr.ToString("x") + ")"; return false; }
                Guid iid = new Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
                object o;
                hr = dev.Activate(ref iid, 23, IntPtr.Zero, out o);
                if (hr != 0) { Error = "no audio client (0x" + hr.ToString("x") + ")"; return false; }
                client = (IAudioClient)o;
                IntPtr fmt;
                hr = client.GetMixFormat(out fmt);
                if (hr != 0) { Error = "no mix format (0x" + hr.ToString("x") + ")"; return false; }
                try
                {
                    int tag = (ushort)Marshal.ReadInt16(fmt, 0);
                    Channels = Marshal.ReadInt16(fmt, 2);
                    Rate = Marshal.ReadInt32(fmt, 4);
                    int bits = Marshal.ReadInt16(fmt, 14);
                    int sub = tag == 0xFFFE ? Marshal.ReadInt32(fmt, 24) : tag;
                    Float = sub == 3;
                    if (!(Float && bits == 32) && !(sub == 1 && bits == 16)) { Error = "unsupported audio format (" + bits + " bit)"; return false; }
                    if (Channels < 1 || Rate < 8000) { Error = "unsupported audio format"; return false; }
                    // 0x00020000 = AUDCLNT_STREAMFLAGS_LOOPBACK, shared mode, a one second buffer
                    hr = client.Initialize(0, 0x00020000, 10000000, 0, fmt, IntPtr.Zero);
                    if (hr != 0) { Error = "loopback init failed (0x" + hr.ToString("x") + ")"; return false; }
                }
                finally { CoTaskMemFree(fmt); }
                return true;
            }
            catch (Exception ex) { Error = ex.GetType().Name + ": " + ex.Message; return false; }
        }

        void Run()
        {
            IMMDeviceEnumerator en = null; IMMDevice dev = null; IAudioClient client = null; IAudioCaptureClient cap = null;
            try
            {
                if (!OpenClient(out en, out dev, out client)) { opened.Set(); return; }
                Guid ci = new Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317");
                object o;
                int hr = client.GetService(ref ci, out o);
                if (hr != 0) { Error = "no capture client (0x" + hr.ToString("x") + ")"; opened.Set(); return; }
                cap = (IAudioCaptureClient)o;
                hr = client.Start();
                if (hr != 0) { Error = "loopback start failed (0x" + hr.ToString("x") + ")"; opened.Set(); return; }
                try
                {
                    long lat = 0, defP = 0, minP = 0; uint bufFrames = 0;
                    client.GetStreamLatency(out lat); client.GetDevicePeriod(out defP, out minP); client.GetBufferSize(out bufFrames);
                    LatencyInfo = "stream latency " + (lat / 10000.0).ToString("0.0", CultureInfo.InvariantCulture) + " ms, device period " + (defP / 10000.0).ToString("0.0", CultureInfo.InvariantCulture) + " ms (min " + (minP / 10000.0).ToString("0.0", CultureInfo.InvariantCulture) + "), buffer " + bufFrames + " frames, polled every 5 ms";
                }
                catch { }
                opened.Set();
                int bpf = Channels * (Float ? 4 : 2);
                var sw = Stopwatch.StartNew();
                long written = 0;
                long gapMin = Rate / 50;   // 20 ms
                var tmp = new byte[1 << 16];
                while (!stop)
                {
                    uint pkt;
                    if (retarget)
                    {
                        retarget = false;
                        try { client.Stop(); } catch { }
                        Release(cap); Release(client); Release(dev); Release(en);
                        en = null; dev = null; client = null; cap = null;
                        if (!OpenClient(out en, out dev, out client)) break;
                        object o2;
                        if (client.GetService(ref ci, out o2) != 0) break;
                        cap = (IAudioCaptureClient)o2;
                        if (client.Start() != 0) break;
                    }
                    if (cap.GetNextPacketSize(out pkt) != 0) break;
                    if (pkt > 0)
                    {
                        while (pkt > 0 && !stop)
                        {
                            IntPtr data; uint frames, flags; ulong dp, qp;
                            if (cap.GetBuffer(out data, out frames, out flags, out dp, out qp) != 0) { stop = true; break; }
                            int bytes = (int)frames * bpf;
                            if (tmp.Length < bytes) tmp = new byte[bytes];
                            if ((flags & 2) != 0) Array.Clear(tmp, 0, bytes);   // AUDCLNT_BUFFERFLAGS_SILENT
                            else Marshal.Copy(data, tmp, 0, bytes);
                            cap.ReleaseBuffer(frames);
                            Packets++; if ((flags & 2) != 0) FlaggedSilent++;
                            if ((flags & 2) == 0)
                            {
                                float bp = 0;
                                if (Float) { for (int k = 0; k + 4 <= bytes; k += 4) { float v = Math.Abs(BitConverter.ToSingle(tmp, k)); if (v > bp) bp = v; } }
                                else { for (int k = 0; k + 2 <= bytes; k += 2) { float v = Math.Abs(BitConverter.ToInt16(tmp, k) / 32768f); if (v > bp) bp = v; } }
                                if (bp > Peak) Peak = bp;
                                if (bp > 0.0005f) NonSilentFrames += frames;
                            }
                            sink.Write(tmp, 0, bytes);
                            written += frames; Frames += frames;
                            if (cap.GetNextPacketSize(out pkt) != 0) break;
                        }
                        sink.Flush();
                    }
                    else
                    {
                        long gap = (long)(sw.Elapsed.TotalSeconds * Rate) - written;
                        if (gap > gapMin)
                        {
                            int n = (int)Math.Min(gap, Rate / 10);
                            int bytes = n * bpf;
                            if (tmp.Length < bytes) tmp = new byte[bytes];
                            Array.Clear(tmp, 0, bytes);
                            sink.Write(tmp, 0, bytes);
                            sink.Flush();
                            written += n; SilentFrames += n;
                        }
                        Thread.Sleep(5);
                    }
                }
            }
            catch (Exception) { }   // ffmpeg is gone: the session's watcher reports it
            finally
            {
                try { if (client != null) client.Stop(); } catch { }
                Release(cap); Release(client); Release(dev); Release(en);
                opened.Set();
            }
        }

        public void Stop()
        {
            stop = true;
            Thread t = thread;
            if (t != null && t != Thread.CurrentThread) t.Join(1500);
        }
    }

    // ---------------------------------------------------------------- Cast Streaming: the protocol Chrome's "Mirroring" speaks
    //
    // A TV's "Chrome Mirroring" receiver app (0F5096E8) takes, over the normal Cast connection, an OFFER (what streams the sender
    // will send, with an AES key per stream) and answers with a UDP port. The sender then sends RTP-like packets of encoded
    // frames (H.264 + Opus), each frame AES-CTR encrypted, plus an RTCP sender report every 0.5 s mapping RTP time to NTP time.
    // The receiver plays every frame at (its capture time + the target delay), so audio and video that are stamped with the
    // same clock stay in lip-sync and the delay is a fixed, chosen number. Wire formats follow Open Screen's cast/streaming
    // (rtp_packetizer.cc, frame_crypto.cc, compound_rtcp_parser.cc, offer / answer messages).

    static class CsCrypto
    {
        // AES-128-CTR as the receiver does it: the counter block is 8 zero bytes + the frame id (low 32 bits, big endian) + 4
        // zero bytes, XOR the stream's iv mask; the whole block counts up as one big-endian number, one step per 16 bytes.
        public static byte[] Nonce(byte[] ivMask, uint frameId)
        {
            var n = new byte[16];
            n[8] = (byte)(frameId >> 24); n[9] = (byte)(frameId >> 16); n[10] = (byte)(frameId >> 8); n[11] = (byte)frameId;
            for (int i = 0; i < 16; i++) n[i] ^= ivMask[i];
            return n;
        }

        public static byte[] Crypt(ICryptoTransform ecb, byte[] ivMask, uint frameId, byte[] data, int len)
        {
            int blocks = (len + 15) / 16;
            var ctr = new byte[Math.Max(1, blocks) * 16];
            byte[] c = Nonce(ivMask, frameId);
            for (int b = 0; b < blocks; b++)
            {
                System.Buffer.BlockCopy(c, 0, ctr, b * 16, 16);
                for (int k = 15; k >= 0; k--) { if (++c[k] != 0) break; }
            }
            byte[] ks;
            lock (ecb) ks = ecb.TransformFinalBlock(ctr, 0, blocks * 16);
            var o = new byte[len];
            for (int i = 0; i < len; i++) o[i] = (byte)(data[i] ^ ks[i]);
            return o;
        }

        public static ICryptoTransform Ecb(byte[] key)
        {
            var aes = Aes.Create();
            aes.Mode = CipherMode.ECB; aes.Padding = PaddingMode.None; aes.Key = key;
            return aes.CreateEncryptor();
        }

        public static string Hex(byte[] b) { var sb = new StringBuilder(); foreach (byte x in b) sb.Append(x.ToString("x2")); return sb.ToString(); }
    }

    // Splits an Annex-B H.264 byte stream (ffmpeg -f h264 with an access unit delimiter in front of every frame) into frames.
    // A frame is complete when the next delimiter arrives (one frame interval later); the delimiter itself is dropped.
    sealed class CsAnnexB
    {
        byte[] buf = new byte[1 << 20];
        int len, scan;
        public Action<byte[], int, bool> OnFrame;   // data (start codes, SPS/PPS/SEI/slices), length, is an IDR frame
        public long Frames;

        public void Feed(byte[] b, int n)
        {
            if (len + n > buf.Length) Array.Resize(ref buf, Math.Max(buf.Length * 2, len + n));
            System.Buffer.BlockCopy(b, 0, buf, len, n);
            len += n;
            while (true)
            {
                int a = FindAud(0);
                if (a < 0) { if (len > 3) { Shift(len - 3); } scan = 0; return; }
                if (a > 1) { Shift(a); scan = 0; continue; }   // junk before the first delimiter
                int next = FindAud(Math.Max(a + 4, scan));
                if (next < 0) { scan = Math.Max(a + 4, len - 3); return; }
                Emit(a, next);
            }
        }

        int FindAud(int from)
        {
            for (int i = from; i + 3 < len; i++)
                if (buf[i] == 0 && buf[i + 1] == 0 && buf[i + 2] == 1 && (buf[i + 3] & 0x1F) == 9) return i;
            return -1;
        }

        void Shift(int from)
        {
            System.Buffer.BlockCopy(buf, from, buf, 0, len - from);
            len -= from;
        }

        // frame = buf[start .. end): [00] 00 00 01 09 xx  NALs...  [00]
        void Emit(int start, int next)
        {
            int e = next;
            while (e > start && buf[e - 1] == 0) e--;   // the zero before the next 3-byte start code
            // skip the delimiter: start code (3) + header (1) + payload (1+)
            int p = start + 4;
            int t = -1;
            for (int i = p; i + 2 < e; i++) if (buf[i] == 0 && buf[i + 1] == 0 && buf[i + 2] == 1) { t = i; break; }
            if (t >= 0 && e > t)
            {
                bool key = false;
                for (int i = t; i + 3 < e; i++)
                    if (buf[i] == 0 && buf[i + 1] == 0 && buf[i + 2] == 1) { int nt = buf[i + 3] & 0x1F; if (nt == 5) key = true; i += 3; }
                var f = new byte[e - t];
                System.Buffer.BlockCopy(buf, t, f, 0, f.Length);
                Frames++;
                Action<byte[], int, bool> cb = OnFrame;
                if (cb != null) cb(f, f.Length, key);
            }
            Shift(next);
            scan = 0;
        }
    }

    // One stream (audio or video) of a Cast Streaming session: ids, key, packetizer state, a short history for retransmits
    sealed class CsStream
    {
        public string Name;
        public uint Ssrc, RecvSsrc;
        public int PayloadType, Rate, Index;
        public byte[] Key, Mask;
        public ICryptoTransform Ecb;
        public uint RtpBase;
        public ushort Seq;
        public uint NextFrame;
        public long Packets, Octets, Frames, Retransmits, Nacks, Plis;
        public readonly object Lock = new object();
        public readonly SortedDictionary<uint, byte[][]> Sent = new SortedDictionary<uint, byte[][]>();
        public bool Started;
        public double FirstSent, FirstCap;
        // from the receiver's log: how late (+) or early (-) each frame was played out against its ideal time, in ms
        public int PlayN; public double PlaySum, PlayMax = -9999, PlayMin = 9999;
        public readonly List<int> PlayLog = new List<int>();
        public uint Checkpoint;
        public volatile bool Acked;
        public int ReceiverDelay;
        public long LastRetx;      // stopwatch ms of the last retransmit of anything
    }

    // The UDP side: packets out (paced), sender reports out, the receiver's RTCP in.
    sealed class CsSender
    {
        public const int MaxPacket = 1400, HeaderSize = 19;
        public CsStream[] Streams = new CsStream[0];
        public Action<string> Trace;
        public Action PictureLoss;           // the receiver asks for a key frame
        public volatile bool Dead;
        public DateTime LastRx = DateTime.UtcNow;
        public long RxPackets;
        public string LastAudioFb = "";
        public double OpenedAt;
        public readonly Dictionary<string, double> RtcpFirst = new Dictionary<string, double>();
        public readonly List<string> FrameDbg = new List<string>();
        public readonly Dictionary<string, int> RtcpSeen = new Dictionary<string, int>();
        public readonly Dictionary<string, string> RtcpSample = new Dictionary<string, string>();
        Socket sock;
        IPEndPoint dest;
        readonly Stopwatch clock = Stopwatch.StartNew();
        double ntpAtZero;
        static readonly int PaceN = int.TryParse(Environment.GetEnvironmentVariable("BF_PACEN"), out PaceNv) && PaceNv > 0 ? PaceNv : 8;
        static int PaceNv;
        static readonly double PaceSec = double.TryParse(Environment.GetEnvironmentVariable("BF_PACEMS"), out PaceMsv) && PaceMsv > 0 ? PaceMsv / 1000.0 : 0.00025;
        static double PaceMsv;
        Thread srThread, rxThread;
        static readonly Random rnd = new Random();
        static uint SharedBase; static bool SharedBaseSet;
        // adaptive-latency header extension (Chrome sends it on the first frames of each stream until the receiver acks): delay in ms, 0 = off
        public int PlayoutExtMs = Environment.GetEnvironmentVariable("BF_PDEXT") == "1" ? 200 : 0;

        public double Now { get { return clock.Elapsed.TotalSeconds; } }

        public static byte[] RandomBytes(int n) { var b = new byte[n]; using (var r = RandomNumberGenerator.Create()) r.GetBytes(b); return b; }

        public static CsStream NewStream(string name, int index, bool audio, int payloadType, int rate)
        {
            var s = new CsStream();
            s.Name = name; s.Index = index; s.PayloadType = payloadType; s.Rate = rate;
            lock (rnd) s.Ssrc = (uint)(audio ? rnd.Next(1, 50001) : rnd.Next(50001, 100001));
            s.Key = RandomBytes(16); s.Mask = RandomBytes(16);
            s.Ecb = CsCrypto.Ecb(s.Key);
            lock (rnd)
            {
                // RTP timestamp origin: 0 for both streams by default (a receiver that lines audio up with video by RTP time, not only by the
                // sender reports, then sees them aligned). BF_RTPBASE=rand: independent random origins; shared: one random origin for both.
                string bm = Environment.GetEnvironmentVariable("BF_RTPBASE");
                if (bm == "rand") s.RtpBase = (uint)rnd.Next();
                else if (bm == "shared") { if (!SharedBaseSet) { SharedBase = (uint)rnd.Next(); SharedBaseSet = true; } s.RtpBase = SharedBase; }
                else s.RtpBase = 0;
                s.Seq = (ushort)rnd.Next(0, 65536);
            }
            return s;
        }

        public void Open(string host, int port)
        {
            if (CastLink.LoopbackOnly && host != "127.0.0.1") throw new CastError("selftest: refusing to stream to " + host);
            dest = new IPEndPoint(IPAddress.Parse(host), port);
            sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            sock.Bind(new IPEndPoint(IPAddress.Any, 0));
            sock.SendBufferSize = 1 << 20; sock.ReceiveBufferSize = 1 << 20;
            try { sock.DontFragment = false; } catch { }
            try { sock.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.TypeOfService, 0xB8); } catch { }   // EF: Wi-Fi voice class, best effort
            // NTP time (seconds since 1900) at clock zero; only differences matter to the receiver
            ntpAtZero = (DateTime.UtcNow - new DateTime(1900, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
            LastRx = DateTime.UtcNow; OpenedAt = Now;
            rxThread = new Thread(RxLoop); rxThread.IsBackground = true; rxThread.Name = "cs-rx"; rxThread.Start();
            srThread = new Thread(SrLoop); srThread.IsBackground = true; srThread.Name = "cs-sr"; srThread.Start();
        }

        public void Close()
        {
            Dead = true;
            try { if (sock != null) sock.Close(); } catch { }
        }

        public uint RtpAt(CsStream s, double sec) { return unchecked(s.RtpBase + (uint)(long)(sec * s.Rate)); }

        void Raw(byte[] p) { try { sock.SendTo(p, dest); } catch { } }

        // one encoded frame: encrypt, cut into packets, send (a big frame is paced so it does not hit the Wi-Fi as one burst)
        public void SendFrame(CsStream s, byte[] data, int len, bool key, double captureSec)
        {
            lock (s.Lock)
            {
                uint fid = s.NextFrame++;
                uint refId = key || fid == 0 ? fid : fid - 1;
                uint ts = RtpAt(s, captureSec);
                if (s.Name == "audio") lock (FrameDbg) if (FrameDbg.Count < 3000) FrameDbg.Add(string.Format("fid {0} cap {1:0.000} now {2:0.000} len {3} ts {4}", fid, captureSec, Now, len, ts));
                byte[] enc = CsCrypto.Crypt(s.Ecb, s.Mask, fid, data, len);
                bool ext = PlayoutExtMs > 0 && !s.Acked;
                int maxPayload = MaxPacket - HeaderSize - (PlayoutExtMs > 0 ? 4 : 0);
                int n = Math.Max(1, (len + maxPayload - 1) / maxPayload);
                var pk = new byte[n][];
                for (int i = 0; i < n; i++)
                {
                    int off = i * maxPayload, c = Math.Min(maxPayload, len - off);
                    int xl = ext && i == 0 ? 4 : 0;
                    var p = new byte[HeaderSize + xl + Math.Max(0, c)];
                    p[0] = 0x80;
                    p[1] = (byte)((i == n - 1 ? 0x80 : 0) | s.PayloadType);
                    ushort sq = unchecked(s.Seq++);
                    p[2] = (byte)(sq >> 8); p[3] = (byte)sq;
                    p[4] = (byte)(ts >> 24); p[5] = (byte)(ts >> 16); p[6] = (byte)(ts >> 8); p[7] = (byte)ts;
                    p[8] = (byte)(s.Ssrc >> 24); p[9] = (byte)(s.Ssrc >> 16); p[10] = (byte)(s.Ssrc >> 8); p[11] = (byte)s.Ssrc;
                    p[12] = (byte)((key ? 0x80 : 0) | 0x40 | (xl > 0 ? 1 : 0));       // key frame, has a reference frame id, extension count
                    p[13] = (byte)fid;
                    p[14] = (byte)(i >> 8); p[15] = (byte)i;
                    p[16] = (byte)((n - 1) >> 8); p[17] = (byte)(n - 1);
                    p[18] = (byte)refId;
                    if (xl > 0) { p[19] = 0x04; p[20] = 0x02; p[21] = (byte)(PlayoutExtMs >> 8); p[22] = (byte)PlayoutExtMs; }   // type 1 << 10 | size 2, then the delay in ms
                    if (c > 0) System.Buffer.BlockCopy(enc, off, p, HeaderSize + xl, c);
                    pk[i] = p;
                }
                s.Sent[fid] = pk;
                while (s.Sent.Count > (s.Name == "video" ? 120 : 90)) { uint old = s.Sent.Keys.First(); s.Sent.Remove(old); }
                if (!s.Started) { s.FirstSent = Now; s.FirstCap = captureSec; }
                s.Started = true; s.Frames++;
                long t0 = Stopwatch.GetTimestamp();
                for (int i = 0; i < n; i++)
                {
                    Raw(pk[i]);
                    s.Packets++; s.Octets += pk[i].Length - HeaderSize - (ext && i == 0 ? 4 : 0);
                    if (n > 24 && i % PaceN == PaceN - 1)   // pacing: about 8 packets (11 kB) per 0.25 ms = 350 Mbit/s at most, spread large frames out
                    {
                        long until = t0 + (long)((i + 1) / PaceN * PaceSec * Stopwatch.Frequency);
                        while (Stopwatch.GetTimestamp() < until) Thread.SpinWait(50);
                    }
                }
            }
        }

        int srMs;
        void SrLoop()
        {
            while (!Dead)
            {
                int ms = int.TryParse(Environment.GetEnvironmentVariable("BF_SRMS"), out srMs) ? srMs : 500;
                Thread.Sleep(ms <= 0 ? 500 : ms);
                if (ms < 0) continue;
                try { SendReports(); } catch { }
            }
        }

        public void SendReports() { SendReports(false); }
        public void SendReports(bool early)
        {
            foreach (CsStream s in Streams)
            {
                if (s.Packets == 0 && !early && Environment.GetEnvironmentVariable("BF_SR0") != "1") continue;   // like libcast: a stream's first report follows its first frame
                double now = Now;
                var p = new byte[28];
                p[0] = 0x80; p[1] = 200; p[2] = 0; p[3] = 6;
                Put32(p, 4, s.Ssrc);
                double ntp = ntpAtZero + now + (UseShift ? NtpShift : 0);
                uint sec = (uint)Math.Floor(ntp);
                uint frac = (uint)((ntp - Math.Floor(ntp)) * 4294967296.0);
                Put32(p, 8, sec); Put32(p, 12, frac);
                Put32(p, 16, RtpAt(s, now));
                Put32(p, 20, (uint)s.Packets); Put32(p, 24, (uint)s.Octets);
                Raw(p);
            }
        }

        static void Put32(byte[] b, int o, uint v) { b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16); b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)v; }
        static uint Get32(byte[] b, int o) { return (uint)((b[o] << 24) | (b[o + 1] << 16) | (b[o + 2] << 8) | b[o + 3]); }

        void RxLoop()
        {
            var buf = new byte[2048];
            while (!Dead)
            {
                try
                {
                    EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                    int n = sock.ReceiveFrom(buf, ref from);
                    if (n < 8) continue;
                    if (!((IPEndPoint)from).Address.Equals(dest.Address)) continue;
                    LastRx = DateTime.UtcNow; RxPackets++;
                    HandleRtcp(buf, n);
                }
                catch (Exception) { if (Dead) return; Thread.Sleep(5); }
            }
        }

        CsStream ByRecv(uint ssrc) { foreach (CsStream s in Streams) if (s.RecvSsrc == ssrc) return s; return null; }
        CsStream BySender(uint ssrc) { foreach (CsStream s in Streams) if (s.Ssrc == ssrc) return s; return null; }

        public void HandleRtcp(byte[] b, int n)
        {
            int i = 0;
            while (i + 4 <= n)
            {
                int pt = b[i + 1], sub = b[i] & 0x1F, plen = ((b[i + 2] << 8) | b[i + 3]) * 4;
                if ((b[i] >> 6) != 2 || i + 4 + plen > n) return;
                int p = i + 4, end = p + plen;
                lock (RtcpSeen)
                {
                    string kk = pt + "/" + sub;
                    if (!RtcpFirst.ContainsKey(kk)) RtcpFirst[kk] = Now;
                    int c; RtcpSeen.TryGetValue(kk, out c); RtcpSeen[kk] = c + 1;
                    if (c < 2) { var hx = new StringBuilder(); for (int z = i; z < Math.Min(end, i + 64); z++) hx.Append(b[z].ToString("x2")); RtcpSample[kk + "#" + c] = hx.ToString(); }
                }
                if (pt == 206 && sub == 1 && plen >= 8)
                {
                    CsStream s = BySender(Get32(b, p + 4));
                    if (s != null) { s.Plis++; Action pl = PictureLoss; if (pl != null && s.Name == "video") pl(); }
                }
                else if (pt == 206 && sub == 15 && plen >= 16) Feedback(b, p, end);
                else if (pt == 204 && sub == 2 && plen >= 8 && Get32(b, p + 4) == 0x43415354) ReceiverLog(b, p, end);
                else if (pt == 207 && plen >= 16 && b[p + 4] == 4 && Environment.GetEnvironmentVariable("BF_NODLRR") != "1") ReplyDlrr(b, p);
                i = end;
            }
        }

        // the receiver's XR "receiver reference time" report: Chrome's sender answers it with a DLRR block so the receiver can measure the
        // round trip (and with it the clock offset it plays frames by)
        int dlrrSent;
        public readonly List<double> ClockOffs = new List<double>();
        public volatile bool UseShift = Environment.GetEnvironmentVariable("BF_SHIFT") == "1";
        double NtpShift;
        public bool HaveClock { get { lock (RtcpSeen) return ClockOffs.Count > 0; } }
        void ReplyDlrr(byte[] b, int p)
        {
            CsStream s = ByRecv(Get32(b, p));
            if (s == null) return;
            double tvNtp = Get32(b, p + 8) + Get32(b, p + 12) / 4294967296.0;
            double off = tvNtp - (ntpAtZero + Now);
            lock (RtcpSeen)
            {
                ClockOffs.Add(off); if (ClockOffs.Count > 400) ClockOffs.RemoveAt(0);
                if (ClockOffs.Count == 1) NtpShift = off; else NtpShift += 0.1 * (off - NtpShift);   // follow the TV's own clock (it can be seconds off)
            }
            uint lrr = (Get32(b, p + 8) << 16) | (Get32(b, p + 12) >> 16);
            var o = new byte[20];
            o[0] = 0x80; o[1] = 207; o[2] = 0; o[3] = 4;
            Put32(o, 4, s.Ssrc);
            o[8] = 5; o[9] = 0; o[10] = 0; o[11] = 3;
            Put32(o, 12, s.RecvSsrc);
            Put32(o, 16, lrr);
            // the delay since that report arrived: well under a millisecond, here (the receiver subtracts it); 1/65536 s units
            var o2 = new byte[24]; Array.Copy(o, o2, 20); Put32(o2, 20, 0); o2[3] = 5;
            Raw(o2);
            dlrrSent++;
        }

        void Feedback(byte[] b, int p, int end)
        {
            CsStream s = BySender(Get32(b, p + 4));
            if (s == null || Get32(b, p + 8) != 0x43415354) return;
            if (s.Name == "audio") { var hx = new StringBuilder(); for (int z = p - 4; z < Math.Min(end, p + 60); z++) hx.Append(b[z].ToString("x2")); LastAudioFb = hx.ToString(); }
            int ck = b[p + 12], loss = b[p + 13], delay = (b[p + 14] << 8) | b[p + 15];
            s.ReceiverDelay = delay;
            if (ck != 0xFF) s.Acked = true;
            uint maxSent = s.NextFrame == 0 ? 0 : s.NextFrame - 1;
            uint ckFull = maxSent - ((maxSent - (uint)ck) & 0xFF);
            s.Checkpoint = ckFull;
            int q = p + 16;
            for (int k = 0; k < loss && q + 4 <= end; k++, q += 4)
            {
                int fb = b[q], pid = (b[q + 1] << 8) | b[q + 2], bits = b[q + 3];
                uint d = (uint)((fb - (int)(ckFull & 0xFF)) & 0xFF);
                if (d == 0) d = 256;
                uint fid = ckFull + d;
                s.Nacks++;
                Retransmit(s, fid, pid);
                if (pid != 0xFFFF) for (int bit = 0; bit < 8; bit++) if ((bits & (1 << bit)) != 0) Retransmit(s, fid, pid + 1 + bit);
            }
            if (FbDbg != null)
            {
                var sb = new StringBuilder();
                sb.AppendFormat("{0:0.000} {1} sent={2} ck={3} loss={4} dly={5}", Now, s.Name, maxSent, ck, loss, delay);
                int q2 = p + 16;
                for (int k = 0; k < loss && q2 + 4 <= end; k++, q2 += 4) sb.AppendFormat(" [f{0} p{1:x} m{2:x2}]", b[q2], (b[q2 + 1] << 8) | b[q2 + 2], b[q2 + 3]);
                if (q2 + 6 <= end && Get32(b, q2) == 0x43535432) { sb.AppendFormat(" CST2 n={0} sz={1} bits=", b[q2 + 4], b[q2 + 5]); for (int z = 0; z < b[q2 + 5] && q2 + 6 + z < end; z++) sb.Append(b[q2 + 6 + z].ToString("x2")); }
                string full = sb.ToString(); lock (FbDbg) if (FbDbg.Count < 20000) FbDbg.Add(full + "	" + s.Name + " ck=" + ck + " loss=" + loss + (loss > 0 ? full.Substring(full.IndexOf("[")) : "") + (full.Contains("bits=") ? full.Substring(full.IndexOf("bits=")) : ""));
            }
        }
        public List<string> FbDbg;

        void Retransmit(CsStream s, uint fid, int pid)
        {
            byte[][] pk;
            lock (s.Lock) { if (!s.Sent.TryGetValue(fid, out pk)) return; }
            if (pid == 0xFFFF) { foreach (byte[] x in pk) { Raw(x); s.Retransmits++; } }
            else if (pid < pk.Length) { Raw(pk[pid]); s.Retransmits++; }
        }

        // the receiver's event log: per frame, how late the frame played against its ideal time (audio type 2, video 6, unified 12)
        void ReceiverLog(byte[] b, int p, int end)
        {
            CsStream s = ByRecv(Get32(b, p));
            if (s == null) return;
            int q = p + 8;
            while (q + 8 <= end)
            {
                uint data = Get32(b, q + 4);
                int events = 1 + (int)(data >> 24);
                q += 8;
                for (int e = 0; e < events && q + 4 <= end; e++, q += 4)
                {
                    int dv = (short)((b[q] << 8) | b[q + 1]);
                    int type = ((b[q + 2] << 8) | b[q + 3]) >> 12;
                    if (type == 2 || type == 6 || type == 12)
                    {
                        s.PlayN++; s.PlaySum += dv; if (dv > s.PlayMax) s.PlayMax = dv; if (dv < s.PlayMin) s.PlayMin = dv;
                        lock (s.PlayLog) { s.PlayLog.Add(dv); if (s.PlayLog.Count > 2000) s.PlayLog.RemoveAt(0); }
                    }
                }
            }
        }

        public string Stats()
        {
            var sb = new StringBuilder();
            lock (RtcpSeen) foreach (var kv in RtcpSeen) sb.Append("rtcp " + kv.Key + "=" + kv.Value + "(first +" + (RtcpFirst[kv.Key] - OpenedAt).ToString("0.00") + ") ");
            foreach (CsStream s in Streams)
                sb.Append(s.Name + ": first@" + s.FirstSent.ToString("0.00") + "/cap" + s.FirstCap.ToString("0.000") + " frames " + s.Frames + " packets " + s.Packets + " nacks " + s.Nacks + " resent " + s.Retransmits + " plis " + s.Plis
                    + " recvDelay " + s.ReceiverDelay + " ckpt " + s.Checkpoint + " playout n=" + s.PlayN + (s.PlayN > 0 ? " mean " + (s.PlaySum / s.PlayN).ToString("0.0") + " min " + s.PlayMin + " max " + s.PlayMax : "") + "; ");
            return sb.ToString();
        }
    }

    // What the widget does with this PC's screen / window / sound: ffmpeg encodes (hardware when there is one), this class stamps
    // every frame with the SAME clock and hands it to the CsSender.
    sealed class CsPipeline
    {
        public CsSender Out;
        public CsStream Video, Audio;
        public int Fps = 30;
        public double VideoLagSec = LagFor(30, "x264"), AudioLagSec = 0.035;    // how old a frame is when ffmpeg hands it over (see Stamp): the capture time = arrival - this
        public Action<string> Trace;
        public DateTime Spawned = DateTime.UtcNow;
        public volatile bool Ready;           // the receiver answered: frames may go out
        public bool NeedKey = true, AudioMode;
        static int EnvI(string n) { int v; return int.TryParse(Environment.GetEnvironmentVariable(n), out v) ? v : 0; }
        readonly int ADelay = EnvI("BF_ADELAY"), VDelay = EnvI("BF_VDELAY");
        public long VideoIn, AudioIn, Dropped;
        public readonly List<string> AudioDbg = new List<string>();
        public double VideoLagSeen, AudioLagSeen;
        public Process VideoProc, AudioProc;
        readonly List<string> err = new List<string>();
        Socket asock;
        Thread vthread, athread, vErr, aErr;
        volatile bool stop;
        public string LastError { get { lock (err) return string.Join(" | ", err.Skip(Math.Max(0, err.Count - 3)).ToArray()); } }
        public bool VideoAlive { get { return vRestarting || (VideoProc != null && !VideoProc.HasExited); } }
        volatile bool vRestarting; volatile int vGen;

        // Frames come out of ffmpeg at an exact rate (30 fps; 20 ms Opus packets) but reach us in bursts, so arrival times jitter by tens of
        // ms. The capture time of a frame is therefore NOT its arrival: it is `anchor + media time`, where the anchor is the smallest
        // (arrival - lag - media time) seen so far (the least-delayed frame shows the true pipeline delay), allowed to creep up slowly
        // so a clock that runs slightly differently is followed. Stamps come out evenly spaced, and both streams read the same clock.
        sealed class Clock
        {
            double anchor; bool have;
            public double Map(double media, double arrival, double lag)
            {
                double cand = arrival - lag - media;
                if (!have) { anchor = cand; have = true; }
                else anchor = Math.Min(anchor + 0.00005, cand);
                return anchor + media;
            }
        }
        // The arrival of a frame minus this is its capture time. A frame leaves ffmpeg when the NEXT one's access unit delimiter shows (one frame
        // period later) after about 27 ms of capture + encode (tools\lag_probe.py: x264 30 fps 43.5 ms floor, 60 fps 25.2 ms; Quick Sync about 5 ms more).
        public static double LagFor(int fps, string kind) { return 0.0267 + 1.0 / Math.Max(1, fps) + (kind != null && kind.StartsWith("qsv") ? 0.005 : 0); }
        Clock vClock = new Clock();
        readonly Clock aClock = new Clock();
        // lip-sync test sources (a flash and a beep generated at the same media time): both streams are stamped from ONE origin, so the stamps say
        // "simultaneous" and what the TV does with them can be judged by eye and ear
        public bool SyncStamps;
        public volatile int AudioOffsetMs;                 // live: CastSession.SetAudioOffset (the sound-sync buttons); added to the audio stamps
        // libopus delays its output by its look-ahead (312 samples = 6.5 ms) and the Cast OFFER has no way to tell the receiver to skip it, so the
        // receiver plays each Opus frame that much late: the audio stamps are moved earlier by it (measured with tools\lag_probe.py)
        public static double OpusPreSkipSec = 0.0065;
        double aPrevTs, aDur = 0.010; bool aPrevHave;
        public long AudioTrimDropped;                      // Opus frames left out so that a move of the sound earlier does not overlap the frame before
        // A change of the sound-sync offset moves the stamps of the NEXT frames: later opens a gap (silence) the size of the step, earlier would play
        // frames on top of each other. So a frame whose stamp starts well before the end of the one sent before it is left out (the step's worth of
        // audio, a few 10 ms frames), and everything after it is back-to-back again. Ordinary jitter (a few ms) is left alone.
        public bool AudioOverlaps(double ts)
        {
            if (!aPrevHave) return false;
            return ts < aPrevTs + aDur - 0.005;
        }
        public void AudioSent(double ts, double mediaStep)
        {
            if (mediaStep > 0.001 && mediaStep < 0.05 && mediaStep < aDur + 0.0005) aDur = mediaStep;
            aPrevTs = ts; aPrevHave = true;
        }
        double syncOrigin; bool syncHave;
        public double SyncSkew;
        readonly object syncLock = new object();
        double SyncTs(double media, double arrival)
        {
            lock (syncLock)
            {
                double cand = arrival - media;
                if (!syncHave) { syncOrigin = cand; syncHave = true; }
                else syncOrigin = Math.Min(syncOrigin + 0.00005, cand);
                if (cand - syncOrigin > SyncSkew) SyncSkew = cand - syncOrigin;
                return syncOrigin + media;
            }
        }
        long vFrames;
        uint aRtp0, aPrevRts; bool aHave; double aFirstTs;

        void Log(Process p, bool video)
        {
            var t = new Thread(delegate ()
            {
                try { string line; while ((line = p.StandardError.ReadLine()) != null) if (line.Trim().Length > 0) lock (err) { err.Add((video ? "v: " : "a: ") + line.Trim()); if (err.Count > 40) err.RemoveAt(0); } }
                catch { }
            });
            t.IsBackground = true; t.Start();
        }

        static Process Spawn(string ff, List<string> args, bool stdin)
        {
            var psi = new ProcessStartInfo(ff, string.Join(" ", args.Select(a => CastFfmpeg.Quote(a)).ToArray()));
            psi.UseShellExecute = false; psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true; psi.RedirectStandardError = true; psi.RedirectStandardInput = stdin;
            Process p = Process.Start(psi);
            CastJob.Assign(p);
            return p;
        }

        public void StartVideo(string ff, List<string> args)
        {
            Spawned = DateTime.UtcNow;
            Process p = Spawn(ff, args, false);
            VideoProc = p;
            Log(p, true);
            var ann = new CsAnnexB();
            int gen = ++vGen;   // a frame still on its way out of an older capture (restarted by RestartVideo) is not sent
            ann.OnFrame = delegate (byte[] f, int n, bool key) { if (gen == vGen) OnVideo(f, n, key); };
            vthread = new Thread(delegate ()
            {
                var b = new byte[65536];
                try { Stream o = p.StandardOutput.BaseStream; int n; while ((n = o.Read(b, 0, b.Length)) > 0) ann.Feed(b, n); } catch { }
            });
            vthread.IsBackground = true; vthread.Name = "cs-video"; vthread.Start();
        }

        // The captured window moved or was resized: the capture is started again on the new rectangle. The stream goes on (same SSRC, same
        // canvas size); the new capture starts its own frame count and clock like the first one did, and its first picture is a key frame.
        public long VideoRestarts;
        public void RestartVideo(string ff, List<string> args)
        {
            vRestarting = true;
            try
            {
                Process old = VideoProc;
                vGen++;
                if (old != null) { try { if (!old.HasExited) old.Kill(); } catch { } try { old.WaitForExit(1500); } catch { } }
                Thread ot = vthread;
                if (ot != null) { try { ot.Join(1000); } catch { } }
                vClock = new Clock(); vFrames = 0; NeedKey = true;
                StartVideo(ff, args);
                VideoRestarts++;
            }
            finally { vRestarting = false; }
        }

        void OnVideo(byte[] f, int n, bool key)
        {
            double arrival = Out.Now;
            VideoIn++;
            if (VideoIn == 1 && Trace != null) Trace("first picture from ffmpeg after " + (long)((DateTime.UtcNow - Spawned).TotalMilliseconds) + " ms, key=" + key + ", " + n + " bytes");
            double ts = vClock.Map(vFrames++ / (double)Fps, arrival, VideoLagSec);
            if (SyncStamps) ts = SyncTs(vFrames - 1 >= 0 ? (vFrames - 1) / (double)Fps : 0, arrival);
            VideoLagSeen = arrival - ts;
            if (!Ready) { NeedKey = true; return; }
            if (VDelay > 0 && Audio != null && (!Audio.Started || Out.Now - Audio.FirstSent < VDelay / 1000.0)) { NeedKey = true; return; }
            if (NeedKey) { if (!key) { Dropped++; return; } NeedKey = false; }
            if (Trace != null && Video.Frames < 3)
            {
                var sb = new StringBuilder();
                for (int i = 0; i + 3 < n; i++) if (f[i] == 0 && f[i + 1] == 0 && f[i + 2] == 1) { sb.Append((f[i + 3] & 0x1F) + " "); i += 3; }
                Trace("video frame " + Video.Frames + " key=" + key + " bytes=" + n + " NALs: " + sb + " head=" + CsCrypto.Hex(f.Take(40).ToArray()));
            }
            Out.SendFrame(Video, f, n, key, ts);
        }

        // audio: PCM goes to ffmpeg's stdin (or a lavfi test source is used), Opus packets come back as RTP on a loopback port
        public void StartAudio(string ff, Func<int, List<string>> args, Func<Stream, bool> feed)
        {
            asock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            asock.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            asock.ReceiveBufferSize = 1 << 20;
            int port = ((IPEndPoint)asock.LocalEndPoint).Port;
            List<string> a = args(port);
            Process p = Spawn(ff, a, feed != null);
            AudioProc = p;
            Log(p, false);
            if (feed != null) feed(p.StandardInput.BaseStream);
            athread = new Thread(delegate ()
            {
                var b = new byte[4096];
                while (!stop)
                {
                    try
                    {
                        int n = asock.Receive(b);
                        if (n < 13 || (b[0] >> 6) != 2) continue;
                        double arrival = Out.Now;
                        uint rts = (uint)((b[4] << 24) | (b[5] << 16) | (b[6] << 8) | b[7]);
                        if (!aHave) { aRtp0 = rts; aHave = true; }
                        AudioIn++;
                        double ts = aClock.Map((uint)(rts - aRtp0) / 48000.0, arrival, AudioLagSec);
                        if (Environment.GetEnvironmentVariable("BF_AEXACT") == "1") { double med = (uint)(rts - aRtp0) / 48000.0; if (!Audio.Started && Ready && (Video.Started || AudioMode || VDelay > 0)) aFirstTs = ts - med; if (aFirstTs != 0) ts = aFirstTs + med; }
                        if (SyncStamps) ts = SyncTs((uint)(rts - aRtp0) / 48000.0, arrival);
                        ts += (EnvI("BF_ASHIFT") + AudioOffsetMs) / 1000.0 - OpusPreSkipSec;
                        AudioLagSeen = arrival - ts;
                        lock (AudioDbg) if (AudioDbg.Count < 4000) AudioDbg.Add(string.Format("#{0} arr {1:0.000} ts {2:0.000} len {3} ready {4}", AudioIn, arrival, ts, n, Ready));
                        if (!Ready || (!Video.Started && !AudioMode && VDelay <= 0)) continue;
                        if (ADelay > 0 && (!Video.Started || Out.Now - Video.FirstSent < ADelay / 1000.0)) continue;   // both streams start together: the receiver stalls audio that runs ahead of the first picture
                        int hdr = 12 + (b[0] & 0x0F) * 4;
                        if ((b[0] & 0x10) != 0 && hdr + 4 <= n) hdr += 4 + 4 * ((b[hdr + 2] << 8) | b[hdr + 3]);
                        if (n <= hdr) continue;
                        double step = aHave && aPrevRts != rts ? (uint)(rts - aPrevRts) / 48000.0 : 0;
                        aPrevRts = rts;
                        if (AudioOverlaps(ts)) { AudioTrimDropped++; continue; }
                        AudioSent(ts, step);
                        var pl = new byte[n - hdr];
                        System.Buffer.BlockCopy(b, hdr, pl, 0, pl.Length);
                        Out.SendFrame(Audio, pl, pl.Length, true, ts);
                    }
                    catch { if (stop) return; Thread.Sleep(2); }
                }
            });
            athread.IsBackground = true; athread.Name = "cs-audio"; athread.Start();
        }

        public void Stop()
        {
            stop = true;
            try { if (asock != null) asock.Close(); } catch { }
            foreach (Process p in new[] { VideoProc, AudioProc })
            {
                if (p == null) continue;
                try { if (!p.HasExited) p.Kill(); } catch { }
                try { p.WaitForExit(1500); } catch { }
            }
        }
    }


    // ---------------------------------------------------------------- the encoders the mirroring engine can use, probed once
    //
    // "qsv-hw": the whole picture path on the GPU (desktop duplication -> Intel Quick Sync, no pixels cross to the CPU);
    // "nvenc" / "amf" / "qsv-sw": a hardware encoder fed from system memory; "x264": software, always there in the usual builds.
    static class CastMirrorEnc
    {
        static string cached;
        static string cachedFor;

        // The encoder of a screen / window cast: the first of nvenc, Quick Sync (all on the GPU), amf, Quick Sync (picture through RAM) that really
        // keeps the cast's frame rate on this PC in a 3 s probe of the real screen; else x264 on the CPU (1080p60 ultrafast: about 1.9 cores of 16
        // with the capture, measured). The answer is kept in cast-encoder.txt for 14 days, per ffmpeg and frame rate; the file also lists what
        // each candidate did.
        public static string Pick(string ff) { return Pick(ff, 30, 5000); }
        public static string Pick(string ff, int fps, int kbps)
        {
            lock (typeof(CastMirrorEnc))
            {
                string tag = fps > 30 ? "v2 hi" : "v2 lo";      // probed at 60 fps ("hi": good for 30 fps too) or at 30 fps only
                if (cached != null && (cachedFor == ff + tag || cachedFor == ff + "v2 hi")) return cached;
                string file = Path.Combine(Settings.Dir, "cast-encoder.txt");
                try
                {
                    if (File.Exists(file) && (DateTime.Now - File.GetLastWriteTime(file)).TotalDays < 14)
                    {
                        string[] l = File.ReadAllLines(file);
                        if (l.Length >= 3 && l[1] == ff && (l[2] == tag || l[2] == "v2 hi")) { cached = l[0]; cachedFor = ff + l[2]; return cached; }
                    }
                }
                catch { }
                string list = "";
                try { list = CastFfmpeg.RunCapture(ff, "-hide_banner -encoders", 15000); } catch { }
                string pick = "x264";
                var notes = new List<string>();
                foreach (string k in new[] { "nvenc", "qsv-hw", "amf", "qsv-sw" })
                {
                    string enc = k == "nvenc" ? "h264_nvenc" : k == "amf" ? "h264_amf" : "h264_qsv";
                    if (list.IndexOf(" " + enc + " ", StringComparison.Ordinal) < 0) { notes.Add(k + ": not in this ffmpeg"); continue; }
                    string why;
                    bool ok = Probe(ff, k, fps, kbps, out why);
                    notes.Add(k + ": " + (ok ? "ok, " : "no, ") + why);
                    if (ok) { pick = k; break; }
                }
                cached = pick; cachedFor = ff + tag;
                try
                {
                    var o = new List<string> { pick, ff, tag };
                    o.AddRange(notes);
                    File.WriteAllLines(file, o.ToArray());
                }
                catch { }
                return pick;
            }
        }

        // 3.5 s of the real screen through the chain into a null sink: it must start, and come out at (nearly) the cast's frame rate
        static bool Probe(string ff, string kind, int fps, int kbps, out string why)
        {
            why = "";
            try
            {
                int w, h;
                var t = new CastTarget(); t.ScreenW = 1920; t.ScreenH = 1080;   // a 16:9 screen: the chain without padding, the one that must work on the GPU
                List<string> a = CastFfmpeg.BuildMirrorVideo(t, kind, null, fps, kbps, fps, out w, out h);
                int i = a.IndexOf("-bsf:v");
                a.RemoveRange(i, a.Count - i);
                a.InsertRange(0, new[] { "-t", "3.5", "-stats" });
                int li = a.IndexOf("-loglevel"); a[li + 1] = "info";
                a.AddRange(new[] { "-f", "null", "-" });
                var sw = Stopwatch.StartNew();
                string o = CastFfmpeg.RunCapture(ff, string.Join(" ", a.Select(x => CastFfmpeg.Quote(x)).ToArray()), 15000);
                var all = Regex.Matches(o, @"frame=\s*(\d+)");
                int frames = all.Count > 0 ? int.Parse(all[all.Count - 1].Groups[1].Value) : 0;
                bool err = o.IndexOf("Error initializing", StringComparison.OrdinalIgnoreCase) >= 0 || o.IndexOf("Could not open encoder", StringComparison.OrdinalIgnoreCase) >= 0;
                why = frames + " frames of " + (int)(3.5 * fps) + " in " + sw.ElapsedMilliseconds + " ms" + (err ? ", the encoder did not start" : "");
                return !err && frames >= 3.5 * fps * 0.7;
            }
            catch (Exception e) { why = e.Message; return false; }
        }
    }

    // ---------------------------------------------------------------- one cast

    sealed class CastSession
    {
        public const string AppId = "CC1AD845";          // the Default Media Receiver
        public const string StreamPath = "/cast.mp4";
        public const int StartTimeoutMs = 12000;
        public static bool Demo;                          // --cast-demo: no network, no ffmpeg

        public readonly CastTv Tv;
        public CastTarget Target;
        public Action<CastSession, string, string> OnState;   // (session, "connecting" | "casting" | "stopped" | "error", message) on worker threads
        public string State = "idle", Message = "", Variant = "", Url = "";
        public bool WantAudio = true, AudioIncluded;
        public string Ffmpeg, TestVideo, TestAudio;       // the tests swap the capture for lavfi sources
        public bool ForceLoopback, AudioOnly, AudioApp;
        public bool MirrorKindForced;                     // a test with lavfi sources that still wants the mirroring engine
        public StreamHub Hub;
        public CastHttp Http;
        public Process Proc;
        public int Port;                                  // overrides the Tv's, for the tests
        public int LostLimitSeconds = 20;
        public int FetchWaitMs = 15000;                   // how long the TV may take to start pulling the stream once it says PLAYING
        public bool InJob;                                // ffmpeg is in the kill-on-close Job Object
        // --cast-test: every media status the TV sends, one line each. While LogPath is set the same lines also go to the cast log file.
        Action<string> userTrace;
        public Action<string> Trace { get { return LogPath != null || userTrace != null ? (Action<string>)TraceLine : null; } set { userTrace = value; } }
        void TraceLine(string s) { Log(s); Action<string> u = userTrace; if (u != null) u(s); }

        // the cast log: %LOCALAPPDATA%\BatteryFloat\cast-last.txt, written only while a cast is starting or running, overwritten by the next cast
        // (small: capped), so a failure can be read from disk afterwards. The widget sets LogPath; the tests leave it null.
        public static string LogPath;
        static readonly object logLock = new object();
        int logBytes; bool logOpen;
        public void Log(string line)
        {
            string path = LogPath;
            if (path == null || line == null) return;
            lock (logLock)
            {
                try
                {
                    string t = DateTime.Now.ToString("HH:mm:ss.fff") + " T+" + (long)(DateTime.UtcNow - startedAt).TotalMilliseconds + "  " + line.Replace("\r", " ").Replace("\n", " | ");
                    if (t.Length > 1200) t = t.Substring(0, 1200) + "...";
                    if (!logOpen) { Directory.CreateDirectory(Path.GetDirectoryName(path)); RotateLogs(path); File.WriteAllText(path, "Battery Float cast log " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + Environment.NewLine, new UTF8Encoding(true)); logOpen = true; }
                    if (logBytes > 300000) return;
                    logBytes += t.Length + 2;
                    File.AppendAllText(path, t + Environment.NewLine, new UTF8Encoding(false));
                }
                catch { }
            }
        }
        // the last five casts' logs: cast-last.txt is the newest, cast-last-1.txt the one before ... cast-last-4.txt the oldest kept
        public static void RotateLogs(string path)
        {
            try
            {
                string dir = Path.GetDirectoryName(path), stem = Path.GetFileNameWithoutExtension(path), ext = Path.GetExtension(path);
                Func<int, string> Old = delegate (int n) { return Path.Combine(dir, stem + "-" + n + ext); };
                for (int n = 4; n >= 1; n--)
                {
                    string from = n == 1 ? path : Old(n - 1), to = Old(n);
                    if (n == 4 && File.Exists(to)) File.Delete(to);
                    if (File.Exists(from)) { if (File.Exists(to)) File.Delete(to); File.Move(from, to); }
                }
            }
            catch { }
        }
        public static int AudioOffsetMs;                  // cast_audio_offset_ms
        public static int DefaultDelayMs = 200;           // cast_delay_ms
        public static bool MutePc = true;                 // cast_mute_pc: the PC goes silent while a screen / window cast carries its sound to the TV
        static CastSession Current;
        static CastSession()
        {
            // a cast never outlives the app, a crash included: the TV is told to quit its player and the PC's sound comes back
            AppDomain.CurrentDomain.ProcessExit += delegate { Emergency(); };
            AppDomain.CurrentDomain.UnhandledException += delegate { Emergency(); };
        }
        static void Emergency()
        {
            try { CastSession c = Current; if (c != null && c.Active) c.Stop(true); } catch { }
            try { CastMute.Off(); } catch { }
        }
        bool pcMuted, scopedAudio;
        public string AudioScope = "";                    // "screen", "app" (one process tree), "whole PC" (everything but this widget): what the cast's sound is
        LoopbackAudio audioProbe; bool audioWatching;

        // A window cast takes the sound of the app's process tree. When that tree stays silent for 3 s while the rest of the PC is playing, the
        // app's sound comes from a process outside its tree: the cast moves to the whole PC's sound (the widget's own excluded) instead of silence.
        // The second capture that listens for this runs only until the app's own capture has heard something, 60 s at most.
        void StartAudioWatch()
        {
            if (AudioScope != "app" || audio == null || Demo || audioWatching) return;
            audioWatching = true;
            var t = new Thread(delegate ()
            {
                var probe = new LoopbackAudio();
                try
                {
                    probe.ProcessId = Process.GetCurrentProcess().Id; probe.Exclude = true;
                    audioProbe = probe;
                    if (!probe.Start(Stream.Null)) { Log("AUDIO watch: no second capture (" + probe.Error + ")"); return; }
                    var sw = Stopwatch.StartNew();
                    while (!stopping.WaitOne(400) && sw.Elapsed.TotalSeconds < 60)
                    {
                        LoopbackAudio a = audio;
                        if (a == null) return;
                        if (a.NonSilentFrames > 0) { Log("AUDIO the app's capture hears sound (" + a.NonSilentFrames + " frames)"); return; }
                        if (AudioTarget.SwitchToWholePc(sw.Elapsed.TotalSeconds, a.NonSilentFrames, probe.Peak))
                        {
                            Log("AUDIO the app's process tree is silent but the PC plays (peak " + probe.Peak.ToString("0.0000", CultureInfo.InvariantCulture) + "): switching to the sound of the whole PC");
                            AudioScope = "whole PC";
                            a.Retarget(Process.GetCurrentProcess().Id, true);
                            Set("casting", Message);
                            return;
                        }
                    }
                    if (!stopping.WaitOne(0)) Log("AUDIO watch ended: the app's capture heard nothing and neither did the PC");
                }
                catch (Exception ex) { Log("AUDIO watch: " + ex.Message); }
                finally { try { probe.Stop(); } catch { } audioProbe = null; }
            });
            t.IsBackground = true; t.Name = "cast-audio-watch"; t.Start();
        }
        // the PC's sound for the cast: a screen cast takes everything but this app's own, a window cast only that app's process tree
        // (Windows' per-process loopback keeps delivering while the PC is muted, which the device-wide loopback does not). Older Windows
        // or a failure: the device-wide loopback, and the PC is left unmuted.
        LoopbackAudio OpenLoopback()
        {
            if (MutePc && !CastLink.LoopbackOnly && Target.File == null && !AudioOnly && (Target.Screen || Target.Hwnd != IntPtr.Zero))
            {
                var sc = new LoopbackAudio();
                if (Target.Screen) { sc.ProcessId = Process.GetCurrentProcess().Id; sc.Exclude = true; AudioScope = "screen"; }
                else
                {
                    string how; List<int> fam;
                    int wpid = CastWin.PidOf(Target.Hwnd), core = CastWin.CoreWindowPid(Target.Hwnd);
                    int root = 0;
                    try { root = AudioTarget.Resolve(wpid, core, ProcTable.Snapshot(), out how, out fam); } catch (Exception ex) { how = "resolve failed: " + ex.Message; }
                    Log("AUDIO target window '" + Target.Label + "' owner pid " + wpid + " (" + CastWin.ExeOf(wpid) + "), core window pid " + core + ": " + how + " => capture " + (root > 0 ? "pid " + root + " and its children" : "the whole PC"));
                    if (root > 0) { sc.ProcessId = root; AudioScope = "app"; }
                    else { sc.ProcessId = Process.GetCurrentProcess().Id; sc.Exclude = true; AudioScope = "whole PC"; }
                }
                if (sc.ProcessId > 0 && sc.Probe()) { scopedAudio = true; Log("AUDIO per-process loopback (" + (sc.Exclude ? "everything but this app" : "pid " + sc.ProcessId) + ")"); return sc; }
                Log("AUDIO per-process loopback unavailable (" + sc.Error + "): the PC's whole sound, the PC stays unmuted");
            }
            var la = new LoopbackAudio();
            if (la.Probe()) return la;
            Log("AUDIO no loopback: " + la.Error);
            return null;
        }
        public static string Engine = "auto";             // "auto": Chrome's mirroring when Chrome is installed, else the stream; "stream": always the stream
        public string ChromeExe, ChromeSource, ChromeProfile, EngineUsed = "", Note = "";   // the tests / --cast-test can pin Chrome and the window it picks
        public int ChromeWaitMs = 10000;                  // how long one Chrome start may take to list the TV
        ChromeMirror chrome;
        public const string MirrorAppId = "0F5096E8";     // Chrome Mirroring: the receiver app Chrome's Cast to the screen uses
        public const string NsWebrtc = "urn:x-cast:com.google.cast.webrtc";
        string launchApp = AppId;
        public int TargetDelayMs = DefaultDelayMs;                   // the receiver plays every frame this long after it was captured: the delay, and the buffer that keeps it steady
        // how closely the mirroring offer imitates Chrome's own (captured from its log): 0 = our first version, 1 = + the app launch Chrome sends and GET_CAPABILITIES,
        // 2 = + Chrome's offer fields (h264 profile string, frame rate, bit rate, target delay 200), 3 = + Chrome's audio (10 ms Opus VBR) and video level 4.0 / 5 Mbit
        public static int ChromeLike = EnvInt("BF_CL", 3);
        // Picture quality of a screen / window cast (the mirroring engine). The TV's own answer says its display is 1920x1080 at 60 Hz.
        //   quality  = 1080p60, 8 Mbit/s, H.264 Main level 4.2     balanced = 1080p30, 8 Mbit/s     safe = 1080p30, 5 Mbit/s, level 4.0 (what it was before)
        // cast_fps / cast_kbps override the preset's numbers; a cast that the TV refuses, or that this PC / the Wi-Fi cannot keep up, steps down one tier by itself.
        public static string QualityPreset = "quality";
        public static int FpsOverride, KbpsOverride;
        public static string EncoderPref = "auto";
        public static readonly string[] Tiers = { "quality", "balanced", "safe" };
        public static void PresetOf(string preset, out int fps, out int kbps)
        {
            if (preset == "safe") { fps = 30; kbps = 5000; }
            else if (preset == "balanced") { fps = 30; kbps = 8000; }
            else { fps = 60; kbps = 8000; }
        }
        public static void ApplyQuality(Settings c) { QualityPreset = c.CastQuality; FpsOverride = c.CastFps; KbpsOverride = c.CastKbps; EncoderPref = c.CastEncoder; CastFile.TryHevc = c.CastHevc || Environment.GetEnvironmentVariable("BF_HEVC") == "1"; }
        public string Tier = QualityPreset;                // the tier this cast runs at now (it can step down)
        public int MirrorKbps, MirrorFps, MirrorGop;
        void InitQuality()
        {
            int f, k; PresetOf(Tier, out f, out k);
            MirrorFps = EnvInt("BF_FPS", Tier == QualityPreset && FpsOverride > 0 ? FpsOverride : f);
            MirrorKbps = EnvInt("BF_KBPS", Tier == QualityPreset && KbpsOverride > 0 ? KbpsOverride : k);
            MirrorGop = EnvInt("BF_GOP", MirrorFps);
            if (EncoderPref != "auto" && MirrorEncoder == null) MirrorEncoder = EncoderPref;
        }
        static int EnvInt(string n, int d) { int v; return int.TryParse(Environment.GetEnvironmentVariable(n), out v) && v > 0 ? v : d; }
        public string MirrorEncoder, MirrorKind = "";     // the tests pin an encoder kind; MirrorKind is the one used
        public CsPipeline Pipe;
        public CsSender Snd;
        public long FirstFrameMs;                         // from Start() to the first frame sent to the TV
        public bool SyncStamps;                           // --cast-test mirror-sync: one stamp origin for both streams (see CsPipeline.SyncStamps)
        public string MirrorTestAudio;                    // --cast-test: a lavfi tone instead of the PC's sound
        readonly ManualResetEvent answered = new ManualResetEvent(false);
        string answerJson;

        LoopbackAudio audio;
        CastLink link;
        readonly List<string> errTail = new List<string>();
        readonly object lk = new object();
        readonly ManualResetEvent stopping = new ManualResetEvent(false);
        readonly ManualResetEvent launched = new ManualResetEvent(false);
        readonly ManualResetEvent mediaOk = new ManualResetEvent(false);
        string transportId, sessionId, failText;
        bool tornDown, finalSet, appSeen, played, mediaPlayed, loadSent;
        Thread thread;

        public CastSession(CastTv tv, CastTarget target) { Tv = tv; Target = target; InitQuality(); }

        public bool Active { get { return State == "connecting" || State == "casting"; } }
        public string ErrorTail { get { lock (errTail) return string.Join(" | ", errTail.Skip(Math.Max(0, errTail.Count - 2)).ToArray()); } }

        void Set(string state, string message)
        {
            lock (lk)
            {
                if (state == "stopped" || state == "error") { if (finalSet) return; finalSet = true; }
                State = state; Message = message;
            }
            Log("STATE " + state + "  " + message);
            if (state == "casting") { StartMediaPoll(); StartAudioWatch(); }
            if (state == "casting" && scopedAudio && AudioIncluded && !pcMuted) { pcMuted = CastMute.On(); Log("PC " + (pcMuted ? "muted for the cast (kept muted while it runs; restored when it ends)" : "left as it was"));
                if (pcMuted) CastMute.StartGuard(delegate (float d) { ForeignVolume(d); }); }
            Action<CastSession, string, string> cb = OnState;
            if (cb != null) try { cb(this, state, message); } catch { }
        }

        DateTime startedAt = DateTime.UtcNow;

        public CastSession Start()
        {
            startedAt = DateTime.UtcNow;
            Current = this;
            Log("START " + Tv.Name + " " + Tv.Host + ":" + (Port > 0 ? Port : Tv.Port) + " model=" + Tv.Model + "  target=" + (Target.File != null ? "file " + Target.File : Target.Screen ? "screen " + Target.ScreenW + "x" + Target.ScreenH : "window " + Target.Label + " " + Target.W + "x" + Target.H + " at " + Target.X + "," + Target.Y + " mon " + Target.Monitor)
                + "  engine=" + Engine + " delay=" + TargetDelayMs + "ms audio=" + WantAudio + " pid=" + Process.GetCurrentProcess().Id + " exe=" + Application.ExecutablePath + " ffmpeg=" + (Ffmpeg ?? CastFfmpeg.Find()) + " os=" + Environment.OSVersion.Version);
            thread = new Thread(Run);
            thread.IsBackground = true;
            thread.Name = "cast-session";
            thread.Start();
            return this;
        }

        sealed class Cancelled : Exception { }
        void Check() { if (stopping.WaitOne(0)) throw new Cancelled(); }

        void Run()
        {
            try
            {
                Set("connecting", "Connecting to " + Tv.Name + "...");
                if (Demo) { DemoRun(); return; }
                if (Target.File != null) { RunFile(); return; }
                if (TestVideo == null || MirrorKindForced)
                {
                    if (Engine == "chrome") { if (RunChrome()) return; Log("ENGINE chrome gave up: " + Note); }
                    else if (Engine != "stream")
                    {
                        bool mok = RunMirror();
                        while (!mok && TierDown()) mok = RunMirror();
                        if (mok) return;
                        Log("ENGINE mirror gave up: " + Note + " -> next engine");
                        if (CastFfmpeg.Find() == null && Engine == "auto" && RunChrome()) return;
                    }
                }
                EngineUsed = "stream";
                string ff = Ffmpeg ?? CastFfmpeg.Find();
                if (ff == null) throw new CastError("Cast needs ffmpeg: winget install Gyan.FFmpeg");
                string enc = TestVideo != null ? "libx264" : CastFfmpeg.PickEncoder(ff);
                Check();
                string ip = CastNet.LanIpFor(Tv.Host);
                Hub = new StreamHub();
                Http = CastHttp.Start(Hub, IPAddress.Parse(ip), Tv.Host);
                Url = "http://" + ip + ":" + Http.Port + StreamPath;
                Check();

                var opts = new FfOpts();
                opts.Encoder = enc; opts.TestVideo = TestVideo; opts.TestAudio = TestAudio;
                if (TestAudio != null) AudioIncluded = true;
                else if (WantAudio && TestVideo == null)
                {
                    var la = OpenLoopback();
                    if (la != null) { opts.AudioRate = la.Rate; opts.AudioCh = la.Channels; opts.AudioFloat = la.Float; audio = la; }
                    // else: video only (the reason is in la.Error)
                }
                Check();
                StartCapture(ff, opts);
                Check();

                link = new CastLink();
                link.OnMessage = HandleMsg;
                link.OnClosed = LinkClosed;
                link.Connect(Tv.Host, Port > 0 ? Port : Tv.Port, 8000);
                Check();
                link.Send("receiver-0", CastLink.NsConn, "{\"type\":\"CONNECT\"}");
                link.Send("receiver-0", CastLink.NsRecv, "{\"type\":\"LAUNCH\",\"appId\":\"" + AppId + "\",\"requestId\":" + link.NextId() + "}");
                if (!WaitFor(launched, 25000)) throw new CastError(failText ?? "The TV didn't start its player.");
                Check();
                link.Send(transportId, CastLink.NsConn, "{\"type\":\"CONNECT\"}");
                played = true;
                link.Send(transportId, CastLink.NsMedia, LoadJson());
                loadSent = true;
                if (!WaitFor(mediaOk, 25000)) throw new CastError(failText ?? ("The TV didn't start the stream." + FirewallHint()));
                // the TV says it plays, but it has to PULL the stream from this PC: until it has, a firewall may be eating its connection
                var fw = Stopwatch.StartNew();
                while (Http.Gets == 0 && fw.ElapsedMilliseconds < FetchWaitMs) { Check(); stopping.WaitOne(100); }
                if (Http.Gets == 0) throw new CastError("The TV couldn't reach this PC." + FirewallHint());
                Check();
                Set("casting", "Casting to " + Tv.Name);
                Watch();
            }
            catch (Cancelled) { }
            catch (Exception ex)
            {
                if (!stopping.WaitOne(0)) Fail(ex is CastError ? ex.Message : ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                if (stopping.WaitOne(0)) { Teardown(); Set("stopped", "Cast stopped."); }
            }
        }

        // ---- Chrome's mirroring: the screen or one window, through a dedicated Chrome (see ChromeMirror). false = not possible here,
        // the caller carries on with the ffmpeg stream
        bool RunChrome()
        {
            string exe = ChromeExe ?? ChromeMirror.Find();
            string src = ChromeSource ?? (Target.Screen ? (System.Windows.Forms.Screen.AllScreens.Length > 1 ? "Screen 1" : "Entire screen") : Target.Title);
            if (exe == null || string.IsNullOrEmpty(src)) { Note = exe == null ? "Chrome is not installed" : "the window has no title"; return false; }
            var cm = new ChromeMirror();
            try
            {
                // Chrome's own discovery finds this TV within ~6 s on about half of its starts and not at all on the others (the speakers always show):
                // a fresh Chrome is the cure, so up to three tries, then the stream
                for (int attempt = 1; ; attempt++)
                {
                    Set("connecting", attempt == 1 ? "Starting Chrome's Cast..." : "Starting Chrome's Cast (try " + attempt + ")...");
                    cm = new ChromeMirror();
                    chrome = cm;
                    cm.Launch(exe, ChromeProfile ?? Path.Combine(Settings.Dir, "cast-chrome"), src, Tv.Name);
                    Check();
                    if (cm.WaitForSink(attempt < 3 ? ChromeWaitMs : ChromeWaitMs + 4000, delegate { return stopping.WaitOne(0); })) break;
                    Check();
                    string saw = string.Join(", ", cm.Sinks.ToArray());
                    cm.Stop();
                    chrome = null;
                    if (attempt >= 3) throw new CastFallback("Chrome did not find " + Tv.Name + " in 3 tries (it saw: " + saw + ")");
                }
                Check();
                Set("connecting", "Connecting to " + Tv.Name + "...");
                cm.StartMirroring();
                if (!cm.WaitForSession(20000, delegate { return stopping.WaitOne(0); })) { Check(); throw new CastFallback("Chrome did not start casting. " + cm.LastIssue); }
                Check();
                EngineUsed = "chrome";
                cm.HideWindow();
                Set("casting", "Casting to " + Tv.Name);
                int idle = 0;
                while (!stopping.WaitOne(500))
                {
                    if (!cm.Alive) { Fail("Chrome's cast stopped (Chrome closed)."); return true; }
                    idle = cm.Session == null ? idle + 1 : 0;
                    if (idle >= 4) { End("The TV left the cast."); return true; }
                }
                return true;
            }
            catch (CastFallback ex)
            {
                Note = ex.Message;
                try { cm.Stop(); } catch { }
                chrome = null;
                Set("connecting", "Connecting to " + Tv.Name + "...");
                return false;
            }
        }

        // ---- Cast Streaming: the protocol Chrome's mirroring speaks, sent by this widget itself (no Chrome). false = this TV / PC
        // cannot do it, the caller carries on with the next engine
        // The TV refused the offer / the capture would not run at this quality: the same cast again one step lower (a hardware encoder that does
        // not work -> x264; 1080p60 8 Mbit/s -> 1080p30 8 Mbit/s -> 1080p30 5 Mbit/s), because a cast that starts at lower quality beats none.
        // Only for those failures: a TV without the mirroring app or one that is off gets the usual next engine at once.
        bool TierDown()
        {
            string n = Note ?? "";
            bool quality = n.Contains("refused the mirroring offer") || n.Contains("did not answer the mirroring offer") || n.Contains("capture stopped") || n.Contains("no picture");
            if (!quality || stopping.WaitOne(0) || TestVideo != null && !MirrorKindForced) return false;
            if (MirrorKind != "x264" && MirrorKind != "" && (MirrorEncoder == null || MirrorEncoder != "x264") && (n.Contains("capture") || n.Contains("no picture")))
            {
                Log("QUALITY the " + MirrorKind + " encoder failed (" + n + "): again with x264");
                MirrorEncoder = "x264"; return true;
            }
            int i = Array.IndexOf(Tiers, Tier);
            if (i < 0 || i >= Tiers.Length - 1) return false;
            string from = Tier + " " + MirrorFps + " fps " + MirrorKbps + " kbps";
            if (qualityFrom == null) qualityFrom = MirrorFps + " fps " + (MirrorKbps / 1000) + " Mbit/s";
            Tier = Tiers[i + 1];
            int f, k; PresetOf(Tier, out f, out k);
            MirrorFps = Math.Min(MirrorFps, f); MirrorKbps = k; MirrorGop = MirrorFps;
            Log("QUALITY step down after \"" + n + "\": " + from + " -> " + Tier + " " + MirrorFps + " fps " + MirrorKbps + " kbps");
            QualityNote = "the TV did not take " + qualityFrom + ": " + MirrorFps + " fps, " + (MirrorKbps / 1000) + " Mbit/s";
            return true;
        }

        public string QualityNote = ""; string qualityFrom;
        public double StepDownBelow = 0.80;            // live: below this share of the frame rate coming out of the encoder (two 3 s looks in a row) -> 30 fps
        public bool SteppedDown;
        long qIn, qPk, qRt; double qT = -1; int qBad;
        public double VideoFpsNow;                     // frames per second that came out of the encoder in the last 3 s
        // every 3 s: how many frames the encoder really delivered, and how much of what was sent the TV had to ask for again
        string QualityWatch(string ff, string kind, CsPipeline pipe, int W, int H)
        {
            double now = Environment.TickCount / 1000.0;
            if (qT < 0) { qT = now; qIn = pipe.VideoIn; qPk = pipe.Video.Packets; qRt = pipe.Video.Retransmits; return null; }
            if (now - qT < 3) return null;
            double dt = now - qT;
            long dIn = pipe.VideoIn - qIn, dPk = pipe.Video.Packets - qPk, dRt = pipe.Video.Retransmits - qRt;
            qT = now; qIn = pipe.VideoIn; qPk = pipe.Video.Packets; qRt = pipe.Video.Retransmits;
            VideoFpsNow = dIn / dt;
            if (MirrorFps <= 30 || SteppedDown || (DateTime.UtcNow - startedAt).TotalSeconds < 6) { qBad = 0; return null; }
            bool slow = VideoFpsNow < MirrorFps * StepDownBelow;
            bool lossy = dPk >= 300 && dRt * 8 > dPk;          // more than 12 % of the packets asked for again: the Wi-Fi cannot carry it
            qBad = slow || lossy ? qBad + 1 : 0;
            if (qBad < 2) return null;
            qBad = 0; SteppedDown = true;
            string why = slow ? "this PC delivered only " + VideoFpsNow.ToString("0") + " fps from the encoder" : "the TV asked for " + (100 * dRt / Math.Max(1, dPk)) + " % of the packets again";
            string from = MirrorFps + " fps " + MirrorKbps + " kbps";
            MirrorFps = 30; MirrorKbps = Math.Min(MirrorKbps, 8000); MirrorGop = 30; Tier = "balanced";
            pipe.Fps = 30; pipe.VideoLagSec = CsPipeline.LagFor(30, kind);
            int w2, h2;
            List<string> va = CastFfmpeg.BuildMirrorVideo(Target, kind, TestVideo, MirrorFps, MirrorKbps, MirrorGop, out w2, out h2);
            Log("QUALITY step down live: " + why + "; " + from + " -> 30 fps " + MirrorKbps + " kbps");
            QualityNote = "30 fps: " + why;
            pipe.RestartVideo(ff, va);
            Action<CastSession, string, string> cb = OnState;
            Message = "Casting to " + Tv.Name + " (30 fps: " + why + ")";
            if (cb != null) try { cb(this, "casting", Message); } catch { }
            return null;
        }

        // A window cast follows its window: it is looked at twice a second, and when it has moved or been resized (and stayed so for a moment,
        // so a drag is not chased) the capture is restarted on the new rectangle, into the same 1920x1080 canvas. Closed: the cast ends.
        // Minimized, or entirely off screen: the last picture stays. Returns the reason to stop the cast, or null.
        public Func<CastTarget> FollowProbe;     // the selftest replaces it
        public int FollowEveryMs = 500, FollowRestarts;
        CastTarget followSeen; DateTime followLast = DateTime.MinValue;
        string FollowWindow(string ff, string kind, CsPipeline pipe, int W, int H)
        {
            CastTarget t = Target;
            if (t == null || t.Screen || t.File != null || t.Hwnd == IntPtr.Zero || !t.HasRect) return null;
            if (FollowProbe == null && TestVideo != null) return null;
            if (FollowProbe == null)
            {
                if (!CastWin.Alive(t.Hwnd)) return "The captured window closed.";
                if (CastWin.Minimized(t.Hwnd)) return null;
            }
            CastTarget n;
            try { n = FollowProbe != null ? FollowProbe() : CastWin.Refresh(t); } catch { return null; }
            if (n == null) return "The captured window closed.";
            if (!n.HasRect) return null;
            if (CastWin.SameArea(t, n, 1)) { followSeen = null; return null; }
            if (followSeen == null || !CastWin.SameArea(followSeen, n, 2)) { followSeen = n; return null; }   // wait until it has stopped moving
            if ((DateTime.UtcNow - followLast).TotalMilliseconds < 1500) return null;
            followSeen = null; followLast = DateTime.UtcNow;
            int w2, h2;
            List<string> va = CastFfmpeg.BuildMirrorVideo(n, kind, TestVideo, MirrorFps, MirrorKbps, MirrorGop, out w2, out h2);
            if (w2 != W || h2 != H) { Log("FOLLOW: the new size would change the stream (" + w2 + "x" + h2 + " instead of " + W + "x" + H + "); kept as it was"); return null; }
            Log("FOLLOW window " + t.W + "x" + t.H + " at " + t.X + "," + t.Y + " mon " + t.Monitor + " -> " + n.W + "x" + n.H + " at " + n.X + "," + n.Y + " mon " + n.Monitor);
            pipe.RestartVideo(ff, va);
            FollowRestarts++;
            Target = n;
            return null;
        }

        bool RunMirror()
        {
            string ff = Ffmpeg ?? CastFfmpeg.Find();
            if (ff == null) { Note = "ffmpeg is not installed"; return false; }
            bool test = TestVideo != null;
            Pipe = null; Snd = null;
            answered.Reset(); answerJson = null; launched.Reset();   // a second go (one tier lower) must not see the first one's answer
            try
            {
                string kind = MirrorEncoder ?? (test ? "x264" : CastMirrorEnc.Pick(ff, MirrorFps, MirrorKbps));
                MirrorKind = kind;
                launchApp = AudioOnly && AudioApp ? "85CDB22F" : MirrorAppId;
                link = new CastLink();
                link.OnMessage = HandleMsg;
                link.OnClosed = LinkClosed;
                Action<string> T = delegate (string what) { if (Trace != null) Trace("T+" + (long)(DateTime.UtcNow - startedAt).TotalMilliseconds + " ms " + what); };
                link.Connect(Tv.Host, Port > 0 ? Port : Tv.Port, 8000);
                T("link up");
                Check();
                link.Send("receiver-0", CastLink.NsConn, "{\"type\":\"CONNECT\"}");
                link.Send("receiver-0", CastLink.NsRecv, "{\"type\":\"LAUNCH\",\"appId\":\"" + launchApp + "\"," + (ChromeLike >= 1 ? "\"language\":\"en-US\",\"supportedAppTypes\":[\"WEB\"]," : "") + "\"requestId\":" + link.NextId() + "}");
                // while the TV starts its app (about a second) the capture starts too: ffmpeg needs half a second of its own
                int W, H;
                List<string> vargs = CastFfmpeg.BuildMirrorVideo(Target, kind, TestVideo, MirrorFps, MirrorKbps, MirrorGop, out W, out H);
                LoopbackAudio la = null;
                if ((!test || ForceLoopback) && WantAudio && MirrorTestAudio == null) { la = OpenLoopback(); }
                bool withAudio = la != null || MirrorTestAudio != null;
                var snd = new CsSender(); Snd = snd;
                snd.Trace = Trace;
                if (Environment.GetEnvironmentVariable("BF_FBDBG") == "1") snd.FbDbg = new List<string>();
                var pipe = new CsPipeline(); Pipe = pipe;
                pipe.Out = snd; pipe.Trace = Trace; pipe.Fps = MirrorFps; pipe.VideoLagSec = CsPipeline.LagFor(MirrorFps, kind); pipe.AudioMode = AudioOnly; pipe.SyncStamps = SyncStamps; pipe.AudioOffsetMs = AudioOffsetMs;
                CsStream audioS = withAudio ? CsSender.NewStream("audio", Environment.GetEnvironmentVariable("BF_SWAPIDX") == "1" ? 1 : 0, true, 127, 48000) : null;
                CsStream videoS = CsSender.NewStream("video", withAudio ? (Environment.GetEnvironmentVariable("BF_SWAPIDX") == "1" ? 0 : 1) : 0, false, 96, 90000);
                pipe.Video = videoS; pipe.Audio = audioS;
                snd.Streams = AudioOnly ? new[] { audioS } : withAudio ? new[] { audioS, videoS } : new[] { videoS };
                Log("VIDEO ffmpeg kind=" + kind + " quality=" + Tier + " " + MirrorFps + " fps " + MirrorKbps + " kbps out=" + W + "x" + H + " args: " + string.Join(" ", vargs.ToArray()) + "   audio=" + (withAudio ? (la != null ? "loopback " + la.Rate + " Hz " + la.Channels + " ch" : "test source") : "none"));
                if (!AudioOnly) pipe.StartVideo(ff, vargs);
                if (withAudio)
                {
                    LoopbackAudio laf = la;
                    pipe.StartAudio(ff, delegate (int port) { return CastFfmpeg.BuildMirrorAudio(laf != null ? laf.Rate : 48000, laf != null ? laf.Channels : 2, laf == null || laf.Float, MirrorTestAudio, port); },
                        la == null ? null : (Func<Stream, bool>)delegate (Stream st) { audio = laf; AudioIncluded = laf.Start(st); if (laf.LatencyInfo.Length > 0) Log("AUDIO capture " + laf.LatencyInfo); return AudioIncluded; });
                    if (la == null) AudioIncluded = true;
                }
                Check();
                T("ffmpeg started");
                if (!WaitFor(launched, 25000)) throw new CastFallback(failText ?? "The TV didn't start its mirroring app.");
                T("app launched");
                Check();
                link.Send(transportId, CastLink.NsConn, "{\"type\":\"CONNECT\"}");
                played = true;
                string offer = OfferJson(audioS, videoS, W, H);
                if (Trace != null) Trace("SENT " + offer);
                offerAt = DateTime.UtcNow;
                link.Send(transportId, NsWebrtc, offer);
                var aw = Stopwatch.StartNew();
                while (!answered.WaitOne(100)) { Check(); if (failText != null) throw new CastFallback(failText); if (aw.ElapsedMilliseconds > 8000) throw new CastFallback("The TV did not answer the mirroring offer."); }
                T("answered");
                if (ChromeLike >= 1) try { link.Send(transportId, NsWebrtc, "{\"seqNum\":2,\"type\":\"GET_CAPABILITIES\"}"); } catch { }
                Dictionary<string, object> ad = J(answerJson);
                if (S(ad, "result") != "ok") throw new CastFallback("The TV refused the mirroring offer: " + answerJson);
                var ans = ad["answer"] as Dictionary<string, object>;
                int udp = int.Parse(S(ans, "udpPort"));
                var idx = ((System.Collections.IEnumerable)ans["sendIndexes"]).Cast<object>().Select(x => int.Parse(x.ToString())).ToList();
                var ssrcs = ((System.Collections.IEnumerable)ans["ssrcs"]).Cast<object>().Select(x => uint.Parse(x.ToString())).ToList();
                for (int i = 0; i < idx.Count && i < ssrcs.Count; i++)
                    foreach (CsStream st in snd.Streams) if (st.Index == idx[i]) st.RecvSsrc = ssrcs[i];
                snd.Open(Tv.Host, udp);
                snd.PictureLoss = delegate { pipe.NeedKey = true; };
                snd.SendReports();
                // the TV needs about half a second after the answer before it listens: what is sent earlier is lost, comes back as a NACK long
                // after its playout time, and has left the audio pipeline stuck. So nothing is sent until the TV has shown life.
                if (Environment.GetEnvironmentVariable("BF_NOWAIT") != "1")
                {
                    var rw = Stopwatch.StartNew();
                    while ((snd.RxPackets == 0 || (snd.UseShift && !snd.HaveClock)) && rw.ElapsedMilliseconds < 3000) { Check(); snd.SendReports(true); Thread.Sleep(50); }
                    T("receiver alive after " + rw.ElapsedMilliseconds + " ms (" + snd.RxPackets + " packets)");
                }
                int dly; if (int.TryParse(Environment.GetEnvironmentVariable("BF_DELAY"), out dly) && dly > 0) { for (int q = 0; q < dly; q += 100) { snd.SendReports(); Thread.Sleep(100); } }
                pipe.Ready = true;
                var fw = Stopwatch.StartNew();
                while (!AudioOnly && videoS.Frames == 0)
                {
                    Check();
                    if (!pipe.VideoAlive) throw new CastFallback("The capture stopped: " + pipe.LastError);
                    if (fw.ElapsedMilliseconds > 8000) throw new CastFallback("The capture produced no picture. " + pipe.LastError);
                    Thread.Sleep(5);
                }
                FirstFrameMs = (long)(DateTime.UtcNow - startedAt).TotalMilliseconds;
                T("first frame sent");
                EngineUsed = "mirror";
                Set("casting", "Casting to " + Tv.Name + (QualityNote.Length > 0 ? " (" + QualityNote + ")" : ""));
                var tick = Stopwatch.StartNew();
                var followTick = Stopwatch.StartNew();
                var probe = Stopwatch.StartNew(); int probes = 0;
                while (!stopping.WaitOne(250))
                {
                    if (Trace != null && Environment.GetEnvironmentVariable("BF_STATUS") == "1" && probe.ElapsedMilliseconds > 2500 * (probes + 1) && probes < 4)
                    {
                        probes++;
                        string gs = probes == 1 ? "[\"wifiSnr\",\"wifiSpeed\",\"wifiFcsError\"]" : probes == 2 ? "[\"audioPlayoutDelay\",\"videoPlayoutDelay\",\"playoutDelay\",\"stats\",\"status\"]" : "[]";
                        try { link.Send(transportId, NsWebrtc, "{\"type\":\"GET_STATUS\",\"seqNum\":" + (10 + probes) + ",\"get\":" + gs + "}"); } catch { }
                        if (probes == 3) try { link.Send(transportId, NsWebrtc, "{\"type\":\"GET_CAPABILITIES\",\"seqNum\":20}"); } catch { }
                    }
                    if (!AudioOnly && !pipe.VideoAlive) { Fail((Target.Screen ? "Screen capture stopped." : "The captured window closed.") + " " + pipe.LastError); return true; }
                    if (!AudioOnly) { string qw = QualityWatch(ff, kind, pipe, W, H); if (qw != null) { Fail(qw); return true; } }
                    if (!AudioOnly && followTick.ElapsedMilliseconds >= FollowEveryMs)
                    {
                        followTick.Restart();
                        string fw2 = FollowWindow(ff, kind, pipe, W, H);
                        if (fw2 != null) { Fail(fw2); return true; }
                    }
                    if ((DateTime.UtcNow - snd.LastRx).TotalSeconds > 12) { Fail("The TV stopped answering the stream."); return true; }
                    if (tick.ElapsedMilliseconds >= 5000 && Trace != null) { tick.Restart(); Trace("STATS " + snd.Stats() + "vIn " + pipe.VideoIn + " aIn " + pipe.AudioIn + " drop " + pipe.Dropped + " vfps " + VideoFpsNow.ToString("0.0") + " vLag " + pipe.VideoLagSeen.ToString("0.000") + " aLag " + pipe.AudioLagSeen.ToString("0.000") + (audio != null ? " | capture " + AudioScope + ": " + audio.NonSilentFrames + " non-silent frames of " + audio.Frames + ", peak " + audio.Peak.ToString("0.0000", CultureInfo.InvariantCulture) : "")); }
                }
                return true;
            }
            catch (CastFallback ex)
            {
                Note = ex.Message;
                Log("MIRROR FALLBACK: " + ex.Message + (Pipe != null ? " | ffmpeg: " + Pipe.LastError : "") + (Snd != null ? " | " + Snd.Stats() : ""));
                try { if (Pipe != null) Pipe.Stop(); } catch { }
                try { if (Snd != null) Snd.Close(); } catch { }
                try { if (audio != null) audio.Stop(); } catch { }
                audio = null; Pipe = null; Snd = null;
                CastLink l = link;
                link = null;
                if (l != null)
                {
                    try { if (sessionId != null) l.Send("receiver-0", CastLink.NsRecv, "{\"type\":\"STOP\",\"sessionId\":\"" + Esc(sessionId) + "\",\"requestId\":" + l.NextId() + "}"); } catch { }
                    Thread.Sleep(100);
                    try { l.Close(); } catch { }
                }
                transportId = null; sessionId = null; failText = null; played = false; appSeen = false; launched.Reset();
                launchApp = AppId;
                Set("connecting", "Connecting to " + Tv.Name + "...");
                return false;
            }
        }

        static string Ext() { string e = Environment.GetEnvironmentVariable("BF_RTPEXT"); return string.IsNullOrEmpty(e) ? "" : "\"rtpExtensions\":\"" + e + "\","; }
        public string OfferJson(CsStream a, CsStream v, int w, int h)
        {
            var sb = new StringBuilder();
            sb.Append("{\"type\":\"OFFER\",\"seqNum\":1,\"offer\":{\"castMode\":\"mirroring\",\"supportedStreams\":[");
            if (a != null)
                sb.Append("{\"index\":" + a.Index + ",\"type\":\"audio_source\",\"codecName\":\"opus\",\"rtpProfile\":\"cast\",\"rtpPayloadType\":" + a.PayloadType + ",\"ssrc\":" + a.Ssrc
                    + ",\"targetDelay\":" + TargetDelayMs + ",\"aesKey\":\"" + CsCrypto.Hex(a.Key) + "\",\"aesIvMask\":\"" + CsCrypto.Hex(a.Mask) + "\",\"receiverRtcpEventLog\":true," + Ext()
                    + "\"timeBase\":\"1/48000\",\"channels\":2,\"bitRate\":128000,\"codecParameter\":\"\"},");
            if (!AudioOnly) sb.Append("{\"index\":" + v.Index + ",\"type\":\"video_source\",\"codecName\":\"h264\",\"rtpProfile\":\"cast\",\"rtpPayloadType\":" + v.PayloadType + ",\"ssrc\":" + v.Ssrc
                + ",\"targetDelay\":" + TargetDelayMs + ",\"aesKey\":\"" + CsCrypto.Hex(v.Key) + "\",\"aesIvMask\":\"" + CsCrypto.Hex(v.Mask) + "\",\"receiverRtcpEventLog\":true," + Ext()
                + "\"timeBase\":\"1/90000\",\"channels\":1,\"codecParameter\":\"" + (ChromeLike >= 2 ? (MirrorFps > 30 ? "avc1.4d002a" : "avc1.4d0028") : "") + "\",\"maxFrameRate\":\"" + MirrorFps + (ChromeLike >= 2 ? "" : "/1") + "\",\"maxBitRate\":" + MirrorKbps * 1000
                + ",\"protection\":\"\",\"profile\":\"\",\"level\":\"\",\"errorRecoveryMode\":\"\",\"resolutions\":[{\"width\":" + w + ",\"height\":" + h + "}]}");
            if (AudioOnly && sb[sb.Length - 1] == ',') sb.Length--;
            sb.Append("]}}");
            return sb.ToString();
        }

        // ---- a video file: the TV pulls it from this PC and plays it itself (no capture, no encoding, no delay, seekable with its remote).
        // Formats a Cast receiver cannot play go through ffmpeg as a live stream instead; so does a file the TV turns down.
        public string FileMode = "";                      // "direct" | "convert" once decided
        public string FileWhy = "";
        public bool ForceConvert;                         // the tests (the picture is re-encoded)

        void RunFile()
        {
            string file = Target.File;
            if (!File.Exists(file)) throw new CastError("The file isn't there any more: " + Path.GetFileName(file));
            string ff = Ffmpeg ?? CastFfmpeg.Find();
            string ext = Path.GetExtension(file).ToLowerInvariant();
            string why = "forced";
            bool direct = false;
            string plan = "convert";
            CastFile.Info finfo = null;
            if (ForcePlan != null) { plan = ForcePlan; finfo = CastFile.Probe(file, ff); }
            else if (!ForceConvert) plan = CastFile.Plan(file, ff, out why, out finfo);
            direct = plan == "direct";
            FileWhy = why; FilePlan = plan;
            if (finfo != null) FileDuration = finfo.Duration;
            if (!direct && ff == null)
                throw new CastError("The TV can't play " + ext + " files (" + why + ") as they are, and converting them needs ffmpeg: winget install Gyan.FFmpeg");
            Check();
            string ip = CastNet.LanIpFor(Tv.Host);
            Hub = new StreamHub();
            Http = CastHttp.Start(Hub, IPAddress.Parse(ip), Tv.Host);
            Check();
            link = new CastLink();
            link.OnMessage = HandleMsg;
            link.OnClosed = LinkClosed;
            link.Connect(Tv.Host, Port > 0 ? Port : Tv.Port, 8000);
            Check();
            link.Send("receiver-0", CastLink.NsConn, "{\"type\":\"CONNECT\"}");
            link.Send("receiver-0", CastLink.NsRecv, "{\"type\":\"LAUNCH\",\"appId\":\"" + AppId + "\",\"requestId\":" + link.NextId() + "}");
            if (!WaitFor(launched, 25000)) throw new CastError(failText ?? "The TV didn't start its player.");
            Check();
            link.Send(transportId, CastLink.NsConn, "{\"type\":\"CONNECT\"}");
            played = true;
            if (direct)
            {
                FileMode = "direct";
                Http.FilePath = file; Http.FileType = CastFile.ContentType(ext); Http.FileUrlPath = "/file" + ext;
                Url = "http://" + ip + ":" + Http.Port + Http.FileUrlPath;
                mediaOk.Reset(); failText = null; loadSent = true;
                // a TV whose player has only just started sometimes ignores the first LOAD without a word (seen on a cold start): ask again once
                bool ok = false;
                for (int attempt = 0; attempt < 2 && !ok && failText == null && !idleRefused; attempt++)
                {
                    string lj = LoadJson(false, Http.FileType);
                    if (Trace != null) Trace("SENT " + lj);
                    link.Send(transportId, CastLink.NsMedia, lj);
                    ok = WaitLoad(attempt == 0 ? 8000 : 15000);
                }
                if (ok)
                {
                    // PLAYING can still turn into a refusal a moment later (a codec it cannot decode): give it a beat before saying "casting"
                    var fw = Stopwatch.StartNew();
                    while (Http.Gets == 0 && fw.ElapsedMilliseconds < FetchWaitMs) { Check(); stopping.WaitOne(100); }
                    if (Http.Gets == 0) throw new CastError("The TV couldn't reach this PC." + FirewallHint());
                    stopping.WaitOne(1500);
                    Check();
                    if (failText == null) { Set("casting", "Playing " + Target.Label + " on " + Tv.Name); Watch(); return; }
                }
                // the TV turned the file down
                Check();
                if (ff == null) throw new CastError(failText ?? ("The TV can't play this file (" + why + "); converting needs ffmpeg: winget install Gyan.FFmpeg"));
                Http.FilePath = null;
                mediaPlayed = false; failText = null; mediaOk.Reset();
            }
            // convert: ffmpeg paces the file in real time into the live stream. "remux" (the picture is H.264 the TV can play) copies the picture and
            // converts only the sound: no quality loss, starts at once. Pause is the TV's own; a jump (seek) restarts ffmpeg at the new place and
            // loads the stream again (RestartFileAt), so the card has the same controls as a file the TV plays itself.
            FileMode = "convert";
            bool copy = plan == "remux";
            for (int attempt = 0; ; attempt++)
            {
                var opts = new FfOpts();
                opts.CopyVideo = copy;
                opts.HdrTrc = finfo != null && finfo.Hdr ? finfo.Transfer : null;
                opts.Encoder = copy ? "libx264" : (TestVideo != null || ForceConvert && Ffmpeg != null ? "libx264" : CastFfmpeg.PickEncoder(ff));
                FileOpts = opts; FileFfmpeg = ff; FileCopy = copy;
                try
                {
                    StartCapture(ff, opts);
                    Check();
                    Url = "http://" + ip + ":" + Http.Port + StreamPath;
                    int before = Http.Gets;
                    mediaOk.Reset(); failText = null; loadSent = true;
                    link.Send(transportId, CastLink.NsMedia, LoadJson(true, "video/mp4"));
                    if (!WaitFor(mediaOk, 25000)) throw new CastError(failText ?? ("The TV didn't start the stream." + FirewallHint()));
                    var fw2 = Stopwatch.StartNew();
                    while (Http.Gets <= before && fw2.ElapsedMilliseconds < FetchWaitMs) { Check(); stopping.WaitOne(100); }
                    if (Http.Gets <= before) throw new CastError("The TV couldn't reach this PC." + FirewallHint());
                    Check();
                    lock (mediaLk) { PosBase = 0; MediaTime = 0; mediaStamp = clockMs.ElapsedMilliseconds; PlayerState = "PLAYING"; if (FileDuration > 0) MediaDuration = FileDuration; }
                    break;
                }
                catch (CastError ex)
                {
                    // copying the picture was not accepted (ffmpeg or the TV): once more with the picture re-encoded
                    if (!copy || attempt > 0) throw;
                    Log("REMUX failed (" + ex.Message + "): converting the picture instead");
                    copy = false; KillProc(); try { Hub.Close(); } catch { }
                    Hub = new StreamHub(); Http.SetHub(Hub); mediaPlayed = false; failText = null; mediaOk.Reset();
                    FilePlan = "convert";
                }
            }
            Set("casting", "Playing " + Target.Label + " on " + Tv.Name + (FileCopy ? " (sound converted)" : " (converted)"));
            Watch();
        }

        // ---- a converted file: jumping around and pausing (the TV sees a live stream, so ffmpeg is restarted at the new place)
        public string FilePlan = "", ForcePlan; public bool FileCopy; public double FileDuration, PosBase; public string FileFfArgs = "";
        public int LongPauseSec = 25;                    // paused longer than this: resume = restart the stream at the same place (the TV's connection may have timed out)
        public int Restarts;
        public bool FfSuspended { get { return ffSuspended; } }
        FfOpts FileOpts; string FileFfmpeg;
        volatile bool restarting; bool restartBusy, ffSuspended; double seekTarget = -1; DateTime pausedAt;
        string tvState = ""; long tvStateAt;
        bool IsConv { get { return Target.File != null && FileMode == "convert"; } }

        [DllImport("ntdll.dll")] static extern int NtSuspendProcess(IntPtr h);
        [DllImport("ntdll.dll")] static extern int NtResumeProcess(IntPtr h);
        void SuspendFfmpeg(bool on)
        {
            Process p = Proc;
            if (p == null || ffSuspended == on) return;
            try { if (!p.HasExited) { if (on) NtSuspendProcess(p.Handle); else NtResumeProcess(p.Handle); } } catch { }
            ffSuspended = on;
            Log("FILE ffmpeg " + (on ? "paused with the TV (no more picture is made)" : "running again"));
        }

        // jump to sec seconds in a converted file: ffmpeg restarts there, the TV loads the stream again; calls made meanwhile collapse into the last one
        void RestartFileAt(double sec)
        {
            lock (mediaLk)
            {
                sec = Math.Max(0, FileDuration > 1 ? Math.Min(FileDuration - 1, sec) : sec);
                seekTarget = sec; PosBase = sec; MediaTime = 0; mediaStamp = clockMs.ElapsedMilliseconds; PlayerState = "BUFFERING";   // the card shows the new place at once
                if (restartBusy) return;
                restartBusy = true;
            }
            var t = new Thread(RestartLoop); t.IsBackground = true; t.Name = "cast-seek"; t.Start();
        }

        void RestartLoop()
        {
            try
            {
                while (true)
                {
                    double sec;
                    lock (mediaLk) { if (seekTarget < 0) { restartBusy = false; return; } sec = seekTarget; seekTarget = -1; }
                    var sw = Stopwatch.StartNew();
                    restarting = true; restartUntil = DateTime.UtcNow.AddSeconds(25);
                    Log("SEEK restarting the stream at " + sec.ToString("0.0", CultureInfo.InvariantCulture) + " s");
                    ffSuspended = false;
                    KillProc();
                    try { if (Hub != null) Hub.Close(); } catch { }
                    Hub = new StreamHub(); Http.SetHub(Hub);
                    FileOpts.StartSec = sec;
                    StartCapture(FileFfmpeg, FileOpts);
                    Check();
                    mediaPlayed = false; mediaOk.Reset(); failText = null;
                    link.Send(transportId, CastLink.NsMedia, LoadJson(true, "video/mp4"));
                    WaitFor(mediaOk, 12000);
                    restarting = false; Restarts++;
                    lock (mediaLk) { PlayerState = "PLAYING"; mediaStamp = clockMs.ElapsedMilliseconds; }
                    Log("SEEK stream is playing again after " + sw.ElapsedMilliseconds + " ms");
                }
            }
            catch (Cancelled) { }
            catch (Exception ex) { lock (mediaLk) restartBusy = false; restarting = false; if (!stopping.WaitOne(0)) Fail("Couldn't jump to that place in the file. " + ex.Message); }
        }
        DateTime restartUntil = DateTime.MinValue;

        void DemoRun()
        {
            if (stopping.WaitOne(900)) return;
            if (Target.File != null) lock (mediaLk) { mediaSessionId = 1; PlayerState = "PLAYING"; MediaDuration = 5400; MediaTime = 1260; mediaStamp = clockMs.ElapsedMilliseconds; VolLevel = 0.6; }
            else lock (mediaLk) VolLevel = 0.6;
            Set("casting", Target.File != null ? "Playing " + Target.Label + " on " + Tv.Name : "Casting to " + Tv.Name);
            stopping.WaitOne();
        }

        // waits for the event; false on timeout; throws Cancelled on a stop, and a failure reported meanwhile ends the wait
        // the answer to a file LOAD: PLAYING / BUFFERING, a refusal, or (the TV that cannot decode the file) IDLE and nothing more for 3 s
        bool WaitLoad(int ms)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < ms)
            {
                if (mediaOk.WaitOne(100)) return failText == null;
                Check();
                if (failText != null) return false;
                long ia = idleAt;
                if (ia != 0 && !mediaPlayed && clockMs.ElapsedMilliseconds - ia > 3000) { idleRefused = true; Log("FILE the TV went IDLE on the LOAD and never played: taken as a refusal"); return false; }
            }
            return false;
        }

        bool WaitFor(ManualResetEvent ev, int ms)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < ms)
            {
                if (ev.WaitOne(100)) return failText == null;
                Check();
                if (failText != null) return false;
            }
            return false;
        }

        // appended to a failure when the TV never asked this PC for the stream
        string FirewallHint()
        {
            return Http != null && Http.Gets == 0 ? " If Windows asked about the firewall, allow Battery Code on private networks, then cast again." : "";
        }

        string LoadJson() { return LoadJson(true, "video/mp4"); }

        long idleAt; bool idleRefused;                     // when the TV answered a LOAD with IDLE (and has not played since): a file it cannot decode, said without a word
        int loadReq;                                       // the requestId of the LOAD in force: an answer about an older one is not about this one
        string LoadJson(bool live, string contentType)
        {
            loadReq = link.NextId(); idleAt = 0;
            return "{\"type\":\"LOAD\",\"requestId\":" + loadReq + ",\"sessionId\":\"" + Esc(sessionId) + "\",\"autoplay\":true,\"currentTime\":0,"
                + "\"media\":{\"contentId\":\"" + Esc(Url) + "\",\"streamType\":\"" + (live ? "LIVE" : "BUFFERED") + "\",\"contentType\":\"" + contentType + "\","
                + "\"metadata\":{\"metadataType\":0,\"title\":\"" + Esc("Battery Code: " + Target.Label) + "\"}}}";
        }

        public static string Esc(string s)
        {
            var sb = new StringBuilder();
            foreach (char c in s ?? "")
            {
                if (c == '"' || c == '\\') sb.Append('\\').Append(c);
                else if (c < 32) sb.Append("\\u").Append(((int)c).ToString("x4"));
                else sb.Append(c);
            }
            return sb.ToString();
        }

        // ---- capture

        void StartCapture(string ff, FfOpts opts)
        {
            string last = "";
            foreach (string variant in CastFfmpeg.Variants(Target, TestVideo != null))
            {
                Check();
                List<string> args = CastFfmpeg.BuildArgs(Target, variant, opts);
                var psi = new ProcessStartInfo(ff, string.Join(" ", args.Select(a => CastFfmpeg.Quote(a)).ToArray()));
                psi.UseShellExecute = false; psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true; psi.RedirectStandardError = true;
                bool pipe = opts.AudioRate > 0 && opts.TestAudio == null;
                psi.RedirectStandardInput = pipe;
                lock (errTail) errTail.Clear();
                Process p = Process.Start(psi);
                Proc = p;
                if (Target.File != null) { FileFfArgs = psi.Arguments; Log("FILE ffmpeg " + psi.Arguments); }
                InJob = CastJob.Assign(p);
                Variant = variant;
                StreamHub hub = Hub;
                var rt = new Thread(delegate ()
                {
                    var b = new byte[65536];
                    try { Stream o = p.StandardOutput.BaseStream; int n; while ((n = o.Read(b, 0, b.Length)) > 0) hub.Feed(b, n); } catch { }
                });
                rt.IsBackground = true; rt.Name = "cast-ffmpeg-out"; rt.Start();
                var et = new Thread(delegate ()
                {
                    try
                    {
                        string line;
                        while ((line = p.StandardError.ReadLine()) != null)
                            if (line.Trim().Length > 0) lock (errTail) { errTail.Add(line.Trim()); if (errTail.Count > 30) errTail.RemoveAt(0); }
                    }
                    catch { }
                });
                et.IsBackground = true; et.Name = "cast-ffmpeg-err"; et.Start();
                if (pipe && audio != null)
                {
                    // BEFORE waiting for the init segment: ffmpeg writes no header until every input has produced data, and the
                    // audio input only produces when we feed it
                    if (audio.Start(p.StandardInput.BaseStream)) AudioIncluded = true;
                }
                var sw = Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < StartTimeoutMs)
                {
                    if (hub.WaitInit(100)) break;
                    if (p.HasExited) break;
                    Check();
                }
                if (hub.InitReady) return;
                last = ErrorTail;
                KillProc();
                if (audio != null) audio.Stop();
                hub.Close();
                Hub = new StreamHub();
                Http.SetHub(Hub);
                if (pipe && audio != null) { audio = OpenLoopback(); if (audio == null) opts.AudioRate = 0; }
            }
            throw new CastError(Target.File != null ? "Couldn't convert the file." + (last.Length > 0 ? " " + last : "") : "Couldn't capture the " + (Target.Screen ? "screen" : "window") + "." + (last.Length > 0 ? " " + last : " ffmpeg produced no video."));
        }

        void KillProc()
        {
            Process p = Proc;
            Proc = null;
            if (p == null) return;
            try { if (!p.HasExited) p.Kill(); } catch { }
            try { p.WaitForExit(1500); } catch { }
            try { p.Dispose(); } catch { }
        }

        // ---- receiver messages (on the link's reader thread)

        static Dictionary<string, object> J(string json)
        {
            try { return new JavaScriptSerializer().DeserializeObject(json) as Dictionary<string, object>; } catch { return null; }
        }

        static string S(Dictionary<string, object> d, string k)
        {
            object v;
            return d != null && d.TryGetValue(k, out v) && v != null ? v.ToString() : null;
        }

        void HandleMsg(CastPb.Msg m)
        {
            Dictionary<string, object> d = J(m.Json);
            string type = S(d, "type");
            if ((m.Ns == CastLink.NsRecv && !(pollStarted && type == "RECEIVER_STATUS" && State == "casting")) || m.Ns == CastLink.NsConn) Log("TV " + m.Ns.Substring(m.Ns.LastIndexOf('.') + 1) + " " + (m.Json.Length > 500 ? m.Json.Substring(0, 500) : m.Json));
            if (m.Ns == CastLink.NsRecv)
            {
                if (type == "RECEIVER_STATUS")
                {
                    object st;
                    bool mine = false;
                    if (d.TryGetValue("status", out st) && st is Dictionary<string, object>)
                    {
                        object apps;
                        var sd = (Dictionary<string, object>)st;
                        UpdateVolume(sd);
                        if (sd.TryGetValue("applications", out apps) && apps is System.Collections.IEnumerable)
                            foreach (object a in (System.Collections.IEnumerable)apps)
                            {
                                var ad = a as Dictionary<string, object>;
                                if (ad != null && S(ad, "appId") == launchApp)
                                {
                                    mine = true;
                                    if (transportId == null) { transportId = S(ad, "transportId"); sessionId = S(ad, "sessionId"); launched.Set(); }
                                }
                            }
                    }
                    if (mine) appSeen = true;
                    else if (appSeen && State == "casting") End("The TV left the cast.");
                }
                else if (type == "LAUNCH_ERROR") { failText = "The TV refused to start its player (" + (S(d, "reason") ?? "unknown") + ")."; launched.Set(); }
            }
            else if (m.Ns == CastLink.NsConn)
            {
                if (type == "CLOSE" && played) End(CloseText());
            }
            else if (m.Ns == NsWebrtc)
            {
                Action<string> tr = Trace;
                if (tr != null) try { tr("WEBRTC " + (m.Json.Length > 700 ? m.Json.Substring(0, 700) : m.Json)); } catch { }
                if (type == "ANSWER") { answerJson = m.Json; answered.Set(); }
                else if (type == "STATUS" && Snd != null) { }
            }
            else if (m.Ns == CastLink.NsMedia)
            {
                Action<string> tr = Trace;
                if (tr != null && !(pollStarted && type == "MEDIA_STATUS" && !StateChanges(d))) try { tr(m.Json.Length > 600 ? m.Json.Substring(0, 600) : m.Json); } catch { }
                int rq; bool stale = int.TryParse(S(d, "requestId"), out rq) && rq != 0 && loadReq != 0 && rq != loadReq;
                if ((type == "LOAD_FAILED" || type == "INVALID_REQUEST" || type == "LOAD_CANCELLED") && stale)
                    Log("MEDIA " + type + " for request " + rq + " ignored: the LOAD in force is " + loadReq + " (a TV cancels a LOAD when the next one replaces it)");
                else if (type == "LOAD_FAILED" || type == "INVALID_REQUEST" || type == "LOAD_CANCELLED")
                {
                    if (State == "casting") End("The TV stopped the stream.");
                    else { failText = "The TV couldn't play the stream (" + type.ToLowerInvariant().Replace('_', ' ') + ")." + FirewallHint(); mediaOk.Set(); }
                }
                else if (type == "MEDIA_STATUS")
                {
                    object arr;
                    if (d.TryGetValue("status", out arr) && arr is System.Collections.IEnumerable)
                        foreach (object o in (System.Collections.IEnumerable)arr)
                        {
                            var sd = o as Dictionary<string, object>;
                            string ps = S(sd, "playerState"), why = S(sd, "idleReason");
                            UpdateMedia(sd);
                            if (ps == "IDLE" && idleAt == 0 && State != "casting" && sd != null && sd.ContainsKey("media")) idleAt = clockMs.ElapsedMilliseconds;
                            if (ps == "PLAYING" || ps == "BUFFERING") { idleAt = 0; mediaPlayed = true; mediaOk.Set(); }
                            else if (ps == "IDLE" && restarting) { }   // the old stream going away while the new one loads
                            else if (ps == "IDLE" && why == "ERROR") { if (State == "casting") End("The TV couldn't keep playing the stream."); else { failText = "The TV couldn't play the stream." + FirewallHint(); mediaOk.Set(); } }
                            else if (ps == "IDLE" && mediaPlayed && (why == "CANCELLED" || why == "INTERRUPTED" || why == "FINISHED")) End("The cast ended on the TV.");
                        }
                }
            }
        }

        // does this media status say something new (another player state)? the 3-second poll's repeats stay out of the log
        bool StateChanges(Dictionary<string, object> d)
        {
            object arr;
            if (d != null && d.TryGetValue("status", out arr) && arr is System.Collections.IEnumerable)
                foreach (object o in (System.Collections.IEnumerable)arr)
                {
                    string ps = S(o as Dictionary<string, object>, "playerState");
                    if (ps != null && ps != PlayerState) return true;
                }
            return false;
        }

        // ---- playback controls: a file the TV plays itself (Default Media Receiver) can be paused, sought and read back; the volume is the TV's
        // (receiver status) and works for any cast the native link carries. Nothing polls unless a cast is running: one small thread, only
        // while casting, asking the TV for its status every few seconds (the position in between is extrapolated locally).
        public double MediaTime, MediaDuration, VolLevel = -1;
        public string PlayerState = "";
        public bool VolMuted;
        int mediaSessionId;
        long mediaStamp;                                   // Environment.TickCount64-like (Stopwatch ms) when MediaTime was valid
        static readonly Stopwatch clockMs = Stopwatch.StartNew();
        readonly object mediaLk = new object();
        bool pollStarted;

        public bool HasMediaControls { get { return State == "casting" && Target.File != null && (FileMode == "direct" || (FileMode == "convert" && FileDuration > 1) || Demo) && mediaSessionId != 0 && (link != null || Demo); } }
        public bool HasVolume { get { return State == "casting" && (link != null || Demo) && chrome == null; } }
        public bool Paused { get { return PlayerState == "PAUSED"; } }

        // the sound-sync trim: only the built-in Cast Streaming engine stamps the audio itself (the ffmpeg stream and Chrome do not)
        public bool HasAudioTrim { get { return State == "casting" && Target.File == null && ((EngineUsed == "mirror" && Pipe != null && Pipe.Audio != null) || Demo); } }
        public const int AudioOffsetRange = 800;
        int demoOffset;
        public int AudioOffsetNow { get { return Pipe != null ? Pipe.AudioOffsetMs : (Demo ? demoOffset : AudioOffsetMs); } }
        // moves the sound against the picture from now on (negative = sound earlier); returns the value in force
        public int SetAudioOffset(int ms)
        {
            ms = Math.Max(-AudioOffsetRange, Math.Min(AudioOffsetRange, ms));
            AudioOffsetMs = ms; demoOffset = ms;
            CsPipeline p = Pipe;
            if (p != null) p.AudioOffsetMs = ms;
            Log("CONTROL sound sync " + ms + " ms");
            return ms;
        }
        public int TrimAudio(int deltaMs) { return SetAudioOffset(AudioOffsetNow + deltaMs); }

        static double Num(object o)
        {
            try { return o == null ? 0 : Convert.ToDouble(o, CultureInfo.InvariantCulture); } catch { return 0; }
        }

        // the current position: the TV's last report plus the time since, while it is playing
        public double Position()
        {
            lock (mediaLk)
            {
                double t = MediaTime + (IsConv ? PosBase : 0);
                if (PlayerState == "PLAYING") t += (clockMs.ElapsedMilliseconds - mediaStamp) / 1000.0;
                if (MediaDuration > 0 && t > MediaDuration) t = MediaDuration;
                return t < 0 ? 0 : t;
            }
        }

        void UpdateMedia(Dictionary<string, object> sd)
        {
            if (sd == null) return;
            lock (mediaLk)
            {
                object v;
                if (sd.TryGetValue("mediaSessionId", out v)) { int id = (int)Num(v); if (id != 0) mediaSessionId = id; }
                string ps = S(sd, "playerState");
                if (ps != null) { tvState = ps; tvStateAt = clockMs.ElapsedMilliseconds; }
                bool conv = IsConv;
                if (ps != null)
                {
                    // a converted file is a live stream to the TV: its clock says nothing about the file, ours does (PosBase + time played)
                    if (conv && ps == "PLAYING" && PlayerState != "PLAYING") mediaStamp = clockMs.ElapsedMilliseconds;
                    if (!(conv && ps == "IDLE")) PlayerState = ps;
                }
                if (!conv && sd.TryGetValue("currentTime", out v)) { MediaTime = Num(v); mediaStamp = clockMs.ElapsedMilliseconds; }
                if (!conv && sd.TryGetValue("media", out v) && v is Dictionary<string, object>)
                {
                    object du;
                    if (((Dictionary<string, object>)v).TryGetValue("duration", out du) && Num(du) > 0) MediaDuration = Num(du);
                }
                if (sd.TryGetValue("volume", out v)) UpdateVolumeFrom(v);
            }
        }

        void UpdateVolume(Dictionary<string, object> sd)
        {
            object v;
            if (sd != null && sd.TryGetValue("volume", out v)) lock (mediaLk) UpdateVolumeFrom(v);
        }

        void UpdateVolumeFrom(object v)
        {
            var vd = v as Dictionary<string, object>;
            if (vd == null) return;
            object x;
            if (vd.TryGetValue("level", out x)) VolLevel = Math.Max(0, Math.Min(1, Num(x)));
            if (vd.TryGetValue("muted", out x) && x is bool) VolMuted = (bool)x;
        }

        // sends on a pool thread: the click path never waits on the TV's socket
        void SendAsync(string dst, string ns, string json, string what)
        {
            CastLink l = link;
            if (l == null || dst == null) return;
            ThreadPool.QueueUserWorkItem(delegate { try { l.Send(dst, ns, json); } catch (Exception ex) { Log("CONTROL " + what + " failed: " + ex.Message); } });
        }

        void MediaCmd(string type, string extra)
        {
            CastLink l = link; int ms = mediaSessionId;
            if (l == null || ms == 0) return;
            Log("CONTROL " + type + extra);
            SendAsync(transportId, CastLink.NsMedia, "{\"type\":\"" + type + "\",\"mediaSessionId\":" + ms + extra + ",\"requestId\":" + l.NextId() + "}", type);
        }

        void Optimistic(string state, double? to)
        {
            lock (mediaLk)
            {
                double now = Position(), bas = IsConv ? PosBase : 0;
                MediaTime = (to.HasValue ? to.Value : now) - bas; mediaStamp = clockMs.ElapsedMilliseconds;
                if (state != null) PlayerState = state;
            }
        }

        public void Pause()
        {
            if (!HasMediaControls) return;
            Optimistic("PAUSED", null); MediaCmd("PAUSE", "");
            if (IsConv) { pausedAt = DateTime.UtcNow; SuspendFfmpeg(true); }   // nothing is made (or buffered) while the TV waits
        }
        public void Play()
        {
            if (!HasMediaControls) return;
            if (IsConv && (DateTime.UtcNow - pausedAt).TotalSeconds > LongPauseSec && Paused)
            {
                // a long pause: the TV's connection to the stream may be gone, so start a fresh one at the same place
                Log("FILE resumed after " + (long)(DateTime.UtcNow - pausedAt).TotalSeconds + " s: restarting the stream at the same place");
                RestartFileAt(Position()); return;
            }
            if (IsConv) SuspendFfmpeg(false);
            Optimistic("PLAYING", null); MediaCmd("PLAY", "");
            if (IsConv)
            {
                // the TV did not start playing again within a few seconds: load the stream again at this place
                long at = clockMs.ElapsedMilliseconds;
                var w = new Thread(delegate ()
                {
                    if (stopping.WaitOne(5000) || restarting) return;
                    if (tvStateAt <= at || tvState != "PLAYING") { Log("FILE the TV did not resume (" + tvState + "): restarting the stream"); RestartFileAt(Position()); }
                });
                w.IsBackground = true; w.Name = "cast-resume-watch"; w.Start();
            }
        }
        // the PC's volume keys / slider while the PC is muted for this cast: the laptop's volume is put back and the change goes to the TV instead
        void ForeignVolume(float delta)
        {
            if (!HasVolume || VolLevel < 0) return;
            double v = VolLevel + delta * 2.5;
            Log("PC volume key " + (delta > 0 ? "up" : "down") + " -> TV volume " + v.ToString("0.00", CultureInfo.InvariantCulture));
            SetVolume(v);
        }
        public void TogglePause() { if (Paused) Play(); else Pause(); }

        public void Seek(double sec)
        {
            if (!HasMediaControls) return;
            double max = MediaDuration > 1 ? MediaDuration - 0.5 : double.MaxValue;
            sec = Math.Max(0, Math.Min(max, sec));
            if (IsConv) { RestartFileAt(sec); return; }
            Optimistic(null, sec);
            MediaCmd("SEEK", ",\"currentTime\":" + sec.ToString("0.###", CultureInfo.InvariantCulture));
        }

        public void SeekBy(double delta) { Seek(Position() + delta); }

        public void SetVolume(double level)
        {
            if (!HasVolume) return;
            level = Math.Max(0, Math.Min(1, level));
            lock (mediaLk) { VolLevel = level; if (level > 0) VolMuted = false; }
            CastLink l = link;
            Log("CONTROL SET_VOLUME " + level.ToString("0.00", CultureInfo.InvariantCulture));
            if (l != null) SendAsync("receiver-0", CastLink.NsRecv, "{\"type\":\"SET_VOLUME\",\"volume\":{\"level\":" + level.ToString("0.###", CultureInfo.InvariantCulture) + (level > 0 ? ",\"muted\":false" : "") + "},\"requestId\":" + l.NextId() + "}", "SET_VOLUME");
        }

        public void SetMuted(bool muted)
        {
            if (!HasVolume) return;
            lock (mediaLk) VolMuted = muted;
            CastLink l = link;
            Log("CONTROL MUTE " + muted);
            if (l != null) SendAsync("receiver-0", CastLink.NsRecv, "{\"type\":\"SET_VOLUME\",\"volume\":{\"muted\":" + (muted ? "true" : "false") + "},\"requestId\":" + l.NextId() + "}", "SET_VOLUME");
        }

        public void ToggleMute() { SetMuted(!VolMuted); }

        public void RequestStatus()
        {
            CastLink l = link;
            if (l == null) return;
            SendAsync("receiver-0", CastLink.NsRecv, "{\"type\":\"GET_STATUS\",\"requestId\":" + l.NextId() + "}", "GET_STATUS");
            if (HasMediaControls) SendAsync(transportId, CastLink.NsMedia, "{\"type\":\"GET_STATUS\",\"requestId\":" + l.NextId() + "}", "GET_STATUS");
        }

        // one status request now (the volume), and for a file every 3 s until the cast ends
        void StartMediaPoll()
        {
            lock (mediaLk) { if (pollStarted || Demo || link == null || chrome != null) return; pollStarted = true; }
            var t = new Thread(delegate ()
            {
                try
                {
                    RequestStatus();
                    if (Target.File == null) return;          // a screen / window cast: the volume is read once, then only on a change
                    while (!stopping.WaitOne(3000)) { if (State != "casting") break; RequestStatus(); }
                }
                catch (Exception ex) { Log("POLL " + ex.Message); }
            });
            t.IsBackground = true; t.Name = "cast-status"; t.Start();
        }

        // why the TV closed the link, for the notice: how long after the offer, and what our side was doing (the capture's own error if it had died)
        string CloseText()
        {
            string t = "The TV closed the connection";
            if (offerAt != DateTime.MinValue) t += " " + (long)(DateTime.UtcNow - offerAt).TotalSeconds + " s after the offer";
            CsPipeline pp = Pipe; CsSender ss = Snd;
            if (pp != null && !pp.VideoAlive && !AudioOnly) t += "; the capture had stopped" + (pp.LastError.Length > 0 ? " (" + pp.LastError + ")" : "");
            else if (ss != null && ss.Streams.Length > 0 && ss.Streams.All(x => x.Frames == 0)) t += ", before any picture was sent" + (ss.RxPackets == 0 ? " (it had sent nothing back)" : "");
            return t + ".";
        }
        DateTime offerAt = DateTime.MinValue;

        void LinkClosed(string why)
        {
            Log("LINK closed: " + why);
            if (stopping.WaitOne(0)) return;
            if (State == "casting") End(why);
            else { failText = why; launched.Set(); mediaOk.Set(); }
        }

        // while casting: the capture dying (the window closed...) ends it; the TV's side arrives through HandleMsg / LinkClosed
        void Watch()
        {
            while (!stopping.WaitOne(500))
            {
                Process p = Proc;
                if (p != null && p.HasExited)
                {
                    if (Target.File != null && Hub != null && p.ExitCode == 0) { stopping.WaitOne(4000); End("The file finished."); return; }   // let the TV drain the last fragments
                    string tail = ErrorTail;
                    Fail((Target.File != null ? "Converting the file failed." : Target.Screen ? "Screen capture stopped." : "The captured window closed.") + (tail.Length > 0 ? " (" + tail + ")" : ""));
                    return;
                }
            }
        }

        // ---- ending: every road runs the same teardown once

        void Fail(string message)
        {
            Set("error", message);
            stopping.Set();
            Teardown();
        }

        // the cast ended from the TV's side (or the link): tear down, report as stopped
        void End(string message)
        {
            Set("stopped", message);
            stopping.Set();
            Teardown();
        }

        // user stop, or the widget quitting. wait = false returns at once (the click path); true is bounded (the exit path)
        public void Stop(bool wait)
        {
            stopping.Set();
            if (wait) { Teardown(); Set("stopped", "Cast stopped."); }
            else
            {
                var t = new Thread(delegate () { Teardown(); Set("stopped", "Cast stopped."); });
                t.IsBackground = true; t.Name = "cast-stop"; t.Start();
            }
        }

        void Teardown()
        {
            lock (lk) { if (tornDown) return; tornDown = true; }
            stopping.Set();
            // local processes and sockets first (instant); the TV is told to quit its player last and bounded, because a TV that
            // has vanished would otherwise hold this up for a socket timeout
            try { if (audio != null) audio.Stop(); } catch { }
            try { if (chrome != null) chrome.Stop(); } catch { }
            try { if (Pipe != null) Pipe.Stop(); } catch { }
            try { if (Snd != null) Snd.Close(); } catch { }
            KillProc();
            if (pcMuted) { pcMuted = false; bool back = CastMute.Off(); Log("PC sound restored: " + back); }
            try { if (Hub != null) Hub.Close(); } catch { }
            try { if (Http != null) Http.Stop(); } catch { }
            CastLink l = link;
            if (l != null && played)
            {
                var bye = new Thread(delegate ()
                {
                    try { if (sessionId != null) l.Send("receiver-0", CastLink.NsRecv, "{\"type\":\"STOP\",\"sessionId\":\"" + Esc(sessionId) + "\",\"requestId\":" + l.NextId() + "}"); } catch { }
                    Thread.Sleep(150);
                    try { l.Close(); } catch { }
                });
                bye.IsBackground = true; bye.Start();
                bye.Join(1500);
            }
            if (l != null) try { l.Close(); } catch { }
        }
    }

    // ---------------------------------------------------------------- Chrome's own mirroring, driven over DevTools
    //
    // Chrome casts the screen / a window to a TV with its Cast Streaming protocol (a real-time encode, ~0.3 s) instead of a
    // fragmented MP4 over HTTP (seconds behind). The widget starts a DEDICATED Chrome for that (its own profile folder, a window parked
    // off screen, none of the user's tabs), and presses Chrome's Cast through the DevTools "Cast" domain: Cast.startDesktopMirroring.
    // The "which screen / window?" picker is answered by --auto-select-desktop-capture-source, so there is no dialog.

    // a failure that means "this engine cannot do it": the session carries on with the ffmpeg stream instead
    sealed class CastFallback : Exception { public CastFallback(string m) : base(m) { } }

    // DevTools over a WebSocket, by hand (System.Net.WebSockets): requests with ids, answers matched by id, everything else is an event
    sealed class CdpClient
    {
        System.Net.WebSockets.ClientWebSocket ws;
        Thread reader;
        int nextId;
        readonly Dictionary<int, string> answers = new Dictionary<int, string>();
        readonly object lk = new object();
        public Action<string, Dictionary<string, object>> OnEvent;
        public volatile bool Closed;

        public void Connect(string url)
        {
            ws = new System.Net.WebSockets.ClientWebSocket();
            if (!ws.ConnectAsync(new Uri(url), CancellationToken.None).Wait(8000)) throw new CastFallback("Chrome's DevTools did not answer.");
            reader = new Thread(ReadLoop); reader.IsBackground = true; reader.Name = "cdp-reader"; reader.Start();
        }

        void ReadLoop()
        {
            var buf = new byte[64 * 1024];
            try
            {
                while (ws.State == System.Net.WebSockets.WebSocketState.Open)
                {
                    var ms = new MemoryStream();
                    System.Net.WebSockets.WebSocketReceiveResult r;
                    do
                    {
                        r = ws.ReceiveAsync(new ArraySegment<byte>(buf), CancellationToken.None).Result;
                        if (r.MessageType == System.Net.WebSockets.WebSocketMessageType.Close) { Closed = true; lock (lk) Monitor.PulseAll(lk); return; }
                        ms.Write(buf, 0, r.Count);
                    } while (!r.EndOfMessage);
                    string json = Encoding.UTF8.GetString(ms.ToArray());
                    Dictionary<string, object> d = null;
                    try { d = new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024 }.DeserializeObject(json) as Dictionary<string, object>; } catch { }
                    if (d == null) continue;
                    object id;
                    if (d.TryGetValue("id", out id)) { lock (lk) { answers[Convert.ToInt32(id)] = json; Monitor.PulseAll(lk); } }
                    else
                    {
                        object m, p;
                        d.TryGetValue("method", out m); d.TryGetValue("params", out p);
                        Action<string, Dictionary<string, object>> cb = OnEvent;
                        if (cb != null && m != null) try { cb(m.ToString(), p as Dictionary<string, object>); } catch { }
                    }
                }
            }
            catch { }
            Closed = true;
            lock (lk) Monitor.PulseAll(lk);
        }

        // sends a command and waits for its answer; returns the raw JSON of the answer, or throws with DevTools' own error text
        public string Call(string method, string paramsJson, int timeoutMs)
        {
            int id = Interlocked.Increment(ref nextId);
            byte[] b = Encoding.UTF8.GetBytes("{\"id\":" + id + ",\"method\":\"" + method + "\",\"params\":" + (paramsJson ?? "{}") + "}");
            if (!ws.SendAsync(new ArraySegment<byte>(b), System.Net.WebSockets.WebSocketMessageType.Text, true, CancellationToken.None).Wait(timeoutMs)) throw new CastFallback("Chrome did not take the command.");
            var sw = Stopwatch.StartNew();
            lock (lk)
            {
                while (!answers.ContainsKey(id))
                {
                    if (Closed) throw new CastFallback("Chrome closed.");
                    int left = timeoutMs - (int)sw.ElapsedMilliseconds;
                    if (left <= 0) throw new CastFallback("Chrome did not answer " + method + ".");
                    Monitor.Wait(lk, Math.Min(left, 500));
                }
                string a = answers[id]; answers.Remove(id);
                if (a.Contains("\"error\"")) throw new CastFallback(method + ": " + (Regex.Match(a, "\"message\":\"([^\"]*)\"").Groups[1].Value));
                return a;
            }
        }

        public void Close() { try { if (ws != null) ws.Abort(); } catch { } Closed = true; }
    }

    sealed class ChromeMirror
    {
        public Process Proc;
        public string SinkSession;                         // what Chrome says the TV is doing ("Casting screen"), null when idle
        public volatile bool SawSink;                      // the TV's name has been listed by Chrome at least once
        public readonly List<string> Sinks = new List<string>();
        public string LastIssue = "";
        public string Exe;
        CdpClient cdp;
        string sinkName;
        readonly object lk = new object();
        readonly ManualResetEvent changed = new ManualResetEvent(false);

        [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr l);
        delegate bool EnumProc(IntPtr h, IntPtr l);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int cmd);

        public static string Find()
        {
            foreach (string root in new[] { Environment.GetEnvironmentVariable("ProgramFiles"), Environment.GetEnvironmentVariable("ProgramFiles(x86)"), Environment.GetEnvironmentVariable("LOCALAPPDATA") })
            {
                if (string.IsNullOrEmpty(root)) continue;
                string p = Path.Combine(root, "Google", "Chrome", "Application", "chrome.exe");
                if (File.Exists(p)) return p;
            }
            return null;
        }

        static int FreePort()
        {
            var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            l.Start();
            int p = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            return p;
        }

        // starts the dedicated Chrome, connects DevTools and switches Cast discovery on
        public void Launch(string exe, string profile, string source, string tvName)
        {
            Exe = exe; sinkName = tvName;
            int port = FreePort();
            Directory.CreateDirectory(profile);
            var args = new List<string> { "--user-data-dir=" + profile, "--remote-debugging-port=" + port, "--no-first-run", "--no-default-browser-check", "--lang=en-US",
                "--start-minimized", "--window-size=320,200", "--disable-session-crashed-bubble", "--hide-crash-restore-bubble",
                "--auto-select-desktop-capture-source=" + source, "about:blank" };
            string xtra = Environment.GetEnvironmentVariable("BF_CHROME_EXTRA");   // debugging: more Chrome switches, separated by |
            if (!string.IsNullOrEmpty(xtra)) args.InsertRange(args.Count - 1, xtra.Split('|'));
            var psi = new ProcessStartInfo(exe, string.Join(" ", args.Select(a => CastFfmpeg.Quote(a)).ToArray()));
            psi.UseShellExecute = false;
            Proc = Process.Start(psi);
            CastJob.Assign(Proc);
            string wsUrl = null;
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 20000 && wsUrl == null)
            {
                if (Proc.HasExited) throw new CastFallback("Chrome exited at start.");
                try
                {
                    var req = (System.Net.HttpWebRequest)System.Net.WebRequest.Create("http://127.0.0.1:" + port + "/json");
                    req.Timeout = 1500;
                    using (var rs = new StreamReader(req.GetResponse().GetResponseStream()))
                    {
                        var list = new JavaScriptSerializer().DeserializeObject(rs.ReadToEnd()) as object[];
                        foreach (object o in list ?? new object[0])
                        {
                            var d = o as Dictionary<string, object>;
                            if (d != null && d.ContainsKey("type") && d["type"].ToString() == "page" && d.ContainsKey("webSocketDebuggerUrl")) { wsUrl = d["webSocketDebuggerUrl"].ToString(); break; }
                        }
                    }
                }
                catch { Thread.Sleep(200); }
            }
            if (wsUrl == null) throw new CastFallback("Chrome's DevTools did not come up.");
            cdp = new CdpClient();
            cdp.OnEvent = OnEvent;
            cdp.Connect(wsUrl);
            cdp.Call("Cast.enable", "{}", 8000);
        }

        // the window only exists because DevTools needs a page to talk to. Chrome finds TVs only while that window is on the desktop (a window
        // parked off screen finds none; a minimized one does), so it starts minimized and is hidden once the cast is running
        public void HideWindow()
        {
            uint pid = (uint)Proc.Id;
            EnumWindows(delegate (IntPtr h, IntPtr l)
            {
                uint p; GetWindowThreadProcessId(h, out p);
                if (p == pid) ShowWindow(h, 0);
                return true;
            }, IntPtr.Zero);
        }

        void OnEvent(string method, Dictionary<string, object> p)
        {
            if (method == "Cast.sinksUpdated" && p != null && p.ContainsKey("sinks"))
            {
                var names = new List<string>();
                string session = null;
                bool seen = false;
                foreach (object o in (System.Collections.IEnumerable)p["sinks"])
                {
                    var d = o as Dictionary<string, object>;
                    if (d == null) continue;
                    string n = d.ContainsKey("name") ? d["name"].ToString() : "";
                    names.Add(n);
                    if (string.Equals(n, sinkName, StringComparison.OrdinalIgnoreCase)) { seen = true; session = d.ContainsKey("session") && d["session"] != null ? d["session"].ToString() : null; }
                }
                lock (lk) { Sinks.Clear(); Sinks.AddRange(names); if (seen) SawSink = true; SinkSession = session; }
                changed.Set();
            }
            else if (method == "Cast.issueUpdated" && p != null && p.ContainsKey("issueMessage")) { LastIssue = p["issueMessage"].ToString(); changed.Set(); }
        }

        public bool SinkVisible { get { lock (lk) return Sinks.Any(n => string.Equals(n, sinkName, StringComparison.OrdinalIgnoreCase)); } }

        // Chrome's own discovery is slow and now and then misses a TV on its first try: switch it off and on again every few seconds
        public bool WaitForSink(int ms, Func<bool> cancelled)
        {
            var sw = Stopwatch.StartNew();
            int lastKick = 0;
            while (sw.ElapsedMilliseconds < ms)
            {
                if (SinkVisible) return true;
                if (cancelled()) return false;
                if (Proc.HasExited || cdp.Closed) throw new CastFallback("Chrome closed.");
                if (sw.ElapsedMilliseconds - lastKick > 8000)
                {
                    lastKick = (int)sw.ElapsedMilliseconds;
                    try { cdp.Call("Cast.disable", "{}", 4000); cdp.Call("Cast.enable", "{}", 4000); } catch (CastFallback) { }
                }
                Thread.Sleep(150);
            }
            return SinkVisible;
        }

        public void StartMirroring()
        {
            cdp.Call("Cast.startDesktopMirroring", "{\"sinkName\":\"" + CastSession.Esc(sinkName) + "\"}", 15000);
        }

        public bool WaitForSession(int ms, Func<bool> cancelled)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < ms)
            {
                lock (lk) if (SinkSession != null) return true;
                if (cancelled()) return false;
                if (Proc.HasExited || cdp.Closed) throw new CastFallback("Chrome closed.");
                Thread.Sleep(100);
            }
            return false;
        }

        public bool Alive { get { return Proc != null && !Proc.HasExited && !cdp.Closed; } }
        public string Session { get { lock (lk) return SinkSession; } }

        public void Stop()
        {
            try { if (cdp != null && !cdp.Closed && sinkName != null) { cdp.Call("Cast.stopCasting", "{\"sinkName\":\"" + CastSession.Esc(sinkName) + "\"}", 3000); Thread.Sleep(600); } } catch { }
            try { if (cdp != null) cdp.Close(); } catch { }
            Process p = Proc;
            if (p != null)
            {
                try { if (!p.HasExited) { var k = Process.Start(new ProcessStartInfo("taskkill", "/F /T /PID " + p.Id) { CreateNoWindow = true, UseShellExecute = false }); k.WaitForExit(3000); } } catch { }
                try { if (!p.HasExited) p.Kill(); } catch { }
                try { p.WaitForExit(2000); } catch { }
            }
        }
    }

    static class CastPeek
    {
        // what the TV is running right now (display names), read over a second Cast connection; "" = nothing
        public static string Apps(CastTv tv)
        {
            string result = null;
            var done = new ManualResetEvent(false);
            var link = new CastLink();
            try
            {
                link.OnMessage = delegate (CastPb.Msg m)
                {
                    if (m.Ns != CastLink.NsRecv || !m.Json.Contains("RECEIVER_STATUS")) return;
                    var names = new List<string>();
                    foreach (Match x in Regex.Matches(m.Json, "\"displayName\":\"([^\"]*)\"")) names.Add(x.Groups[1].Value);
                    result = string.Join(",", names.ToArray());
                    done.Set();
                };
                link.Connect(tv.Host, tv.Port, 6000);
                link.Send("receiver-0", CastLink.NsConn, "{\"type\":\"CONNECT\"}");
                link.Send("receiver-0", CastLink.NsRecv, "{\"type\":\"GET_STATUS\",\"requestId\":" + link.NextId() + "}");
                done.WaitOne(5000);
            }
            catch (Exception ex) { return "error " + ex.Message; }
            finally { try { link.Close(); } catch { } }
            return result ?? "no answer";
        }
    }

    // batteryfloat.exe --cast-test <result.txt> <TV name part> <seconds> file <video file>   |   ... live
    // A short cast of NEUTRAL content to one TV, for trying the pipeline on real hardware without touching the screen: the video file,
    // or a generated test pattern (ffmpeg lavfi) through the live path. Logs the TV's media status and stops after <seconds>. Never
    // casts the screen or a window, and refuses anything that looks like a speaker.
    static class CastTest
    {
        public static int Run(string[] args)
        {
            var log = new StringBuilder();
            Action<string> L = delegate (string s) { lock (log) log.AppendLine(DateTime.Now.ToString("HH:mm:ss.fff") + "  " + s); };
            int rc = 1;
            try
            {
                Native.SetProcessDPIAware();   // physical pixel sizes for the screen, as the widget itself runs
                CastMute.RestoreStale();
                string name = args[2].ToLowerInvariant();
                int secs = Math.Max(3, Math.Min(600, int.Parse(args[3])));
                bool mirror = args[4] == "mirror" || args[4] == "mirror-q" || args[4] == "mirror-sync" || args[4] == "mirror-loop" || args[4] == "mirror-audio" || args[4] == "mirror-audio0", mscreen = args[4] == "mirror-screen" || args[4] == "mirror-screen-sine" || args[4] == "mirror-win";
                if (mirror || mscreen) CastSession.Engine = "mirror";
                if (args[4] == "clock") CastSession.Engine = "chrome";
                bool live = args[4] == "live" || mirror, clock = args[4] == "clock";
                string file = live ? null : (args.Length > 5 ? args[5] : null);
                if (clock) file = null;
                if (!live && !clock && !mscreen && (file == null || !File.Exists(file))) { L("no such file"); File.WriteAllText(args[1], log.ToString(), new UTF8Encoding(true)); return 2; }
                if (name.Contains("speaker")) { L("refusing a speaker"); File.WriteAllText(args[1], log.ToString(), new UTF8Encoding(true)); return 2; }
                var sc = new CastScanner();
                sc.Start(8000);
                var sw = Stopwatch.StartNew();
                while (sc.Scanning && sw.ElapsedMilliseconds < 12000) Thread.Sleep(100);
                CastTv tv = sc.Shown().FirstOrDefault(x => x.Name.ToLowerInvariant().Contains(name));
                if (tv == null) { L("TV not found among: " + string.Join(", ", sc.Shown().Select(x => x.Name).ToArray())); File.WriteAllText(args[1], log.ToString(), new UTF8Encoding(true)); return 2; }
                L("TV " + tv.Name + " " + tv.Model + " " + tv.Host);
                Process clockProc = null;
                CastTarget tgt;
                if (clock)
                {
                    // a throwaway Chrome window showing a clock page (title "cast clock test"): the only thing this test ever casts
                    string chromeExe = ChromeMirror.Find();
                    string page = args.Length > 5 ? args[5] : "";
                    if (chromeExe == null || !File.Exists(page)) { L("need Chrome and the clock page"); File.WriteAllText(args[1], log.ToString(), new UTF8Encoding(true)); return 2; }
                    string prof2 = Path.Combine(Path.GetTempPath(), "bf-clock-" + Guid.NewGuid().ToString("N").Substring(0, 6));
                    clockProc = Process.Start(new ProcessStartInfo(chromeExe, "--user-data-dir=\"" + prof2 + "\" --no-first-run --no-default-browser-check --window-size=1280,720 \"file:///" + page.Replace('\\', '/') + "\"") { UseShellExecute = false });
                    Thread.Sleep(3500);
                    tgt = new CastTarget(); tgt.Screen = false; tgt.Title = "cast clock test"; tgt.App = "Chrome";
                }
                else if (args[4] == "mirror-win")
                {
                    // "This app": the first usable window whose title contains BF_WINTITLE (a window the user opened; nothing is opened here)
                    string wt = (Environment.GetEnvironmentVariable("BF_WINTITLE") ?? "").ToLowerInvariant();
                    var ws = wt.Length == 0 ? null : CastWin.List(Process.GetCurrentProcess().Id).FirstOrDefault(x => x.Title.ToLowerInvariant().Contains(wt));
                    if (ws == null) { L("no window with BF_WINTITLE=" + wt); File.WriteAllText(args[1], log.ToString(), new UTF8Encoding(true)); return 2; }
                    L("window: " + ws.Title + " (" + ws.App + ")");
                    tgt = CastWin.ForWindow(ws.Hwnd);
                }
                else tgt = live || mscreen ? CastWin.ForScreen() : CastTarget.ForFile(file);
                CastSession s = new CastSession(tv, tgt), s2 = null;
                s2 = s;
                if (clock) s.ChromeSource = "cast clock test";
                if (live) s.TestVideo = mirror ? "testsrc2=size=1280x720:rate=30" : "testsrc=size=1280x720:rate=30";
                if (args[4] == "mirror-sync")
                {
                    // a white flash for 3 frames at the start of every second, a 50 ms 1 kHz beep (pitch: BF_TONE) at the same media time
                    s.SyncStamps = true;
                    s.TestVideo = "nullsrc=size=1280x720:rate=30,geq=lum='if(lt(mod(T,1),0.09),235,16)':cb=128:cr=128";
                }
                if (args[4] == "mirror-q")
                {
                    // the picture-quality run: 1920x1080 at the cast's frame rate (BF_FPS, default the preset's), a bar sweeping across at speed, a frame counter, a white
                    // strip that flashes for 0.1 s every second together with a beep of BF_TONE Hz; the encoder is the one a real cast would use (BF_ENC to pin one)
                    string ffq = s.Ffmpeg ?? CastFfmpeg.Find();
                    s.MirrorEncoder = Environment.GetEnvironmentVariable("BF_ENC") ?? (ffq == null ? "x264" : CastMirrorEnc.Pick(ffq, s.MirrorFps, s.MirrorKbps));
                    s.TestVideo = "testsrc2=size=1920x1080:rate=" + s.MirrorFps + ",drawbox=x=0:y=0:w=iw:h=60:color=white:t=fill:enable='lt(mod(t,1),0.1)'";
                    L("quality run: " + s.MirrorFps + " fps, " + s.MirrorKbps + " kbps, encoder " + s.MirrorEncoder + ", tone " + (Environment.GetEnvironmentVariable("BF_TONE") ?? "440") + " Hz");
                }
                if (args[4] == "mirror-loop") s.ForceLoopback = true;
                if (args[4] == "mirror-audio") { s.AudioOnly = true; s.AudioApp = true; }
                if (args[4] == "mirror-audio0") s.AudioOnly = true;
                if (args[4] == "mirror-screen-sine") s.MirrorTestAudio = "sine=frequency=440:sample_rate=48000";
                if (mirror) { s.MirrorKindForced = true; if (args[4] == "mirror-sync") s.MirrorTestAudio = "aevalsrc='if(lt(mod(t,1),0.05),0.8*sin(2*PI*" + (Environment.GetEnvironmentVariable("BF_TONE") ?? "1000") + "*t),0)':s=48000:c=stereo"; else if (!s.ForceLoopback) s.MirrorTestAudio = "sine=frequency=" + (Environment.GetEnvironmentVariable("BF_TONE") ?? "440") + ":sample_rate=48000"; if (args.Length > 5) s.TargetDelayMs = int.Parse(args[5]); }
                if (mscreen && args.Length > 5) s.TargetDelayMs = int.Parse(args[5]);
                s.OnState = delegate (CastSession x, string st, string m) { L("STATE " + st + "  " + m); };
                s.Trace = delegate (string j)
                {
                    L("MEDIA " + (j.Length > 260 ? j.Substring(0, 260) + "..." : j));
                    Match cm = Regex.Match(j, "\"playerState\":\"PLAYING\",\"currentTime\":([0-9.]+)");
                    if (!cm.Success) cm = Regex.Match(j, "\"currentTime\":([0-9.]+),\"[a-zA-Z]*\":.*\"playerState\":\"PLAYING\"");
                    if (cm.Success && s2 != null && s2.Http != null && s2.Http.FirstGet != DateTime.MaxValue && live)
                        L("LAGSAMPLE  since first pull " + (DateTime.Now - s2.Http.FirstGet).TotalSeconds.ToString("0.00") + " s, TV at " + cm.Groups[1].Value + " s");
                };
                s.Start();
                var t0 = Stopwatch.StartNew();
                while (s.State != "casting" && s.State != "error" && s.State != "stopped" && t0.ElapsedMilliseconds < 40000) Thread.Sleep(100);
                L("reached " + s.State + " after " + t0.ElapsedMilliseconds + " ms  firstFrame=" + s.FirstFrameMs + " ms  kind=" + s.MirrorKind + "  engine=" + s.EngineUsed + " mode=" + s.FileMode + " why=" + s.FileWhy + " variant=" + s.Variant + " note=" + s.Note + " msg=" + s.Message);
                if (s.State == "casting")
                {
                    L("TV is running: [" + CastPeek.Apps(tv) + "]");
                    var play = Stopwatch.StartNew();
                    while (play.ElapsedMilliseconds < secs * 1000L && s.State == "casting")
                    {
                        Thread.Sleep(2000);
                        L("tick  state=" + s.State + (s.Hub != null ? "  hubFragments=" + s.Hub.Fragments : "") + (s.Http != null ? "  gets=" + s.Http.Gets : ""));
                        if (s.Snd != null) L("mirror " + s.Snd.Stats() + " rxRtcp=" + s.Snd.RxPackets);
                    }
                    rc = 0;
                    if (args[4] == "mirror-q" && s.Snd != null && s.Pipe != null)
                    {
                        // what the TV really received: frames sent / played (the receiver's own event log) per second, the share it asked again for, its acks
                        CsStream vq = s.Snd.Streams.FirstOrDefault(x => x.Name == "video");
                        double sec = Math.Max(1, play.ElapsedMilliseconds / 1000.0 - 1);
                        if (vq != null)
                            L("RESULT " + s.MirrorFps + " fps/" + s.MirrorKbps + " kbps/" + s.MirrorKind + ": sent " + vq.Frames + " frames = " + (vq.Frames / sec).ToString("0.0") + " fps, " + (vq.Octets * 8 / sec / 1e6).ToString("0.0") + " Mbit/s; TV played " + vq.PlayN + " frames = " + (vq.PlayN / sec).ToString("0.0") + " fps (late mean " + (vq.PlayN > 0 ? (vq.PlaySum / vq.PlayN).ToString("0") : "-") + " ms, max " + vq.PlayMax + "); packets " + vq.Packets + ", asked again " + vq.Nacks + ", resent " + vq.Retransmits + "; acked up to frame " + vq.Checkpoint + " of " + vq.NextFrame + "; encoder fps " + s.VideoFpsNow.ToString("0.0") + "; quality " + s.Tier + (s.QualityNote.Length > 0 ? " [" + s.QualityNote + "]" : ""));
                    }
                }
                if (s.Snd != null) lock (s.Snd.RtcpSeen) foreach (var kv in s.Snd.RtcpSample) L("RTCP " + kv.Key + " " + kv.Value);
                if (s.Pipe != null) L("ffmpeg stderr: " + s.Pipe.LastError);
                if (s.Snd != null) lock (s.Snd.RtcpSeen) if (s.Snd.ClockOffs.Count > 0) L("TV clock minus ours (ms): n=" + s.Snd.ClockOffs.Count + " min=" + (s.Snd.ClockOffs.Min() * 1000).ToString("0") + " max=" + (s.Snd.ClockOffs.Max() * 1000).ToString("0") + " first=" + (s.Snd.ClockOffs[0] * 1000).ToString("0"));
                if (s.Snd != null) L("last audio feedback " + s.Snd.LastAudioFb);
                if (s.Pipe != null && s.Pipe.SyncStamps) L("sync stamps: later stream arrived up to " + (s.Pipe.SyncSkew * 1000).ToString("0") + " ms behind the shared origin; audio shift " + (Environment.GetEnvironmentVariable("BF_ASHIFT") ?? "0") + " ms");
                if (s.Snd != null && s.Snd.FbDbg != null) lock (s.Snd.FbDbg) { string last = ""; int cnt = 0; foreach (string fl in s.Snd.FbDbg) { string[] kp = fl.Split('	'); if (kp[1] == last) { cnt++; continue; } if (cnt > 0) L("   ... x" + cnt); L("FB " + kp[0]); last = kp[1]; cnt = 0; } if (cnt > 0) L("   ... x" + cnt); }
                if (s.Snd != null) lock (s.Snd.FrameDbg) for (int di = 120; di < Math.Min(140, s.Snd.FrameDbg.Count); di++) L("FR " + s.Snd.FrameDbg[di]);
                if (s.Http != null) lock (s.Http.Log) foreach (string h in s.Http.Log.Take(25)) L("HTTP " + h);
                s.Stop(true);
                L("stopped: state=" + s.State + " " + s.Message);
                Thread.Sleep(1500);
                L("TV is running after the stop: [" + CastPeek.Apps(tv) + "]");
                L("ffmpeg processes left: " + Process.GetProcessesByName("ffmpeg").Length);
                if (clockProc != null) try { Process.Start(new ProcessStartInfo("taskkill", "/F /T /PID " + clockProc.Id) { CreateNoWindow = true, UseShellExecute = false }).WaitForExit(4000); } catch { }
            }
            catch (Exception ex) { L("EXCEPTION " + ex); }
            File.WriteAllText(args[1], log.ToString(), new UTF8Encoding(true));
            return rc;
        }
    }

    // ---------------------------------------------------------------- diagnostics

    static class Dump
    {
        public static int Run(string path)
        {
            var sb = new StringBuilder();
            sb.AppendLine("Battery Float diagnostic  " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  on " + Environment.MachineName);
            Snapshot s = Pnp.Scan();
            sb.AppendLine();
            sb.AppendLine("Bluetooth devices (" + s.Bt.Count + "):");
            foreach (BtDevice d in s.Bt)
                sb.AppendLine(string.Format("  {0,-3} {1}  connected={2}  container={3}  {4}", d.Ble ? "LE" : "BR", d.Mac,
                    d.Connected.HasValue ? d.Connected.Value.ToString() : "?", d.Container, d.Name));
            sb.AppendLine();
            sb.AppendLine("Devices with a Windows battery value (" + s.Batteries.Count + "):");
            foreach (BatteryNode b in s.Batteries)
                sb.AppendLine(string.Format("  {0}%  connected={1}  {2}  [{3}]", b.Battery, b.Connected.HasValue ? b.Connected.Value.ToString() : "?", b.Name, b.Id));
            sb.AppendLine();
            sb.AppendLine("Paired Apple audio devices (" + s.Apple.Count + "):");
            foreach (AppleDev a in s.Apple)
                sb.AppendLine(string.Format("  {0}  pid=0x{1:X4} ({2})  connected={3}  {4}", a.Mac, a.Pid, Models.Name(a.Pid), a.Connected, a.Name));

            sb.AppendLine();
            sb.AppendLine("Drives (bus: 7 USB, 0xC SD, 0xD MMC, 0x11 NVMe, 0xB SATA, 0xE/0xF virtual):");
            var dlog = new List<string>();
            List<DriveItem> drives = Drives.Scan(dlog);
            foreach (string l in dlog) sb.AppendLine("  " + l);
            foreach (DriveItem d in drives)
                sb.AppendLine(string.Format("  shown: {0} {1}  {2} free of {3}", d.Letter, d.Label, Drives.Size(d.Free), Drives.Size(d.Total)));

            sb.AppendLine();
            sb.AppendLine("PlayStation controllers (DualSense / Edge, HID input report status byte):");
            var plog = new List<string>();
            List<PadReading> pads = Pads.Read(plog);
            foreach (string l in plog) sb.AppendLine("  " + l);
            foreach (PadReading p in pads)
                sb.AppendLine(string.Format("  shown: {0} {1}%  {2}  {3}", p.Name, p.Pct, p.Usb ? "USB" : "Bluetooth",
                    p.Full ? "fully charged" : (p.Charging ? "charging" : "discharging")));
            if (plog.Count == 0) sb.AppendLine("  (no DualSense found)");

            var scanner = new AppleScanner();
            scanner.SetSnapshot(s);
            var lines = new List<string>();
            var seen = new HashSet<string>();
            scanner.Trace = delegate (AppleReading r, bool connected, string why)
            {
                lock (lines)
                {
                    string k = r.Hex + why;
                    if (!seen.Add(k) || lines.Count > 60) return;
                    lines.Add(string.Format("  {0:HH:mm:ss} {1}  [{2}...]  -> {3}", r.At, r.Describe(), r.Hex, why));
                }
            };
            var t = new Thread(delegate () { scanner.EnsureRunning(true); });
            t.SetApartmentState(ApartmentState.MTA);
            t.Start();
            t.Join();
            Thread.Sleep(12000);
            string status = scanner.Status;
            scanner.EnsureRunning(false);

            sb.AppendLine();
            sb.AppendLine("Apple battery broadcasts in 12 s (watcher " + status + (scanner.LastError != null ? ", error " + scanner.LastError : "") + "):");
            lock (lines) foreach (string l in lines) sb.AppendLine(l);
            if (lines.Count == 0) sb.AppendLine("  (none)");
            Dictionary<int, AppleReading> final = scanner.Copy();
            sb.AppendLine();
            sb.AppendLine("Readings kept:");
            foreach (var kv in final) sb.AppendLine("  " + kv.Value.Describe());
            try
            {
                File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));
                return 0;
            }
            catch { return 1; }
        }
    }

    static class Program
    {
        [STAThread]
        static int Main(string[] args)
        {
            if (args.Length >= 1 && args[0] == "--dump")
                return Dump.Run(args.Length >= 2 ? args[1] : Path.Combine(Path.GetTempPath(), "batteryfloat-dump.txt"));
            if (args.Length >= 2 && args[0] == "--demo") return Island.Demo(args[1]);
            if (args.Length >= 2 && args[0] == "--discover") return CastScanner.Discover(args[1]);
            if (args.Length >= 5 && args[0] == "--cast-test") return CastTest.Run(args);
            if (args.Length >= 3 && args[0] == "--cast-peek")
            {
                var sc = new CastScanner(); sc.Start(6000);
                var w = Stopwatch.StartNew();
                while (sc.Scanning && w.ElapsedMilliseconds < 9000) Thread.Sleep(100);
                CastTv tv = sc.Shown().FirstOrDefault(x => x.Name.ToLowerInvariant().Contains(args[2].ToLowerInvariant()));
                File.WriteAllText(args[1], tv == null ? "TV not found among: " + string.Join(", ", sc.Shown().Select(x => x.Name).ToArray()) : tv.Name + " " + tv.Host + " running: [" + CastPeek.Apps(tv) + "]");
                return 0;
            }
            if (args.Length >= 2 && args[0] == "--cast-demo") return Island.CastDemo(args[1]);
            if (args.Length >= 2 && args[0] == "--check-login") { File.WriteAllText(args[1], Accounts.Check()); return 0; }
            if (args.Length >= 1 && (args[0] == "--switch" || args[0] == "--accounts" || args[0] == "--guard" || args[0] == "--test-guard"))
            {
                ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | (SecurityProtocolType)12288;
                try
                {
                    if (args[0] == "--switch") return Cli.Switch(args.Length >= 2 ? args[1] : "next");
                    if (args[0] == "--accounts") return Cli.List();
                    if (args[0] == "--test-guard" && args.Length >= 2) return Cli.TestGuard(args[1]);
                    if (args[0] == "--guard" && args.Length >= 4) return Cli.Guard(args[1], args[2], int.Parse(args[3]));
                }
                catch (Exception ex) { Console.WriteLine("Battery Code: " + ex.GetType().Name + " " + ex.Message); return 1; }
                return 2;
            }
            if (args.Length >= 1 && args[0] == "--pinned-demo") Island.FakeDevices = true;
            bool pinned = args.Length >= 1 && (args[0] == "--pinned" || args[0] == "--pinned-demo");

            bool created;
            using (var single = new Mutex(true, @"Local\BatteryFloat.Single", out created))
            {
                if (!created) { try { Cli.Ping(); } catch { } return 0; }
                Native.SetProcessDPIAware();
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Settings cfg = Settings.Load();
                ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | (SecurityProtocolType)12288;   // TLS 1.2 + 1.3
                if (cfg.RestorePending) KeepAwake.Restore(cfg);   // crash safety: keep awake does not survive a restart
                cfg.Save();
                try { AutoStart.Set(cfg.Autostart); } catch { }   // re-register every start (keeps the path right)
                var island = new Island(cfg, pinned);
                island.MakeTray();
                island.Show();
                Application.Run(new ApplicationContext());
                GC.KeepAlive(island);
                GC.KeepAlive(single);
            }
            return 0;
        }
    }
}
