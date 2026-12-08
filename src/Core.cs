// Platform-independent logic: configuration, message types and the input router.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace CursorTravel
{
    public enum Side { Off = 0, Left = 1, Right = 2, Top = 3, Bottom = 4 }

    public struct KeyInfo
    {
        public int Vk;
        public int Scan;
        public bool Extended;

        public KeyInfo(int vk, int scan, bool extended)
        {
            Vk = vk;
            Scan = scan;
            Extended = extended;
        }
    }

    /// <summary>A device that can receive this computer's mouse and keyboard.</summary>
    public interface ITarget
    {
        string Name { get; }
        bool Ready { get; }
        Side Side { get; }
        void Enter(float ratio);
        /// <summary>Control is leaving; the target must release anything still held.</summary>
        void Leave();
        /// <summary>Returns true when the target decided the pointer travelled back to this computer.</summary>
        bool Move(int dx, int dy);
        void Button(int button, bool down);
        void Wheel(int delta, bool horizontal);
        void Key(KeyInfo key, bool down);
    }

    public interface IScreen
    {
        Rectangle Bounds { get; }
        Point Center { get; }
        void SetCursor(Point p);
    }

    public static class Edges
    {
        public const int CornerMargin = 8;
        public const int Inset = 5;

        public static bool Hit(Point p, Rectangle b, Side side)
        {
            bool inY = p.Y >= b.Top + CornerMargin && p.Y < b.Bottom - CornerMargin;
            bool inX = p.X >= b.Left + CornerMargin && p.X < b.Right - CornerMargin;
            switch (side)
            {
                case Side.Left: return inY && p.X <= b.Left;
                case Side.Right: return inY && p.X >= b.Right - 1;
                case Side.Top: return inX && p.Y <= b.Top;
                case Side.Bottom: return inX && p.Y >= b.Bottom - 1;
                default: return false;
            }
        }

        /// <summary>Position along the edge, 0..1.</summary>
        public static float Ratio(Point p, Rectangle b, Side side)
        {
            float r = (side == Side.Left || side == Side.Right)
                ? (p.Y - b.Top) / (float)Math.Max(1, b.Height - 1)
                : (p.X - b.Left) / (float)Math.Max(1, b.Width - 1);
            return Clamp01(r);
        }

        public static Point PointAt(Rectangle b, Side side, float ratio)
        {
            ratio = Clamp01(ratio);
            int y = b.Top + (int)Math.Round(ratio * (b.Height - 1));
            int x = b.Left + (int)Math.Round(ratio * (b.Width - 1));
            switch (side)
            {
                case Side.Left: return new Point(b.Left + Inset, y);
                case Side.Right: return new Point(b.Right - 1 - Inset, y);
                case Side.Top: return new Point(x, b.Top + Inset);
                default: return new Point(x, b.Bottom - 1 - Inset);
            }
        }

        public static Side Opposite(Side s)
        {
            switch (s)
            {
                case Side.Left: return Side.Right;
                case Side.Right: return Side.Left;
                case Side.Top: return Side.Bottom;
                case Side.Bottom: return Side.Top;
                default: return Side.Off;
            }
        }

        public static float Clamp01(float v)
        {
            if (float.IsNaN(v) || v < 0) return 0;
            return v > 1 ? 1 : v;
        }
    }

    /// <summary>
    /// Decides whether each local input event stays here or goes to another device.
    /// Every method returns true when the event must be swallowed locally.
    /// </summary>
    public class Router
    {
        const int VkEscape = 0x1B;
        const int CooldownMs = 250;

        readonly object gate = new object();
        readonly IScreen screen;
        readonly List<ITarget> targets = new List<ITarget>();
        // Which side received the key-down, so the matching key-up goes to the same place.
        readonly Dictionary<int, ITarget> keyOwner = new Dictionary<int, ITarget>();
        readonly Dictionary<int, ITarget> buttonOwner = new Dictionary<int, ITarget>();
        readonly Stopwatch sinceSwitch = Stopwatch.StartNew();
        ITarget active;
        float lastRatio = 0.5f;
        bool firstSwitch = true;

        public event Action<ITarget> ActiveChanged;
        /// <summary>Ctrl+Alt+S was pressed: switch the laptop sound on or off.</summary>
        public event Action SoundShortcut;

        public Router(IScreen screen)
        {
            this.screen = screen;
        }

        public ITarget Active { get { lock (gate) return active; } }

        public void SetTargets(IEnumerable<ITarget> list)
        {
            lock (gate)
            {
                ReleaseLocked();
                targets.Clear();
                targets.AddRange(list);
            }
        }

        public bool MouseMove(Point p)
        {
            lock (gate)
            {
                CheckAlive();
                if (active != null)
                {
                    Point c = screen.Center;
                    int dx = p.X - c.X, dy = p.Y - c.Y;
                    // Events queued before the cursor was re-centred would look like a huge jump.
                    Rectangle b = screen.Bounds;
                    if (sinceSwitch.ElapsedMilliseconds < 60 && (Math.Abs(dx) > b.Width / 4 || Math.Abs(dy) > b.Height / 4))
                        return true;
                    if ((dx != 0 || dy != 0) && active.Move(dx, dy) && !AnyButtonOwnedBy(active))
                        ReturnLocked(lastRatio);
                    return true;
                }

                if (AnyButtonDown()) return false; // never switch in the middle of a drag
                if (!firstSwitch && sinceSwitch.ElapsedMilliseconds < CooldownMs) return false;
                Rectangle bounds = screen.Bounds;
                foreach (ITarget t in targets)
                {
                    if (!t.Ready || !Edges.Hit(p, bounds, t.Side)) continue;
                    lastRatio = Edges.Ratio(p, bounds, t.Side);
                    active = t;
                    MarkSwitch();
                    screen.SetCursor(screen.Center);
                    t.Enter(lastRatio);
                    Raise();
                    return true;
                }
                return false;
            }
        }

        public bool Button(int button, bool down)
        {
            lock (gate)
            {
                CheckAlive();
                return Route(buttonOwner, button, down, delegate(ITarget t) { t.Button(button, down); });
            }
        }

        public bool Wheel(int delta, bool horizontal)
        {
            lock (gate)
            {
                CheckAlive();
                if (active == null) return false;
                active.Wheel(delta, horizontal);
                return true;
            }
        }

        public bool Key(KeyInfo key, bool down)
        {
            lock (gate)
            {
                CheckAlive();
                bool ctrlAlt = down && Held(0xA2, 0xA3, 0x11) && Held(0xA4, 0xA5, 0x12);
                if (active != null && ctrlAlt && key.Vk == VkEscape)
                {
                    keyOwner[KeyId(key)] = active; // so the Esc key-up is swallowed too
                    ReturnLocked(lastRatio);
                    return true;
                }
                Action toggle = SoundShortcut;
                if (ctrlAlt && key.Vk == 0x53 && toggle != null && !keyOwner.ContainsKey(KeyId(key)))
                {
                    keyOwner[KeyId(key)] = Swallowed;
                    toggle();
                    return true;
                }
                // Ctrl+Alt+arrow jumps to the device on that side, without pushing against the edge.
                // Games keep the pointer away from the edges, so this is the way over while playing.
                Side toward = ArrowSide(key.Vk);
                if (ctrlAlt && toward != Side.Off && !keyOwner.ContainsKey(KeyId(key)))
                {
                    if (active == null)
                    {
                        foreach (ITarget t in targets)
                        {
                            if (!t.Ready || t.Side != toward) continue;
                            keyOwner[KeyId(key)] = Swallowed;
                            lastRatio = 0.5f;
                            active = t;
                            MarkSwitch();
                            screen.SetCursor(screen.Center);
                            t.Enter(lastRatio);
                            Raise();
                            return true;
                        }
                    }
                    else if (toward == Edges.Opposite(active.Side))
                    {
                        keyOwner[KeyId(key)] = Swallowed;
                        ReturnLocked(lastRatio);
                        return true;
                    }
                }
                return Route(keyOwner, KeyId(key), down, delegate(ITarget t) { t.Key(key, down); }, key.Vk);
            }
        }

        /// <summary>Called when a device reports that the pointer came back.</summary>
        public void ReturnFrom(ITarget t, float ratio)
        {
            lock (gate)
            {
                if (active == t) ReturnLocked(ratio);
            }
        }

        /// <summary>Takes control back unconditionally (escape hotkey, lock screen, exit).</summary>
        public void Release()
        {
            lock (gate) ReleaseLocked();
        }

        /// <summary>The connection to this device ended or was replaced.</summary>
        public void Drop(ITarget t)
        {
            lock (gate)
            {
                if (active == t) ReturnLocked(lastRatio);
            }
        }

        /// <summary>For lock screen and user switching, where key releases never reach us.</summary>
        public void Reset()
        {
            lock (gate)
            {
                ReleaseLocked();
                keyOwner.Clear();
                buttonOwner.Clear();
                vkOfKey.Clear();
            }
        }

        /// <summary>Takes control back if the active device went away.</summary>
        public void Watchdog()
        {
            lock (gate) CheckAlive();
        }

        // ----- internals -----

        readonly Dictionary<int, int> vkOfKey = new Dictionary<int, int>();

        /// <summary>Owner of a shortcut key: its release goes nowhere.</summary>
        static readonly ITarget Swallowed = new NoTarget();

        class NoTarget : ITarget
        {
            public string Name { get { return ""; } }
            public bool Ready { get { return false; } }
            public Side Side { get { return Side.Off; } }
            public void Enter(float ratio) { }
            public void Leave() { }
            public bool Move(int dx, int dy) { return false; }
            public void Button(int button, bool down) { }
            public void Wheel(int delta, bool horizontal) { }
            public void Key(KeyInfo k, bool down) { }
        }

        static Side ArrowSide(int vk)
        {
            switch (vk)
            {
                case 0x25: return Side.Left;
                case 0x26: return Side.Top;
                case 0x27: return Side.Right;
                case 0x28: return Side.Bottom;
                default: return Side.Off;
            }
        }

        static int KeyId(KeyInfo k)
        {
            int code = k.Scan != 0 ? k.Scan : 0x10000 + k.Vk;
            return k.Extended ? code | 0x1000000 : code;
        }

        bool Route(Dictionary<int, ITarget> owners, int id, bool down, Action<ITarget> send, int vk = 0)
        {
            ITarget owner;
            bool known = owners.TryGetValue(id, out owner);
            if (down)
            {
                if (!known)
                {
                    owner = active; // null means this computer
                    owners[id] = owner;
                    if (vk != 0) vkOfKey[id] = vk;
                }
            }
            else
            {
                owners.Remove(id);
                if (vk != 0) vkOfKey.Remove(id);
                if (!known) owner = null; // pressed before we started watching
            }
            if (owner == null) return false;
            if (owner == active) send(owner);
            return true; // belongs to a device: never leak it to this computer
        }

        bool Held(params int[] vks)
        {
            foreach (int v in vkOfKey.Values)
                if (Array.IndexOf(vks, v) >= 0) return true;
            return false;
        }

        bool AnyButtonDown()
        {
            return buttonOwner.Count > 0;
        }

        bool AnyButtonOwnedBy(ITarget t)
        {
            foreach (ITarget o in buttonOwner.Values)
                if (o == t) return true;
            return false;
        }

        void CheckAlive()
        {
            if (active != null && !active.Ready) ReturnLocked(lastRatio);
        }

        void ReleaseLocked()
        {
            if (active != null) ReturnLocked(lastRatio);
        }

        void ReturnLocked(float ratio)
        {
            ITarget t = active;
            active = null;
            MarkSwitch();
            screen.SetCursor(Edges.PointAt(screen.Bounds, t.Side, ratio));
            t.Leave();
            Raise();
        }

        void MarkSwitch()
        {
            firstSwitch = false;
            sinceSwitch.Restart();
        }

        void Raise()
        {
            Action<ITarget> h = ActiveChanged;
            if (h != null) h(active);
        }
    }

    /// <summary>Plain key=value settings file kept next to the program.</summary>
    public class Config
    {
        public bool IsMain = true;
        public string Key = "";
        public Side ComputerSide = Side.Right;
        public Side PhoneSide = Side.Left;
        public string HostAddress = "";
        public int Port = 45781;
        public double PhoneSpeed = 1.0;
        public int PhoneReturnPush = 120;
        public bool Clipboard = true;
        public int ClipboardLimitMb = 100;
        public bool Sound = true;

        public static Config Load(string path)
        {
            Config c = new Config();
            if (!File.Exists(path)) return c;
            foreach (string raw in File.ReadAllLines(path))
            {
                string line = raw.Trim();
                int eq = line.IndexOf('=');
                if (line.StartsWith("#") || eq <= 0) continue;
                string k = line.Substring(0, eq).Trim().ToLowerInvariant();
                string v = line.Substring(eq + 1).Trim();
                int i;
                double d;
                Side s;
                switch (k)
                {
                    case "role": c.IsMain = !v.Equals("laptop", StringComparison.OrdinalIgnoreCase); break;
                    case "key": c.Key = v; break;
                    case "computer_side": if (TrySide(v, out s)) c.ComputerSide = s; break;
                    case "phone_side": if (TrySide(v, out s)) c.PhoneSide = s; break;
                    case "host": c.HostAddress = v; break;
                    case "port": if (int.TryParse(v, out i) && i > 0 && i < 65535) c.Port = i; break;
                    case "phone_speed":
                        if (double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out d) && d >= 0.1 && d <= 10) c.PhoneSpeed = d;
                        break;
                    case "clipboard": c.Clipboard = !v.Equals("off", StringComparison.OrdinalIgnoreCase); break;
                    case "clipboard_limit_mb": if (int.TryParse(v, out i) && i >= 1 && i <= 500) c.ClipboardLimitMb = i; break;
                    case "sound": c.Sound = !v.Equals("off", StringComparison.OrdinalIgnoreCase); break;
                    case "phone_return_push": if (int.TryParse(v, out i) && i >= 0 && i <= 5000) c.PhoneReturnPush = i; break;
                }
            }
            return c;
        }

        static bool TrySide(string v, out Side s)
        {
            return Enum.TryParse<Side>(v, true, out s) && Enum.IsDefined(typeof(Side), s);
        }

        public void Save(string path)
        {
            File.WriteAllLines(path, new string[] {
                "# CursorTravel settings. Keep the key private.",
                "role=" + (IsMain ? "main" : "laptop"),
                "key=" + Key,
                "# side of the main PC where each device sits: left, right, top, bottom, off",
                "computer_side=" + ComputerSide.ToString().ToLowerInvariant(),
                "phone_side=" + PhoneSide.ToString().ToLowerInvariant(),
                "# laptop only: main PC address, leave empty to find it automatically",
                "host=" + HostAddress,
                "port=" + Port,
                "# phone pointer speed multiplier, and how far to push past the edge to come back",
                "phone_speed=" + PhoneSpeed.ToString(CultureInfo.InvariantCulture),
                "phone_return_push=" + PhoneReturnPush,
                "# copy and paste follows you between the computers: on or off, and the largest copy sent",
                "clipboard=" + (Clipboard ? "on" : "off"),
                "clipboard_limit_mb=" + ClipboardLimitMb,
                "# play the laptop sound on the main PC (its own speakers go quiet meanwhile): on or off",
                "sound=" + (Sound ? "on" : "off")
            });
        }

        const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

        public static string NewKey()
        {
            byte[] r = new byte[16];
            using (RNGCryptoServiceProvider rng = new RNGCryptoServiceProvider()) rng.GetBytes(r);
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < r.Length; i++)
            {
                if (i > 0 && i % 4 == 0) sb.Append('-');
                sb.Append(Alphabet[r[i] & 31]);
            }
            return sb.ToString();
        }

        public static string NormalizeKey(string key)
        {
            StringBuilder sb = new StringBuilder();
            foreach (char ch in (key ?? "").ToUpperInvariant())
                if (char.IsLetterOrDigit(ch)) sb.Append(ch);
            return sb.ToString();
        }
    }
}
