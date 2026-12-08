// Offline tests. They never hook, move or type on the real desktop.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace CursorTravel
{
    class FakeScreen : IScreen
    {
        public Point Cursor;
        public Rectangle Bounds { get { return new Rectangle(0, 0, 1920, 1080); } }
        public Point Center { get { return new Point(960, 540); } }
        public void SetCursor(Point p) { Cursor = p; }
    }

    class FakeTarget : ITarget
    {
        public List<string> Log = new List<string>();
        public bool IsReady = true, WantsBack;
        public Side Where = Side.Right;
        public string Name { get { return "fake"; } }
        public bool Ready { get { return IsReady; } }
        public Side Side { get { return Where; } }
        public void Enter(float ratio) { Log.Add("enter"); }
        public void Leave() { Log.Add("leave"); }
        public bool Move(int dx, int dy) { Log.Add("move " + dx + " " + dy); return WantsBack; }
        public void Button(int b, bool down) { Log.Add("button " + b + " " + down); }
        public void Wheel(int d, bool h) { Log.Add("wheel " + d); }
        public void Key(KeyInfo k, bool down) { Log.Add("key " + k.Vk + " " + down); }
    }

    class FakeInjector : IInjector
    {
        public List<string> Log = new List<string>();
        void Add(string s) { lock (Log) Log.Add(s); }
        public bool Has(string s) { lock (Log) return Log.Contains(s); }
        public void Enter(Side side, float ratio) { Add("enter " + side + " " + ratio); }
        public void Leave() { Add("leave"); }
        public float? Move(int dx, int dy) { Add("move " + dx + " " + dy); return dx < -100 ? (float?)0.25f : null; }
        public void Button(int b, bool down) { Add("button " + b + " " + down); }
        public void Wheel(int d, bool h) { Add("wheel " + d + " " + h); }
        public void Key(KeyInfo k, bool down) { Add("key " + k.Vk + " " + k.Scan + " " + k.Extended + " " + down); }
    }

    // Stands in for the Windows clipboard, so tests never overwrite what the user copied.
    class FakeClipboard : IClipboardStore
    {
        uint sequence = 1;
        public ClipData Content;
        public List<string> Files = new List<string>();
        public int Writes;
        public uint Sequence { get { lock (this) return sequence; } }
        public ClipData Read() { lock (this) return Content; }
        public void Write(ClipData d, List<string> files) { lock (this) { Content = d; Files = files; sequence++; Writes++; } }
        public void Copy(ClipData d) { lock (this) { Content = d; sequence++; } }
    }

    static class Tests
    {
        static ClipData Text(string s)
        {
            ClipData d = new ClipData();
            d.Add(ClipKind.Text, System.Text.Encoding.UTF8.GetBytes(s));
            return d;
        }

        static string TextOf(FakeClipboard c)
        {
            lock (c) return c.Content == null || c.Content.Items.Count == 0 ? null : System.Text.Encoding.UTF8.GetString(c.Content.Items[0].Data);
        }

        static void ClipTests()
        {
            string root = Path.Combine(Path.GetTempPath(), "ct-test-" + Guid.NewGuid().ToString("N"));
            Config host = new Config();
            host.Key = Config.NewKey();
            host.Port = 47830;
            FakeClipboard pc = new FakeClipboard(), lap = new FakeClipboard();
            pc.Copy(Text("copied before start"));
            string notice = "";
            ClipSync pcSync = new ClipSync(pc, delegate(Action a) { a(); }, 8 * 1024 * 1024, delegate(string s) { notice = s; }, root);
            ClipSync lapSync = new ClipSync(lap, delegate(Action a) { a(); }, 8 * 1024 * 1024, delegate { }, root);
            FakeInjector inj = new FakeInjector();
            using (ComputerTarget t = new ComputerTarget(host, delegate { }))
            {
                t.ClipReceived += pcSync.Receive;
                t.Start();
                Config cc = new Config();
                cc.Key = host.Key;
                cc.Port = host.Port;
                cc.HostAddress = "127.0.0.1";
                using (LaptopClient c = new LaptopClient(cc, inj, delegate { }))
                {
                    int left = 0;
                    c.ClipReceived += lapSync.Receive;
                    c.ControlLeft += delegate { left++; lapSync.Push(c.ClipSender()); };
                    c.Start();
                    Check(WaitFor(delegate { return t.Ready && t.ClipSender() != null && c.ClipSender() != null; }), "both sides offer the clipboard");

                    pcSync.Push(t.ClipSender());
                    Thread.Sleep(200);
                    Check(lap.Writes == 0, "what was copied before starting stays put");

                    pc.Copy(Text("h\u00e9llo \u0645\u0631\u062d\u0628\u0627"));
                    pcSync.Push(t.ClipSender());
                    Check(WaitFor(delegate { return TextOf(lap) == "h\u00e9llo \u0645\u0631\u062d\u0628\u0627"; }), "text goes PC to laptop");

                    t.Leave();
                    Thread.Sleep(300);
                    Check(left == 1 && pc.Writes == 0, "a received copy is not echoed back");

                    lap.Copy(Text("from the laptop"));
                    t.Leave();
                    Check(WaitFor(delegate { return TextOf(pc) == "from the laptop"; }), "text comes back when control leaves the laptop");

                    byte[] big = new byte[5 * 1024 * 1024];
                    new Random(7).NextBytes(big);
                    ClipData image = new ClipData();
                    image.Add(ClipKind.Png, big);
                    pc.Copy(image);
                    int writes = lap.Writes;
                    // Move the pointer as soon as the transfer starts and see how far it had to wait.
                    int pieces = 0, seenAt = 0;
                    Action<byte[]> watch = delegate
                    {
                        pieces++;
                        if (pieces == 1) t.Move(7, 7);
                        else if (seenAt == 0 && inj.Has("move 7 7")) seenAt = pieces;
                        Thread.Sleep(1); // a link slower than loopback
                    };
                    c.ClipReceived += watch;
                    pcSync.Push(t.ClipSender());
                    Check(WaitFor(delegate { return seenAt != 0 || lap.Writes > writes; }) && seenAt > 0 && seenAt < 60, "the pointer keeps moving during a large copy");
                    Console.WriteLine("        pointer movement arrived after " + seenAt + " of 161 pieces");
                    Stopwatch took = Stopwatch.StartNew();
                    Check(WaitFor(delegate { return lap.Writes > writes; }, 20000), "5 MB arrives");
                    c.ClipReceived -= watch;
                    Check(WaitFor(delegate { return t.SendBuffer == 8192; }), "small send buffer is back after a large copy");

                    lock (lap) Check(Convert.ToBase64String(lap.Content.Items[0].Data) == Convert.ToBase64String(big), "5 MB is identical");

                    // A second copy replaces one that is still being sent.
                    pc.Copy(image);
                    Func<byte[], bool> real = t.ClipSender();
                    int sentPieces = 0;
                    bool ended = false;
                    pcSync.Push(delegate(byte[] m)
                    {
                        if (m == null) { bool r = real(null); ended = true; return r; }
                        sentPieces++;
                        Thread.Sleep(2);
                        return real(m);
                    });
                    WaitFor(delegate { return sentPieces > 3; });
                    pc.Copy(Text("newer"));
                    pcSync.Push(t.ClipSender());
                    Check(WaitFor(delegate { return ended && TextOf(lap) == "newer"; }) && sentPieces < 161 && WaitFor(delegate { return t.SendBuffer == 8192; }),
                        "a newer copy cancels the old one and restores the buffer");

                    
                    Func<byte[], bool> laptopSend = c.ClipSender();

                    laptopSend(new byte[ClipWire.Chunk + 13]);
                    laptopSend(null);
                    Check(c.SendBuffer == 8192, "the laptop restores its buffer too");
                    Console.WriteLine("        5 MB took " + took.ElapsedMilliseconds + " ms on loopback");

                    string src = Path.Combine(root, "src");
                    Directory.CreateDirectory(Path.Combine(src, "folder", "empty"));
                    File.WriteAllText(Path.Combine(src, "folder", "a.txt"), "alpha");
                    File.WriteAllText(Path.Combine(src, "b.txt"), "beta");
                    ClipData files = new ClipData();
                    files.Paths = new string[] { Path.Combine(src, "folder"), Path.Combine(src, "b.txt") };
                    pc.Copy(files);
                    writes = lap.Writes;
                    pcSync.Push(t.ClipSender());
                    Check(WaitFor(delegate { return lap.Writes > writes; }) && lap.Files.Count == 2
                        && File.ReadAllText(Path.Combine(lap.Files[0], "a.txt")) == "alpha" && Directory.Exists(Path.Combine(lap.Files[0], "empty"))
                        && File.ReadAllText(lap.Files[1]) == "beta", "files and folders arrive as copies");

                    ClipData huge = new ClipData();
                    huge.Add(ClipKind.Png, new byte[13 * 1024 * 1024]);
                    pc.Copy(huge);
                    writes = lap.Writes;
                    pcSync.Push(t.ClipSender());
                    Check(WaitFor(delegate { return notice.Contains("larger than"); }) && lap.Writes == writes, "the size limit is enforced");

                    pc.Copy(null);
                    pcSync.Push(t.ClipSender());
                    Thread.Sleep(200);
                    Check(lap.Writes == writes && t.Ready, "private or empty content is not sent");
                }

                // A laptop without clipboard support (older version, or switched off).
                WaitFor(delegate { return !t.Ready; });
                Config old = new Config();
                old.Key = host.Key;
                old.Port = host.Port;
                old.HostAddress = "127.0.0.1";
                old.Clipboard = false;
                using (LaptopClient c = new LaptopClient(old, new FakeInjector(), delegate { }))
                {
                    c.Start();
                    Check(WaitFor(delegate { return t.Ready; }) && t.ClipSender() == null && c.ClipSender() == null, "a laptop without the feature gets no clipboard data");
                }
            }
            Check(!ClipFiles.SafeName("..\\evil") && !ClipFiles.SafeName("C:\\x") && !ClipFiles.SafeName("\\x") && ClipFiles.SafeName("a\\b.txt"), "unsafe file names are rejected");
            try { Directory.Delete(root, true); }
            catch (IOException) { }
        }

        // Plays the network role of the sound card and the laptop's capture, so no device is touched.
        class FakeSink : ISoundSink
        {
            public MemoryStream Got = new MemoryStream();
            public int Rate;
            public void Add(byte[] pcm, int offset, int bytes, int rate) { lock (Got) { Got.Write(pcm, offset, bytes); Rate = rate; } }
            public void Clear() { }
            public long Length { get { lock (Got) return Got.Length; } }
        }

        class FakeSource : IDisposable
        {
            public volatile bool Disposed, Quiet;
            public FakeSource(Action<byte[], int, int> sound, Func<bool> silence)
            {
                Thread t = new Thread(delegate()
                {
                    byte[] pcm = new byte[1920];
                    for (int i = 0; i < pcm.Length; i++) pcm[i] = (byte)(i * 7);
                    while (!Disposed) { sound(pcm, pcm.Length, 44100); Quiet = silence(); Thread.Sleep(10); }
                });
                t.IsBackground = true;
                t.Start();
            }
            public void Dispose() { Disposed = true; }
        }

        /// <summary>Runs the playout buffer against a simulated sound card, 1 ms per step.</summary>
        static SoundBuffer Simulate(double senderSpeed, int seconds, Func<int, bool> stalled, out int worstMs, out int silentMs)
        {
            SoundBuffer b = new SoundBuffer();
            byte[] packet = new byte[1920], dst = new byte[48000 * 4];
            double made = 0;
            int pending = 0, held = 0;
            worstMs = 0;
            silentMs = 0;
            for (int t = 1; t <= seconds * 1000; t++)
            {
                made += 48 * senderSpeed;
                while (made >= 480) { made -= 480; held++; }
                if (!stalled(t)) for (; held > 0; held--) b.Add(packet, 0, packet.Length, 48000, t);
                bool sounding = pending > 0;
                pending = Math.Max(0, pending - 48);
                int want = 960 - pending;
                if (want > 0) pending += b.Take(dst, want, pending, t);
                if (t > 1000)
                {
                    if (pending == 0 && !stalled(t) && sounding) silentMs++;
                    worstMs = Math.Max(worstMs, (b.QueuedFrames + pending) / 48 + held * 10);
                }
            }
            return b;
        }

        static void SoundTests()
        {
            int worst, silent;
            SoundBuffer b = Simulate(1.0, 30, delegate { return false; }, out worst, out silent);
            Check(silent == 0 && worst <= 80, "steady sound plays without gaps and stays in step (" + worst + " ms)");
            b = Simulate(1.005, 120, delegate { return false; }, out worst, out silent);
            Check(worst <= 90, "a laptop clock running fast does not build up delay (" + worst + " ms)");
            b = Simulate(0.995, 120, delegate { return false; }, out worst, out silent);
            Check(silent < 40 && b.ReserveMs <= 50, "a laptop clock running slow does not cause gaps (" + silent + " ms silent, reserve " + b.ReserveMs + ")");
            b = Simulate(1.0, 20, delegate(int t) { return t > 5000 && t < 10000; }, out worst, out silent);
            Check(b.ReserveMs == 30, "pausing a video does not add delay (reserve " + b.ReserveMs + " ms)");
            b = Simulate(1.0, 8, delegate(int t) { return t > 5000 && t < 5070; }, out worst, out silent);
            Check(b.ReserveMs == 50, "a Wi-Fi hiccup makes the reserve grow once (reserve " + b.ReserveMs + " ms)");

            // Muting is decided every 4 ms from whether the PC confirms and whether sound is recorded.
            MuteGuard g = new MuteGuard();
            bool m = false;
            for (int t = 0; t < 400; t += 4) m = g.Update(false, true, t);
            Check(!m, "the laptop stays loud until the PC confirms");
            for (int t = 400; t < 3000; t += 4) m = g.Update(true, true, t);
            Check(m && !g.Broken, "it goes quiet once confirmed, while sound keeps being recorded");
            for (int t = 3000; t < 6000; t += 4) m = g.Update(true, false, t);
            Check(m, "a paused video keeps it quiet");
            m = g.Update(false, false, 6000);
            Check(!m, "it comes back when the PC stops confirming");

            g = new MuteGuard();
            for (int t = 0; t < 3000; t += 4) m = g.Update(true, false, t);
            Check(!m, "nothing playing yet: the speakers are left alone");
            bool mutedNow = false;
            for (int t = 3000; t < 6000; t += 4) mutedNow = m = g.Update(true, !mutedNow, t); // this driver records silence when muted
            Check(!m && g.Broken, "a laptop that records silence when muted keeps its speakers on");

            byte[] enc = new byte[32], mac = new byte[32];
            new Random(3).NextBytes(enc);
            new Random(4).NextBytes(mac);
            SoundPackets send = new SoundPackets(enc, mac), recv = new SoundPackets(enc, mac);
            byte[] pcm = new byte[1280];
            new Random(5).NextBytes(pcm);
            byte[] p1 = send.Seal(pcm, 0, pcm.Length, 48000), p2 = send.Seal(pcm, 0, 640, 44100);
            int rate;
            byte[] back = recv.Open(p1, p1.Length, out rate);
            Check(back != null && rate == 48000 && Convert.ToBase64String(back) == Convert.ToBase64String(pcm), "a sound packet arrives intact");
            Check(recv.Open(p1, p1.Length, out rate) == null, "a replayed sound packet is ignored");
            byte[] p3 = send.Seal(pcm, 0, 16, 48000);
            back = recv.Open(p3, p3.Length, out rate);
            Check(back != null && recv.Open(p2, p2.Length, out rate) == null, "a late sound packet is skipped");
            byte[] p4 = send.Seal(pcm, 0, 16, 48000);
            p4[40] ^= 1;
            Check(recv.Open(p4, p4.Length, out rate) == null, "a tampered sound packet is rejected");
            byte[] other = new byte[32];
            SoundPackets stranger = new SoundPackets(other, other);
            byte[] p5 = stranger.Seal(pcm, 0, 16, 48000);
            Check(recv.Open(p5, p5.Length, out rate) == null, "sound sealed with another key is rejected");
            byte[] alive = send.Seal(new byte[0], 0, 0, 48000);
            back = recv.Open(alive, alive.Length, out rate);
            Check(back != null && back.Length == 0, "an empty keepalive packet is accepted");

            Config host = new Config();
            host.Key = Config.NewKey();
            host.Port = 47850;
            FakeSink sink = new FakeSink();
            string pcStatus = "", lapStatus = "";
            FakeSource source = null;
            using (ComputerTarget t = new ComputerTarget(host, delegate(string s) { pcStatus = s; }))
            {
                t.SoundSink = sink;
                t.Start();
                Config cc = new Config();
                cc.Key = host.Key;
                cc.Port = host.Port;
                cc.HostAddress = "127.0.0.1";
                LaptopClient c = new LaptopClient(cc, new FakeInjector(), delegate(string s) { lapStatus = s; });
                c.SoundSource = delegate(Action<byte[], int, int> sound, Func<bool> silence) { return source = new FakeSource(sound, silence); };
                c.Start();
                Check(WaitFor(delegate { return sink.Length > 20000; }), "the laptop's sound reaches the PC");
                byte[] got;
                lock (sink.Got) got = sink.Got.ToArray();
                bool same = sink.Rate == 44100;
                for (int i = 0; i < 1920 && same; i++) same = got[i] == (byte)(i * 7);
                Check(same, "the sound arrives unchanged, at its own sample rate");
                Check(WaitFor(delegate { return source.Quiet; }), "the laptop goes quiet only after the PC confirms it hears it");
                Check(WaitFor(delegate { return pcStatus.Contains("sound plays here") && lapStatus.Contains("sound plays on the main PC"); }), "both windows say where the sound plays");
                FakeSource first = source;
                t.SetSound(false);
                Check(WaitFor(delegate { return first.Disposed; }), "switching sound off on the PC stops it at once");
                long before = sink.Length;
                Thread.Sleep(300);
                Check(sink.Length == before, "and nothing more is played");
                t.SetSound(true);
                Check(WaitFor(delegate { return source != first && source != null && sink.Length > before; }), "switching it back on resumes the sound");
                FakeSource second = source;
                c.SetSound(false);
                Check(WaitFor(delegate { return second.Disposed; }), "switching sound off on the laptop stops it at once");
                c.SetSound(true);
                Check(WaitFor(delegate { return source != second && !source.Disposed; }), "switching it back on there resumes the sound");
                c.Dispose();
                Check(WaitFor(delegate { return source.Disposed; }), "closing the laptop side stops the capture and its speakers come back");
            }

            // The laptop may not offer sound (older version, or switched off): nothing is sent.
            host.Port = 47860;
            sink = new FakeSink();
            source = null;
            using (ComputerTarget t = new ComputerTarget(host, delegate { }))
            {
                t.SoundSink = sink;
                t.Start();
                Config cc = new Config();
                cc.Key = host.Key;
                cc.Port = host.Port;
                cc.HostAddress = "127.0.0.1";
                cc.Sound = false;
                using (LaptopClient c = new LaptopClient(cc, new FakeInjector(), delegate { }))
                {
                    c.SoundSource = delegate(Action<byte[], int, int> sound, Func<bool> silence) { return source = new FakeSource(sound, silence); };
                    c.Start();
                    Check(WaitFor(delegate { return t.Ready; }), "a laptop with sound switched off still connects");
                    Thread.Sleep(1500);
                    Check(source == null && sink.Length == 0, "and no sound is captured or sent");
                }
            }
        }

        static int failures, count;

        static void Check(bool ok, string name)
        {
            count++;
            if (!ok) failures++;
            Console.WriteLine((ok ? "  ok    " : "  FAIL  ") + name);
        }

        static bool WaitFor(Func<bool> f, int ms = 5000)
        {
            for (int i = 0; i < ms / 20; i++)
            {
                if (f()) return true;
                Thread.Sleep(20);
            }
            return f();
        }

        static void KeyReplayTests()
        {
            // vk, captured scan, captured E0 flag -> expected scan, expected E0 flag
            Replay("right shift flagged extended by the hook", new KeyInfo(0xA1, 0x36, true), 0x36, false);
            Replay("left shift", new KeyInfo(0xA0, 0x2A, false), 0x2A, false);
            Replay("right ctrl keeps E0", new KeyInfo(0xA3, 0x1D, true), 0x1D, true);
            Replay("AltGr's extra ctrl", new KeyInfo(0xA2, 0x21D, false), 0x1D, false);
            Replay("right alt keeps E0", new KeyInfo(0xA5, 0x38, true), 0x38, true);
            Replay("space", new KeyInfo(0x20, 0x39, false), 0x39, false);
            Replay("arrow keeps E0", new KeyInfo(0x26, 0x48, true), 0x48, true);
            Check(InputHook.Captures(0x41, 0, IntPtr.Zero), "capture: physical key");
            Check(InputHook.Captures(0x20, 0x10, new IntPtr(0x54435552)), "capture: Space re-typed by another program");
            Check(!InputHook.Captures(0x20, 0x10, WinInjector.Translate(new KeyInfo(0x20, 0x39, false), true).extra), "capture: our own replay is ignored");
            Check(!InputHook.Captures(0xE7, 0x10, IntPtr.Zero), "capture: injected text characters are ignored");
        }

        static void Replay(string name, KeyInfo captured, int scan, bool extended)
        {
            Native.KEYBDINPUT i = WinInjector.Translate(captured, true);
            Native.KEYBDINPUT up = WinInjector.Translate(captured, false);
            Check(i.wScan == scan && i.wVk == 0 && i.dwFlags == (extended ? 9u : 8u) && up.dwFlags == (i.dwFlags | 2u), "replay: " + name);
        }

        static void QueueTests()
        {
            List<string> sent = new List<string>();
            int x = 0, y = 0, frames = 0;
            Stopwatch clock = Stopwatch.StartNew();
            long lastSent = 0;
            using (SendQueue q = new SendQueue(
                delegate(int dx, int dy) { lock (sent) { x += dx; y += dy; frames++; lastSent = clock.ElapsedMilliseconds; sent.Add("move " + dx); } },
                delegate { }))
            {
                // A fast mouse: one movement per millisecond.
                int moves = 0;
                while (clock.ElapsedMilliseconds < 1000)
                {
                    q.Move(1, 2);
                    moves++;
                    Thread.Sleep(1);
                }
                long end = clock.ElapsedMilliseconds;
                Check(WaitFor(delegate { lock (sent) return x == moves && y == moves * 2; }), "no movement is lost");
                Console.WriteLine("        " + moves + " movements sent as " + frames + " frames, tail " + (lastSent - end) + " ms");
                Check(frames <= 270 && frames < moves / 2, "fast movement is rate limited");
                Check(lastSent - end < 25, "the last movement is not held back");

                Thread.Sleep(20);
                lock (sent) sent.Clear();
                q.Move(1, 0);
                q.Move(2, 0);
                q.Post(delegate { lock (sent) sent.Add("click"); });
                q.Move(5, 0);
                WaitFor(delegate { lock (sent) return sent.Contains("move 5"); });
                lock (sent)
                {
                    int click = sent.IndexOf("click"), before = 0;
                    for (int i = 0; i < click; i++) before += int.Parse(sent[i].Substring(5));
                    Check(click >= 0 && before == 3 && sent[sent.Count - 1] == "move 5", "clicks stay in order with movement");
                }
            }
        }

        static int Main()
        {
            Native.EnablePreciseTimers();
            KeyReplayTests();
            QueueTests();
            EdgeTests();
            RouterTests();
            HidTests();
            ConfigTests();
            NetworkTests();
            ClipTests();
            SoundTests();
            AdbTests();
            Console.WriteLine(count - failures + "/" + count + " passed");
            return failures == 0 ? 0 : 1;
        }

        static void EdgeTests()
        {
            Rectangle b = new Rectangle(0, 0, 1920, 1080);
            Check(Edges.Hit(new Point(1919, 500), b, Side.Right), "right edge triggers");
            Check(Edges.Hit(new Point(-3, 500), b, Side.Left), "left edge triggers");
            Check(!Edges.Hit(new Point(1919, 2), b, Side.Right), "corners do not trigger");
            Check(!Edges.Hit(new Point(1000, 500), b, Side.Right), "middle does not trigger");
            Check(Edges.PointAt(b, Side.Right, 0.5f).X == 1914, "return point is inside the edge");
        }

        static void RouterTests()
        {
            FakeScreen s = new FakeScreen();
            FakeTarget t = new FakeTarget();
            Router r = new Router(s);
            r.SetTargets(new ITarget[] { t });
            KeyInfo a = new KeyInfo(0x41, 0x1E, false), ctrl = new KeyInfo(0xA2, 0x1D, false),
                alt = new KeyInfo(0xA4, 0x38, false), esc = new KeyInfo(0x1B, 0x01, false), shift = new KeyInfo(0xA0, 0x2A, false);

            Check(!r.MouseMove(new Point(500, 500)) && !r.Key(a, true) && !r.Key(a, false), "local input passes through");
            r.Button(0, true);
            Check(!r.MouseMove(new Point(1919, 500)) && r.Active == null, "no switch while dragging");
            r.Button(0, false);
            r.Key(shift, true); // held before crossing
            Check(r.MouseMove(new Point(1919, 500)) && r.Active == t && s.Cursor == s.Center, "crossing switches and centres cursor");
            Thread.Sleep(80);
            Check(r.MouseMove(new Point(970, 537)) && t.Log.Contains("move 10 -3"), "movement is forwarded as deltas");
            Check(r.Key(a, true) && r.Key(a, false) && t.Log.Contains("key 65 True") && t.Log.Contains("key 65 False"), "keys go to the device");
            Check(!r.Key(shift, false), "a key held before crossing is released locally");
            Check(r.Button(0, true) && r.Button(0, false) && r.Wheel(120, false), "buttons and wheel go to the device");
            t.WantsBack = true;
            r.Button(0, true);
            r.MouseMove(new Point(950, 540));
            Check(r.Active == t, "no return while a remote button is held");
            r.Button(0, false);
            t.WantsBack = false;

            r.Key(ctrl, true);
            r.Key(alt, true);
            Check(r.Key(esc, true) && r.Active == null && t.Log.Contains("leave"), "Ctrl+Alt+Esc comes back");
            Check(r.Key(esc, false) && r.Key(ctrl, false) && r.Key(alt, false), "their releases do not leak to this PC");
            Check(s.Cursor.X == 1914, "cursor returns at the same edge");
            Check(!r.Key(a, true) && !r.Key(a, false), "typing is local again");

            KeyInfo right = new KeyInfo(0x27, 0x4D, true), left = new KeyInfo(0x25, 0x4B, true);
            t.Log.Clear();
            Check(!r.Key(ctrl, true) && !r.Key(alt, true), "Ctrl and Alt still reach this PC");
            Check(r.Key(right, true) && r.Active == t && t.Log.Contains("enter"), "Ctrl+Alt+Right jumps to the device on the right");
            Check(r.Key(right, true) && r.Key(right, false) && !t.Log.Contains("key 39 True") && !t.Log.Contains("key 39 False"), "the arrow is swallowed, held or released");
            Check(!r.Key(ctrl, false) && !r.Key(alt, false), "Ctrl and Alt are released here, where they were pressed");
            Check(r.Key(a, true) && r.Key(a, false) && t.Log.Contains("key 65 True"), "typing goes to the device after the jump");
            r.Key(ctrl, true);
            r.Key(alt, true);
            Check(r.Key(right, true) && r.Active == t && t.Log.Contains("key 39 True"), "Ctrl+Alt+Right on the device is ordinary input there");
            r.Key(right, false);
            Check(r.Key(left, true) && r.Active == null && t.Log.Contains("leave"), "Ctrl+Alt+Left comes back to this PC");
            Check(r.Key(left, false) && r.Key(ctrl, false) && r.Key(alt, false), "and its releases do not leak to this PC");
            r.Key(ctrl, true);
            r.Key(alt, true);
            Check(!r.Key(left, true) && !r.Key(left, false) && r.Active == null, "no device on the left: Ctrl+Alt+Left stays an ordinary shortcut");
            KeyInfo sKey = new KeyInfo(0x53, 0x1F, false);
            int toggles = 0;
            r.SoundShortcut += delegate { toggles++; };
            Check(r.Key(sKey, true) && r.Key(sKey, true) && r.Key(sKey, false) && toggles == 1, "Ctrl+Alt+S switches the laptop sound once and is swallowed");
            r.Key(ctrl, false);
            r.Key(alt, false);

            Thread.Sleep(300);
            r.MouseMove(new Point(1919, 500));
            t.IsReady = false;
            Check(!r.Key(a, true) && r.Active == null, "lost device gives control back at once");
            r.Key(a, false);
            Thread.Sleep(300);
            Check(!r.MouseMove(new Point(1919, 500)), "disconnected device is never entered");

            t.IsReady = true;
            r.MouseMove(new Point(1919, 500));
            r.ReturnFrom(t, 0.5f);
            Check(r.Active == null, "device can hand control back");

            Thread.Sleep(300);
            r.MouseMove(new Point(1919, 500));
            r.Drop(t);
            Check(r.Active == null, "a replaced connection gives control back");

            r.Key(a, true);
            r.Reset();
            Thread.Sleep(300);
            r.MouseMove(new Point(1919, 500));
            t.Log.Clear();
            r.Key(a, true);
            Check(t.Log.Contains("key 65 True"), "reset forgets keys whose release was missed");
            r.Release();
        }

        static string Hex(byte[] b) { return BitConverter.ToString(b); }

        static void HidTests()
        {
            Check(Hex(Hid.MouseReport(1, 5, -4, 0, 0)) == "0D-00-02-00-05-01-05-FC-00-00", "mouse report bytes");
            Check(Hex(Hid.MouseReport(0, 999, -999, 0, 0)) == "0D-00-02-00-05-00-7F-81-00-00", "mouse deltas are clamped");
            byte[] c = Hid.Create(Hid.MouseId, "m", new byte[] { 0xAA, 0xBB });
            Check(Hex(c) == "0C-00-02-00-00-00-00-01-6D-00-02-AA-BB", "create-device bytes");
            Check(Hid.MouseDescriptor.Length == 67 && Hid.KeyboardDescriptor.Length == 63, "descriptor lengths");
            Check(Hid.Usage(new KeyInfo(0x41, 0x1E, false)) == 0x04, "A maps to usage 4");
            Check(Hid.Usage(new KeyInfo(0x26, 0x48, true)) == 0x52 && Hid.Usage(new KeyInfo(0x68, 0x48, false)) == 0x60, "arrow and keypad differ");
            Check(Hid.Usage(new KeyInfo(0xA2, 0x21D, false)) == 0, "synthetic AltGr Ctrl is skipped");
            KeyboardState k = new KeyboardState();
            Check(Hex(k.Apply(0xE1, true)) == "02-00-00-00-00-00-00-00", "shift is a modifier bit");
            Check(Hex(k.Apply(0x04, true)) == "02-00-04-00-00-00-00-00", "shift + a report");
            Check(k.Apply(0x04, true) == null, "repeat sends nothing");
            Check(Hex(k.Clear()) == "00-00-00-00-00-00-00-00", "clear releases all");

            PointerEstimate p = new PointerEstimate(Side.Left, 1080, 100);
            Check(!p.Move(-300, 0) && !p.Move(250, 0), "moving inside the phone stays there");
            Check(!p.Move(100, 0) && p.Move(100, 0), "pushing past the PC-side edge returns");
            p.Reset();
            p.Move(-5000, 0);
            Check(!p.Move(1000, 0) && p.Move(200, 0), "far side is clamped to the phone width");
        }

        static void ConfigTests()
        {
            string f = Path.GetTempFileName();
            Config c = new Config();
            c.IsMain = false;
            c.Key = Config.NewKey();
            c.ComputerSide = Side.Top;
            c.PhoneSide = Side.Off;
            c.PhoneSpeed = 1.5;
            c.Save(f);
            Config d = Config.Load(f);
            Check(!d.IsMain && d.Key == c.Key && d.ComputerSide == Side.Top && d.PhoneSide == Side.Off && d.PhoneSpeed == 1.5, "settings round-trip");
            File.WriteAllText(f, "computer_side=9\nport=abc\nphone_side=bottom");
            d = Config.Load(f);
            Check(d.ComputerSide == Side.Right && d.Port == 45781 && d.PhoneSide == Side.Bottom, "bad values keep defaults");
            File.Delete(f);
            Check(Config.NormalizeKey(c.Key).Length == 16 && c.Key != Config.NewKey(), "keys are random");
        }

        static void NetworkTests()
        {
            Config host = new Config();
            host.Key = Config.NewKey();
            host.Port = 47810;
            float returned = -1;
            FakeInjector inj = new FakeInjector();
            using (ComputerTarget t = new ComputerTarget(host, delegate { }))
            {
                t.Returned += delegate(ITarget x, float r) { returned = r; };
                t.Start();

                Config wrong = new Config();
                wrong.Key = Config.NewKey();
                wrong.Port = host.Port;
                wrong.HostAddress = "127.0.0.1";
                string status = "";
                FakeInjector bad = new FakeInjector();
                using (LaptopClient c = new LaptopClient(wrong, bad, delegate(string s) { status = s; }))
                {
                    c.Start();
                    Check(WaitFor(delegate { return status.Contains("Authentication failed"); }) && !t.Ready, "wrong key is rejected");
                }

                Config right = new Config();
                right.Key = host.Key.ToLowerInvariant();
                right.Port = host.Port;
                right.HostAddress = "127.0.0.1";
                using (LaptopClient c = new LaptopClient(right, inj, delegate { }))
                {
                    c.Start();
                    Check(WaitFor(delegate { return t.Ready; }), "right key connects");
                    t.Enter(0.5f);
                    t.Move(3, 4);
                    t.Key(new KeyInfo(65, 30, false), true);
                    t.Button(1, true);
                    t.Wheel(-120, false);
                    Check(WaitFor(delegate { return inj.Has("wheel -120 False"); }), "events arrive");
                    Check(inj.Has("enter Right 0.5") && inj.Has("move 3 4") && inj.Has("key 65 30 False True") && inj.Has("button 1 True"), "events are intact");
                    Thread.Sleep(6500);
                    Check(t.Ready, "idle link stays up with heartbeats");
                    t.Move(-500, 0);
                    Check(WaitFor(delegate { return returned == 0.25f; }), "laptop can send control back");
                }
                Check(WaitFor(delegate { return !t.Ready; }), "host notices a disconnect");
                Check(WaitFor(delegate { return inj.Has("leave"); }), "laptop releases keys on disconnect");
            }

            using (System.Net.Sockets.UdpClient u = Discovery.Serve(47820))
            {
                IPAddress found = Discovery.Find(47820, 1500);
                Check(found != null, "discovery finds the main PC");
            }
        }

        static void AdbTests()
        {
            Check(Adb.ReadyDevices("List of devices attached\r\n192.168.1.5:4000\tdevice\r\nabc\toffline\r\n").Count == 1, "parses adb devices");
            List<string> m = Adb.MdnsAddresses("List of discovered mdns services\nadb-X-y\t_adb-tls-connect._tcp\t192.168.1.5:37123\n");
            Check(m.Count == 1 && m[0] == "192.168.1.5:37123", "parses mdns services");
            Check(Adb.Pair("1.2.3.4:5 & calc", "123456").StartsWith("Enter the address"), "pairing input is validated");
            Check(Adb.Connect("x; y").StartsWith("Enter the address"), "connect input is validated");
            Check(!Adb.Pair("192.168.1.20:37123", "abc").StartsWith("Enter the address"), "a normal address is accepted");
            Check(Adb.Available && Adb.Run("version").Contains("Android Debug Bridge"), "bundled adb runs and its output is captured");
        }
    }
}
