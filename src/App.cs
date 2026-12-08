// Settings window, tray icon and start-up.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace CursorTravel
{
    class MainForm : Form
    {
        readonly string configPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "cursortravel.ini");
        Config cfg;

        readonly Segment mainRole = new Segment(), laptopRole = new Segment();
        readonly InputField keyField = new InputField("XXXX-XXXX-XXXX-XXXX", true), hostField = new InputField("Found automatically"),
            addressField = new InputField("Phone IP:port"), codeField = new InputField("6-digit code");
        readonly DeskMap desk = new DeskMap();
        readonly ActionButton newKey = new ActionButton(), apply = new ActionButton(true), pair = new ActionButton();
        readonly StatusLine computerStatus = new StatusLine(), phoneStatus = new StatusLine();
        readonly Caption hint = new Caption(8.5f, Theme.Muted);
        readonly Card keyCard = new Card(), deskCard = new Card(), phoneCard = new Card(), hostCard = new Card();
        readonly Toggle clipboardBox = new Toggle(), soundBox = new Toggle();
        SoundPlayer player;
        internal static readonly string muteMarker = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "cursortravel.muted");
        readonly PictureBox logo = new PictureBox();
        readonly Caption title = new Caption(15, Theme.Text, true), subtitle = new Caption(9, Theme.Muted);
        TextBox keyBox { get { return keyField.Box; } }
        TextBox hostBox { get { return hostField.Box; } }
        TextBox pairAddress { get { return addressField.Box; } }
        TextBox pairCode { get { return codeField.Box; } }
        ClipSync clip;
        readonly NotifyIcon tray = new NotifyIcon();
        readonly Banner banner = new Banner();
        readonly System.Windows.Forms.Timer watchdog = new System.Windows.Forms.Timer();

        Router router;
        InputHook hook;
        ComputerTarget computer;
        PhoneTarget phone;
        LaptopClient client;
        WinInjector injector;
        int generation;
        bool exiting, usedAdb;
        readonly bool startHidden;

        public MainForm()
        {
            bool firstRun = !File.Exists(configPath);
            cfg = Config.Load(configPath);
            if (firstRun) cfg.Key = Config.NewKey();
            startHidden = !firstRun && cfg.Key.Length > 0;

            Text = "CursorTravel";
            using (Graphics g = CreateGraphics()) Theme.Scale = g.DpiX / 96f;
            Font = Theme.Font(9);
            BackColor = Theme.Back;
            ForeColor = Theme.Text;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            Icon = Theme.AppIcon(SystemInformation.IconSize);
            Build();

            mainRole.Checked = cfg.IsMain;
            laptopRole.Checked = !cfg.IsMain;
            keyBox.Text = cfg.Key;
            hostBox.Text = cfg.HostAddress;
            desk.LaptopSide = cfg.ComputerSide;
            desk.PhoneSide = cfg.PhoneSide;
            clipboardBox.Checked = cfg.Clipboard;
            soundBox.Checked = cfg.Sound;
            string generated = firstRun ? cfg.Key : null;
            mainRole.CheckedChanged += delegate
            {
                // On first run, a laptop must type the main PC key rather than keep a fresh one.
                if (generated != null)
                {
                    if (!mainRole.Checked && keyBox.Text == generated) keyBox.Text = "";
                    else if (mainRole.Checked && keyBox.Text == "") keyBox.Text = generated;
                }
                ShowRole();
            };
            newKey.Click += delegate { keyBox.Text = Config.NewKey(); };
            soundBox.CheckedChanged += delegate { SetSound(soundBox.Checked); };
            apply.Click += delegate { Apply(); };
            pair.Click += delegate { PairPhone(); };
            pairCode.TextChanged += delegate { pair.Text = pairCode.Text.Trim().Length == 0 ? "Connect" : "Pair phone"; pair.Invalidate(); };
            ShowRole();

            ContextMenuStrip menu = new ContextMenuStrip();
            menu.Renderer = new ToolStripProfessionalRenderer(new DarkMenuColors());
            menu.ShowImageMargin = false;
            menu.Items.Add("Settings", null, delegate { ShowSettings(); });
            menu.Items.Add("Exit", null, delegate { ShowSettings(); exiting = true; Close(); });
            foreach (ToolStripItem item in menu.Items) item.ForeColor = Theme.Text;
            tray.Icon = Theme.AppIcon(SystemInformation.SmallIconSize);
            tray.Text = "CursorTravel";
            tray.ContextMenuStrip = menu;
            tray.Visible = true;
            tray.DoubleClick += delegate { ShowSettings(); };

            watchdog.Interval = 500;
            watchdog.Tick += delegate { if (router != null) router.Watchdog(); };
            watchdog.Start();
            SystemEvents.SessionSwitch += OnSessionSwitch;

            IntPtr h = Handle; // needed so background threads can post status before the window is shown
            if (startHidden) BeginInvoke((MethodInvoker)StartServices);
        }

        protected override void SetVisibleCore(bool value)
        {
            if (startHidden && !shownOnce)
            {
                shownOnce = true;
                value = false;
            }
            base.SetVisibleCore(value);
        }

        bool shownOnce;

        void ShowSettings()
        {
            Show();
            WindowState = FormWindowState.Normal;
            Activate();
        }

        static void Put(Control parent, Control c, int x, int y, int w, int h, string text = null)
        {
            if (text != null) c.Text = text;
            c.Bounds = Theme.R(x, y, w, h);
            parent.Controls.Add(c);
        }

        void Build()
        {
            logo.Image = Theme.Logo();
            logo.SizeMode = PictureBoxSizeMode.Zoom;
            Put(this, logo, 24, 16, 48, 48);
            Put(this, title, 84, 15, 360, 28, "CursorTravel");
            Put(this, subtitle, 86, 43, 360, 20, "One mouse and keyboard. Just push the edge.");

            Put(this, mainRole, 24, 78, 214, 34, "Main PC");
            Put(this, laptopRole, 242, 78, 214, 34, "Laptop");

            keyCard.Title = "Pairing key";
            keyCard.Note = "Same on both computers";
            Put(this, keyCard, 24, 122, 432, 76);
            Put(keyCard, keyField, 13, 34, 308, 31);
            Put(keyCard, newKey, 329, 34, 90, 31, "New key");

            deskCard.Title = "Your desk";
            deskCard.Note = "Drag each device to where it sits";
            Put(this, deskCard, 24, 208, 432, 220);
            Put(deskCard, desk, 13, 36, 406, 172);

            phoneCard.Title = "Android phone";
            phoneCard.Note = "Wireless debugging, first time only";
            Put(this, phoneCard, 24, 438, 432, 100);
            Put(phoneCard, addressField, 13, 34, 186, 31);
            Put(phoneCard, codeField, 207, 34, 108, 31);
            Put(phoneCard, pair, 323, 34, 96, 31, "Connect");
            Caption help = new Caption(8.5f, Theme.Muted);
            help.BackColor = Theme.Surface;
            Put(phoneCard, help, 12, 73, 408, 18, "Pair with the 6-digit code, or leave it empty to connect by address.");

            hostCard.Title = "Main PC address";
            hostCard.Note = "Leave empty to find it automatically";
            Put(this, hostCard, 24, 208, 432, 76);
            Put(hostCard, hostField, 13, 34, 406, 31);

            Put(this, clipboardBox, 24, 0, 250, 36, "Copy and paste follows me");
            Put(this, soundBox, 24, 0, 270, 36);
            Put(this, apply, 316, 0, 140, 36, "Save and start");
            Put(this, computerStatus, 24, 0, 432, 22);
            Put(this, phoneStatus, 24, 0, 432, 22);
            Put(this, hint, 22, 0, 434, 34, "Closing this window keeps CursorTravel running near the clock.");
        }

        void ShowRole()
        {
            bool main = mainRole.Checked;
            deskCard.Visible = phoneCard.Visible = main;
            hostCard.Visible = !main;
            newKey.Visible = main;
            keyField.Width = Theme.S(main ? 308 : 406);
            // Scrolling is only for screens too short to show everything.
            AutoScrollPosition = Point.Empty;
            AutoScroll = false;
            int y = main ? 550 : 298;
            soundBox.Text = main ? "Hear the laptop's sound here" : "Play my sound on the main PC";
            soundBox.Invalidate();
            clipboardBox.Top = Theme.S(y);
            soundBox.Top = Theme.S(y + 38);
            apply.Top = Theme.S(y + 19);
            y += 38;
            computerStatus.Top = Theme.S(y + 48);
            phoneStatus.Top = Theme.S(y + 70);
            phoneStatus.Visible = main;
            hint.Top = Theme.S(y + (main ? 98 : 76));
            int height = Theme.S(y + (main ? 130 : 108));
            Rectangle area = Screen.FromControl(this).WorkingArea;
            int room = area.Height - Theme.S(48);
            ClientSize = new Size(Theme.S(480) + (height > room ? SystemInformation.VerticalScrollBarWidth : 0), Math.Min(height, room));
            AutoScroll = height > room;
        }

        protected override void WndProc(ref Message m)
        {
            // Windows is shutting down: bring the laptop speakers back before the program is ended.
            if (m.Msg == 0x16 && m.WParam != IntPtr.Zero) StopServices();
            base.WndProc(ref m);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Theme.DarkTitleBar(Handle);
        }

        void Apply()
        {
            Config next = Config.Load(configPath);
            next.IsMain = mainRole.Checked;
            next.Key = keyBox.Text.Trim().ToUpperInvariant();
            next.ComputerSide = desk.LaptopSide;
            next.PhoneSide = desk.PhoneSide;
            next.HostAddress = hostBox.Text.Trim();
            next.Clipboard = clipboardBox.Checked;
            next.Sound = soundBox.Checked;
            if (Config.NormalizeKey(next.Key).Length < 16)
            {
                MessageBox.Show(this, "Enter the full 16-character pairing key shown on the main PC.", Text);
                return;
            }
            if (next.IsMain && next.ComputerSide != CursorTravel.Side.Off && next.ComputerSide == next.PhoneSide)
            {
                MessageBox.Show(this, "The laptop and the phone need different sides.", Text);
                return;
            }
            try { next.Save(configPath); }
            catch (Exception e)
            {
                MessageBox.Show(this, "Could not save settings. Put the CursorTravel folder somewhere writable.\n\n" + e.Message, Text);
                return;
            }
            cfg = next;
            StartServices();
        }

        Action<string> Status(Control label)
        {
            int mine = generation;
            return delegate(string s)
            {
                if (IsDisposed) return;
                try
                {
                    BeginInvoke((MethodInvoker)delegate
                    {
                        if (mine != generation) return;
                        label.Text = s;
                        string t = "CursorTravel - " + s;
                        tray.Text = t.Length > 63 ? t.Substring(0, 63) : t;
                    });
                }
                catch (InvalidOperationException) { }
            };
        }

        ClipSync NewClipSync()
        {
            if (!cfg.Clipboard) return null;
            ClipFiles.CleanOld(ClipFiles.Root, TimeSpan.FromDays(1));
            Action<string> label = Status(hint);
            Action<string> notice = delegate(string s)
            {
                label(s);
                // The window is usually hidden, so say it next to the clock as well.
                OnUi(delegate { tray.ShowBalloonTip(3000, "CursorTravel", s, ToolTipIcon.Info); });
            };
            return new ClipSync(new WinClipboard(), OnUi, cfg.ClipboardLimitMb * 1024L * 1024L, notice);
        }

        void OnUi(Action a)
        {
            if (IsDisposed) return;
            try { BeginInvoke(a); }
            catch (InvalidOperationException) { }
        }

        void StartServices()
        {
            StopServices();
            generation++;
            computerStatus.Text = phoneStatus.Text = "";
            try
            {
                if (!cfg.IsMain)
                {
                    injector = new WinInjector();
                    client = new LaptopClient(cfg, injector, Status(computerStatus));
                    Action<string> soundStatus = Status(hint);
                    client.SoundSource = delegate(Action<byte[], int, int> sound, Func<bool> silence)
                    {
                        return new SoundCapture(sound, soundStatus, muteMarker, silence);
                    };
                    clip = NewClipSync();
                    if (clip != null)
                    {
                        ClipSync c = clip;
                        LaptopClient lc = client;
                        lc.ClipReceived += c.Receive;
                        lc.ControlLeft += delegate { OnUi(delegate { c.Push(lc.ClipSender()); }); };
                    }
                    client.Start();
                    return;
                }
                router = new Router(new WinScreen());
                router.ActiveChanged += OnActiveChanged;
                router.SoundShortcut += delegate
                {
                    OnUi(delegate
                    {
                        if (computer == null) return;
                        soundBox.Checked = !soundBox.Checked;
                        tray.ShowBalloonTip(2000, "CursorTravel", soundBox.Checked ? "Laptop sound: in this PC's headset" : "Laptop sound: back on the laptop", ToolTipIcon.Info);
                    });
                };
                Router r = router;
                List<ITarget> targets = new List<ITarget>();
                if (cfg.ComputerSide != CursorTravel.Side.Off)
                {
                    computer = new ComputerTarget(cfg, Status(computerStatus));
                    player = new SoundPlayer(Status(hint)); // idle until sound arrives
                    computer.SoundSink = player;
                    computer.Returned += delegate(ITarget t, float ratio) { r.ReturnFrom(t, ratio); };
                    ComputerTarget pc = computer;
                    computer.Lost += delegate { r.Drop(pc); };
                    clip = NewClipSync();
                    if (clip != null) computer.ClipReceived += clip.Receive;
                    computer.Start();
                    targets.Add(computer);
                }
                if (cfg.PhoneSide != CursorTravel.Side.Off)
                {
                    usedAdb = true;
                    phone = new PhoneTarget(cfg, Status(phoneStatus));
                    phone.Lost += delegate { r.Watchdog(); };
                    phone.Start();
                    targets.Add(phone);
                }
                router.SetTargets(targets);
                hook = new InputHook(router);
                hook.Start();
            }
            catch (Exception e)
            {
                StopServices();
                computerStatus.Text = "Could not start: " + e.Message;
                ShowSettings();
            }
        }

        void StopServices()
        {
            if (hook != null) hook.Dispose();
            if (router != null) router.Release();
            if (computer != null) computer.Dispose();
            if (phone != null) phone.Dispose();
            if (client != null) client.Dispose();
            if (player != null) player.Dispose();
            if (injector != null) injector.Leave();
            hook = null;
            router = null;
            computer = null;
            phone = null;
            client = null;
            player = null;
            injector = null;
            clip = null;
            banner.Hide();
        }

        /// <summary>The sound switch takes effect at once and is remembered, no restart needed.</summary>
        void SetSound(bool on)
        {
            if (cfg == null || cfg.Sound == on || cfg.IsMain != mainRole.Checked) return;
            cfg.Sound = on;
            if (computer != null) computer.SetSound(on);
            if (client != null) client.SetSound(on);
            try
            {
                if (File.Exists(configPath))
                {
                    Config saved = Config.Load(configPath);
                    saved.Sound = on;
                    saved.Save(configPath);
                }
            }
            catch (Exception) { } // still applied for now
        }

        void OnActiveChanged(ITarget t)
        {
            if (IsDisposed) return;
            string name = t == null ? null : t.Name;
            BeginInvoke((MethodInvoker)delegate
            {
                if (t != null && t == computer && clip != null) clip.Push(computer.ClipSender());
                if (name == null) banner.Hide();
                else banner.ShowFor(name);
            });
        }

        void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
        {
            Router r = router;
            if (r != null) r.Reset();
        }

        void PairPhone()
        {
            pair.Enabled = false;
            usedAdb = true;
            string address = pairAddress.Text, code = pairCode.Text;
            bool connectOnly = code.Trim().Length == 0;
            phoneStatus.Text = connectOnly ? "Phone: connecting..." : "Phone: pairing...";
            ThreadPool.QueueUserWorkItem(delegate
            {
                string result = !Adb.Available ? "The tools folder is missing next to the program."
                    : connectOnly ? Adb.Connect(address) : Adb.Pair(address, code);
                BeginInvoke((MethodInvoker)delegate
                {
                    pair.Enabled = true;
                    MessageBox.Show(this, result, Text);
                });
            });
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!exiting && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Hide();
                return;
            }
            SystemEvents.SessionSwitch -= OnSessionSwitch;
            generation++;
            StopServices();
            tray.Visible = false;
            if (usedAdb && Adb.Available)
            {
                try { Adb.Run("kill-server", 3000); }
                catch (Exception) { }
            }
            base.OnFormClosing(e);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            base.OnFormClosed(e);
            Application.ExitThread();
        }
    }

    static class Program
    {
        [STAThread]
        static void Main()
        {
            bool created;
            using (Mutex single = new Mutex(true, "CursorTravel.SingleInstance", out created))
            {
                if (!created)
                {
                    MessageBox.Show("CursorTravel is already running. Look for its icon near the clock.", "CursorTravel");
                    return;
                }
                SoundCapture.RepairMute(MainForm.muteMarker); // in case the program was ended while the laptop was quiet
                Native.EnableDpiAwareness();
                Native.EnablePreciseTimers();
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                MainForm form = new MainForm();
                form.Visible = true;
                Application.Run();
                GC.KeepAlive(single);
            }
        }
    }
}
