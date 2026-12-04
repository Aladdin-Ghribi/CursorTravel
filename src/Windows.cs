// Win32 layer: global input capture on the main PC, input replay on the laptop.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace CursorTravel
{
    static class Native
    {
        public const int WH_KEYBOARD_LL = 13, WH_MOUSE_LL = 14;
        public const int WM_KEYDOWN = 0x100, WM_SYSKEYDOWN = 0x104;
        public const int WM_MOUSEMOVE = 0x200, WM_LBUTTONDOWN = 0x201, WM_LBUTTONUP = 0x202,
            WM_RBUTTONDOWN = 0x204, WM_RBUTTONUP = 0x205, WM_MBUTTONDOWN = 0x207, WM_MBUTTONUP = 0x208,
            WM_MOUSEWHEEL = 0x20A, WM_XBUTTONDOWN = 0x20B, WM_XBUTTONUP = 0x20C, WM_MOUSEHWHEEL = 0x20E;
        public const uint LLMHF_INJECTED = 1, LLKHF_EXTENDED = 1, LLKHF_INJECTED = 0x10;
        /// <summary>Marks the input we replay, so it is never captured again.</summary>
        public static readonly IntPtr OwnInput = new IntPtr(0x43545231);

        [StructLayout(LayoutKind.Sequential)]
        public struct POINT { public int X, Y; }

        [StructLayout(LayoutKind.Sequential)]
        public struct MSLLHOOKSTRUCT { public POINT pt; public uint mouseData, flags, time; public IntPtr extra; }

        [StructLayout(LayoutKind.Sequential)]
        public struct KBDLLHOOKSTRUCT { public uint vkCode, scanCode, flags, time; public IntPtr extra; }

        [StructLayout(LayoutKind.Sequential)]
        public struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr extra; }

        [StructLayout(LayoutKind.Sequential)]
        public struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public IntPtr extra; }

        [StructLayout(LayoutKind.Explicit)]
        public struct InputUnion
        {
            [FieldOffset(0)] public MOUSEINPUT mouse;
            [FieldOffset(0)] public KEYBDINPUT keyboard;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct INPUT { public uint type; public InputUnion u; }

        public delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr SetWindowsHookEx(int id, HookProc proc, IntPtr module, uint thread);
        [DllImport("user32.dll")]
        public static extern bool UnhookWindowsHookEx(IntPtr hook);
        [DllImport("user32.dll")]
        public static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr GetModuleHandle(string name);
        [DllImport("user32.dll")]
        public static extern bool SetCursorPos(int x, int y);
        [DllImport("user32.dll")]
        public static extern bool GetCursorPos(out POINT p);
        [DllImport("user32.dll")]
        public static extern int GetSystemMetrics(int index);
        [DllImport("user32.dll", SetLastError = true)]
        public static extern uint SendInput(uint count, INPUT[] inputs, int size);
        [DllImport("user32.dll")]
        public static extern bool SetProcessDpiAwarenessContext(IntPtr context);
        [DllImport("user32.dll")]
        public static extern bool SetProcessDPIAware();

        [DllImport("winmm.dll")]
        static extern uint timeBeginPeriod(uint ms);
        [DllImport("kernel32.dll")]
        static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32.dll")]
        static extern bool SetProcessInformation(IntPtr process, int infoClass, ref PowerThrottling info, int size);

        [StructLayout(LayoutKind.Sequential)]
        struct PowerThrottling { public uint Version, ControlMask, StateMask; }

        /// <summary>Millisecond-accurate waits, also while we only live in the tray.</summary>
        public static void EnablePreciseTimers()
        {
            timeBeginPeriod(1);
            // Windows 11 would otherwise ignore the request for programs without a visible window.
            PowerThrottling p = new PowerThrottling { Version = 1, ControlMask = 4, StateMask = 0 };
            try { SetProcessInformation(GetCurrentProcess(), 4, ref p, Marshal.SizeOf(typeof(PowerThrottling))); }
            catch (EntryPointNotFoundException) { }
        }

        public static void EnableDpiAwareness()
        {
            try { if (SetProcessDpiAwarenessContext(new IntPtr(-4))) return; }
            catch (EntryPointNotFoundException) { }
            SetProcessDPIAware();
        }
    }

    public class WinScreen : IScreen
    {
        public Rectangle Bounds
        {
            get
            {
                return new Rectangle(Native.GetSystemMetrics(76), Native.GetSystemMetrics(77),
                    Native.GetSystemMetrics(78), Native.GetSystemMetrics(79));
            }
        }

        public Point Center
        {
            get { return new Point(Native.GetSystemMetrics(0) / 2, Native.GetSystemMetrics(1) / 2); }
        }

        public void SetCursor(Point p)
        {
            Native.SetCursorPos(p.X, p.Y);
        }
    }

    /// <summary>Low-level mouse and keyboard hooks on a dedicated thread.</summary>
    public class InputHook : IDisposable
    {
        readonly Router router;
        readonly Native.HookProc mouseProc, keyProc; // kept alive for the native side
        IntPtr mouseHook, keyHook;
        Thread thread;
        ApplicationContext context;
        Control marshal;
        Exception startError;

        public InputHook(Router router)
        {
            this.router = router;
            mouseProc = Mouse;
            keyProc = Keyboard;
        }

        public void Start()
        {
            ManualResetEvent ready = new ManualResetEvent(false);
            thread = new Thread(delegate()
            {
                try
                {
                    context = new ApplicationContext();
                    marshal = new Control();
                    marshal.CreateControl();
                    IntPtr h = marshal.Handle;
                    IntPtr module = Native.GetModuleHandle(null);
                    mouseHook = Native.SetWindowsHookEx(Native.WH_MOUSE_LL, mouseProc, module, 0);
                    keyHook = Native.SetWindowsHookEx(Native.WH_KEYBOARD_LL, keyProc, module, 0);
                    if (mouseHook == IntPtr.Zero || keyHook == IntPtr.Zero)
                        throw new InvalidOperationException("Could not capture mouse and keyboard");
                }
                catch (Exception e)
                {
                    startError = e;
                    Unhook();
                    ready.Set();
                    return;
                }
                ready.Set();
                Application.Run(context);
                Unhook();
            });
            thread.IsBackground = true;
            thread.Priority = ThreadPriority.Highest;
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            ready.WaitOne();
            if (startError != null) throw startError;
        }

        IntPtr Mouse(int code, IntPtr wParam, IntPtr lParam)
        {
            try
            {
                if (code >= 0)
                {
                    Native.MSLLHOOKSTRUCT s = (Native.MSLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(Native.MSLLHOOKSTRUCT));
                    if ((s.flags & Native.LLMHF_INJECTED) == 0 && HandleMouse((int)wParam, s)) return new IntPtr(1);
                }
            }
            catch (Exception) { router.Release(); }
            return Native.CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
        }

        bool HandleMouse(int message, Native.MSLLHOOKSTRUCT s)
        {
            int high = (short)(s.mouseData >> 16);
            switch (message)
            {
                case Native.WM_MOUSEMOVE: return router.MouseMove(new Point(s.pt.X, s.pt.Y));
                case Native.WM_LBUTTONDOWN: return router.Button(0, true);
                case Native.WM_LBUTTONUP: return router.Button(0, false);
                case Native.WM_RBUTTONDOWN: return router.Button(1, true);
                case Native.WM_RBUTTONUP: return router.Button(1, false);
                case Native.WM_MBUTTONDOWN: return router.Button(2, true);
                case Native.WM_MBUTTONUP: return router.Button(2, false);
                case Native.WM_XBUTTONDOWN: return router.Button(2 + high, true);
                case Native.WM_XBUTTONUP: return router.Button(2 + high, false);
                case Native.WM_MOUSEWHEEL: return router.Wheel(high, false);
                case Native.WM_MOUSEHWHEEL: return router.Wheel(high, true);
                default: return router.Active != null;
            }
        }

        IntPtr Keyboard(int code, IntPtr wParam, IntPtr lParam)
        {
            try
            {
                if (code >= 0)
                {
                    Native.KBDLLHOOKSTRUCT s = (Native.KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(Native.KBDLLHOOKSTRUCT));
                    if (Captures(s.vkCode, s.flags, s.extra))
                    {
                        int m = (int)wParam;
                        bool down = m == Native.WM_KEYDOWN || m == Native.WM_SYSKEYDOWN;
                        KeyInfo k = new KeyInfo((int)s.vkCode, (int)s.scanCode, (s.flags & Native.LLKHF_EXTENDED) != 0);
                        if (router.Key(k, down)) return new IntPtr(1);
                    }
                }
            }
            catch (Exception) { router.Release(); }
            return Native.CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
        }

        /// <summary>
        /// Some programs (hold-to-talk tools, remappers) take a key away and type it again
        /// themselves, so injected keys must be forwarded too. Only our own replays and
        /// text-character injections, which carry no real key, are left alone.
        /// </summary>
        internal static bool Captures(uint vk, uint flags, IntPtr extra)
        {
            if ((flags & Native.LLKHF_INJECTED) == 0) return true;
            return extra != Native.OwnInput && vk != 0xE7; // VK_PACKET
        }

        void Unhook()
        {
            if (mouseHook != IntPtr.Zero) Native.UnhookWindowsHookEx(mouseHook);
            if (keyHook != IntPtr.Zero) Native.UnhookWindowsHookEx(keyHook);
            mouseHook = keyHook = IntPtr.Zero;
        }

        public void Dispose()
        {
            router.Release();
            if (thread != null && thread.IsAlive && marshal != null)
            {
                marshal.BeginInvoke((MethodInvoker)delegate { context.ExitThread(); });
                thread.Join(1000);
            }
        }
    }

    /// <summary>Replays the main PC's input on the laptop with SendInput.</summary>
    public class WinInjector : IInjector
    {
        const uint MOVE = 0x1, LEFTDOWN = 0x2, LEFTUP = 0x4, RIGHTDOWN = 0x8, RIGHTUP = 0x10, MIDDLEDOWN = 0x20,
            MIDDLEUP = 0x40, XDOWN = 0x80, XUP = 0x100, WHEEL = 0x800, HWHEEL = 0x1000, VIRTUALDESK = 0x4000, ABSOLUTE = 0x8000;
        const uint KEY_EXTENDED = 0x1, KEY_UP = 0x2, KEY_SCANCODE = 0x8;

        readonly object gate = new object();
        readonly WinScreen screen = new WinScreen();
        readonly HashSet<int> buttons = new HashSet<int>();
        readonly Dictionary<int, KeyInfo> keys = new Dictionary<int, KeyInfo>();
        Side side = Side.Off; // where this laptop sits relative to the main PC
        readonly System.Diagnostics.Stopwatch sinceMove = new System.Diagnostics.Stopwatch();
        Point position;

        public void Enter(Side s, float ratio)
        {
            lock (gate)
            {
                side = s;
                Point p = Edges.PointAt(screen.Bounds, Edges.Opposite(s), ratio);
                MoveTo(p.X, p.Y);
            }
        }

        public void Leave()
        {
            lock (gate)
            {
                foreach (KeyInfo k in new List<KeyInfo>(keys.Values)) SendKey(k, false);
                foreach (int b in new List<int>(buttons)) SendButton(b, false);
                keys.Clear();
                buttons.Clear();
                side = Side.Off;
            }
        }

        public float? Move(int dx, int dy)
        {
            lock (gate)
            {
                if (side == Side.Off) return null;
                // While moves are streaming, the system cursor lags behind what we already sent
                // (especially when the program under it is busy), and adding to that stale value
                // loses movement. Only read it back after a pause, e.g. if the touchpad was used.
                if (!sinceMove.IsRunning || sinceMove.ElapsedMilliseconds > 250)
                {
                    Native.POINT now;
                    if (!Native.GetCursorPos(out now)) return null; // locked or secure desktop
                    position = new Point(now.X, now.Y);
                }
                sinceMove.Restart();
                Point c = position;
                Rectangle b = screen.Bounds;
                int x = c.X + dx, y = c.Y + dy;
                Side back = Edges.Opposite(side);
                bool crossed = (back == Side.Left && x < b.Left) || (back == Side.Right && x >= b.Right)
                    || (back == Side.Top && y < b.Top) || (back == Side.Bottom && y >= b.Bottom);
                if (crossed && buttons.Count == 0)
                {
                    float ratio = Edges.Ratio(new Point(c.X, c.Y), b, back);
                    side = Side.Off;
                    return ratio;
                }
                MoveTo(Math.Max(b.Left, Math.Min(b.Right - 1, x)), Math.Max(b.Top, Math.Min(b.Bottom - 1, y)));
                return null;
            }
        }

        public void Button(int button, bool down)
        {
            lock (gate)
            {
                if (down) buttons.Add(button);
                else buttons.Remove(button);
                SendButton(button, down);
            }
        }

        public void Wheel(int delta, bool horizontal)
        {
            SendMouse(0, 0, unchecked((uint)delta), horizontal ? HWHEEL : WHEEL);
        }

        public void Key(KeyInfo k, bool down)
        {
            lock (gate)
            {
                int id = (k.Vk << 17) | (k.Scan << 1) | (k.Extended ? 1 : 0);
                if (down) keys[id] = k;
                else keys.Remove(id);
                SendKey(k, down);
            }
        }

        // Absolute positioning avoids applying this machine's mouse acceleration a second time.
        void MoveTo(int x, int y)
        {
            position = new Point(x, y);
            sinceMove.Restart();
            Rectangle b = screen.Bounds;
            int nx = (int)(((long)(x - b.Left) * 65536 + b.Width - 1) / b.Width);
            int ny = (int)(((long)(y - b.Top) * 65536 + b.Height - 1) / b.Height);
            SendMouse(nx, ny, 0, MOVE | ABSOLUTE | VIRTUALDESK);
        }

        void SendButton(int button, bool down)
        {
            switch (button)
            {
                case 0: SendMouse(0, 0, 0, down ? LEFTDOWN : LEFTUP); break;
                case 1: SendMouse(0, 0, 0, down ? RIGHTDOWN : RIGHTUP); break;
                case 2: SendMouse(0, 0, 0, down ? MIDDLEDOWN : MIDDLEUP); break;
                case 3:
                case 4: SendMouse(0, 0, (uint)(button - 2), down ? XDOWN : XUP); break;
            }
        }

        void SendKey(KeyInfo k, bool down)
        {
            Native.INPUT input = new Native.INPUT();
            input.type = 1;
            input.u.keyboard = Translate(k, down);
            Send(input);
        }

        // Modifier keys by virtual key: the scan code and E0 prefix they really have. The capture
        // hook can flag Right Shift as extended, and replaying that produces no key at all.
        static readonly Dictionary<int, KeyInfo> modifiers = new Dictionary<int, KeyInfo> {
            { 0xA0, new KeyInfo(0xA0, 0x2A, false) }, { 0xA1, new KeyInfo(0xA1, 0x36, false) },
            { 0xA2, new KeyInfo(0xA2, 0x1D, false) }, { 0xA3, new KeyInfo(0xA3, 0x1D, true) },
            { 0xA4, new KeyInfo(0xA4, 0x38, false) }, { 0xA5, new KeyInfo(0xA5, 0x38, true) },
            { 0x5B, new KeyInfo(0x5B, 0x5B, true) }, { 0x5C, new KeyInfo(0x5C, 0x5C, true) } };

        internal static Native.KEYBDINPUT Translate(KeyInfo k, bool down)
        {
            KeyInfo fixedKey;
            if (modifiers.TryGetValue(k.Vk, out fixedKey)) k = fixedKey;
            Native.KEYBDINPUT i = new Native.KEYBDINPUT();
            // Media/browser keys, Pause and Num Lock are only reliable by virtual key.
            bool byVk = k.Scan == 0 || (k.Vk >= 0xA6 && k.Vk <= 0xB7) || k.Vk == 0x13 || k.Vk == 0x90;
            if (byVk) i.wVk = (ushort)k.Vk;
            else
            {
                i.wScan = (ushort)(k.Scan & 0xFF);
                i.dwFlags = KEY_SCANCODE;
            }
            if (k.Extended) i.dwFlags |= KEY_EXTENDED;
            if (!down) i.dwFlags |= KEY_UP;
            i.extra = Native.OwnInput;
            return i;
        }

        void SendMouse(int x, int y, uint data, uint flags)
        {
            Native.INPUT input = new Native.INPUT();
            input.type = 0;
            input.u.mouse = new Native.MOUSEINPUT { dx = x, dy = y, mouseData = data, dwFlags = flags };
            Send(input);
        }

        static void Send(Native.INPUT input)
        {
            Native.SendInput(1, new Native.INPUT[] { input }, Marshal.SizeOf(typeof(Native.INPUT)));
        }
    }
}
