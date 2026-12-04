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
    /// <summary>Small banner shown while another device has the mouse and keyboard.</summary>
    class Banner : Form
    {
        readonly Label label = new Label();

        public Banner()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            BackColor = Color.FromArgb(30, 30, 30);
            label.ForeColor = Color.White;
            label.Dock = DockStyle.Fill;
            label.TextAlign = ContentAlignment.MiddleCenter;
            label.Font = new Font("Segoe UI", 10);
            Controls.Add(label);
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

        public void ShowFor(string device)
        {
            label.Text = "Controlling " + device + "  -  Ctrl+Alt+Esc to come back";
            Rectangle s = Screen.PrimaryScreen.Bounds;
            Size = new Size(s.Width / 3, s.Height / 22);
            Location = new Point(s.Left + (s.Width - Width) / 2, s.Top);
            Opacity = 0.9;
            Show();
        }
    }

    class MainForm : Form
    {
        readonly string configPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "cursortravel.ini");
        Config cfg;

        readonly RadioButton mainRole = new RadioButton(), laptopRole = new RadioButton();
        readonly TextBox keyBox = new TextBox(), hostBox = new TextBox(), pairAddress = new TextBox(), pairCode = new TextBox();
        readonly ComboBox computerSide = new ComboBox(), phoneSide = new ComboBox();
        readonly Button newKey = new Button(), apply = new Button(), pair = new Button();
        readonly Label computerStatus = new Label(), phoneStatus = new Label(), hint = new Label();
        readonly GroupBox mainGroup = new GroupBox(), laptopGroup = new GroupBox();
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
            SuspendLayout();
            Font = new Font("Segoe UI", 9);
            ClientSize = new Size(440, 480);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            Icon = SystemIcons.Application;

            Place(this, mainRole, "This PC has the mouse and keyboard", 14, 10, 400);
            Place(this, laptopRole, "This is the laptop (it gets controlled)", 14, 34, 400);
            Place(this, new Label(), "Pairing key (same on both computers):", 14, 66, 400);
            Place(this, keyBox, cfg.Key, 14, 88, 300);
            Place(this, newKey, "New key", 324, 86, 100);

            mainGroup.SetBounds(14, 120, 412, 226);
            mainGroup.Text = "Where is each device, seen from this PC?";
            Controls.Add(mainGroup);
            Place(mainGroup, new Label(), "Laptop", 12, 30, 70);
            Side(computerSide, 90, 26, cfg.ComputerSide);
            Place(mainGroup, new Label(), "Phone", 12, 62, 70);
            Side(phoneSide, 90, 58, cfg.PhoneSide);
            Place(mainGroup, new Label(), "First time only - on the phone: Developer options > Wireless", 12, 98, 395);
            Place(mainGroup, new Label(), "debugging > Pair device with pairing code. Type both here:", 12, 116, 395);
            Place(mainGroup, new Label(), "IP:port", 12, 148, 70);
            Place(mainGroup, pairAddress, "", 90, 145, 180);
            Place(mainGroup, new Label(), "Code", 12, 180, 70);
            Place(mainGroup, pairCode, "", 90, 177, 100);
            Place(mainGroup, pair, "Connect", 280, 175, 110);
            Place(mainGroup, new Label(), "Not found later? Enter the main screen's IP:port, no code.", 12, 204, 395);
            pairCode.TextChanged += delegate { pair.Text = pairCode.Text.Trim().Length == 0 ? "Connect" : "Pair phone"; };

            laptopGroup.SetBounds(14, 120, 412, 100);
            laptopGroup.Text = "Main PC";
            Controls.Add(laptopGroup);
            Place(laptopGroup, new Label(), "Address (leave empty to find it automatically)", 12, 28, 390);
            Place(laptopGroup, hostBox, cfg.HostAddress, 12, 54, 220);

            Place(this, apply, "Save and start", 14, 350, 140);
            Place(this, hint, "Closing this window keeps CursorTravel running in the tray.", 14, 386, 412);
            Place(this, computerStatus, "", 14, 410, 412);
            computerStatus.Height = 34;
            Place(this, phoneStatus, "", 14, 446, 412);
            phoneStatus.Height = 30;
            computerStatus.AutoSize = phoneStatus.AutoSize = false;

            mainRole.Checked = cfg.IsMain;
            laptopRole.Checked = !cfg.IsMain;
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
            apply.Click += delegate { Apply(); };
            pair.Click += delegate { PairPhone(); };
            ShowRole();
            AutoScaleDimensions = new SizeF(96, 96);
            AutoScaleMode = AutoScaleMode.Dpi;
            ResumeLayout(false);
            PerformLayout();

            ContextMenu menu = new ContextMenu();
            menu.MenuItems.Add("Settings", delegate { ShowSettings(); });
            menu.MenuItems.Add("Exit", delegate { ShowSettings(); exiting = true; Close(); });
            tray.Icon = SystemIcons.Application;
            tray.Text = "CursorTravel";
            tray.ContextMenu = menu;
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

        static void Place(Control parent, Control c, string text, int x, int y, int width)
        {
            c.Text = text;
            c.SetBounds(x, y, width, c is Button ? 28 : c is Label ? 18 : 24);
            parent.Controls.Add(c);
        }

        void Side(ComboBox box, int x, int y, Side value)
        {
            box.DropDownStyle = ComboBoxStyle.DropDownList;
            box.Items.AddRange(new object[] { "Not used", "Left", "Right", "Above", "Below" });
            box.SelectedIndex = (int)value;
            box.SetBounds(x, y, 180, 24);
            mainGroup.Controls.Add(box);
        }

        void ShowRole()
        {
            mainGroup.Visible = mainRole.Checked;
            laptopGroup.Visible = !mainRole.Checked;
            newKey.Visible = mainRole.Checked;
        }

        void Apply()
        {
            Config next = Config.Load(configPath);
            next.IsMain = mainRole.Checked;
            next.Key = keyBox.Text.Trim().ToUpperInvariant();
            next.ComputerSide = (CursorTravel.Side)computerSide.SelectedIndex;
            next.PhoneSide = (CursorTravel.Side)phoneSide.SelectedIndex;
            next.HostAddress = hostBox.Text.Trim();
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

        Action<string> Status(Label label)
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
                    client.Start();
                    return;
                }
                router = new Router(new WinScreen());
                router.ActiveChanged += OnActiveChanged;
                Router r = router;
                List<ITarget> targets = new List<ITarget>();
                if (cfg.ComputerSide != CursorTravel.Side.Off)
                {
                    computer = new ComputerTarget(cfg, Status(computerStatus));
                    computer.Returned += delegate(ITarget t, float ratio) { r.ReturnFrom(t, ratio); };
                    ComputerTarget pc = computer;
                    computer.Lost += delegate { r.Drop(pc); };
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
            if (injector != null) injector.Leave();
            hook = null;
            router = null;
            computer = null;
            phone = null;
            client = null;
            injector = null;
            banner.Hide();
        }

        void OnActiveChanged(ITarget t)
        {
            if (IsDisposed) return;
            string name = t == null ? null : t.Name;
            BeginInvoke((MethodInvoker)delegate
            {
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
