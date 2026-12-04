// Copy and paste that follows the pointer: what you copied is sent when you move to the other computer.
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace CursorTravel
{
    public enum ClipKind : byte { Text = 1, Html = 2, Rtf = 3, Png = 4, File = 5, Folder = 6 }

    public class ClipItem
    {
        public ClipKind Kind;
        public string Name = "";   // relative path, for files and folders
        public byte[] Data = new byte[0];
    }

    public class ClipData
    {
        public List<ClipItem> Items = new List<ClipItem>();
        /// <summary>Copied files and folders whose contents have not been loaded yet.</summary>
        public string[] Paths;

        public void Add(ClipKind kind, byte[] data, string name = "")
        {
            Items.Add(new ClipItem { Kind = kind, Data = data, Name = name });
        }

        public byte[] Serialize()
        {
            MemoryStream ms = new MemoryStream();
            BinaryWriter w = new BinaryWriter(ms, Encoding.UTF8);
            w.Write(Items.Count);
            foreach (ClipItem i in Items)
            {
                w.Write((byte)i.Kind);
                w.Write(i.Name);
                w.Write(i.Data.Length);
                w.Write(i.Data);
            }
            return ms.ToArray();
        }

        public static ClipData Parse(byte[] payload)
        {
            BinaryReader r = new BinaryReader(new MemoryStream(payload), Encoding.UTF8);
            ClipData d = new ClipData();
            int count = r.ReadInt32();
            for (int n = 0; n < count; n++)
            {
                ClipKind kind = (ClipKind)r.ReadByte();
                string name = r.ReadString();
                int length = r.ReadInt32();
                if (length < 0 || length > payload.Length) throw new InvalidDataException("Bad clipboard data");
                byte[] data = r.ReadBytes(length);
                if (data.Length != length) throw new InvalidDataException("Clipboard data cut short");
                d.Add(kind, data, name);
            }
            return d;
        }
    }

    public static class ClipFiles
    {
        public static string Root
        {
            get { return Path.Combine(Path.GetTempPath(), "CursorTravel", "clip"); }
        }

        /// <summary>Reads copied files and folders into the data; returns false when over the limit.</summary>
        public static bool Load(ClipData d, long limit)
        {
            if (d.Paths == null) return true;
            long total = 0;
            HashSet<string> used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string path in d.Paths)
            {
                string clean = path.TrimEnd('\\');
                string name = Path.GetFileName(clean);
                if (name.Length == 0) return false; // a whole drive
                string unique = name;
                for (int n = 2; !used.Add(unique); n++)
                    unique = Path.GetFileNameWithoutExtension(name) + " (" + n + ")" + Path.GetExtension(name);
                if (!Add(d, clean, unique, limit, ref total)) return false;
            }
            return true;
        }

        static bool Add(ClipData d, string path, string relative, long limit, ref long total)
        {
            FileAttributes a = File.GetAttributes(path);
            if ((a & FileAttributes.Directory) != 0)
            {
                d.Add(ClipKind.Folder, new byte[0], relative);
                if ((a & FileAttributes.ReparsePoint) != 0) return true; // do not follow links
                foreach (string child in Directory.GetFileSystemEntries(path))
                    if (!Add(d, child, relative + "\\" + Path.GetFileName(child), limit, ref total)) return false;
                return d.Items.Count <= 20000;
            }
            total += new FileInfo(path).Length;
            if (total > limit) return false;
            d.Add(ClipKind.File, File.ReadAllBytes(path), relative);
            return true;
        }

        public static bool SafeName(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            foreach (string part in name.Split('\\'))
                if (part.Length == 0 || part == "." || part == ".." || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return false;
            return true;
        }

        /// <summary>Writes received files under a new folder and returns the top-level paths.</summary>
        public static List<string> Save(ClipData d, string root)
        {
            List<string> top = new List<string>();
            string folder = null;
            foreach (ClipItem i in d.Items)
            {
                if (i.Kind != ClipKind.File && i.Kind != ClipKind.Folder) continue;
                if (!SafeName(i.Name)) throw new InvalidDataException("Unsafe file name received");
                if (folder == null) folder = Path.Combine(root, Guid.NewGuid().ToString("N").Substring(0, 8));
                string target = Path.Combine(folder, i.Name);
                if (i.Kind == ClipKind.Folder) Directory.CreateDirectory(target);
                else
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(target));
                    File.WriteAllBytes(target, i.Data);
                }
                if (i.Name.IndexOf('\\') < 0) top.Add(target);
            }
            return top;
        }

        /// <summary>Deletes received folders older than the given age, except the one named in keep.</summary>
        public static void CleanOld(string root, TimeSpan age, string keep = null)
        {
            try
            {
                if (!Directory.Exists(root)) return;
                foreach (string d in Directory.GetDirectories(root))
                {
                    if (string.Equals(d, keep, StringComparison.OrdinalIgnoreCase)) continue;
                    if (DateTime.UtcNow - Directory.GetCreationTimeUtc(d) <= age) continue;
                    try { Directory.Delete(d, true); }
                    catch (IOException) { } // a file in it is still open
                    catch (UnauthorizedAccessException) { }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    public interface IClipboardStore
    {
        /// <summary>Changes every time something is copied.</summary>
        uint Sequence { get; }
        /// <summary>Returns null when there is nothing to share (empty, or marked private).</summary>
        ClipData Read();
        void Write(ClipData data, List<string> files);
    }

    /// <summary>Splits a payload into network messages and puts it back together.</summary>
    public static class ClipWire
    {
        public const int Chunk = 32 * 1024;
        const int Header = 13;
        static int nextId;

        public static IEnumerable<byte[]> Split(byte[] payload)
        {
            int id = Interlocked.Increment(ref nextId);
            for (int at = 0; at < payload.Length; at += Chunk)
            {
                int n = Math.Min(Chunk, payload.Length - at);
                byte[] m = new byte[Header + n];
                m[0] = Msg.Clip;
                Buffer.BlockCopy(BitConverter.GetBytes(id), 0, m, 1, 4);
                Buffer.BlockCopy(BitConverter.GetBytes(payload.Length), 0, m, 5, 4);
                Buffer.BlockCopy(BitConverter.GetBytes(at), 0, m, 9, 4);
                Buffer.BlockCopy(payload, at, m, Header, n);
                yield return m;
            }
        }

        public class Assembler
        {
            int id, got;
            byte[] buffer;
            uint startedAt;

            /// <summary>Returns the payload once complete. sequence is the local clipboard state when it began.</summary>
            public byte[] Feed(byte[] m, long limit, Func<uint> localSequence, out uint sequence)
            {
                sequence = 0;
                if (m.Length <= Header) return null;
                int mid = BitConverter.ToInt32(m, 1), total = BitConverter.ToInt32(m, 5), at = BitConverter.ToInt32(m, 9);
                int n = m.Length - Header;
                if (at == 0)
                {
                    // Names and headers add a little to the file bytes covered by the limit.
                    if (total <= 0 || total > limit + 4 * 1024 * 1024) { buffer = null; return null; }
                    id = mid;
                    got = 0;
                    buffer = new byte[total];
                    startedAt = localSequence();
                }
                if (buffer == null || mid != id || at != got || total != buffer.Length || n > buffer.Length - got) { buffer = null; return null; }
                Buffer.BlockCopy(m, Header, buffer, got, n);
                got += n;
                if (got < buffer.Length) return null;
                byte[] done = buffer;
                buffer = null;
                sequence = startedAt;
                return done;
            }
        }
    }

    public class ClipSync
    {
        readonly IClipboardStore store;
        readonly Action<Action> onUi;
        readonly Action<string> status;
        readonly long limit;
        readonly string root;
        readonly ClipWire.Assembler assembler = new ClipWire.Assembler();
        long synced, pending = -1; // clipboard sequence numbers
        int generation;

        public ClipSync(IClipboardStore store, Action<Action> onUi, long limit, Action<string> status, string root = null)
        {
            this.store = store;
            this.onUi = onUi;
            this.limit = limit;
            this.status = status;
            this.root = root ?? ClipFiles.Root;
            synced = store.Sequence; // what was copied before we started stays here
        }

        /// <summary>Control is moving to the other computer: send anything newly copied. Call on the UI thread.</summary>
        public void Push(Func<byte[], bool> send)
        {
            if (send == null) return;
            uint now = store.Sequence;
            if (now == Interlocked.Read(ref synced) || now == Interlocked.Read(ref pending)) return;
            ClipData d;
            try { d = store.Read(); }
            catch (Exception e) { status("Copy not sent: " + e.Message); return; }
            if (d == null)
            {
                Interlocked.Exchange(ref synced, now);
                return;
            }
            Interlocked.Exchange(ref pending, now);
            int mine = Interlocked.Increment(ref generation);
            ThreadPool.QueueUserWorkItem(delegate
            {
                bool done = false, started = false;
                try
                {
                    byte[] payload = ClipFiles.Load(d, limit) ? d.Serialize() : null;
                    if (payload == null || payload.Length > limit + 4 * 1024 * 1024)
                    {
                        status("Copy not sent: larger than " + limit / (1024 * 1024) + " MB");
                        Interlocked.Exchange(ref synced, now); // do not retry on every crossing
                        return;
                    }
                    bool big = payload.Length > 1024 * 1024;
                    if (big) status("Sending your copy (" + payload.Length / (1024 * 1024) + " MB)...");
                    done = true;
                    foreach (byte[] m in ClipWire.Split(payload))
                    {
                        // A newer copy replaces this one.
                        if (Thread.VolatileRead(ref generation) != mine) { done = false; break; }
                        started = true;
                        if (!send(m)) { done = false; break; }
                    }
                    if (done)
                    {
                        Interlocked.Exchange(ref synced, now);
                        if (big) status("Copy is ready to paste on the other computer");
                    }
                }
                catch (Exception e) { status("Copy not sent: " + e.Message); }
                finally
                {
                    if (started) send(null); // also after a cancelled or failed transfer
                    Interlocked.CompareExchange(ref pending, -1, now);
                }
            });
        }

        /// <summary>A clipboard message arrived. Cheap enough for the network thread.</summary>
        public void Receive(byte[] message)
        {
            uint before;
            if (message.Length > 13 && BitConverter.ToInt32(message, 9) == 0)
            {
                int total = BitConverter.ToInt32(message, 5);
                if (total > 1024 * 1024 && total <= limit + 4 * 1024 * 1024)
                    status("Receiving your copy (" + total / (1024 * 1024) + " MB)...");
            }
            byte[] payload = assembler.Feed(message, limit, delegate { return store.Sequence; }, out before);
            if (payload == null) return;
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    ClipData d = ClipData.Parse(payload);
                    List<string> files = ClipFiles.Save(d, root);
                    if (files.Count > 0) ClipFiles.CleanOld(root, TimeSpan.FromHours(1), Path.GetDirectoryName(files[0]));
                    onUi(delegate
                    {
                        try
                        {
                            if (store.Sequence != before) return; // something newer was copied here meanwhile
                            store.Write(d, files);
                            Interlocked.Exchange(ref synced, store.Sequence); // do not send it straight back
                            if (payload.Length > 1024 * 1024) status("Copy received, ready to paste");
                        }
                        catch (Exception e) { status("Copy not received: " + e.Message); }
                    });
                }
                catch (Exception e) { status("Copy not received: " + e.Message); }
            });
        }
    }

    /// <summary>The real Windows clipboard. Must be used from the window's (STA) thread.</summary>
    public class WinClipboard : IClipboardStore
    {
        [DllImport("user32.dll")]
        static extern uint GetClipboardSequenceNumber();

        public uint Sequence { get { return GetClipboardSequenceNumber(); } }

        public ClipData Read()
        {
            for (int attempt = 0; ; attempt++)
            {
                try { return ReadOnce(); }
                catch (ExternalException) // another program is holding the clipboard
                {
                    if (attempt >= 5) throw;
                    Thread.Sleep(50);
                }
            }
        }

        static ClipData ReadOnce()
        {
            IDataObject o = Clipboard.GetDataObject();
            if (o == null || IsPrivate(o)) return null;
            ClipData d = new ClipData();
            if (o.GetDataPresent(DataFormats.FileDrop))
            {
                d.Paths = o.GetData(DataFormats.FileDrop) as string[];
                return d.Paths == null || d.Paths.Length == 0 ? null : d;
            }
            AddText(d, o, DataFormats.UnicodeText, ClipKind.Text);
            AddText(d, o, DataFormats.Html, ClipKind.Html);
            AddText(d, o, DataFormats.Rtf, ClipKind.Rtf);
            MemoryStream png = o.GetDataPresent("PNG") ? o.GetData("PNG") as MemoryStream : null;
            if (png != null) d.Add(ClipKind.Png, png.ToArray());
            else if (Clipboard.ContainsImage())
            {
                using (Image image = Clipboard.GetImage())
                    if (image != null)
                    {
                        MemoryStream ms = new MemoryStream();
                        image.Save(ms, ImageFormat.Png);
                        d.Add(ClipKind.Png, ms.ToArray());
                    }
            }
            return d.Items.Count == 0 ? null : d;
        }

        static void AddText(ClipData d, IDataObject o, string format, ClipKind kind)
        {
            if (!o.GetDataPresent(format)) return;
            string s = o.GetData(format) as string;
            if (!string.IsNullOrEmpty(s)) d.Add(kind, Encoding.UTF8.GetBytes(s));
        }

        // Password managers mark secrets with these formats; they are never sent.
        static bool IsPrivate(IDataObject o)
        {
            if (o.GetDataPresent("ExcludeClipboardContentFromMonitorProcessing")) return true;
            return IsZero(o, "CanIncludeInClipboardHistory") || IsZero(o, "CanUploadToCloudClipboard");
        }

        static bool IsZero(IDataObject o, string format)
        {
            if (!o.GetDataPresent(format)) return false;
            MemoryStream ms = o.GetData(format) as MemoryStream;
            if (ms == null) return true;
            byte[] b = ms.ToArray();
            return b.Length >= 4 && BitConverter.ToInt32(b, 0) == 0;
        }

        public void Write(ClipData d, List<string> files)
        {
            DataObject o = new DataObject();
            bool any = false;
            Bitmap bitmap = null;
            foreach (ClipItem i in d.Items)
            {
                switch (i.Kind)
                {
                    case ClipKind.Text: o.SetData(DataFormats.UnicodeText, Encoding.UTF8.GetString(i.Data)); break;
                    case ClipKind.Html: o.SetData(DataFormats.Html, Encoding.UTF8.GetString(i.Data)); break;
                    case ClipKind.Rtf: o.SetData(DataFormats.Rtf, Encoding.UTF8.GetString(i.Data)); break;
                    case ClipKind.Png:
                        using (Image loaded = Image.FromStream(new MemoryStream(i.Data))) bitmap = new Bitmap(loaded);
                        o.SetData(DataFormats.Bitmap, true, bitmap);
                        o.SetData("PNG", false, new MemoryStream(i.Data));
                        break;
                    default: continue;
                }
                any = true;
            }
            if (files.Count > 0)
            {
                StringCollection list = new StringCollection();
                list.AddRange(files.ToArray());
                o.SetFileDropList(list);
                any = true;
            }
            try
            {
                if (any) Clipboard.SetDataObject(o, true, 10, 50);
            }
            finally
            {
                if (bitmap != null) bitmap.Dispose();
            }
        }
    }
}
