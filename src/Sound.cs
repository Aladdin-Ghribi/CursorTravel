// Hear the laptop in the main PC's headset: the laptop's sound is captured, sent over the local
// network and played on the PC, mixed with the PC's own sound. The laptop's speakers stay quiet.
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;

namespace CursorTravel
{
    /// <summary>The parts of the Windows audio API (WASAPI) that are needed here.</summary>
    static class CoreAudio
    {
        [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
        class DeviceEnumerator { }

        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IMMDeviceEnumerator
        {
            void EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
            void GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
            void GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
        }

        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IMMDevice
        {
            void Activate(ref Guid iid, int context, IntPtr parameters, [MarshalAs(UnmanagedType.IUnknown)] out object result);
            void OpenPropertyStore(int access, out IntPtr store);
            void GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        }

        [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IAudioClient
        {
            void Initialize(int shareMode, uint flags, long bufferDuration, long periodicity, IntPtr format, IntPtr session);
            void GetBufferSize(out uint frames);
            void GetStreamLatency(out long latency);
            void GetCurrentPadding(out uint frames);
            void IsFormatSupported(int shareMode, IntPtr format, out IntPtr closest);
            void GetMixFormat(out IntPtr format);
            void GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
            void Start();
            void Stop();
            void Reset();
            void SetEventHandle(IntPtr handle);
            void GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
        }

        [ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IAudioCaptureClient
        {
            void GetBuffer(out IntPtr data, out uint frames, out uint flags, out ulong devicePosition, out ulong counterPosition);
            void ReleaseBuffer(uint frames);
            void GetNextPacketSize(out uint frames);
        }

        [ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IAudioRenderClient
        {
            void GetBuffer(uint frames, out IntPtr data);
            void ReleaseBuffer(uint frames, uint flags);
        }

        [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IAudioEndpointVolume
        {
            void RegisterControlChangeNotify(IntPtr notify);
            void UnregisterControlChangeNotify(IntPtr notify);
            void GetChannelCount(out uint count);
            void SetMasterVolumeLevel(float db, ref Guid context);
            void SetMasterVolumeLevelScalar(float level, ref Guid context);
            void GetMasterVolumeLevel(out float db);
            void GetMasterVolumeLevelScalar(out float level);
            void SetChannelVolumeLevel(uint channel, float db, ref Guid context);
            void SetChannelVolumeLevelScalar(uint channel, float level, ref Guid context);
            void GetChannelVolumeLevel(uint channel, out float db);
            void GetChannelVolumeLevelScalar(uint channel, out float level);
            void SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid context);
            void GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
        }

        const int Render = 0, Console = 0, All = 23;
        public const uint Loopback = 0x20000, AutoConvert = 0x80000000, GoodResampler = 0x08000000;
        public const uint Silent = 2;

        public static IMMDeviceEnumerator Enumerator()
        {
            return (IMMDeviceEnumerator)new DeviceEnumerator();
        }

        /// <summary>The device Windows plays sound on right now.</summary>
        public static IMMDevice DefaultOutput(IMMDeviceEnumerator e)
        {
            IMMDevice d;
            e.GetDefaultAudioEndpoint(Render, Console, out d);
            return d;
        }

        public static string Id(IMMDevice d)
        {
            string id;
            d.GetId(out id);
            return id;
        }

        public static T Activate<T>(IMMDevice d)
        {
            Guid iid = typeof(T).GUID;
            object o;
            d.Activate(ref iid, All, IntPtr.Zero, out o);
            return (T)o;
        }

        public static T Service<T>(IAudioClient c)
        {
            Guid iid = typeof(T).GUID;
            object o;
            c.GetService(ref iid, out o);
            return (T)o;
        }

        public static void Release(object o)
        {
            if (o != null && Marshal.IsComObject(o))
                try { Marshal.ReleaseComObject(o); }
                catch (Exception) { }
        }

        /// <summary>16-bit stereo PCM, the format sent between the computers.</summary>
        public static IntPtr StereoPcm(int rate)
        {
            IntPtr f = Marshal.AllocCoTaskMem(18);
            byte[] b = new byte[18];
            BitConverter.GetBytes((short)1).CopyTo(b, 0);
            BitConverter.GetBytes((short)2).CopyTo(b, 2);
            BitConverter.GetBytes(rate).CopyTo(b, 4);
            BitConverter.GetBytes(rate * 4).CopyTo(b, 8);
            BitConverter.GetBytes((short)4).CopyTo(b, 12);
            BitConverter.GetBytes((short)16).CopyTo(b, 14);
            Marshal.Copy(b, 0, f, 18);
            return f;
        }
    }

    /// <summary>How the samples in a captured buffer are laid out.</summary>
    public class SampleFormat
    {
        public int Rate, Channels, Bits;
        public bool Float;

        static readonly Guid FloatType = new Guid("00000003-0000-0010-8000-00aa00389b71");

        public static SampleFormat Read(IntPtr wave)
        {
            SampleFormat f = new SampleFormat();
            int tag = (ushort)Marshal.ReadInt16(wave, 0);
            f.Channels = Marshal.ReadInt16(wave, 2);
            f.Rate = Marshal.ReadInt32(wave, 4);
            f.Bits = Marshal.ReadInt16(wave, 14);
            if (tag == 0xFFFE)
            {
                byte[] g = new byte[16];
                Marshal.Copy(new IntPtr(wave.ToInt64() + 24), g, 0, 16);
                f.Float = new Guid(g) == FloatType;
            }
            else f.Float = tag == 3;
            return f;
        }

        /// <summary>Converts captured frames to 16-bit stereo, keeping the front left and right channels.</summary>
        public void ToStereo16(byte[] src, int frames, byte[] dst)
        {
            int bytes = Bits / 8, stride = bytes * Channels;
            for (int i = 0; i < frames; i++)
            {
                int at = i * stride;
                short l = Sample(src, at), r = Channels > 1 ? Sample(src, at + bytes) : l;
                dst[i * 4] = (byte)l;
                dst[i * 4 + 1] = (byte)(l >> 8);
                dst[i * 4 + 2] = (byte)r;
                dst[i * 4 + 3] = (byte)(r >> 8);
            }
        }

        short Sample(byte[] b, int at)
        {
            if (Float && Bits == 32)
            {
                float v = BitConverter.ToSingle(b, at);
                if (v > 1f) v = 1f;
                else if (v < -1f) v = -1f;
                return (short)(v * 32767f);
            }
            if (Float && Bits == 64)
            {
                double v = Math.Max(-1.0, Math.Min(1.0, BitConverter.ToDouble(b, at)));
                return (short)(v * 32767.0);
            }
            switch (Bits)
            {
                case 16: return BitConverter.ToInt16(b, at);
                case 24: return (short)(b[at + 1] | (b[at + 2] << 8));
                case 32: return (short)(BitConverter.ToInt32(b, at) >> 16);
                default: return (short)((b[at] - 128) << 8);
            }
        }
    }

    /// <summary>
    /// Records what the laptop plays (WASAPI loopback) and keeps its own speakers muted meanwhile,
    /// as if its sound output had been moved to the main PC's headset.
    /// </summary>
    public class SoundCapture : IDisposable
    {
        readonly Action<byte[], int, int> sound; // 16-bit stereo bytes, byte count, sample rate
        readonly Action<string> status;
        readonly string marker;
        readonly Func<bool> silence;
        volatile bool stopped;
        readonly Thread thread;

        /// <param name="marker">File noting a mute to undo if the program ends unexpectedly.</param>
        public SoundCapture(Action<byte[], int, int> sound, Action<string> status, string marker, Func<bool> silence)
        {
            this.sound = sound;
            this.status = status;
            this.marker = marker;
            this.silence = silence;
            thread = new Thread(Run);
            thread.IsBackground = true;
            thread.Priority = ThreadPriority.AboveNormal;
            thread.Start();
        }

        void Run()
        {
            while (!stopped)
            {
                try { Capture(); }
                catch (Exception e) { if (!stopped) status("Sound not sent: " + e.Message); }
                for (int i = 0; i < 10 && !stopped; i++) Thread.Sleep(100);
            }
        }

        void Capture()
        {
            CoreAudio.IMMDeviceEnumerator e = null;
            CoreAudio.IMMDevice device = null;
            CoreAudio.IAudioClient client = null;
            CoreAudio.IAudioCaptureClient capture = null;
            CoreAudio.IAudioEndpointVolume volume = null;
            IntPtr format = IntPtr.Zero;
            bool muted = false, quiet = false;
            try
            {
                e = CoreAudio.Enumerator();
                device = CoreAudio.DefaultOutput(e);
                string id = CoreAudio.Id(device);
                client = CoreAudio.Activate<CoreAudio.IAudioClient>(device);
                client.GetMixFormat(out format);
                SampleFormat f = SampleFormat.Read(format);
                client.Initialize(0, CoreAudio.Loopback, 2000000, 0, format, IntPtr.Zero);
                capture = CoreAudio.Service<CoreAudio.IAudioCaptureClient>(client);
                client.Start();
                volume = CoreAudio.Activate<CoreAudio.IAudioEndpointVolume>(device);

                int stride = f.Bits / 8 * f.Channels;
                byte[] raw = new byte[0], pcm = new byte[0];
                int checkedAt = Environment.TickCount;
                MuteGuard guard = new MuteGuard();
                bool loud = false, told = false;
                while (!stopped)
                {
                    // Quiet only while the main PC confirms it is playing the sound, so it is never lost.
                    bool want = guard.Update(silence(), loud, Environment.TickCount);
                    loud = false;
                    if (guard.Broken && !told)
                    {
                        told = true;
                        status("This laptop stops recording its sound when muted, so it also plays on the laptop");
                    }
                    if (want != quiet)
                    {
                        quiet = want;
                        if (want) muted = Mute(volume, id); // false when it was already muted by the user
                        else if (muted) { Unmute(volume); muted = false; }
                    }
                    Thread.Sleep(4);
                    uint next;
                    capture.GetNextPacketSize(out next);
                    while (next > 0 && !stopped)
                    {
                        IntPtr data;
                        uint frames, flags;
                        ulong a, b;
                        capture.GetBuffer(out data, out frames, out flags, out a, out b);
                        int n = (int)frames;
                        if (pcm.Length < n * 4) pcm = new byte[n * 4];
                        if ((flags & CoreAudio.Silent) != 0) Array.Clear(pcm, 0, n * 4);
                        else
                        {
                            if (raw.Length < n * stride) raw = new byte[n * stride];
                            Marshal.Copy(data, raw, 0, n * stride);
                            f.ToStereo16(raw, n, pcm);
                            if (!loud) loud = MuteGuard.Loud(pcm, n * 4);
                        }
                        capture.ReleaseBuffer(frames);
                        if (n > 0) sound(pcm, n * 4, f.Rate);
                        capture.GetNextPacketSize(out next);
                    }
                    // Plugging in headphones on the laptop moves its sound to another device: follow it.
                    if (Environment.TickCount - checkedAt > 1000)
                    {
                        checkedAt = Environment.TickCount;
                        CoreAudio.IMMDevice now = CoreAudio.DefaultOutput(e);
                        bool moved = CoreAudio.Id(now) != id;
                        CoreAudio.Release(now);
                        if (moved) return;
                    }
                }
            }
            finally
            {
                if (muted) Unmute(volume);
                try { if (client != null) client.Stop(); }
                catch (Exception) { }
                if (format != IntPtr.Zero) Marshal.FreeCoTaskMem(format);
                CoreAudio.Release(volume);
                CoreAudio.Release(capture);
                CoreAudio.Release(client);
                CoreAudio.Release(device);
                CoreAudio.Release(e);
            }
        }

        /// <summary>Mutes the speakers unless they already were; returns whether it did.</summary>
        bool Mute(CoreAudio.IAudioEndpointVolume v, string id)
        {
            bool already;
            v.GetMute(out already);
            if (already) return false;
            try { File.WriteAllText(marker, id); }
            catch (Exception) { }
            Guid g = Guid.Empty;
            v.SetMute(true, ref g);
            return true;
        }

        void Unmute(CoreAudio.IAudioEndpointVolume v)
        {
            try
            {
                Guid g = Guid.Empty;
                v.SetMute(false, ref g);
                File.Delete(marker);
            }
            catch (Exception) { }
        }

        /// <summary>Undoes a mute left behind when the program was ended without cleaning up.</summary>
        public static void RepairMute(string marker)
        {
            if (!File.Exists(marker)) return;
            CoreAudio.IMMDeviceEnumerator e = null;
            CoreAudio.IMMDevice d = null;
            CoreAudio.IAudioEndpointVolume v = null;
            try
            {
                string id = File.ReadAllText(marker).Trim();
                e = CoreAudio.Enumerator();
                e.GetDevice(id, out d);
                v = CoreAudio.Activate<CoreAudio.IAudioEndpointVolume>(d);
                Guid g = Guid.Empty;
                v.SetMute(false, ref g);
            }
            catch (Exception) { }
            finally
            {
                CoreAudio.Release(v);
                CoreAudio.Release(d);
                CoreAudio.Release(e);
                try { File.Delete(marker); }
                catch (Exception) { }
            }
        }

        public void Dispose()
        {
            stopped = true;
            thread.Join(2000);
        }
    }

    /// <summary>
    /// Decides when the laptop's speakers may go quiet. Some audio drivers stop recording what the
    /// laptop plays once it is muted; that is noticed by muting only while sound is playing and
    /// checking that it is still recorded. If not, the speakers are left on for good.
    /// </summary>
    public class MuteGuard
    {
        bool muted, heard, probing, seenLoud;
        int lastLoud, mutedAt, unmutedAt;
        public bool Broken { get; private set; }

        public static bool Loud(byte[] pcm, int bytes)
        {
            for (int i = 0; i + 1 < bytes; i += 2)
            {
                int v = (short)(pcm[i] | (pcm[i + 1] << 8));
                if (v > 64 || v < -64) return true;
            }
            return false;
        }

        /// <summary>want: the main PC confirms it plays the sound. loud: sound was recorded just now.</summary>
        public bool Update(bool want, bool loud, int now)
        {
            if (loud) { lastLoud = now; seenLoud = true; }
            if (Broken || !want)
            {
                muted = false;
                return false;
            }
            if (muted)
            {
                if (loud) heard = true;
                if (!heard && now - mutedAt > 800)
                {
                    // Nothing recorded since muting: unmute and listen.
                    muted = false;
                    probing = true;
                    unmutedAt = now;
                }
                return muted;
            }
            if (probing)
            {
                if (now - unmutedAt < 400)
                {
                    if (loud) Broken = true; // the sound was there all along, muting hid it
                    return false;
                }
                probing = false;
            }
            if (seenLoud && now - lastLoud < 200)
            {
                muted = true;
                heard = false;
                mutedAt = now;
            }
            return muted;
        }
    }

    /// <summary>
    /// Received sound waiting to be played. It keeps only a short reserve, so the sound stays in step
    /// with the video on the laptop. The reserve grows after a hiccup on the Wi-Fi and shrinks back
    /// when the network is calm. The two computers' clocks never run at exactly the same speed, so a
    /// small surplus is removed by skipping single samples, and a small shortage is covered by
    /// repeating one; neither can be heard.
    /// </summary>
    public class SoundBuffer
    {
        readonly object gate = new object();
        byte[] ring = new byte[4 * 48000];
        int head, count; // in bytes
        bool playing, dry;
        int reserveMs = 30, calmSince, dryAt, step;
        int rate = 48000;

        public const int MinReserveMs = 20, MaxReserveMs = 150;
        /// <summary>A gap longer than this means the laptop stopped playing, not a network hiccup.</summary>
        public const int PauseMs = 150;
        public int Rate { get { lock (gate) return rate; } }
        public int ReserveMs { get { lock (gate) return reserveMs; } }
        public int QueuedFrames { get { lock (gate) return count / 4; } }

        /// <summary>Adds 16-bit stereo sound. Returns false when the rate changed and playback must restart.</summary>
        public bool Add(byte[] pcm, int offset, int bytes, int newRate, int now)
        {
            lock (gate)
            {
                bool same = newRate == rate;
                if (!same)
                {
                    rate = newRate;
                    head = count = 0;
                    playing = false;
                    ring = new byte[4 * newRate];
                }
                if (dry)
                {
                    // Sound came back right after running out: the network is jittery, keep more in hand.
                    if (now - dryAt < PauseMs) reserveMs = Math.Min(MaxReserveMs, reserveMs + 20);
                    dry = false;
                    calmSince = now;
                }
                bytes -= bytes % 4;
                if (bytes > ring.Length) { offset += bytes - ring.Length; bytes = ring.Length; }
                int over = count + bytes - ring.Length;
                if (over > 0) Drop(over);
                int tail = (head + count) % ring.Length;
                int first = Math.Min(bytes, ring.Length - tail);
                Buffer.BlockCopy(pcm, offset, ring, tail, first);
                Buffer.BlockCopy(pcm, offset + first, ring, 0, bytes - first);
                count += bytes;
                return same;
            }
        }

        /// <summary>
        /// Fills dst with up to frames frames for the speakers. pending is what the sound card still
        /// has queued. Returns the frames written; 0 means nothing to play for now.
        /// </summary>
        public int Take(byte[] dst, int frames, int pending, int now)
        {
            lock (gate)
            {
                int queued = count / 4, reserve = reserveMs * rate / 1000;
                if (!playing)
                {
                    if (queued < reserve) return 0;
                    playing = true;
                    calmSince = now;
                }
                if (queued == 0)
                {
                    if (pending > 0) return 0;
                    playing = false;
                    dry = true;
                    dryAt = now;
                    return 0;
                }
                if (now - calmSince > 20000 && reserveMs > MinReserveMs)
                {
                    reserveMs = Math.Max(MinReserveMs, reserveMs - 10);
                    calmSince = now;
                }
                int surplus = queued - reserve - 30 * rate / 1000;
                bool short_ = queued < reserve / 2;
                int written = 0;
                while (written < frames && count >= 4)
                {
                    bool fiftieth = ++step % 50 == 0;
                    if (surplus > 0 && fiftieth && count >= 8)
                    {
                        Drop(4); // skip one frame
                        surplus--;
                    }
                    for (int k = 0; k < 4; k++) dst[written * 4 + k] = ring[(head + k) % ring.Length];
                    written++;
                    if (!(short_ && fiftieth)) Drop(4); // otherwise this frame plays twice
                }
                return written;
            }
        }

        void Drop(int bytes)
        {
            head = (head + bytes) % ring.Length;
            count -= bytes;
        }

        public void Clear()
        {
            lock (gate)
            {
                head = count = 0;
                playing = dry = false;
            }
        }
    }

    /// <summary>Where received sound goes.</summary>
    public interface ISoundSink
    {
        void Add(byte[] pcm, int offset, int bytes, int rate);
        void Clear();
    }

    /// <summary>Starts capturing this computer's sound. silence says when its speakers may go quiet.</summary>
    public delegate IDisposable SoundSource(Action<byte[], int, int> sound, Func<bool> silence);

    /// <summary>Plays received sound on this PC's current output device, alongside its own sound.</summary>
    public class SoundPlayer : ISoundSink, IDisposable
    {
        public readonly SoundBuffer Buffer = new SoundBuffer();
        readonly Action<string> status;
        volatile bool stopped, restart;
        readonly Thread thread;
        readonly AutoResetEvent arrived = new AutoResetEvent(false);

        /// <summary>How much the sound card keeps queued.</summary>
        const int DeviceMs = 20;

        public SoundPlayer(Action<string> status)
        {
            this.status = status;
            thread = new Thread(Run);
            thread.IsBackground = true;
            thread.Priority = ThreadPriority.Highest;
            thread.Start();
        }

        public void Add(byte[] pcm, int offset, int bytes, int rate)
        {
            if (!Buffer.Add(pcm, offset, bytes, rate, Environment.TickCount)) restart = true;
            arrived.Set();
        }

        public void Clear() { Buffer.Clear(); }

        void Run()
        {
            while (!stopped)
            {
                // The device is open only while sound is coming in.
                if (Buffer.QueuedFrames == 0) { arrived.WaitOne(500); continue; }
                try { Play(); }
                catch (Exception e)
                {
                    if (!stopped) status("Laptop sound: " + e.Message);
                    Buffer.Clear();
                    for (int i = 0; i < 10 && !stopped; i++) Thread.Sleep(100);
                }
            }
        }

        void Play()
        {
            CoreAudio.IMMDeviceEnumerator e = null;
            CoreAudio.IMMDevice device = null;
            CoreAudio.IAudioClient client = null;
            CoreAudio.IAudioRenderClient render = null;
            IntPtr format = IntPtr.Zero;
            try
            {
                restart = false;
                int rate = Buffer.Rate;
                e = CoreAudio.Enumerator();
                device = CoreAudio.DefaultOutput(e);
                string id = CoreAudio.Id(device);
                client = CoreAudio.Activate<CoreAudio.IAudioClient>(device);
                format = CoreAudio.StereoPcm(rate);
                client.Initialize(0, CoreAudio.AutoConvert | CoreAudio.GoodResampler, 1000000, 0, format, IntPtr.Zero);
                uint size;
                client.GetBufferSize(out size);
                render = CoreAudio.Service<CoreAudio.IAudioRenderClient>(client);
                byte[] block = new byte[size * 4];
                bool started = false;
                int checkedAt = Environment.TickCount, soundAt = Environment.TickCount;
                while (!stopped && !restart)
                {
                    uint padding;
                    client.GetCurrentPadding(out padding);
                    int want = DeviceMs * rate / 1000 - (int)padding;
                    int now = Environment.TickCount;
                    if (want > 0)
                    {
                        int n = Buffer.Take(block, Math.Min(want, (int)size - (int)padding), (int)padding, now);
                        if (n > 0)
                        {
                            IntPtr data;
                            render.GetBuffer((uint)n, out data);
                            Marshal.Copy(block, 0, data, n * 4);
                            render.ReleaseBuffer((uint)n, 0);
                            if (!started) { client.Start(); started = true; }
                            soundAt = now;
                        }
                    }
                    // Nothing for a while: let the device go until sound comes back.
                    if (now - soundAt > 3000 && padding == 0) { Buffer.Clear(); return; }
                    if (now - checkedAt > 1000)
                    {
                        // A headset plugged in on the PC becomes the default device: follow it.
                        checkedAt = now;
                        CoreAudio.IMMDevice current = CoreAudio.DefaultOutput(e);
                        bool moved = CoreAudio.Id(current) != id;
                        CoreAudio.Release(current);
                        if (moved) return;
                    }
                    arrived.WaitOne(3);
                }
            }
            finally
            {
                try { if (client != null) client.Stop(); }
                catch (Exception) { }
                if (format != IntPtr.Zero) Marshal.FreeCoTaskMem(format);
                CoreAudio.Release(render);
                CoreAudio.Release(client);
                CoreAudio.Release(device);
                CoreAudio.Release(e);
            }
        }

        public void Dispose()
        {
            stopped = true;
            arrived.Set();
            thread.Join(2000);
        }
    }

    /// <summary>
    /// Sound travels in its own UDP packets so a late packet is simply skipped instead of delaying
    /// everything after it. Each packet is encrypted and authenticated with keys from the pairing.
    /// Layout: sequence (8) | sample rate (4) | IV (16) | encrypted sound | HMAC-SHA256 (32).
    /// A packet without sound is a keepalive that says the laptop is still sending.
    /// </summary>
    public class SoundPackets
    {
        public const int MaxSoundBytes = 1280; // keeps a packet inside one Wi-Fi frame
        readonly byte[] enc;
        readonly HMACSHA256 mac;
        readonly Aes aes = Aes.Create();
        readonly RNGCryptoServiceProvider rng = new RNGCryptoServiceProvider();
        readonly object gate = new object();
        long seq, last = -1;

        public SoundPackets(byte[] encKey, byte[] macKey)
        {
            enc = encKey;
            mac = new HMACSHA256(macKey);
        }

        public byte[] Seal(byte[] pcm, int offset, int bytes, int rate)
        {
            lock (gate)
            {
                byte[] iv = new byte[16];
                rng.GetBytes(iv);
                byte[] ct;
                using (ICryptoTransform t = aes.CreateEncryptor(enc, iv))
                    ct = t.TransformFinalBlock(pcm, offset, bytes);
                byte[] p = new byte[28 + ct.Length + 32];
                BitConverter.GetBytes(seq++).CopyTo(p, 0);
                BitConverter.GetBytes(rate).CopyTo(p, 8);
                iv.CopyTo(p, 12);
                ct.CopyTo(p, 28);
                mac.ComputeHash(p, 0, 28 + ct.Length).CopyTo(p, 28 + ct.Length);
                return p;
            }
        }

        /// <summary>Returns the sound in a packet, or null when it is forged, replayed or out of date.</summary>
        public byte[] Open(byte[] p, int length, out int rate)
        {
            rate = 0;
            if (length < 28 + 16 + 32 || (length - 28 - 32) % 16 != 0) return null;
            lock (gate)
            {
                byte[] m = mac.ComputeHash(p, 0, length - 32);
                int diff = 0;
                for (int i = 0; i < 32; i++) diff |= m[i] ^ p[length - 32 + i];
                if (diff != 0) return null;
                long s = BitConverter.ToInt64(p, 0);
                if (s <= last) return null; // late or replayed: playing it now would only sound wrong
                int r = BitConverter.ToInt32(p, 8);
                if (r < 8000 || r > 384000) return null;
                last = s;
                rate = r;
                byte[] iv = new byte[16];
                System.Buffer.BlockCopy(p, 12, iv, 0, 16);
                using (ICryptoTransform t = aes.CreateDecryptor(enc, iv))
                    return t.TransformFinalBlock(p, 28, length - 60);
            }
        }
    }

    /// <summary>On the main PC: receives the laptop's sound packets and plays them.</summary>
    public class SoundReceiver : IDisposable
    {
        readonly UdpClient udp;
        readonly ISoundSink sink;
        volatile SoundPackets keys;
        volatile IPAddress from;
        volatile bool stopped;
        int heardAt;
        volatile bool heard;

        public SoundReceiver(int port, ISoundSink sink)
        {
            this.sink = sink;
            udp = new UdpClient(new IPEndPoint(IPAddress.Any, port));
            udp.Client.ReceiveBufferSize = 256 * 1024;
            Thread t = new Thread(Run);
            t.IsBackground = true;
            t.Priority = ThreadPriority.AboveNormal;
            t.Start();
        }

        public int Port { get { return ((IPEndPoint)udp.Client.LocalEndPoint).Port; } }

        /// <summary>True while valid packets from the laptop keep arriving.</summary>
        public bool Hearing
        {
            get { return heard && keys != null && Environment.TickCount - Thread.VolatileRead(ref heardAt) < 2500; }
        }

        /// <summary>Accepts sound from this laptop with these keys; null stops accepting.</summary>
        public void Accept(IPAddress laptop, SoundPackets packets)
        {
            heard = false;
            from = laptop;
            keys = packets;
            if (packets == null) sink.Clear();
        }

        void Run()
        {
            IPEndPoint remote = new IPEndPoint(IPAddress.Any, 0);
            while (!stopped)
            {
                byte[] p;
                try { p = udp.Receive(ref remote); }
                catch (Exception) { if (stopped) return; continue; }
                SoundPackets k = keys;
                IPAddress a = from;
                if (k == null || a == null || !remote.Address.Equals(a)) continue;
                int rate;
                byte[] pcm = k.Open(p, p.Length, out rate);
                if (pcm == null) continue;
                Thread.VolatileWrite(ref heardAt, Environment.TickCount);
                heard = true;
                if (pcm.Length > 0 && keys == k) sink.Add(pcm, 0, pcm.Length, rate);
            }
        }

        public void Dispose()
        {
            stopped = true;
            udp.Close();
        }
    }

    /// <summary>On the laptop: captures its sound and sends it to the main PC.</summary>
    public class SoundSender : IDisposable
    {
        readonly UdpClient udp = new UdpClient(AddressFamily.InterNetwork);
        readonly SoundPackets packets;
        readonly IPEndPoint target;
        readonly IDisposable capture;
        readonly Timer keepalive;
        int ackAt, lastRate = 48000;
        volatile bool acked;

        public SoundSender(IPEndPoint target, SoundPackets packets, SoundSource source)
        {
            this.target = target;
            this.packets = packets;
            keepalive = new Timer(delegate { Send(new byte[0], 0, lastRate); }, null, 0, 1000);
            capture = source(Send, delegate { return Playing; });
        }

        /// <summary>The main PC confirms it is playing the sound.</summary>
        public void Heard()
        {
            Thread.VolatileWrite(ref ackAt, Environment.TickCount);
            acked = true;
        }

        /// <summary>True while the main PC keeps confirming; the laptop's speakers stay quiet only then.</summary>
        public bool Playing
        {
            get { return acked && Environment.TickCount - Thread.VolatileRead(ref ackAt) < 3000; }
        }

        void Send(byte[] pcm, int bytes, int rate)
        {
            lastRate = rate;
            int at = 0;
            do
            {
                int n = Math.Min(SoundPackets.MaxSoundBytes, bytes - at);
                byte[] p = packets.Seal(pcm, at, n, rate);
                try { udp.Send(p, p.Length, target); }
                catch (Exception) { } // a lost packet is a tiny gap, nothing more
                at += n;
            } while (at < bytes);
        }

        public void Dispose()
        {
            keepalive.Dispose();
            capture.Dispose();
            udp.Close();
        }
    }
}
