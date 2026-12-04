// Look and feel: one quiet dark palette and the few controls the window is built from.
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace CursorTravel
{
    static class Theme
    {
        public static readonly Color Back = Color.FromArgb(23, 25, 33);
        public static readonly Color Surface = Color.FromArgb(30, 34, 44);
        public static readonly Color Field = Color.FromArgb(20, 22, 29);
        public static readonly Color Border = Color.FromArgb(46, 52, 65);
        public static readonly Color Text = Color.FromArgb(234, 236, 240);
        public static readonly Color Muted = Color.FromArgb(150, 158, 172);
        public static readonly Color Accent = Color.FromArgb(80, 188, 172);
        public static readonly Color AccentSoft = Color.FromArgb(34, 56, 60);
        public static readonly Color Primary = Color.FromArgb(45, 126, 117);
        public static readonly Color PrimaryHover = Color.FromArgb(52, 142, 132);
        public static readonly Color Warn = Color.FromArgb(206, 163, 88);

        public static float Scale = 1f;

        public static int S(int v) { return (int)Math.Round(v * Scale); }

        public static Rectangle R(int x, int y, int w, int h) { return new Rectangle(S(x), S(y), S(w), S(h)); }

        public static Font Font(float size, bool strong = false)
        {
            return new Font(strong ? "Segoe UI Semibold" : "Segoe UI", size);
        }

        public static GraphicsPath Round(RectangleF r, float radius)
        {
            float d = radius * 2;
            GraphicsPath p = new GraphicsPath();
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        public static void Panel(Graphics g, RectangleF r, Color fill, Color border, float radius = 8)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            r = new RectangleF(r.X + 0.5f, r.Y + 0.5f, r.Width - 1, r.Height - 1);
            using (GraphicsPath p = Round(r, radius * Scale))
            using (SolidBrush b = new SolidBrush(fill))
            using (Pen pen = new Pen(border))
            {
                g.FillPath(b, p);
                g.DrawPath(pen, p);
            }
        }

        public static void Write(Graphics g, string text, Font font, Color color, Rectangle r, TextFormatFlags flags)
        {
            TextRenderer.DrawText(g, text, font, r, color, flags | TextFormatFlags.NoPrefix);
        }

        static Stream Resource(string name)
        {
            return Assembly.GetExecutingAssembly().GetManifestResourceStream(name);
        }

        public static Icon AppIcon(Size size)
        {
            Stream s = Resource("app.ico");
            if (s == null) return SystemIcons.Application;
            using (s) return new Icon(s, size);
        }

        public static Image Logo()
        {
            Stream s = Resource("logo.png");
            if (s == null) return null;
            using (s)
            using (Image loaded = Image.FromStream(s)) return new Bitmap(loaded);
        }

        [DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

        public static void DarkTitleBar(IntPtr window)
        {
            try
            {
                int on = 1, back = Back.R | (Back.G << 8) | (Back.B << 16);
                DwmSetWindowAttribute(window, 20, ref on, 4);   // dark mode
                DwmSetWindowAttribute(window, 35, ref back, 4); // caption colour (Windows 11)
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr SendMessage(IntPtr window, int message, IntPtr w, string l);

        public static void Placeholder(TextBox box, string text)
        {
            box.HandleCreated += delegate { SendMessage(box.Handle, 0x1501, new IntPtr(1), text); };
        }
    }

    /// <summary>A titled area with a hairline border.</summary>
    class Card : Panel
    {
        public string Title = "", Note = "";

        public Card()
        {
            DoubleBuffered = true;
            BackColor = Theme.Back;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Theme.Panel(e.Graphics, ClientRectangle, Theme.Surface, Theme.Border);
            using (Font strong = Theme.Font(9.5f, true))
            using (Font small = Theme.Font(8.5f))
            {
                Theme.Write(e.Graphics, Title, strong, Theme.Text, Theme.R(13, 9, 200, 20), TextFormatFlags.Left);
                Theme.Write(e.Graphics, Note, small, Theme.Muted, new Rectangle(Width - Theme.S(293), Theme.S(11), Theme.S(280), Theme.S(18)), TextFormatFlags.Right);
            }
        }
    }

    class Caption : Label
    {
        public Caption(float size, Color color, bool strong = false)
        {
            Font = Theme.Font(size, strong);
            ForeColor = color;
            BackColor = Color.Transparent;
            UseMnemonic = false;
        }
    }

    /// <summary>A text box inside a rounded well; the outline turns teal while typing.</summary>
    class InputField : Panel
    {
        public readonly TextBox Box = new TextBox();

        public InputField(string placeholder, bool monospace = false)
        {
            DoubleBuffered = true;
            BackColor = Theme.Surface;
            Box.BorderStyle = BorderStyle.None;
            Box.BackColor = Theme.Field;
            Box.ForeColor = Theme.Text;
            Box.Font = monospace ? new Font("Consolas", 10.5f) : Theme.Font(10);
            Theme.Placeholder(Box, placeholder);
            Box.GotFocus += delegate { Invalidate(); };
            Box.LostFocus += delegate { Invalidate(); };
            Controls.Add(Box);
            Click += delegate { Box.Focus(); };
        }

        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            Box.SetBounds(Theme.S(10), Math.Max(0, (Height - Box.PreferredHeight) / 2), Math.Max(0, Width - Theme.S(20)), Box.PreferredHeight);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Theme.Panel(e.Graphics, ClientRectangle, Theme.Field, Box.Focused ? Theme.Accent : Theme.Border, 6);
        }
    }

    class ActionButton : Button
    {
        readonly bool primary;
        bool hover;

        public ActionButton(bool primary = false)
        {
            this.primary = primary;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
            Font = Theme.Font(9.5f, true);
            Cursor = Cursors.Hand;
        }

        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(Parent is Card ? Theme.Surface : Theme.Back);
            Color fill = primary ? (hover ? Theme.PrimaryHover : Theme.Primary) : (hover ? Theme.Border : Theme.Surface);
            Color edge = primary ? fill : Theme.Border;
            if (Focused && ShowFocusCues) edge = Theme.Accent;
            Theme.Panel(e.Graphics, ClientRectangle, fill, edge, 6);
            Theme.Write(e.Graphics, Text, Font, Enabled ? Theme.Text : Theme.Muted, ClientRectangle,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }
    }

    /// <summary>One half of the two-way role switch.</summary>
    class Segment : RadioButton
    {
        public Segment()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
            Font = Theme.Font(9.5f, true);
            Cursor = Cursors.Hand;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(Theme.Back);
            Color edge = Checked || (Focused && ShowFocusCues) ? Theme.Accent : Theme.Border;
            Theme.Panel(e.Graphics, ClientRectangle, Checked ? Theme.AccentSoft : Theme.Back, edge, 6);
            Theme.Write(e.Graphics, Text, Font, Checked ? Theme.Text : Theme.Muted, ClientRectangle,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }
    }

    class Toggle : CheckBox
    {
        public Toggle()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
            Font = Theme.Font(9.5f);
            Cursor = Cursors.Hand;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(Theme.Back);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            RectangleF track = new RectangleF(1, (Height - Theme.S(18)) / 2f, Theme.S(34), Theme.S(18));
            using (GraphicsPath p = Theme.Round(track, track.Height / 2))
            using (SolidBrush b = new SolidBrush(Checked ? Theme.Primary : Theme.Field))
            using (Pen pen = new Pen(Focused && ShowFocusCues ? Theme.Accent : Checked ? Theme.Primary : Theme.Border))
            {
                g.FillPath(b, p);
                g.DrawPath(pen, p);
            }
            float d = track.Height - Theme.S(6);
            using (SolidBrush knob = new SolidBrush(Checked ? Theme.Text : Theme.Muted))
                g.FillEllipse(knob, Checked ? track.Right - d - Theme.S(3) : track.X + Theme.S(3), track.Y + Theme.S(3), d, d);
            Theme.Write(g, Text, Font, Theme.Text, new Rectangle(Theme.S(44), 0, Width - Theme.S(44), Height), TextFormatFlags.VerticalCenter);
        }
    }

    /// <summary>A coloured dot and one line of state.</summary>
    class StatusLine : Control
    {
        public StatusLine()
        {
            DoubleBuffered = true;
            Font = Theme.Font(9);
        }

        protected override void OnTextChanged(EventArgs e) { Invalidate(); base.OnTextChanged(e); }

        public static Color Tone(string text)
        {
            string t = (text ?? "").ToLowerInvariant();
            foreach (string bad in new string[] { "disconnected", "not ", "rejected", "could not", "missing", "failed" })
                if (t.Contains(bad)) return Theme.Warn;
            return t.Contains("connected") || t.Contains("ready") ? Theme.Accent : Theme.Muted;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(Theme.Back);
            if (string.IsNullOrEmpty(Text)) return;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (SolidBrush b = new SolidBrush(Tone(Text)))
                e.Graphics.FillEllipse(b, Theme.S(2), Height / 2f - Theme.S(4), Theme.S(7), Theme.S(7));
            Theme.Write(e.Graphics, Text, Font, Theme.Text, new Rectangle(Theme.S(18), 0, Width - Theme.S(18), Height),
                TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        }
    }

    /// <summary>
    /// A picture of the desk: this PC in the middle, and the other devices dragged to the side where
    /// they really are. Keyboard: L or P picks a device, arrows place it, Delete switches it off.
    /// </summary>
    class DeskMap : Control
    {
        public const int Laptop = 0, Phone = 1;
        readonly Side[] sides = { Side.Right, Side.Left };
        static readonly string[] names = { "Laptop", "Phone" };
        int selected, dragging = -1;
        Point grab, mouse, downAt;
        bool moved;

        public DeskMap()
        {
            SetStyle(ControlStyles.Selectable, true);
            DoubleBuffered = true;
            TabStop = true;
            AccessibleName = "Device positions";
        }

        public Side LaptopSide { get { return sides[Laptop]; } set { sides[Laptop] = value; Invalidate(); } }
        public Side PhoneSide { get { return sides[Phone]; } set { sides[Phone] = value; Invalidate(); } }

        /// <summary>Moves a device; whatever already sits there swaps into its old place.</summary>
        public void Place(int device, Side side)
        {
            int other = 1 - device;
            if (side != Side.Off && sides[other] == side) sides[other] = sides[device];
            sides[device] = side;
            Invalidate();
        }

        Rectangle Slot(Side side, int device)
        {
            int w = Theme.S(96), h = Theme.S(44), cx = (Width - w) / 2, cy = (Height - h) / 2;
            switch (side)
            {
                case Side.Left: return new Rectangle(Theme.S(2), cy, w, h);
                case Side.Right: return new Rectangle(Width - w - Theme.S(2), cy, w, h);
                case Side.Top: return new Rectangle(cx, Theme.S(2), w, h);
                case Side.Bottom: return new Rectangle(cx, Height - h - Theme.S(2), w, h);
                default: return new Rectangle(device == Laptop ? Theme.S(2) : Width - w - Theme.S(2), Height - h - Theme.S(2), w, h);
            }
        }

        Rectangle Home { get { return new Rectangle((Width - Theme.S(108)) / 2, (Height - Theme.S(58)) / 2, Theme.S(108), Theme.S(58)); } }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(Theme.Surface);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (Font small = Theme.Font(8.5f))
            using (Font strong = Theme.Font(9, true))
            {
                Point mid = new Point(Width / 2, Height / 2);
                using (Pen path = new Pen(Theme.Accent, Theme.S(2)))
                {
                    path.DashPattern = new float[] { 2.2f, 2.2f };
                    path.StartCap = path.EndCap = LineCap.Round;
                    for (int d = 0; d < 2; d++)
                    {
                        if (sides[d] == Side.Off || d == dragging) continue;
                        Rectangle s = Slot(sides[d], d);
                        g.DrawLine(path, mid, new Point(s.X + s.Width / 2, s.Y + s.Height / 2));
                    }
                }
                foreach (Side side in new Side[] { Side.Left, Side.Right, Side.Top, Side.Bottom })
                {
                    if ((sides[0] == side && dragging != 0) || (sides[1] == side && dragging != 1)) continue;
                    Rectangle r = Slot(side, 0);
                    bool target = dragging >= 0 && r.Contains(mouse);
                    using (GraphicsPath p = Theme.Round(r, Theme.S(8)))
                    using (SolidBrush fill = new SolidBrush(target ? Theme.AccentSoft : Theme.Surface))
                    using (Pen dash = new Pen(target ? Theme.Accent : Theme.Border))
                    {
                        dash.DashStyle = DashStyle.Dash;
                        g.FillPath(fill, p);
                        g.DrawPath(dash, p);
                    }
                    string label = side == Side.Top ? "Above" : side == Side.Bottom ? "Below" : side.ToString();
                    Theme.Write(g, label, small, Theme.Muted, r, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                }

                Rectangle home = Home;
                Theme.Panel(g, home, Theme.Field, Theme.Muted, 7);
                Theme.Write(g, "This PC", strong, Theme.Text, home, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);

                for (int d = 0; d < 2; d++)
                {
                    Rectangle r = Slot(sides[d], d);
                    if (d == dragging && moved) r.Location = new Point(mouse.X - grab.X, mouse.Y - grab.Y);
                    DrawDevice(g, d, r, strong, small);
                }
            }
        }

        void DrawDevice(Graphics g, int device, Rectangle r, Font strong, Font small)
        {
            bool off = sides[device] == Side.Off && !(device == dragging && moved);
            bool focus = Focused && selected == device;
            Theme.Panel(g, r, off ? Theme.Surface : Theme.AccentSoft, focus ? Theme.Text : off ? Theme.Border : Theme.Accent, 8);
            Color ink = off ? Theme.Muted : Theme.Accent;
            using (Pen pen = new Pen(ink, Theme.S(1) * 1.4f))
            {
                float x = r.X + Theme.S(11), y = r.Y + r.Height / 2f;
                if (device == Laptop)
                {
                    g.DrawRectangle(pen, x + Theme.S(2), y - Theme.S(8), Theme.S(16), Theme.S(11));
                    g.DrawLine(pen, x - Theme.S(1), y + Theme.S(7), x + Theme.S(21), y + Theme.S(7));
                }
                else
                {
                    using (GraphicsPath p = Theme.Round(new RectangleF(x + Theme.S(5), y - Theme.S(11), Theme.S(12), Theme.S(21)), Theme.S(3)))
                        g.DrawPath(pen, p);
                    g.DrawLine(pen, x + Theme.S(9), y + Theme.S(6), x + Theme.S(13), y + Theme.S(6));
                }
            }
            Rectangle text = new Rectangle(r.X + Theme.S(37), r.Y, r.Width - Theme.S(39), r.Height);
            if (!off) Theme.Write(g, names[device], strong, Theme.Text, text, TextFormatFlags.VerticalCenter);
            else
            {
                Theme.Write(g, names[device], strong, Theme.Muted, new Rectangle(text.X, r.Y + Theme.S(5), text.Width, Theme.S(18)), TextFormatFlags.Left);
                Theme.Write(g, "off", small, Theme.Muted, new Rectangle(text.X, r.Y + Theme.S(23), text.Width, Theme.S(16)), TextFormatFlags.Left);
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            Focus();
            for (int d = 0; d < 2; d++)
            {
                Rectangle r = Slot(sides[d], d);
                if (e.Button != MouseButtons.Left || !r.Contains(e.Location)) continue;
                selected = dragging = d;
                grab = new Point(e.X - r.X, e.Y - r.Y);
                mouse = downAt = e.Location;
                moved = false;
                Invalidate();
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (dragging < 0)
            {
                Cursor = Slot(sides[0], 0).Contains(e.Location) || Slot(sides[1], 1).Contains(e.Location) ? Cursors.Hand : Cursors.Default;
                return;
            }
            mouse = e.Location;
            if (Math.Abs(e.X - downAt.X) + Math.Abs(e.Y - downAt.Y) > Theme.S(5)) moved = true;
            Invalidate();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (dragging < 0) return;
            int d = dragging;
            dragging = -1;
            if (!moved) Place(d, NextFree(d)); // a plain click walks round the free places
            else
            {
                foreach (Side side in new Side[] { Side.Left, Side.Right, Side.Top, Side.Bottom })
                    if (Slot(side, d).Contains(e.Location)) Place(d, side);
                if (Slot(Side.Off, d).Contains(e.Location)) Place(d, Side.Off);
            }
            Invalidate();
        }

        Side NextFree(int device)
        {
            Side[] order = { Side.Right, Side.Bottom, Side.Left, Side.Top, Side.Off };
            int at = Array.IndexOf(order, sides[device]);
            for (int i = 1; i <= order.Length; i++)
            {
                Side s = order[(at + i) % order.Length];
                if (s == Side.Off || sides[1 - device] != s) return s;
            }
            return Side.Off;
        }

        protected override bool IsInputKey(Keys key)
        {
            return key == Keys.Left || key == Keys.Right || key == Keys.Up || key == Keys.Down || base.IsInputKey(key);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            switch (e.KeyCode)
            {
                case Keys.L: selected = Laptop; break;
                case Keys.P: selected = Phone; break;
                case Keys.Left: Place(selected, Side.Left); break;
                case Keys.Right: Place(selected, Side.Right); break;
                case Keys.Up: Place(selected, Side.Top); break;
                case Keys.Down: Place(selected, Side.Bottom); break;
                case Keys.Delete: Place(selected, Side.Off); break;
                default: base.OnKeyDown(e); return;
            }
            e.Handled = true;
            Invalidate();
        }

        protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
        protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
    }

    class DarkMenuColors : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground { get { return Theme.Surface; } }
        public override Color MenuBorder { get { return Theme.Border; } }
        public override Color MenuItemBorder { get { return Theme.AccentSoft; } }
        public override Color MenuItemSelected { get { return Theme.AccentSoft; } }
        public override Color ImageMarginGradientBegin { get { return Theme.Surface; } }
        public override Color ImageMarginGradientMiddle { get { return Theme.Surface; } }
        public override Color ImageMarginGradientEnd { get { return Theme.Surface; } }
    }

    /// <summary>Small bar shown while another device has the mouse and keyboard.</summary>
    class Banner : Form
    {
        string device = "";

        public Banner()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            BackColor = Theme.Surface;
            DoubleBuffered = true;
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams p = base.CreateParams;
                p.ExStyle |= 0x08000000 | 0x00000080 | 0x00000020 | 0x00080000; // no-activate, tool window, click-through, layered
                return p;
            }
        }

        public void ShowFor(string name)
        {
            device = name;
            Rectangle s = Screen.PrimaryScreen.Bounds;
            Size = new Size(Theme.S(380), Theme.S(36));
            Location = new Point(s.Left + (s.Width - Width) / 2, s.Top + Theme.S(8));
            using (GraphicsPath p = Theme.Round(new RectangleF(0, 0, Width, Height), Theme.S(10))) Region = new Region(p);
            Opacity = 0.95;
            Show();
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Theme.Panel(e.Graphics, ClientRectangle, Theme.Surface, Theme.Accent, 10);
            using (SolidBrush b = new SolidBrush(Theme.Accent))
                e.Graphics.FillEllipse(b, Theme.S(15), Height / 2 - Theme.S(4), Theme.S(8), Theme.S(8));
            using (Font strong = Theme.Font(9.5f, true))
            using (Font small = Theme.Font(8.5f))
            {
                Theme.Write(e.Graphics, "Controlling " + device, strong, Theme.Text, new Rectangle(Theme.S(32), 0, Theme.S(180), Height), TextFormatFlags.VerticalCenter);
                Theme.Write(e.Graphics, "Ctrl+Alt+Esc to return", small, Theme.Muted, new Rectangle(Width - Theme.S(176), 0, Theme.S(162), Height), TextFormatFlags.VerticalCenter | TextFormatFlags.Right);
            }
        }
    }
}
