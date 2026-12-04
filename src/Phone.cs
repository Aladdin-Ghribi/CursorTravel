// Android support: bundled adb + scrcpy-server, driving a virtual HID mouse and keyboard.
// The wire format follows scrcpy v5.0.1 (Apache-2.0); the server rejects any other version.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace CursorTravel
{
    public static class Hid
    {
        public const int KeyboardId = 1, MouseId = 2;

        public static readonly byte[] KeyboardDescriptor = {
            0x05, 0x01, 0x09, 0x06, 0xA1, 0x01,
            0x05, 0x07, 0x19, 0xE0, 0x29, 0xE7, 0x15, 0x00, 0x25, 0x01, 0x75, 0x01, 0x95, 0x08, 0x81, 0x02,
            0x75, 0x08, 0x95, 0x01, 0x81, 0x01,
            0x05, 0x08, 0x19, 0x01, 0x29, 0x05, 0x75, 0x01, 0x95, 0x05, 0x91, 0x02,
            0x75, 0x03, 0x95, 0x01, 0x91, 0x01,
            0x05, 0x07, 0x19, 0x00, 0x29, 0x65, 0x15, 0x00, 0x25, 0x65, 0x75, 0x08, 0x95, 0x06, 0x81, 0x00,
            0xC0 };

        public static readonly byte[] MouseDescriptor = {
            0x05, 0x01, 0x09, 0x02, 0xA1, 0x01, 0x09, 0x01, 0xA1, 0x00,
            0x05, 0x09, 0x19, 0x01, 0x29, 0x05, 0x15, 0x00, 0x25, 0x01, 0x95, 0x05, 0x75, 0x01, 0x81, 0x02,
            0x95, 0x01, 0x75, 0x03, 0x81, 0x01,
            0x05, 0x01, 0x09, 0x30, 0x09, 0x31, 0x09, 0x38, 0x15, 0x81, 0x25, 0x7F, 0x75, 0x08, 0x95, 0x03, 0x81, 0x06,
            0x05, 0x0C, 0x0A, 0x38, 0x02, 0x15, 0x81, 0x25, 0x7F, 0x75, 0x08, 0x95, 0x01, 0x81, 0x06,
            0xC0, 0xC0 };

        public static byte[] Create(int id, string name, byte[] descriptor)
        {
            byte[] n = Encoding.ASCII.GetBytes(name);
            List<byte> m = new List<byte>();
            m.Add(12); // UHID_CREATE
            Add16(m, id);
            Add16(m, 0); // vendor
            Add16(m, 0); // product
            m.Add((byte)n.Length);
            m.AddRange(n);
            Add16(m, descriptor.Length);
            m.AddRange(descriptor);
            return m.ToArray();
        }

        public static byte[] Input(int id, byte[] data)
        {
            List<byte> m = new List<byte>();
            m.Add(13); // UHID_INPUT
            Add16(m, id);
            Add16(m, data.Length);
            m.AddRange(data);
            return m.ToArray();
        }

        static void Add16(List<byte> m, int v)
        {
            m.Add((byte)(v >> 8));
            m.Add((byte)v);
        }

        public static byte[] MouseReport(int buttons, int dx, int dy, int wheel, int pan)
        {
            return Input(MouseId, new byte[] { (byte)buttons, Signed(dx), Signed(dy), Signed(wheel), Signed(pan) });
        }

        static byte Signed(int v)
        {
            return unchecked((byte)(sbyte)Math.Max(-127, Math.Min(127, v)));
        }

        // Windows scan code (set 1) to USB HID usage. Modifiers are returned as 0xE0..0xE7.
        static readonly Dictionary<int, int> plain = Table(
            "01:29 02:1E 03:1F 04:20 05:21 06:22 07:23 08:24 09:25 0A:26 0B:27 0C:2D 0D:2E 0E:2A 0F:2B " +
            "10:14 11:1A 12:08 13:15 14:17 15:1C 16:18 17:0C 18:12 19:13 1A:2F 1B:30 1C:28 1D:E0 " +
            "1E:04 1F:16 20:07 21:09 22:0A 23:0B 24:0D 25:0E 26:0F 27:33 28:34 29:35 2A:E1 2B:31 " +
            "2C:1D 2D:1B 2E:06 2F:19 30:05 31:11 32:10 33:36 34:37 35:38 36:E5 37:55 38:E2 39:2C 3A:39 " +
            "3B:3A 3C:3B 3D:3C 3E:3D 3F:3E 40:3F 41:40 42:41 43:42 44:43 45:48 46:47 " +
            "47:5F 48:60 49:61 4A:56 4B:5C 4C:5D 4D:5E 4E:57 4F:59 50:5A 51:5B 52:62 53:63 56:64 57:44 58:45");

        static readonly Dictionary<int, int> extended = Table(
            "1C:58 1D:E4 35:54 36:E5 37:46 38:E6 45:53 46:48 47:4A 48:52 49:4B 4B:50 4D:4F 4F:4D 50:51 51:4E 52:49 53:4C " +
            "5B:E3 5C:E7 5D:65");

        static Dictionary<int, int> Table(string s)
        {
            Dictionary<int, int> d = new Dictionary<int, int>();
            foreach (string pair in s.Split(new char[] { ' ' }, StringSplitOptions.RemoveEmptyEntries))
                d.Add(Convert.ToInt32(pair.Substring(0, 2), 16), Convert.ToInt32(pair.Substring(3), 16));
            return d;
        }

        public static int Usage(KeyInfo k)
        {
            int u;
            // Scan codes above 0xFF are synthetic (e.g. the extra Ctrl that comes with AltGr).
            if (k.Scan <= 0 || k.Scan > 0xFF) return 0;
            return (k.Extended ? extended : plain).TryGetValue(k.Scan, out u) ? u : 0;
        }
    }

    public class KeyboardState
    {
        int modifiers;
        readonly List<int> keys = new List<int>();

        /// <summary>Returns the new 8-byte report, or null if nothing changed.</summary>
        public byte[] Apply(int usage, bool down)
        {
            if (usage >= 0xE0)
            {
                int bit = 1 << (usage - 0xE0);
                int next = down ? modifiers | bit : modifiers & ~bit;
                if (next == modifiers) return null;
                modifiers = next;
            }
            else if (down)
            {
                if (usage == 0 || keys.Contains(usage)) return null; // Android does its own key repeat
                keys.Add(usage);
            }
            else if (!keys.Remove(usage)) return null;
            return Report();
        }

        public byte[] Clear()
        {
            modifiers = 0;
            keys.Clear();
            return Report();
        }

        byte[] Report()
        {
            byte[] r = new byte[8];
            r[0] = (byte)modifiers;
            for (int i = 0; i < 6; i++)
                r[2 + i] = keys.Count > 6 ? (byte)1 : (i < keys.Count ? (byte)keys[i] : (byte)0);
            return r;
        }
    }

    /// <summary>
    /// Android never reports where its pointer is, so we estimate its distance from the edge that
    /// faces the PC. Clamping at that edge lets the estimate correct itself.
    /// </summary>
    public class PointerEstimate
    {
        readonly Side side;
        readonly int extent, push;
        int depth, over;

        public PointerEstimate(Side side, int extent, int push)
        {
            this.side = side;
            this.extent = extent;
            this.push = push;
        }

        public void Reset() { depth = 0; over = 0; }

        public bool Move(int dx, int dy)
        {
            // Positive "away" moves deeper into the phone, further from the PC.
            int away = side == Side.Left ? -dx : side == Side.Right ? dx : side == Side.Top ? -dy : dy;
            depth += away;
            if (depth < 0)
            {
                over -= depth;
                depth = 0;
            }
            else if (away > 0) over = 0;
            if (depth > extent) depth = extent;
            return over > push;
        }
    }

    public static class Adb
    {
        public const int ServerPort = 45783; // private, so another adb on this PC is left alone

        public static string Folder
        {
            get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "tools"); }
        }

        public static bool Available
        {
            get { return File.Exists(Path.Combine(Folder, "adb.exe")) && File.Exists(Path.Combine(Folder, "scrcpy-server")); }
        }

        /// <summary>endOfOutput, when given, receives one event per stream that is set at end of stream.</summary>
        public static Process Start(string args, StringBuilder output, ManualResetEvent[] endOfOutput = null)
        {
            ProcessStartInfo i = new ProcessStartInfo(Path.Combine(Folder, "adb.exe"), args);
            i.UseShellExecute = false;
            i.CreateNoWindow = true;
            i.RedirectStandardOutput = true;
            i.RedirectStandardError = true;
            i.WorkingDirectory = Folder;
            i.EnvironmentVariables["ANDROID_ADB_SERVER_PORT"] = ServerPort.ToString();
            Process p = new Process();
            p.StartInfo = i;
            Func<int, DataReceivedEventHandler> reader = delegate(int stream)
            {
                return delegate(object s, DataReceivedEventArgs e)
                {
                    if (e.Data == null)
                    {
                        if (endOfOutput != null) endOfOutput[stream].Set();
                        return;
                    }
                    lock (output)
                    {
                        if (output.Length > 8000) output.Remove(0, 4000);
                        output.AppendLine(e.Data);
                    }
                };
            };
            p.OutputDataReceived += reader(0);
            p.ErrorDataReceived += reader(1);
            p.Start();
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            return p;
        }

        public static string Run(string args, int timeoutMs = 15000)
        {
            StringBuilder o = new StringBuilder();
            ManualResetEvent[] end = { new ManualResetEvent(false), new ManualResetEvent(false) };
            using (Process p = Start(args, o, end))
            {
                if (!p.WaitForExit(timeoutMs))
                {
                    try { p.Kill(); }
                    catch (Exception) { }
                    throw new TimeoutException("adb did not answer");
                }
                // The process can exit before its last lines are read. The adb daemon started by
                // start-server may hold the pipes open, so do not wait for those commands.
                if (args != "start-server" && args != "kill-server")
                    foreach (ManualResetEvent e in end) e.WaitOne(1500); // one at a time: also runs on the UI thread
                lock (o) return o.ToString();
            }
        }

        static bool IsAddress(string a)
        {
            return Regex.IsMatch(a, @"^\d{1,3}(\.\d{1,3}){3}:\d{1,5}$");
        }

        /// <summary>Manual fallback for networks where the phone cannot be discovered.</summary>
        public static string Connect(string address)
        {
            address = address.Trim();
            if (!IsAddress(address)) return "Enter the address like 192.168.1.20:37123";
            try
            {
                Run("start-server");
                string r = Run("connect " + address, 10000);
                return r.Contains("connected to") ? "Connected. The phone will be ready in a few seconds."
                    : "Could not connect (pair the phone first): " + r.Trim();
            }
            catch (Exception e) { return "Could not connect: " + e.Message; }
        }

        public static string Pair(string address, string code)
        {
            address = address.Trim();
            code = code.Trim();
            if (!IsAddress(address)) return "Enter the address like 192.168.1.20:37123";
            if (!Regex.IsMatch(code, @"^\d{6}$")) return "The pairing code is 6 digits";
            try
            {
                Run("start-server");
                string r = Run("pair " + address + " " + code, 20000);
                return r.Contains("Successfully paired") ? "Paired. The phone will connect in a few seconds." : "Pairing failed: " + r.Trim();
            }
            catch (Exception e) { return "Pairing failed: " + e.Message; }
        }

        public static List<string> ReadyDevices(string devicesOutput)
        {
            List<string> r = new List<string>();
            foreach (Match m in Regex.Matches(devicesOutput, @"^(\S+)\tdevice\s*$", RegexOptions.Multiline))
                r.Add(m.Groups[1].Value);
            return r;
        }

        public static List<string> MdnsAddresses(string mdnsOutput)
        {
            List<string> r = new List<string>();
            foreach (Match m in Regex.Matches(mdnsOutput, @"_adb-tls-connect\._tcp\.?\s+(\d{1,3}(?:\.\d{1,3}){3}:\d{1,5})"))
                r.Add(m.Groups[1].Value);
            return r;
        }
    }

    public class PhoneTarget : ITarget, IDisposable
    {
        const string ServerVersion = "5.0.1";
        const string RemotePath = "/data/local/tmp/cursortravel-server.jar";

        class Link
        {
            public Stream Stream;
            public SendQueue Queue;
            public volatile bool Dead;
        }

        readonly Config cfg;
        readonly Action<string> status;
        readonly object gate = new object();
        readonly KeyboardState keyboard = new KeyboardState();
        PointerEstimate estimate;
        volatile Link link;
        volatile bool disposed;
        int buttons, wheelRest, panRest;
        double restX, restY;

        public event Action Lost;

        public PhoneTarget(Config cfg, Action<string> status)
        {
            this.cfg = cfg;
            this.status = status;
            estimate = new PointerEstimate(cfg.PhoneSide, 1080, cfg.PhoneReturnPush);
        }

        public string Name { get { return "phone"; } }
        public bool Ready { get { Link l = link; return l != null && !l.Dead; } }
        public Side Side { get { return cfg.PhoneSide; } }

        public void Start()
        {
            if (!Adb.Available)
            {
                status("Phone: the tools folder is missing next to the program");
                return;
            }
            Thread t = new Thread(Run);
            t.IsBackground = true;
            t.Start();
        }

        void Run()
        {
            while (!disposed)
            {
                try
                {
                    string serial = FindDevice();
                    if (serial == null) status("Phone: not found (turn on Wireless debugging; pair it once)");
                    else Session(serial);
                }
                catch (Exception e) { if (!disposed) status("Phone: " + e.Message); }
                for (int i = 0; i < 30 && !disposed; i++) Thread.Sleep(100);
            }
        }

        static string FindDevice()
        {
            Adb.Run("start-server");
            List<string> ready = Adb.ReadyDevices(Adb.Run("devices"));
            if (ready.Count > 0) return ready[0];
            foreach (string address in Adb.MdnsAddresses(Adb.Run("mdns services")))
            {
                Adb.Run("connect " + address, 8000);
                ready = Adb.ReadyDevices(Adb.Run("devices"));
                if (ready.Count > 0) return ready[0];
            }
            return null;
        }

        void Session(string serial)
        {
            string s = "-s \"" + serial + "\" ";
            status("Phone: connecting...");
            string pushed = Adb.Run(s + "push scrcpy-server " + RemotePath, 30000);
            if (!pushed.Contains("pushed")) throw new IOException("could not copy helper: " + pushed.Trim());

            Match size = Regex.Match(Adb.Run(s + "shell wm size"), @"(\d+)x(\d+)");
            int extent = 1080;
            if (size.Success)
            {
                bool horizontal = cfg.PhoneSide == Side.Left || cfg.PhoneSide == Side.Right;
                extent = int.Parse(size.Groups[horizontal ? 1 : 2].Value);
            }

            string scid = new Random().Next(1, int.MaxValue).ToString("x8");
            Match port = Regex.Match(Adb.Run(s + "forward tcp:0 localabstract:scrcpy_" + scid), @"^\s*(\d+)\s*$", RegexOptions.Multiline);
            if (!port.Success) throw new IOException("could not open a tunnel to the phone");
            int local = int.Parse(port.Groups[1].Value);

            StringBuilder log = new StringBuilder();
            Process server = null;
            TcpClient tcp = null;
            Link l = null;
            try
            {
                server = Adb.Start(s + "shell CLASSPATH=" + RemotePath + " app_process / com.genymobile.scrcpy.Server " + ServerVersion
                    + " scid=" + scid + " log_level=info video=false audio=false tunnel_forward=true clipboard_autosync=false", log);
                tcp = Connect(local, server, log);
                NetworkStream stream = tcp.GetStream();
                stream.WriteTimeout = 3000;
                l = new Link { Stream = stream };
                Link mine = l;
                l.Queue = new SendQueue(
                    delegate(int dx, int dy) { SendMotion(mine, dx, dy); },
                    delegate(Exception e) { mine.Dead = true; });
                Write(l, Hid.Create(Hid.KeyboardId, "CursorTravel Keyboard", Hid.KeyboardDescriptor));
                Write(l, Hid.Create(Hid.MouseId, "CursorTravel Mouse", Hid.MouseDescriptor));
                lock (gate)
                {
                    estimate = new PointerEstimate(cfg.PhoneSide, extent, cfg.PhoneReturnPush);
                    keyboard.Clear();
                    buttons = 0;
                }
                // The server sends small status messages; they must be consumed.
                Thread drain = new Thread(delegate()
                {
                    byte[] b = new byte[1024];
                    try { while (stream.Read(b, 0, b.Length) > 0) { } }
                    catch (Exception) { }
                    mine.Dead = true;
                });
                drain.IsBackground = true;
                drain.Start();
                link = l;
                status("Phone: connected");
                int ticks = 0;
                while (!disposed && !l.Dead && !server.HasExited)
                {
                    Thread.Sleep(200);
                    // A dropped Wi-Fi link can leave the local tunnel looking alive, so probe the phone.
                    if (++ticks % 15 == 0 && !Adb.Run(s + "shell echo alive", 4000).Contains("alive")) break;
                }
                if (!disposed) status("Phone: disconnected");
            }
            finally
            {
                if (l != null)
                {
                    l.Dead = true;
                    if (link == l) link = null;
                    Action h = Lost;
                    if (h != null) h();
                    l.Queue.Dispose();
                }
                if (tcp != null) tcp.Close();
                if (server != null)
                {
                    try { if (!server.HasExited) server.Kill(); }
                    catch (Exception) { }
                    server.Dispose();
                }
                try { Adb.Run(s + "forward --remove tcp:" + local, 4000); }
                catch (Exception) { }
            }
        }

        static TcpClient Connect(int port, Process server, StringBuilder log)
        {
            for (int attempt = 0; attempt < 60; attempt++)
            {
                TcpClient c = new TcpClient();
                try
                {
                    c.Connect("127.0.0.1", port);
                    c.NoDelay = true;
                    NetworkStream st = c.GetStream();
                    st.ReadTimeout = 5000;
                    // The tunnel accepts even before the server listens; the first byte proves it is up.
                    if (st.ReadByte() >= 0)
                    {
                        byte[] name = new byte[64];
                        int got = 0;
                        while (got < name.Length)
                        {
                            int n = st.Read(name, got, name.Length - got);
                            if (n <= 0) throw new IOException("handshake cut short");
                            got += n;
                        }
                        st.ReadTimeout = Timeout.Infinite;
                        return c;
                    }
                }
                catch (SocketException) { }
                catch (IOException) { }
                c.Close();
                if (server.HasExited) break;
                Thread.Sleep(100);
            }
            string detail;
            lock (log) detail = log.ToString().Trim();
            throw new IOException("helper did not start. " + detail);
        }

        static void Write(Link l, byte[] m)
        {
            l.Stream.Write(m, 0, m.Length);
        }

        void SendMotion(Link l, int dx, int dy)
        {
            int buttonsNow;
            lock (gate) buttonsNow = buttons;
            do
            {
                int x = Math.Max(-127, Math.Min(127, dx)), y = Math.Max(-127, Math.Min(127, dy));
                Write(l, Hid.MouseReport(buttonsNow, x, y, 0, 0));
                dx -= x;
                dy -= y;
            } while (dx != 0 || dy != 0);
        }

        void Post(byte[] message)
        {
            Link l = link;
            if (l != null) l.Queue.Post(delegate { Write(l, message); });
        }

        public void Enter(float ratio)
        {
            Link l = link;
            if (l == null) return;
            lock (gate)
            {
                estimate.Reset();
                restX = restY = 0;
                wheelRest = panRest = 0;
            }
            // Push the pointer against the PC-facing edge so the estimate starts from a known place.
            int x = Side == Side.Left ? 127 : Side == Side.Right ? -127 : 0;
            int y = Side == Side.Top ? 127 : Side == Side.Bottom ? -127 : 0;
            for (int i = 0; i < 40; i++) Post(Hid.MouseReport(0, x, y, 0, 0));
            // Then step slightly inside.
            Post(Hid.MouseReport(0, -x / 8, -y / 8, 0, 0));
        }

        public void Leave()
        {
            byte[] keys;
            lock (gate)
            {
                buttons = 0;
                keys = keyboard.Clear();
            }
            Post(Hid.Input(Hid.KeyboardId, keys));
            Post(Hid.MouseReport(0, 0, 0, 0, 0));
        }

        public bool Move(int dx, int dy)
        {
            Link l = link;
            if (l == null) return false;
            int x, y;
            bool back;
            lock (gate)
            {
                restX += dx * cfg.PhoneSpeed;
                restY += dy * cfg.PhoneSpeed;
                x = (int)restX;
                y = (int)restY;
                restX -= x;
                restY -= y;
                back = estimate.Move(x, y);
            }
            if (x != 0 || y != 0) l.Queue.Move(x, y);
            return back;
        }

        public void Button(int button, bool down)
        {
            int now;
            lock (gate)
            {
                buttons = down ? buttons | (1 << button) : buttons & ~(1 << button);
                now = buttons;
            }
            Post(Hid.MouseReport(now, 0, 0, 0, 0));
        }

        public void Wheel(int delta, bool horizontal)
        {
            int steps, now;
            lock (gate)
            {
                int total = (horizontal ? panRest : wheelRest) + delta;
                steps = total / 120;
                if (horizontal) panRest = total - steps * 120;
                else wheelRest = total - steps * 120;
                now = buttons;
            }
            if (steps != 0) Post(Hid.MouseReport(now, 0, 0, horizontal ? 0 : steps, horizontal ? steps : 0));
        }

        public void Key(KeyInfo key, bool down)
        {
            int usage = Hid.Usage(key);
            if (usage == 0) return;
            byte[] report;
            lock (gate) report = keyboard.Apply(usage, down);
            if (report != null) Post(Hid.Input(Hid.KeyboardId, report));
        }

        public void Dispose()
        {
            disposed = true;
            Link l = link;
            if (l != null) l.Dead = true;
        }
    }
}
