// Computer-to-computer link: encrypted channel, discovery, main-PC host and laptop client.
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace CursorTravel
{
    public static class Msg
    {
        public const byte Ping = 1, Enter = 2, Leave = 3, Move = 4, Button = 5, Wheel = 6, Key = 7, Return = 8, Hello = 9, Clip = 10, Sound = 11;

        public static byte[] Make(byte type, Action<BinaryWriter> body = null)
        {
            MemoryStream ms = new MemoryStream();
            BinaryWriter w = new BinaryWriter(ms);
            w.Write(type);
            if (body != null) body(w);
            return ms.ToArray();
        }
    }

    /// <summary>
    /// AES-256-CBC + HMAC-SHA256 (encrypt-then-MAC) with per-direction keys derived from the pairing
    /// key and fresh nonces. A running sequence number is authenticated, so replays are rejected.
    /// </summary>
    public class SecureChannel : IDisposable
    {
        static readonly byte[] Magic = Encoding.ASCII.GetBytes("CTR1");
        const int MaxFrame = 65535;
        const byte CanClip = 1, CanSound = 2;

        readonly TcpClient tcp;
        readonly NetworkStream stream;
        readonly object writeGate = new object();
        readonly RNGCryptoServiceProvider rng = new RNGCryptoServiceProvider();
        // Reused for every frame: creating these per mouse movement is expensive.
        readonly Aes sendAes = Aes.Create(), recvAes = Aes.Create();
        HMACSHA256 sendMac, recvMac;
        byte[] sendEnc, recvEnc;
        long sendSeq, recvSeq;

        SecureChannel(TcpClient tcp)
        {
            this.tcp = tcp;
            tcp.NoDelay = true;
            // A small buffer makes a slow link back up into SendQueue, where movements merge.
            tcp.SendBufferSize = 8192;
            stream = tcp.GetStream();
            stream.ReadTimeout = 5000;
            stream.WriteTimeout = 3000;
        }

        /// <summary>The other side understands clipboard messages. Older versions do not.</summary>
        public bool PeerClipboard { get; private set; }
        bool offerClipboard, offerSound;

        /// <summary>Both sides want the laptop sound played on the main PC.</summary>
        public bool PeerSound { get; private set; }
        /// <summary>Keys for the laptop sound packets, bound to this connection.</summary>
        public byte[] SoundEnc, SoundMac;

        internal int SendBuffer { get { return tcp.SendBufferSize; } }

        /// <summary>Allows a bigger send buffer while a large copy is under way.</summary>
        public void Bulk(bool on)
        {
            tcp.SendBufferSize = on ? 128 * 1024 : 8192;
        }

        void SendHello()
        {
            Send(Msg.Make(Msg.Hello, delegate(BinaryWriter w) { w.Write((byte)((offerClipboard ? CanClip : 0) | (offerSound ? CanSound : 0))); }));
        }

        public static SecureChannel AsHost(TcpClient tcp, string pairingKey, bool clipboard = false, bool sound = false)
        {
            SecureChannel c = new SecureChannel(tcp);
            c.offerClipboard = clipboard;
            c.offerSound = sound;
            byte[] ns = c.Random(16);
            c.stream.Write(Magic, 0, 4);
            c.stream.Write(ns, 0, 16);
            byte[] nc = c.ReadExact(16);
            c.Derive(pairingKey, ns, nc, true);
            c.SendHello();
            c.ExpectHello();
            return c;
        }

        public static SecureChannel AsClient(TcpClient tcp, string pairingKey, bool clipboard = false, bool sound = false)
        {
            SecureChannel c = new SecureChannel(tcp);
            c.offerClipboard = clipboard;
            c.offerSound = sound;
            byte[] m = c.ReadExact(4);
            for (int i = 0; i < 4; i++)
                if (m[i] != Magic[i]) throw new InvalidDataException("Not a CursorTravel host");
            byte[] ns = c.ReadExact(16);
            byte[] nc = c.Random(16);
            c.stream.Write(nc, 0, 16);
            c.Derive(pairingKey, ns, nc, false);
            c.ExpectHello(); // the host proves it knows the key before we accept anything
            c.SendHello();
            return c;
        }

        void ExpectHello()
        {
            byte[] h = Receive();
            if (h.Length < 1 || h[0] != Msg.Hello) throw new InvalidDataException("Bad greeting");
            PeerClipboard = offerClipboard && h.Length > 1 && (h[1] & CanClip) != 0;
            PeerSound = offerSound && h.Length > 1 && (h[1] & CanSound) != 0;
        }

        void Derive(string pairingKey, byte[] ns, byte[] nc, bool host)
        {
            byte[] master;
            using (SHA256 sha = SHA256.Create())
                master = sha.ComputeHash(Encoding.UTF8.GetBytes("CursorTravel|" + Config.NormalizeKey(pairingKey)));
            Func<string, byte[]> k = delegate(string label)
            {
                using (HMACSHA256 h = new HMACSHA256(master))
                    return h.ComputeHash(Concat(Encoding.ASCII.GetBytes(label), ns, nc));
            };
            byte[] he = k("host-enc"), hm = k("host-mac"), ce = k("client-enc"), cm = k("client-mac");
            sendEnc = host ? he : ce;
            sendMac = new HMACSHA256(host ? hm : cm);
            recvEnc = host ? ce : he;
            recvMac = new HMACSHA256(host ? cm : hm);
            SoundEnc = k("sound-enc");
            SoundMac = k("sound-mac");
        }

        /// <summary>True when more data from the other side is already waiting.</summary>
        public bool HasData { get { return stream.DataAvailable; } }

        public void Send(byte[] plain)
        {
            lock (writeGate)
            {
                byte[] iv = Random(16);
                byte[] ct;
                using (ICryptoTransform t = sendAes.CreateEncryptor(sendEnc, iv))
                    ct = t.TransformFinalBlock(plain, 0, plain.Length);
                byte[] body = Concat(iv, ct);
                byte[] mac = Mac(sendMac, sendSeq++, body);
                int len = body.Length + mac.Length;
                byte[] frame = Concat(new byte[] { (byte)(len >> 8), (byte)len }, body, mac);
                stream.Write(frame, 0, frame.Length);
            }
        }

        public byte[] Receive()
        {
            byte[] h = ReadExact(2);
            int len = (h[0] << 8) | h[1];
            if (len < 64 || len > MaxFrame) throw new InvalidDataException("Bad frame length");
            byte[] f = ReadExact(len);
            byte[] body = new byte[len - 32];
            Buffer.BlockCopy(f, 0, body, 0, body.Length);
            byte[] expect = Mac(recvMac, recvSeq++, body);
            int diff = 0;
            for (int i = 0; i < 32; i++) diff |= expect[i] ^ f[body.Length + i];
            if (diff != 0) throw new InvalidDataException("Authentication failed (wrong pairing key?)");
            byte[] iv = new byte[16];
            Buffer.BlockCopy(body, 0, iv, 0, 16);
            using (ICryptoTransform t = recvAes.CreateDecryptor(recvEnc, iv))
                return t.TransformFinalBlock(body, 16, body.Length - 16);
        }

        static byte[] Mac(HMACSHA256 h, long seq, byte[] body)
        {
            return h.ComputeHash(Concat(BitConverter.GetBytes(seq), body));
        }

        byte[] Random(int n)
        {
            byte[] b = new byte[n];
            rng.GetBytes(b);
            return b;
        }

        byte[] ReadExact(int n)
        {
            byte[] b = new byte[n];
            int got = 0;
            while (got < n)
            {
                int r = stream.Read(b, got, n - got);
                if (r <= 0) throw new EndOfStreamException("Connection closed");
                got += r;
            }
            return b;
        }

        static byte[] Concat(params byte[][] parts)
        {
            int n = 0;
            foreach (byte[] p in parts) n += p.Length;
            byte[] r = new byte[n];
            int at = 0;
            foreach (byte[] p in parts)
            {
                Buffer.BlockCopy(p, 0, r, at, p.Length);
                at += p.Length;
            }
            return r;
        }

        public void Dispose()
        {
            try { tcp.Close(); }
            catch (Exception) { }
        }
    }

    /// <summary>
    /// Sends queued work on its own thread so the input hook never waits on the network.
    /// Pointer movements are merged and sent at most every few milliseconds, so a fast-polling
    /// mouse cannot flood the Wi-Fi with tiny packets that then arrive late.
    /// </summary>
    public class SendQueue : IDisposable
    {
        const int MoveIntervalMs = 4;
        readonly System.Diagnostics.Stopwatch sinceMove = System.Diagnostics.Stopwatch.StartNew();
        long lastMoveMs = -MoveIntervalMs;

        class Item
        {
            public bool IsMove;
            public int Dx, Dy;
            public Action Run;
        }

        readonly LinkedList<Item> items = new LinkedList<Item>();
        readonly Action<int, int> sendMove;
        readonly Action<Exception> failed;
        bool closed;

        public SendQueue(Action<int, int> sendMove, Action<Exception> failed)
        {
            this.sendMove = sendMove;
            this.failed = failed;
            Thread t = new Thread(Pump);
            t.IsBackground = true;
            t.Start();
        }

        public void Move(int dx, int dy)
        {
            lock (items)
            {
                if (items.Last != null && items.Last.Value.IsMove)
                {
                    items.Last.Value.Dx += dx;
                    items.Last.Value.Dy += dy;
                }
                else Add(new Item { IsMove = true, Dx = dx, Dy = dy });
            }
        }

        public void Post(Action run)
        {
            lock (items) Add(new Item { Run = run });
        }

        void Add(Item i)
        {
            if (closed) return;
            items.AddLast(i);
            Monitor.Pulse(items);
        }

        void Pump()
        {
            try
            {
                while (true)
                {
                    Item i;
                    lock (items)
                    {
                        while (true)
                        {
                            while (items.Count == 0 && !closed) Monitor.Wait(items);
                            if (closed) return;
                            // A lone movement waits out the interval (still collecting deltas);
                            // anything queued behind it sends it at once, keeping the order.
                            if (items.Count > 1 || !items.First.Value.IsMove) break;
                            long wait = lastMoveMs + MoveIntervalMs - sinceMove.ElapsedMilliseconds;
                            if (wait <= 0) break;
                            Monitor.Wait(items, (int)wait);
                        }
                        i = items.First.Value;
                        items.RemoveFirst();
                        if (i.IsMove) lastMoveMs = sinceMove.ElapsedMilliseconds;
                    }
                    if (i.IsMove) sendMove(i.Dx, i.Dy);
                    else i.Run();
                }
            }
            catch (Exception e)
            {
                failed(e);
            }
        }

        public void Dispose()
        {
            lock (items)
            {
                closed = true;
                items.Clear();
                Monitor.PulseAll(items);
            }
        }
    }

    public static class Discovery
    {
        const string Ask = "CTRAVEL1?";
        const string Answer = "CTRAVEL1!";

        public static UdpClient Serve(int port)
        {
            UdpClient u = new UdpClient(new IPEndPoint(IPAddress.Any, port + 1));
            Thread t = new Thread(delegate()
            {
                while (true)
                {
                    try
                    {
                        IPEndPoint from = new IPEndPoint(IPAddress.Any, 0);
                        byte[] d = u.Receive(ref from);
                        if (Encoding.ASCII.GetString(d) != Ask) continue;
                        byte[] r = Encoding.ASCII.GetBytes(Answer);
                        u.Send(r, r.Length, from);
                    }
                    catch (ObjectDisposedException) { return; }
                    catch (SocketException)
                    {
                        if (u.Client == null) return;
                        Thread.Sleep(200);
                    }
                    catch (NullReferenceException) { return; }
                }
            });
            t.IsBackground = true;
            t.Start();
            return u;
        }

        public static IPAddress Find(int port, int timeoutMs)
        {
            using (UdpClient u = new UdpClient(new IPEndPoint(IPAddress.Any, 0)))
            {
                u.EnableBroadcast = true;
                u.Client.ReceiveTimeout = timeoutMs;
                byte[] q = Encoding.ASCII.GetBytes(Ask);
                foreach (IPAddress a in BroadcastAddresses())
                {
                    try { u.Send(q, q.Length, new IPEndPoint(a, port + 1)); }
                    catch (SocketException) { }
                }
                try
                {
                    for (int i = 0; i < 8; i++)
                    {
                        IPEndPoint from = new IPEndPoint(IPAddress.Any, 0);
                        if (Encoding.ASCII.GetString(u.Receive(ref from)) == Answer) return from.Address;
                    }
                }
                catch (SocketException) { }
                return null;
            }
        }

        static IEnumerable<IPAddress> BroadcastAddresses()
        {
            List<IPAddress> list = new List<IPAddress>();
            list.Add(IPAddress.Broadcast);
            foreach (NetworkInterface n in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (n.OperationalStatus != OperationalStatus.Up) continue;
                foreach (UnicastIPAddressInformation u in n.GetIPProperties().UnicastAddresses)
                {
                    if (u.Address.AddressFamily != AddressFamily.InterNetwork || u.IPv4Mask == null) continue;
                    byte[] ip = u.Address.GetAddressBytes(), m = u.IPv4Mask.GetAddressBytes();
                    for (int i = 0; i < 4; i++) ip[i] |= (byte)~m[i];
                    list.Add(new IPAddress(ip));
                }
            }
            return list;
        }

        public static string LocalAddresses()
        {
            List<string> r = new List<string>();
            foreach (NetworkInterface n in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (n.OperationalStatus != OperationalStatus.Up || n.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                if (n.GetIPProperties().GatewayAddresses.Count == 0) continue;
                foreach (UnicastIPAddressInformation u in n.GetIPProperties().UnicastAddresses)
                    if (u.Address.AddressFamily == AddressFamily.InterNetwork) r.Add(u.Address.ToString());
            }
            return string.Join(", ", r.ToArray());
        }
    }

    /// <summary>Runs on the main PC and represents the connected laptop.</summary>
    public class ComputerTarget : ITarget, IDisposable
    {
        class Link
        {
            public SecureChannel Channel;
            public SendQueue Queue;
            public IPAddress Address;
        }

        readonly Config cfg;
        readonly Action<string> status;
        TcpListener listener;
        UdpClient discovery;
        Timer ping;
        volatile Link link;
        volatile bool disposed;
        int handshakes;

        public event Action<ITarget, float> Returned;
        public event Action Lost;
        public event Action<byte[]> ClipReceived;

        /// <summary>Plays the laptop's sound on this PC; null leaves sound off.</summary>
        public ISoundSink SoundSink;
        SoundReceiver sound;
        bool hearing;
        volatile bool soundOn;

        /// <summary>Turns the laptop sound on or off right away, without reconnecting.</summary>
        public void SetSound(bool on)
        {
            soundOn = on;
            Link l = link;
            if (l != null) l.Queue.Post(delegate { AskForSound(l); });
        }

        /// <summary>Tells the laptop to send its sound here, or to stop. Runs on the link's queue.</summary>
        void AskForSound(Link l)
        {
            if (sound == null || !l.Channel.PeerSound || link != l) return;
            if (soundOn)
            {
                sound.Accept(l.Address, new SoundPackets(l.Channel.SoundEnc, l.Channel.SoundMac));
                int port = sound.Port;
                l.Channel.Send(Msg.Make(Msg.Sound, delegate(BinaryWriter w) { w.Write((byte)1); w.Write(port); }));
            }
            else
            {
                sound.Accept(null, null);
                l.Channel.Send(Msg.Make(Msg.Sound, delegate(BinaryWriter w) { w.Write((byte)0); }));
            }
        }

        internal int SendBuffer { get { Link l = link; return l == null ? 0 : l.Channel.SendBuffer; } }

        /// <summary>
        /// Sends clipboard messages to the connected laptop, or null when that is not possible.
        /// Passing null to the sender ends the transfer.
        /// </summary>
        public Func<byte[], bool> ClipSender()
        {
            Link l = link;
            if (l == null || !l.Channel.PeerClipboard) return null;
            AutoResetEvent sent = new AutoResetEvent(false);
            return delegate(byte[] m)
            {
                if (link != l) return false;
                if (m == null)
                {
                    // Back to the small buffer that keeps the pointer responsive.
                    l.Queue.Post(delegate { l.Channel.Bulk(false); sent.Set(); });
                    return sent.WaitOne(10000);
                }
                // One piece at a time through the same queue, so pointer movement slips in between.
                l.Queue.Post(delegate { l.Channel.Bulk(true); l.Channel.Send(m); sent.Set(); });
                return sent.WaitOne(10000) && link == l;
            };
        }

        public ComputerTarget(Config cfg, Action<string> status)
        {
            this.cfg = cfg;
            this.status = status;
        }

        public string Name { get { return "laptop"; } }
        public bool Ready { get { return link != null; } }
        public Side Side { get { return cfg.ComputerSide; } }

        public void Start()
        {
            listener = new TcpListener(IPAddress.Any, cfg.Port);
            listener.Start();
            discovery = Discovery.Serve(cfg.Port);
            soundOn = cfg.Sound;
            if (SoundSink != null)
            {
                try { sound = new SoundReceiver(cfg.Port + 2, SoundSink); }
                catch (SocketException e) { status("Laptop sound is off: " + e.Message); }
            }
            ping = new Timer(delegate
            {
                Link l = link;
                if (l == null) return;
                l.Queue.Post(delegate { l.Channel.Send(Msg.Make(Msg.Ping)); });
                // Tell the laptop its sound arrives here, so it may quiet its own speakers.
                bool now = sound != null && soundOn && l.Channel.PeerSound && sound.Hearing;
                if (now) l.Queue.Post(delegate { l.Channel.Send(Msg.Make(Msg.Sound, delegate(BinaryWriter w) { w.Write((byte)2); })); });
                if (now != hearing)
                {
                    hearing = now;
                    status(now ? "Laptop: connected, its sound plays here" : "Laptop: connected");
                }
            }, null, 1000, 1000);
            Thread t = new Thread(Accept);
            t.IsBackground = true;
            t.Start();
            status("Laptop: waiting (this PC: " + Discovery.LocalAddresses() + ")");
        }

        void Accept()
        {
            while (!disposed)
            {
                TcpClient c;
                try { c = listener.AcceptTcpClient(); }
                catch (Exception) { if (disposed) return; Thread.Sleep(200); continue; }
                if (Interlocked.Increment(ref handshakes) > 4)
                {
                    Interlocked.Decrement(ref handshakes);
                    c.Close();
                    continue;
                }
                Thread t = new Thread(delegate() { Serve(c); });
                t.IsBackground = true;
                t.Start();
            }
        }

        void Serve(TcpClient tcp)
        {
            Link l = null;
            try
            {
                SecureChannel ch;
                try { ch = SecureChannel.AsHost(tcp, cfg.Key, cfg.Clipboard, sound != null); }
                finally { Interlocked.Decrement(ref handshakes); }
                l = new Link { Channel = ch, Address = ((IPEndPoint)tcp.Client.RemoteEndPoint).Address };
                Link mine = l;
                l.Queue = new SendQueue(
                    delegate(int dx, int dy) { mine.Channel.Send(Msg.Make(Msg.Move, delegate(BinaryWriter w) { w.Write(dx); w.Write(dy); })); },
                    delegate(Exception e) { mine.Channel.Dispose(); });
                if (disposed) return;
                Link old = link;
                link = l;
                if (old != null)
                {
                    old.Channel.Dispose();
                    Action replaced = Lost;
                    if (replaced != null) replaced();
                }
                hearing = false;
                status("Laptop: connected");
                if (soundOn) l.Queue.Post(delegate { AskForSound(mine); });
                while (true)
                {
                    byte[] m = ch.Receive();
                    if (m.Length >= 5 && m[0] == Msg.Return)
                    {
                        Action<ITarget, float> h = Returned;
                        if (h != null && link == l) h(this, BitConverter.ToSingle(m, 1));
                    }
                    else if (m.Length > 0 && m[0] == Msg.Clip && ch.PeerClipboard)
                    {
                        Action<byte[]> c = ClipReceived;
                        if (c != null && link == l) c(m);
                    }
                    else if (m.Length >= 2 && m[0] == Msg.Sound && m[1] == 3 && soundOn)
                    {
                        // The laptop's switch was turned back on.
                        l.Queue.Post(delegate { AskForSound(mine); });
                    }
                }
            }
            catch (Exception e)
            {
                if (!disposed && (l == null || link == l)) status("Laptop: " + (l == null ? "rejected a connection - " : "disconnected - ") + e.Message);
            }
            finally
            {
                if (l != null)
                {
                    if (link == l)
                    {
                        link = null;
                        if (sound != null) sound.Accept(null, null);
                        Action h = Lost;
                        if (h != null) h();
                    }
                    l.Queue.Dispose();
                    l.Channel.Dispose();
                }
                else tcp.Close();
            }
        }

        void Post(byte[] m)
        {
            Link l = link;
            if (l != null) l.Queue.Post(delegate { l.Channel.Send(m); });
        }

        public void Enter(float ratio)
        {
            Post(Msg.Make(Msg.Enter, delegate(BinaryWriter w) { w.Write((byte)cfg.ComputerSide); w.Write(ratio); }));
        }

        public void Leave() { Post(Msg.Make(Msg.Leave)); }

        public bool Move(int dx, int dy)
        {
            Link l = link;
            if (l != null) l.Queue.Move(dx, dy);
            return false; // the laptop tells us when its pointer reaches the edge
        }

        public void Button(int button, bool down)
        {
            Post(Msg.Make(Msg.Button, delegate(BinaryWriter w) { w.Write((byte)button); w.Write(down); }));
        }

        public void Wheel(int delta, bool horizontal)
        {
            Post(Msg.Make(Msg.Wheel, delegate(BinaryWriter w) { w.Write(delta); w.Write(horizontal); }));
        }

        public void Key(KeyInfo k, bool down)
        {
            Post(Msg.Make(Msg.Key, delegate(BinaryWriter w) { w.Write((ushort)k.Vk); w.Write((ushort)k.Scan); w.Write(k.Extended); w.Write(down); }));
        }

        public void Dispose()
        {
            disposed = true;
            if (ping != null) ping.Dispose();
            if (listener != null) listener.Stop();
            if (discovery != null) discovery.Close();
            if (sound != null) sound.Dispose();
            Link l = link;
            link = null;
            if (l != null)
            {
                l.Queue.Dispose();
                l.Channel.Dispose();
            }
        }
    }

    /// <summary>What the laptop does with the events it receives.</summary>
    public interface IInjector
    {
        void Enter(Side side, float ratio);
        void Leave();
        /// <summary>Returns the edge ratio when the pointer crossed back, otherwise null.</summary>
        float? Move(int dx, int dy);
        void Button(int button, bool down);
        void Wheel(int delta, bool horizontal);
        void Key(KeyInfo key, bool down);
    }

    /// <summary>Runs on the laptop: finds the main PC, connects and replays its input.</summary>
    public class LaptopClient : IDisposable
    {
        readonly Config cfg;
        readonly IInjector injector;
        readonly Action<string> status;
        volatile bool disposed;
        volatile SecureChannel current;

        public LaptopClient(Config cfg, IInjector injector, Action<string> status)
        {
            soundAllowed = cfg.Sound;
            this.cfg = cfg;
            this.injector = injector;
            this.status = status;
        }

        public event Action<byte[]> ClipReceived;

        /// <summary>Captures this laptop's sound for the main PC; null leaves sound off.</summary>
        public SoundSource SoundSource;
        SoundSender sound;
        volatile bool soundAllowed;
        IPAddress hostIp;
        string connectedTo;
        bool playingThere;

        /// <summary>Control went back to the main PC.</summary>
        public event Action ControlLeft;

        internal int SendBuffer { get { SecureChannel c = current; return c == null ? 0 : c.SendBuffer; } }

        /// <summary>
        /// Sends clipboard messages to the main PC, or null when that is not possible.
        /// Passing null to the sender ends the transfer.
        /// </summary>
        public Func<byte[], bool> ClipSender()
        {
            SecureChannel c = current;
            if (c == null || !c.PeerClipboard) return null;
            return delegate(byte[] m)
            {
                if (current != c || disposed) return false;
                try
                {
                    c.Bulk(m != null);
                    if (m == null) return true;
                    c.Send(m);
                }
                catch (Exception) { c.Dispose(); return false; }
                Thread.Sleep(0); // let heartbeats take their turn
                return true;
            };
        }

        public void Start()
        {
            Thread t = new Thread(Run);
            t.IsBackground = true;
            // Busy programs on the laptop must not delay the pointer.
            t.Priority = ThreadPriority.Highest;
            t.Start();
        }

        void Run()
        {
            while (!disposed)
            {
                try { Session(); }
                catch (Exception e) { if (!disposed) status("Not connected - " + e.Message); }
                if (!disposed) Thread.Sleep(2000);
            }
        }

        void Session()
        {
            string host = cfg.HostAddress;
            if (string.IsNullOrEmpty(host))
            {
                status("Searching for the main PC...");
                IPAddress found = Discovery.Find(cfg.Port, 1500);
                if (found == null) throw new IOException("main PC not found; enter its address if this persists");
                host = found.ToString();
            }
            TcpClient tcp = new TcpClient(AddressFamily.InterNetwork);
            Timer ping = null;
            SecureChannel ch = null;
            try
            {
                IAsyncResult a = tcp.BeginConnect(host, cfg.Port, null, null);
                if (!a.AsyncWaitHandle.WaitOne(3000)) throw new IOException("no answer from " + host);
                tcp.EndConnect(a);
                ch = SecureChannel.AsClient(tcp, cfg.Key, cfg.Clipboard, SoundSource != null);
                hostIp = ((IPEndPoint)tcp.Client.RemoteEndPoint).Address;
                connectedTo = host;
                playingThere = false;
                current = ch;
                if (disposed) return;
                SecureChannel c = ch;
                ping = new Timer(delegate
                {
                    try { c.Send(Msg.Make(Msg.Ping)); }
                    catch (Exception) { c.Dispose(); }
                    SoundSender s = sound;
                    bool there = s != null && s.Playing;
                    if (there != playingThere && current == c)
                    {
                        playingThere = there;
                        status("Connected to " + connectedTo + (there ? ", sound plays on the main PC" : ""));
                    }
                }, null, 1000, 1000);
                status("Connected to " + host);
                while (!disposed) Pump(ch);
            }
            finally
            {
                current = null;
                injector.Leave(); // never leave a key stuck after a drop
                StopSound(); // also brings back the laptop's own speakers
                if (ping != null) ping.Dispose();
                if (ch != null) ch.Dispose();
                tcp.Close();
            }
        }

        /// <summary>
        /// Handles the next message. Movements that piled up while the laptop was busy are applied
        /// as one jump to the latest position instead of being replayed late, one by one.
        /// </summary>
        void Pump(SecureChannel ch)
        {
            byte[] m = ch.Receive();
            int dx = 0, dy = 0, merged = 0;
            while (m != null && m.Length >= 9 && m[0] == Msg.Move)
            {
                dx += BitConverter.ToInt32(m, 1);
                dy += BitConverter.ToInt32(m, 5);
                m = ++merged < 256 && ch.HasData ? ch.Receive() : null;
            }
            if (merged > 0)
            {
                float? back = injector.Move(dx, dy);
                if (back.HasValue)
                    ch.Send(Msg.Make(Msg.Return, delegate(BinaryWriter w) { w.Write(back.Value); }));
            }
            if (m == null) return;
            if (m.Length > 0 && m[0] == Msg.Clip)
            {
                Action<byte[]> c = ClipReceived;
                if (c != null && ch.PeerClipboard) c(m);
                return;
            }
            Handle(m);
            if (m.Length > 0 && m[0] == Msg.Leave)
            {
                Action left = ControlLeft;
                if (left != null) left();
            }
        }

        void Handle(byte[] m)
        {
            BinaryReader r = new BinaryReader(new MemoryStream(m));
            switch (r.ReadByte())
            {
                case Msg.Enter:
                    Side side = (Side)r.ReadByte();
                    injector.Enter(side, r.ReadSingle());
                    break;
                case Msg.Leave:
                    injector.Leave();
                    break;
                case Msg.Button:
                    int b = r.ReadByte();
                    injector.Button(b, r.ReadBoolean());
                    break;
                case Msg.Wheel:
                    int delta = r.ReadInt32();
                    injector.Wheel(delta, r.ReadBoolean());
                    break;
                case Msg.Key:
                    int vk = r.ReadUInt16();
                    int scan = r.ReadUInt16();
                    bool ext = r.ReadBoolean();
                    injector.Key(new KeyInfo(vk, scan, ext), r.ReadBoolean());
                    break;
                case Msg.Sound:
                    Sound(r.ReadByte(), r);
                    break;
            }
        }

        void Sound(byte kind, BinaryReader r)
        {
            SecureChannel ch = current;
            if (ch == null || !ch.PeerSound || SoundSource == null) return;
            if (kind == 1)
            {
                if (!soundAllowed) return;
                int port = r.ReadInt32();
                StopSound();
                if (port > 0 && port < 65536)
                    sound = new SoundSender(new IPEndPoint(hostIp, port), new SoundPackets(ch.SoundEnc, ch.SoundMac), SoundSource);
                if (!soundAllowed) StopSound(); // switched off meanwhile
            }
            else if (kind == 2)
            {
                SoundSender s = sound;
                if (s != null) s.Heard();
            }
            else StopSound();
        }

        /// <summary>Turns sending this laptop's sound on or off right away.</summary>
        public void SetSound(bool on)
        {
            soundAllowed = on;
            if (!on) { StopSound(); return; }
            SecureChannel c = current;
            if (c != null && c.PeerSound && sound == null)
                try { c.Send(Msg.Make(Msg.Sound, delegate(BinaryWriter w) { w.Write((byte)3); })); }
                catch (Exception) { c.Dispose(); }
        }

        void StopSound()
        {
            SoundSender s = Interlocked.Exchange(ref sound, null);
            if (s != null) s.Dispose();
        }

        public void Dispose()
        {
            disposed = true;
            SecureChannel c = current;
            if (c != null) c.Dispose();
            StopSound();
        }
    }
}
