using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace DualSync.Gui
{
    public class MainForm : Form
    {
        [DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

        const string SyncNote = "How to line the laptops up: on the host choose a sync delay, press Start Streaming with Test signal = Clicks, and on the client move " +
                                "Fine adjust until you hear ONE click instead of two. Two laptops joined by an Ethernet cable stay the most stable.";
        static readonly string[] RoleValues = { "Stereo", "Left", "Right", "Mono" };
        static readonly string[] RoleTexts = { "Stereo (both channels)", "Left channel only", "Right channel only", "Mono (left + right mixed)" };

        readonly IEngine _engine;
        readonly AppSettings _settings;
        bool _startHidden;
        bool _exiting;
        bool _busy;
        bool _loading;
        bool _autoStartDone;
        int _tick;

        // shell
        Panel _content;
        Button[] _nav;
        Control[] _pages;
        Label _pill, _linkPill;
        Panel _banner;
        Label _bannerText;
        Label _hostLink, _clientLink, _delayCap;
        ComboBox _cmbLinkMode;
        LinkStatus _link = new LinkStatus();
        bool _profileCable;
        bool _profileInit;
        string _prevLinkKind = "";
        DateTime _cableSearchUntil = DateTime.MinValue, _nextCableSearch = DateTime.MinValue, _lastDelaySave = DateTime.MinValue;
        bool _autoSearching;
        CheckBox _chkAutoDelay, _chkAutoConnect;
        Label _delayNow;
        Timer _timer;
        NotifyIcon _tray;
        ContextMenuStrip _trayMenu;

        // host page
        Button _hostBtn;
        Label _hostState, _hostAddr, _hostDevice;
        LevelMeter _hostMeter;
        StatTile _tClients, _tKbps, _tPackets, _tCapBuf;
        ListBox _hostClients;
        ComboBox _cmbTest, _cmbHostRole, _cmbCapture, _cmbOutHost;
        NumericUpDown _numDelay;
        CheckBox _chkLocal;
        Label _roleHint;
        Control[] _localRows;
        string _hostClientsSig = "";

        // client page
        Button _discoverBtn, _clientBtn;
        Label _discoverState, _clientState;
        ListBox _hostList;
        TextBox _txtHost;
        TrackBar _volume;
        Label _volLabel;
        LevelMeter _clientMeter;
        ComboBox _cmbRole, _cmbOut;
        TrackBar _adjust;
        Label _adjustLabel, _clientRoleNow;
        StatTile _cState, _cOffset, _cRtt, _cError, _cSpeed, _cAhead, _cLost, _cLate, _cUnder, _cSkips;
        readonly List<KnownHost> _listItems = new List<KnownHost>();
        readonly HashSet<string> _foundNow = new HashSet<string>();

        // settings page
        NumericUpDown _setPort, _setPacket, _setCapture, _setDevBuf, _setJitter;
        CheckBox _chkStartup, _chkMinimized, _chkTray, _chkAuto, _chkSync;

        // log page
        TextBox _logBox;

        public MainForm(IEngine engine, AppSettings settings, bool startHidden)
        {
            _engine = engine;
            _settings = settings;
            _startHidden = startHidden;

            // Build the entire 96-DPI tree before autoscaling. Creating a window handle
            // partway through leaves later controls at their original pixel sizes.
            SuspendLayout();
            Text = "DualSync";
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            Font = Theme.Base;
            BackColor = Theme.Bg;
            ForeColor = Theme.Text;
            ClientSize = new Size(940, 720);
            StartPosition = FormStartPosition.CenterScreen;
            using (var bmp = IconFactory.Create(32)) Icon = Icon.FromHandle(bmp.GetHicon());

            _content = new Panel();
            _content.Dock = DockStyle.Fill;
            _content.BackColor = Theme.Bg;
            Controls.Add(_content);       // Fill control first so the docked side bar claims its space first

            _pages = new Control[] { ScrollPage(BuildHostPage()), ScrollPage(BuildClientPage()), ScrollPage(BuildSettingsPage()), BuildLogPage() };
            foreach (var p in _pages) { p.Dock = DockStyle.Fill; _content.Controls.Add(p); }
            _content.Controls.Add(BuildBanner());
            Controls.Add(BuildSidebar());

            BuildTray();
            LoadSettingsIntoControls();

            _timer = new Timer();
            _timer.Interval = 100;
            _timer.Tick += OnTick;
            _timer.Start();

            AppLog.Line += OnLogLine;
            Navigate(_settings.LastMode == "Host" ? 0 : 1);
            RefreshButtons();
            ResumeLayout(true);
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            FitWorkingArea(true);
        }

        protected override void OnDpiChanged(DpiChangedEventArgs e)
        {
            MinimumSize = Size.Empty;
            base.OnDpiChanged(e);
            FitWorkingArea(false);
        }

        void FitWorkingArea(bool initial)
        {
            Rectangle area = Screen.FromControl(this).WorkingArea;
            Size min = SizeFromClientSize(new Size(Theme.Pixels(this, 780), Theme.Pixels(this, 440)));
            MinimumSize = new Size(Math.Min(min.Width, area.Width), Math.Min(min.Height, area.Height));
            if (WindowState != FormWindowState.Normal) return;
            Size target = initial
                ? SizeFromClientSize(new Size(Theme.Pixels(this, 940), Theme.Pixels(this, 720)))
                : Size;
            int width = Math.Min(target.Width, area.Width);
            int height = Math.Min(target.Height, area.Height);
            int x = initial ? area.Left + (area.Width - width) / 2 : Math.Max(area.Left, Math.Min(Left, area.Right - width));
            int y = initial ? area.Top + (area.Height - height) / 2 : Math.Max(area.Top, Math.Min(Top, area.Bottom - height));
            SetBounds(x, y, width, height);
        }

        // ---------------------------------------------------------------------------------------------------------
        // shell: sidebar, tray, window behaviour
        // ---------------------------------------------------------------------------------------------------------

        Control BuildSidebar()
        {
            var side = new Panel();
            side.Dock = DockStyle.Left;
            side.Width = 190;
            side.BackColor = Theme.Side;

            var nav = new FlowLayoutPanel();
            nav.Dock = DockStyle.Fill;
            nav.FlowDirection = FlowDirection.TopDown;
            nav.WrapContents = false;
            nav.BackColor = Theme.Side;

            string[] names = { "Host", "Client", "Settings", "Log" };
            _nav = new Button[names.Length];
            for (int i = 0; i < names.Length; i++)
            {
                int idx = i;
                var b = new Button();
                b.Text = names[i];
                b.Font = Theme.Sub;
                b.Size = new Size(190, 46);
                b.Margin = new Padding(0);
                b.FlatStyle = FlatStyle.Flat;
                b.FlatAppearance.BorderSize = 0;
                b.FlatAppearance.MouseOverBackColor = Color.FromArgb(40, 44, 56);
                b.FlatAppearance.MouseDownBackColor = Color.FromArgb(48, 53, 68);
                b.TextAlign = ContentAlignment.MiddleLeft;
                b.Padding = new Padding(22, 0, 0, 0);
                b.Cursor = Cursors.Hand;
                b.UseVisualStyleBackColor = false;
                b.Click += delegate { Navigate(idx); };
                _nav[i] = b;
                nav.Controls.Add(b);
            }

            var brand = new Panel { Dock = DockStyle.Top, Height = 78, BackColor = Theme.Side };
            var logo = new PictureBox();
            logo.Image = IconFactory.Create(96);
            logo.SizeMode = PictureBoxSizeMode.Zoom;
            logo.Size = new Size(40, 40);
            logo.Location = new Point(20, 20);
            var name = Theme.Label("DualSync", Theme.Big, Theme.Text);
            name.Location = new Point(68, 28);
            brand.Controls.Add(logo);
            brand.Controls.Add(name);

            _pill = new Label();
            _pill.Dock = DockStyle.Bottom;
            _pill.Height = 48;
            _pill.TextAlign = ContentAlignment.MiddleLeft;
            _pill.Padding = new Padding(22, 0, 0, 0);
            _pill.Font = Theme.Base;
            _pill.ForeColor = Theme.Muted;
            _pill.BackColor = Theme.Side;
            _pill.Text = "Idle";

            _linkPill = new Label();
            _linkPill.Dock = DockStyle.Bottom;
            _linkPill.Height = 44;
            _linkPill.TextAlign = ContentAlignment.MiddleLeft;
            _linkPill.Padding = new Padding(22, 0, 0, 0);
            _linkPill.Font = Theme.Base;
            _linkPill.ForeColor = Theme.Muted;
            _linkPill.BackColor = Theme.Side;
            _linkPill.Text = "\u25CF  Checking network...";

            side.Controls.Add(nav);
            side.Controls.Add(_linkPill);
            side.Controls.Add(_pill);
            side.Controls.Add(brand);
            return side;
        }

        Control BuildBanner()
        {
            _banner = new Panel();
            _banner.Dock = DockStyle.Top;
            _banner.Height = 92;
            _banner.BackColor = Color.FromArgb(78, 34, 38);
            _banner.Padding = new Padding(24, 10, 16, 10);
            _banner.Visible = false;
            _bannerText = new Label();
            _bannerText.Dock = DockStyle.Fill;
            _bannerText.Font = Theme.Small;
            _bannerText.ForeColor = Theme.Text;
            _bannerText.BackColor = Color.Transparent;
            _bannerText.UseMnemonic = false;
            var btn = Theme.Button("Open network connections", false, 230, 36);
            btn.Dock = DockStyle.Right;
            btn.Click += delegate { try { Process.Start(new ProcessStartInfo("ncpa.cpl") { UseShellExecute = true }); } catch { } };
            _banner.Controls.Add(_bannerText);
            _banner.Controls.Add(btn);
            return _banner;
        }

        void Navigate(int index)
        {
            for (int i = 0; i < _pages.Length; i++)
            {
                _pages[i].Visible = i == index;
                _nav[i].BackColor = i == index ? Theme.Card : Theme.Side;
                _nav[i].ForeColor = i == index ? Theme.Text : Theme.Muted;
            }
            if (index == 3) RefreshLog();
        }

        void BuildTray()
        {
            _trayMenu = new ContextMenuStrip();
            _trayMenu.Renderer = new ToolStripProfessionalRenderer(new DarkColors());
            _trayMenu.BackColor = Theme.Card;
            _trayMenu.ForeColor = Theme.Text;
            _trayMenu.Font = Theme.Base;
            var open = _trayMenu.Items.Add("Open DualSync");
            open.Click += delegate { ShowFromTray(); };
            _trayMenu.Items.Add(new ToolStripSeparator());
            var exit = _trayMenu.Items.Add("Exit");
            exit.Click += delegate { _exiting = true; Close(); };

            _tray = new NotifyIcon();
            using (var bmp = IconFactory.Create(32)) _tray.Icon = Icon.FromHandle(bmp.GetHicon());
            _tray.Text = "DualSync";
            _tray.ContextMenuStrip = _trayMenu;
            _tray.DoubleClick += delegate { ShowFromTray(); };
            _tray.Visible = true;
        }

        public void RequestShow()
        {
            if (IsHandleCreated) BeginInvoke(new Action(ShowFromTray));
        }

        void ShowFromTray()
        {
            _startHidden = false;
            if (!Visible) Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
            BringToFront();
        }

        protected override void SetVisibleCore(bool value)
        {
            if (_startHidden)
            {
                value = false;
                if (!IsHandleCreated) CreateHandle();
            }
            base.SetVisibleCore(value);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try
            {
                int on = 1;
                if (DwmSetWindowAttribute(Handle, 20, ref on, 4) != 0) DwmSetWindowAttribute(Handle, 19, ref on, 4);
            }
            catch { /* older Windows or not Windows: keep the normal title bar */ }
            if (!_autoStartDone)
            {
                _autoStartDone = true;
                BeginInvoke(new Action(AutoStartIfConfigured));
            }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!_exiting && e.CloseReason == CloseReason.UserClosing && _settings.CloseToTray)
            {
                e.Cancel = true;
                Hide();
                if (!_settings.TrayHintShown)
                {
                    _settings.TrayHintShown = true;
                    SettingsStore.Save(_settings);
                    _tray.ShowBalloonTip(4000, "DualSync is still running", "It keeps working in the background. Click the tray icon to open it again; use its menu to exit.", ToolTipIcon.Info);
                }
                return;
            }
            base.OnFormClosing(e);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            _timer.Stop();
            AppLog.Line -= OnLogLine;
            _tray.Visible = false;
            _tray.Dispose();
            try { _engine.Dispose(); } catch { }
            base.OnFormClosed(e);
        }

        // ---------------------------------------------------------------------------------------------------------
        // page building helpers
        // ---------------------------------------------------------------------------------------------------------

        // Keep scroll position on a fixed viewport. The inner table grows to its full
        // preferred height, so the final row is never squeezed into the viewport.
        static Panel ScrollPage(Control content)
        {
            var view = new Panel { AutoScroll = true, BackColor = Theme.Bg };
            view.Controls.Add(content);
            return view;
        }

        static TableLayoutPanel NewPage()
        {
            var t = new TableLayoutPanel();
            t.ColumnCount = 1;
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            t.Dock = DockStyle.Top;
            t.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            t.AutoSize = true;
            t.BackColor = Theme.Bg;
            t.Padding = new Padding(30, 22, 30, 16);
            return t;
        }

        static void AddRow(TableLayoutPanel page, Control c)
        {
            page.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            page.RowCount = page.RowStyles.Count;
            c.Dock = DockStyle.Fill;
            page.Controls.Add(c, 0, page.RowStyles.Count - 1);
            if (c is Label) Theme.Wrap(c, page);
        }

        static void Header(TableLayoutPanel page, string title, string subtitle)
        {
            var t = Theme.Label(title, Theme.Title, Theme.Text);
            t.Margin = new Padding(0, 0, 0, 2);
            AddRow(page, t);
            var s = Theme.Label(subtitle, Theme.Base, Theme.Muted);
            s.Margin = new Padding(0, 0, 0, 16);
            AddRow(page, s);
        }

        static Label RowLabel(string text)
        {
            var l = Theme.Label(text, Theme.Base, Theme.Muted);
            l.MinimumSize = new Size(124, 26);
            l.TextAlign = ContentAlignment.MiddleLeft;
            l.Margin = new Padding(0, 3, 10, 0);
            return l;
        }

        static FlowLayoutPanel Flow()
        {
            var f = new FlowLayoutPanel();
            f.FlowDirection = FlowDirection.LeftToRight;
            f.WrapContents = true;
            f.AutoSize = true;
            f.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            f.BackColor = Theme.Card;
            f.Margin = new Padding(0, 0, 0, 6);
            return f;
        }

        static Label Hint(string text)
        {
            return Theme.Label(text, Theme.Small, Theme.Muted);
        }

        ListBox MakeList(int height)
        {
            var lb = new ListBox();
            lb.BorderStyle = BorderStyle.None;
            lb.BackColor = Theme.Input;
            lb.ForeColor = Theme.Text;
            lb.Font = Theme.Base;
            lb.IntegralHeight = false;
            lb.Height = height;
            lb.DrawMode = DrawMode.OwnerDrawFixed;
            lb.ItemHeight = Theme.Pixels(lb, 30);
            lb.DpiChangedAfterParent += delegate { lb.ItemHeight = Theme.Pixels(lb, 30); };
            lb.DrawItem += DrawListItem;
            return lb;
        }

        void DrawListItem(object sender, DrawItemEventArgs e)
        {
            var lb = (ListBox)sender;
            if (e.Index < 0 || e.Index >= lb.Items.Count) return;
            bool sel = (e.State & DrawItemState.Selected) != 0;
            Color bg = sel ? Theme.Accent : (e.Index % 2 == 0 ? Theme.Input : Color.FromArgb(52, 56, 70));
            using (var br = new SolidBrush(bg)) e.Graphics.FillRectangle(br, e.Bounds);
            string main, tag;
            ItemText(lb.Items[e.Index], out main, out tag);
            const TextFormatFlags flags = TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter |
                                          TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis;
            int gap = Theme.Pixels(lb, 10);
            var bounds = Rectangle.Inflate(e.Bounds, -gap, 0);
            if (tag.Length > 0)
            {
                int tagWidth = Math.Min(bounds.Width / 2, TextRenderer.MeasureText(e.Graphics, tag, Theme.Small).Width);
                var tagBounds = new Rectangle(bounds.Right - tagWidth, bounds.Y, tagWidth, bounds.Height);
                TextRenderer.DrawText(e.Graphics, tag, Theme.Small, tagBounds, sel ? Theme.Text : Theme.Muted, flags | TextFormatFlags.Right);
                bounds.Width = Math.Max(0, bounds.Width - tagWidth - gap);
            }
            TextRenderer.DrawText(e.Graphics, main, Theme.Base, bounds, Theme.Text, flags);
        }

        string ItemText(object item, out string main, out string tag)
        {
            var h = item as KnownHost;
            var c = item as ClientRow;
            if (h != null)
            {
                string key = h.Address + ":" + h.Port;
                main = (string.IsNullOrEmpty(h.Name) || h.Name == h.Address ? h.Address : h.Name + "     " + h.Address) + (h.Port != _settings.Port ? " (port " + h.Port + ")" : "");
                tag = (IsCableAddress(h.Address) ? "direct cable - " : "") + (_foundNow.Contains(key) ? "found on network" : "saved");
            }
            else if (c != null)
            {
                main = string.IsNullOrEmpty(c.Name) ? c.Endpoint : c.Name + "     " + c.Endpoint;
                tag = "connected " + FormatDuration(c.ConnectedSec);
            }
            else { main = item.ToString(); tag = ""; }
            return main;
        }

        static string FormatDuration(double sec)
        {
            int s = (int)sec;
            if (s < 60) return s + " s";
            if (s < 3600) return (s / 60) + " min " + (s % 60) + " s";
            return (s / 3600) + " h " + ((s % 3600) / 60) + " min";
        }

        static void SetPrimary(Button b, bool danger)
        {
            b.BackColor = danger ? Theme.Danger : Theme.Accent;
            b.FlatAppearance.MouseOverBackColor = danger ? Color.FromArgb(232, 100, 100) : Theme.AccentHover;
            b.FlatAppearance.MouseDownBackColor = danger ? Color.FromArgb(180, 60, 60) : Color.FromArgb(60, 115, 220);
        }

        // ---------------------------------------------------------------------------------------------------------
        // Host page
        // ---------------------------------------------------------------------------------------------------------

        Control BuildHostPage()
        {
            var page = NewPage();
            Header(page, "Host", "Share this PC's audio with another laptop over Wi-Fi or a direct Ethernet cable.");

            var c1 = new Card(null);
            var row = Flow();
            _hostBtn = Theme.Button("Start Streaming", true, 210, 46);
            _hostBtn.Margin = new Padding(0, 0, 16, 0);
            _hostBtn.Click += delegate { OnHostToggle(); };
            _hostState = Theme.Label("Not streaming", Theme.Big, Theme.Muted);
            _hostState.Margin = new Padding(0, 11, 0, 0);
            row.Controls.Add(_hostBtn);
            row.Controls.Add(_hostState);
            c1.Add(row, false);
            var rowT = Flow();
            _cmbTest = Theme.Combo(220);
            _cmbTest.Items.AddRange(new object[] { "Off - use this PC's audio", "Test tone", "Clicks (for lining up)" });
            _cmbTest.SelectedIndex = 0;
            rowT.Controls.Add(RowLabel("Test signal"));
            rowT.Controls.Add(_cmbTest);
            c1.Add(rowT, false);
            c1.Add(Hint("The test signal is played on this PC like any program would, so it also reaches the other laptop. Use Clicks to line the laptops up by ear."), false);
            AddRow(page, c1);

            var cr = new Card("Which sound does this laptop play?");
            var rowR = Flow();
            _cmbHostRole = Theme.Combo(260);
            _cmbHostRole.Items.AddRange(RoleTexts);
            _cmbHostRole.SelectedIndex = 0;
            _cmbHostRole.SelectedIndexChanged += delegate { OnHostRoleChanged(); };
            rowR.Controls.Add(RowLabel("This laptop"));
            rowR.Controls.Add(_cmbHostRole);
            cr.Add(rowR, false);
            _roleHint = Theme.Label("", Theme.Base, Theme.Good);
            cr.Add(_roleHint, false);
            cr.Add(Hint("Left/Right/Mono send that sound to both speakers of the laptop. The other laptop is told the opposite automatically (you can override it there). " +
                        "Without the delay option below this laptop keeps playing normally; to make it play one side only, use Windows' own balance (button below)."), false);
            var bal = Theme.Button("Open Windows sound settings", false, 280, 34);
            bal.Click += delegate { try { Process.Start(new ProcessStartInfo("mmsys.cpl") { UseShellExecute = true }); } catch { } };
            cr.Add(bal, false);
            AddRow(page, cr);

            var cs = new Card("Synchronization");
            var rowL = Flow();
            _hostLink = Theme.Label("Checking network...", Theme.Sub, Theme.Muted);
            _hostLink.Margin = new Padding(0, 4, 0, 0);
            rowL.Controls.Add(RowLabel("Connection"));
            rowL.Controls.Add(_hostLink);
            cs.Add(rowL, false);
            var rowM = Flow();
            _cmbLinkMode = Theme.Combo(380);
            _cmbLinkMode.Items.AddRange(new object[] { "Automatic - cable when plugged in, otherwise wireless", "Always use the cable profile", "Always use the wireless profile" });
            _cmbLinkMode.SelectedIndex = 0;
            _cmbLinkMode.SelectedIndexChanged += delegate { OnLinkModeChanged(); };
            rowM.Controls.Add(RowLabel("Connection type"));
            rowM.Controls.Add(_cmbLinkMode);
            cs.Add(rowM, false);
            var rowD = Flow();
            _numDelay = Theme.Number(10, 1000, 60, 80);
            _numDelay.Margin = new Padding(0, 3, 10, 0);
            _numDelay.ValueChanged += delegate { OnDelayChanged(); };
            _delayCap = RowLabel("Delay (wireless)");
            rowD.Controls.Add(_delayCap);
            rowD.Controls.Add(_numDelay);
            AddPreset(rowD, "Ethernet cable  40", 40);
            AddPreset(rowD, "Good Wi-Fi  90", 90);
            AddPreset(rowD, "Weak Wi-Fi  160", 160);
            cs.Add(rowD, false);
            _chkAutoDelay = Theme.Check("Automatically find the lowest safe delay (takes effect when streaming starts)");
            _chkAutoDelay.CheckedChanged += delegate { if (!_loading) { ReadSettings(); SettingsStore.Save(_settings); } };
            cs.Add(_chkAutoDelay, false);
            _delayNow = Theme.Label("", Theme.Small, Theme.Muted);
            cs.Add(_delayNow, false);
            cs.Add(Hint("DualSync remembers one delay for the cable and one for wireless. Plug in a direct Ethernet cable and it switches to the cable delay by itself; unplug it and it goes back to the wireless one. " +
                        "Every sound is played this many milliseconds after it was captured, on every laptop at the same moment. Bigger survives network hiccups; smaller is closer to real time. " +
                        "If this laptop plays directly (option below off), its own sound is not delayed: automatic mode then only ever RAISES the delay, never below the value you set. " +
                        "With the cable option it can also lower it to the smallest value that is still safe."), false);
            _chkLocal = Theme.Check("Also delay this PC's own sound (needs a virtual cable such as VB-CABLE)");
            _chkLocal.CheckedChanged += delegate { UpdateLocalRows(); if (!_loading) { ReadSettings(); SettingsStore.Save(_settings); } };
            cs.Add(_chkLocal, false);
            var rowC = Flow();
            _cmbCapture = Theme.Combo(430);
            _cmbCapture.SelectedIndexChanged += delegate { if (!_loading) { ReadSettings(); SettingsStore.Save(_settings); } };
            rowC.Controls.Add(RowLabel("Capture from"));
            rowC.Controls.Add(_cmbCapture);
            cs.Add(rowC, false);
            var rowO = Flow();
            _cmbOutHost = Theme.Combo(430);
            _cmbOutHost.SelectedIndexChanged += delegate { if (!_loading) { ReadSettings(); SettingsStore.Save(_settings); SyncOutputCombos(_cmbOutHost); } };
            rowO.Controls.Add(RowLabel("Play on"));
            rowO.Controls.Add(_cmbOutHost);
            cs.Add(rowO, false);
            var setup = Hint("With this option on, both laptops are exactly in step. Setup: install the free VB-CABLE driver, set Windows' default playback device to \"CABLE Input\", then choose CABLE Input under Capture from and your real speakers under Play on. " +
                             "Never choose the same device for both - that would loop back on itself.");
            cs.Add(setup, false);
            _localRows = new Control[] { rowC, rowO };
            AddRow(page, cs);

            var c2 = new Card("Connect the other laptop to");
            _hostAddr = Theme.Label("-", Theme.Mono, Theme.Text);
            c2.Add(_hostAddr, false);
            c2.Add(Hint("On the other laptop open DualSync, go to Client and press Discover hosts, or type one of these addresses. " +
                        "With a direct Ethernet cable just plug it in: the other laptop finds this one by itself within a second or two - no address to type."), false);
            _hostDevice = Theme.Label("", Theme.Small, Theme.Muted);
            c2.Add(_hostDevice, false);
            AddRow(page, c2);

            var c3 = new Card("Live");
            _hostMeter = new LevelMeter();
            _hostMeter.Height = 24;
            c3.Add(_hostMeter, true);
            var tiles = Flow();
            _tClients = new StatTile("Connected devices");
            _tKbps = new StatTile("Sending");
            _tPackets = new StatTile("Packets sent");
            _tCapBuf = new StatTile("This PC's playback");
            tiles.Controls.AddRange(new Control[] { _tClients, _tKbps, _tPackets, _tCapBuf });
            c3.Add(tiles, false);
            AddRow(page, c3);

            var c4 = new Card("Connected devices");
            _hostClients = MakeList(96);
            c4.Add(_hostClients, true);
            AddRow(page, c4);

            var note = Theme.Label(SyncNote, Theme.Small, Theme.Warn);
            AddRow(page, note);
            return page;
        }

        void AddPreset(FlowLayoutPanel row, string text, int ms)
        {
            var b = Theme.Button(text, false, 150, 30);
            b.Font = Theme.Small;
            b.Margin = new Padding(0, 1, 8, 0);
            b.Click += delegate { _numDelay.Value = ms; };
            row.Controls.Add(b);
        }

        void UpdateLocalRows()
        {
            // greyed out rather than hidden: hiding rows inside auto-sized cards is fragile
            foreach (var c in _localRows) c.Enabled = _chkLocal.Checked;
        }

        void OnHostRoleChanged()
        {
            int i = Math.Max(0, _cmbHostRole.SelectedIndex);
            string comp = i == 1 ? "Right channel only" : (i == 2 ? "Left channel only" : (i == 3 ? "Mono (left + right mixed)" : "Stereo (both channels)"));
            _roleHint.Text = "The other laptop will play: " + comp;
            if (_loading) return;
            ReadSettings();
            SettingsStore.Save(_settings);
            _engine.SetHostRole(_settings.HostRole);
        }

        void OnLinkModeChanged()
        {
            if (_loading) return;
            ReadSettings();
            SettingsStore.Save(_settings);
            ApplyProfile(true);
        }

        /// <summary>Show what kind of link we have and switch between the cable and wireless delay profiles.</summary>
        void RefreshLink()
        {
            LinkStatus l = _engine.GetLink();
            bool changed = l.Kind != _link.Kind || l.Address != _link.Address || l.Adapter != _link.Adapter || l.IcsSuspected != _link.IcsSuspected;
            _link = l;
            if (!changed && _profileInit) return;

            string text, pill;
            Color col;
            switch (l.Kind)
            {
                case "DirectCable":
                    text = "Connected by cable  (" + l.Adapter + ", " + l.Address + ")"; pill = "Direct cable"; col = Theme.Good; break;
                case "CablePending":
                    text = "Cable plugged in - Windows is assigning an address (up to a minute)"; pill = "Cable: getting address"; col = Theme.Warn; break;
                case "WiredNetwork":
                    text = "Wired network (router)  (" + l.Adapter + ", " + l.Address + ")  - wireless profile"; pill = "Wired network"; col = Theme.Text; break;
                case "WiFi":
                    text = "Wireless  (" + l.Adapter + ", " + l.Address + ")"; pill = "Wireless"; col = Theme.Text; break;
                default:
                    text = "No network connection"; pill = "No network"; col = Theme.Bad; break;
            }
            _hostLink.Text = text; _hostLink.ForeColor = col;
            _clientLink.Text = text; _clientLink.ForeColor = col;
            _linkPill.Text = "\u25CF  " + pill; _linkPill.ForeColor = col;

            if (l.IcsSuspected)
            {
                _bannerText.Text = "Windows Internet Connection Sharing (or Mobile Hotspot) looks active: '" + l.IcsAdapter + "' has the address " + l.IcsAddress + ". " +
                    "That address is assigned by Windows' own sharing feature, not by DualSync, and it can leave this PC without IPv4 internet. " +
                    "To undo it: Settings > Network & internet > Mobile hotspot > Off; then in Network Connections open each adapter's Properties > Sharing and untick \"Allow other network users to connect...\"; " +
                    "then set the adapter's IPv4 back to automatic (DHCP).";
                if (!_banner.Visible) AppLog.Write("WARNING: " + l.IcsAddress + " (Windows Internet Connection Sharing) found on '" + l.IcsAdapter + "'");
            }
            _banner.Visible = l.IcsSuspected;

            ApplyProfile(_profileInit);

            // cable just plugged in while the app is open: look for the host on it right away
            if (l.Kind == "DirectCable" && _prevLinkKind != "DirectCable" && !_engine.IsRunning && !_busy)
            {
                AppLog.Write("cable connected (" + l.Address + ") - looking for a DualSync host on it");
                _cableSearchUntil = DateTime.Now.AddSeconds(120);   // keep looking: the host may start streaming a little later
                _nextCableSearch = DateTime.Now;
            }
            if (_profileInit && _prevLinkKind == "DirectCable" && l.Kind != "DirectCable") AppLog.Write("cable disconnected - using the wireless profile");
            _prevLinkKind = l.Kind;
            _profileInit = true;
        }

        async void AutoSearchCable()
        {
            _autoSearching = true;
            try { await DiscoverCore(true); }
            catch { }
            finally { _autoSearching = false; }
        }

        void ApplyProfile(bool announce)
        {
            bool cable = LinkProfile.IsCable(_settings, _link);
            if (cable == _profileCable && _profileInit) return;
            _profileCable = cable;
            int ms = cable ? _settings.SyncDelayCableMs : _settings.SyncDelayWirelessMs;
            _loading = true;
            try
            {
                _numDelay.Value = Math.Max(_numDelay.Minimum, Math.Min(_numDelay.Maximum, ms));
                _delayCap.Text = cable ? "Delay (cable)" : "Delay (wireless)";
            }
            finally { _loading = false; }
            _engine.SetSyncDelay(ms);
            if (announce) AppLog.Write((cable ? "cable" : "wireless") + " profile active: sync delay " + ms + " ms");
        }

        void OnDelayChanged()
        {
            if (_loading) return;
            ReadSettings();
            SettingsStore.Save(_settings);
            _engine.SetSyncDelay(LinkProfile.Delay(_settings, _link));
        }

        async void OnHostToggle()
        {
            if (_busy) return;
            _busy = true;
            _hostBtn.Enabled = false;
            try
            {
                if (_engine.IsRunning)
                {
                    _hostBtn.Text = "Stopping...";
                    await Task.Run(() => _engine.Stop());
                }
                else
                {
                    _hostBtn.Text = "Starting...";
                    ReadSettings();
                    _settings.LastMode = "Host";
                    SettingsStore.Save(_settings);
                    bool tone = _settings.TestSignal != "Off";
                    await Task.Run(() => _engine.StartHost(_settings, tone));
                }
            }
            catch (Exception ex)
            {
                AppLog.Write("host start failed: " + ex.Message);
                MessageBox.Show(this, FriendlyError(ex), "DualSync", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            finally
            {
                _busy = false;
                RefreshButtons();
            }
        }

        // ---------------------------------------------------------------------------------------------------------
        // devices
        // ---------------------------------------------------------------------------------------------------------

        List<DeviceItem> _devices = new List<DeviceItem>();

        void RefreshDevices()
        {
            _devices = _engine.GetDevices();
            _loading = true;
            try
            {
                FillDeviceCombo(_cmbCapture, _settings.CaptureDeviceId, true);
                FillDeviceCombo(_cmbOutHost, _settings.OutputDeviceId, false);
                FillDeviceCombo(_cmbOut, _settings.OutputDeviceId, false);
            }
            finally { _loading = false; }
        }

        void FillDeviceCombo(ComboBox cb, string selectedId, bool preferVirtual)
        {
            cb.Items.Clear();
            cb.Items.Add(new DeviceItem { Id = "", Name = "Windows default device", IsDefault = false });
            int sel = 0;
            foreach (var d in _devices)
            {
                int idx = cb.Items.Add(d);
                if (d.Id == selectedId) sel = idx;
            }
            cb.SelectedIndex = sel;
        }

        void SyncOutputCombos(ComboBox changed)
        {
            // the host "Play on" and the client "Play on" are the same setting
            var item = changed.SelectedItem as DeviceItem;
            string id = item == null ? "" : item.Id;
            _loading = true;
            try
            {
                foreach (var cb in new[] { _cmbOut, _cmbOutHost })
                {
                    if (cb == changed) continue;
                    for (int i = 0; i < cb.Items.Count; i++) if (((DeviceItem)cb.Items[i]).Id == id) cb.SelectedIndex = i;
                }
            }
            finally { _loading = false; }
        }

        static string DeviceId(ComboBox cb)
        {
            var d = cb.SelectedItem as DeviceItem;
            return d == null ? "" : d.Id;
        }

        // ---------------------------------------------------------------------------------------------------------
        // Client page
        // ---------------------------------------------------------------------------------------------------------

        Control BuildClientPage()
        {
            var page = NewPage();
            Header(page, "Client", "Play the audio of a host laptop on this PC.");

            var c1 = new Card("Host");
            var r1 = Flow();
            _discoverBtn = Theme.Button("Discover hosts", false, 170, 38);
            _discoverBtn.Margin = new Padding(0, 0, 14, 0);
            _discoverBtn.Click += delegate { OnDiscover(); };
            _discoverState = Theme.Label("", Theme.Base, Theme.Muted);
            _discoverState.Margin = new Padding(0, 9, 0, 0);
            r1.Controls.Add(_discoverBtn);
            r1.Controls.Add(_discoverState);
            c1.Add(r1, false);
            _hostList = MakeList(92);
            _hostList.SelectedIndexChanged += delegate { OnHostPicked(); };
            _hostList.KeyDown += OnHostListKey;
            c1.Add(_hostList, true);
            var r2 = Flow();
            var addrLabel = Theme.Label("Address", Theme.Base, Theme.Muted);
            addrLabel.Margin = new Padding(0, 8, 8, 0);
            _txtHost = new TextBox();
            Theme.StyleInput(_txtHost);
            _txtHost.BorderStyle = BorderStyle.FixedSingle;
            _txtHost.Width = 230;
            _txtHost.Margin = new Padding(0, 4, 16, 0);
            _clientBtn = Theme.Button("Connect", true, 170, 38);
            _clientBtn.Margin = new Padding(0, 0, 16, 0);
            _clientBtn.Click += delegate { OnClientToggle(); };
            _clientState = Theme.Label("Not connected", Theme.Big, Theme.Muted);
            _clientState.Margin = new Padding(0, 8, 0, 0);
            r2.Controls.Add(addrLabel);
            r2.Controls.Add(_txtHost);
            r2.Controls.Add(_clientBtn);
            r2.Controls.Add(_clientState);
            c1.Add(r2, false);
            c1.Add(Hint("Type an IP address or computer name (add :port if it is not the default). Press Delete on a saved host to forget it. " +
                        "With a direct Ethernet cable, use the host's 169.254.x.x address."), false);
            AddRow(page, c1);

            var c4 = new Card("Synchronization");
            _clientLink = Theme.Label("Checking network...", Theme.Sub, Theme.Muted);
            _clientLink.Margin = new Padding(0, 0, 0, 10);
            c4.Add(_clientLink, false);
            var tiles = Flow();
            _cState = new StatTile("State");
            _cOffset = new StatTile("Clock offset");
            _cRtt = new StatTile("Link round trip");
            _cError = new StatTile("Sync error");
            _cSpeed = new StatTile("Speed adjust");
            _cAhead = new StatTile("Headroom");
            _cLost = new StatTile("Lost packets");
            _cLate = new StatTile("Late packets");
            _cUnder = new StatTile("Underruns");
            _cSkips = new StatTile("Re-alignments");
            tiles.Controls.AddRange(new Control[] { _cState, _cOffset, _cRtt, _cError, _cSpeed, _cAhead, _cLost, _cLate, _cUnder, _cSkips });
            c4.Add(tiles, false);
            _clientRoleNow = Theme.Label("", Theme.Base, Theme.Good);
            c4.Add(_clientRoleNow, false);
            c4.Add(Hint("Link round trip is the network's ping time (about 0.5 ms on a cable, 3-10 ms on Wi-Fi). Lost / late / underruns should stay 0: if they climb, " +
                        "raise the Sync delay on the host (automatic delay does this for you). Headroom is how much spare audio you have: about 6 ms or more is safe; Sync error stays within about 1 ms once running."), false);
            AddRow(page, c4);

            var c2 = new Card("This laptop");
            var rr = Flow();
            _cmbRole = Theme.Combo(260);
            _cmbRole.Items.Add("Follow the host's suggestion");
            _cmbRole.Items.AddRange(RoleTexts);
            _cmbRole.SelectedIndex = 0;
            _cmbRole.SelectedIndexChanged += delegate { OnClientRoleChanged(); };
            rr.Controls.Add(RowLabel("Plays"));
            rr.Controls.Add(_cmbRole);
            c2.Add(rr, false);
            var ra = Flow();
            _adjust = new TrackBar();
            _adjust.Minimum = -200;
            _adjust.Maximum = 200;
            _adjust.TickStyle = TickStyle.None;
            _adjust.SmallChange = 1;
            _adjust.LargeChange = 10;
            _adjust.AutoSize = false;
            _adjust.Size = new Size(300, 30);
            _adjust.BackColor = Theme.Card;
            _adjust.ValueChanged += delegate { OnAdjustChanged(); };
            _adjustLabel = Theme.Label("0 ms", Theme.Base, Theme.Text);
            _adjustLabel.Margin = new Padding(8, 6, 0, 0);
            var adjCap = RowLabel("Fine adjust");
            ra.Controls.Add(adjCap);
            ra.Controls.Add(_adjust);
            ra.Controls.Add(_adjustLabel);
            c2.Add(ra, false);
            c2.Add(Hint("Play the host's Clicks test signal. If this laptop's click comes AFTER the host's, move the slider left (negative); if it comes before, move it right."), false);
            var ro = Flow();
            _cmbOut = Theme.Combo(430);
            _cmbOut.SelectedIndexChanged += delegate { if (!_loading) { ReadSettings(); SettingsStore.Save(_settings); SyncOutputCombos(_cmbOut); } };
            ro.Controls.Add(RowLabel("Play on"));
            ro.Controls.Add(_cmbOut);
            c2.Add(ro, false);
            var r3 = Flow();
            var volCap = RowLabel("Volume");
            _volume = new TrackBar();
            _volume.Minimum = 0;
            _volume.Maximum = 200;
            _volume.TickStyle = TickStyle.None;
            _volume.SmallChange = 5;
            _volume.LargeChange = 20;
            _volume.AutoSize = false;
            _volume.Size = new Size(300, 30);
            _volume.BackColor = Theme.Card;
            _volume.ValueChanged += delegate { OnVolumeChanged(); };
            _volLabel = Theme.Label("100%", Theme.Base, Theme.Text);
            _volLabel.Margin = new Padding(8, 6, 0, 0);
            r3.Controls.Add(volCap);
            r3.Controls.Add(_volume);
            r3.Controls.Add(_volLabel);
            c2.Add(r3, false);
            _clientMeter = new LevelMeter();
            _clientMeter.Height = 24;
            c2.Add(_clientMeter, true);
            AddRow(page, c2);

            var note = Theme.Label(SyncNote, Theme.Small, Theme.Warn);
            AddRow(page, note);
            return page;
        }

        void OnClientRoleChanged()
        {
            if (_loading) return;
            ReadSettings();
            SettingsStore.Save(_settings);
            _engine.SetClientRole(_settings.ClientRole);
        }

        void OnAdjustChanged()
        {
            _adjustLabel.Text = (_adjust.Value > 0 ? "+" : "") + _adjust.Value + " ms";
            if (_loading) return;
            _settings.ClientAdjustMs = _adjust.Value;
            SettingsStore.Save(_settings);
            _engine.SetClientAdjust(_adjust.Value);
        }

        void OnHostPicked()
        {
            if (_loading) return;
            var h = _hostList.SelectedItem as KnownHost;
            if (h == null) return;
            _txtHost.Text = h.Port == _settings.Port ? h.Address : (h.Address.IndexOf(':') >= 0 ? "[" + h.Address + "]:" + h.Port : h.Address + ":" + h.Port);
        }

        void OnHostListKey(object sender, KeyEventArgs e)
        {
            if (e.KeyCode != Keys.Delete) return;
            var h = _hostList.SelectedItem as KnownHost;
            if (h == null) return;
            _settings.KnownHosts.RemoveAll(k => k.Address == h.Address && k.Port == h.Port);
            SettingsStore.Save(_settings);
            RebuildHostList();
        }

        void RebuildHostList()
        {
            _loading = true;
            try
            {
                _listItems.Clear();
                _listItems.AddRange(_settings.KnownHosts);
                _hostList.Items.Clear();
                foreach (var h in _listItems) _hostList.Items.Add(h);
            }
            finally { _loading = false; }
        }

        async void OnDiscover()
        {
            await DiscoverCore(false);
        }

        static bool IsCableAddress(string a)
        {
            return a.StartsWith("169.254.") || a.ToLowerInvariant().StartsWith("fe80:");
        }

        /// <param name="auto">search started by plugging in a cable: quieter messages, and connects by itself when exactly one host is found on the cable</param>
        async Task DiscoverCore(bool auto)
        {
            if (_busy) return;
            _discoverBtn.Enabled = false;
            _discoverState.ForeColor = Theme.Muted;
            _discoverState.Text = auto ? "Cable connected - looking for a host on it..." : "Searching...";
            try
            {
                ReadSettings();
                int port = _settings.Port;
                List<KnownHost> found = await Task.Run(() => _engine.DiscoverHosts(port));
                _foundNow.Clear();
                foreach (var f in found)
                {
                    _foundNow.Add(f.Address + ":" + f.Port);
                    var known = _settings.KnownHosts.Find(k => k.Address == f.Address && k.Port == f.Port);
                    if (known != null) known.Name = f.Name;
                }
                _loading = true;
                try
                {
                    _hostList.Items.Clear();
                    _listItems.Clear();
                    foreach (var f in found) { _listItems.Add(f); }
                    foreach (var k in _settings.KnownHosts)
                        if (!_foundNow.Contains(k.Address + ":" + k.Port)) _listItems.Add(k);
                    foreach (var h in _listItems) _hostList.Items.Add(h);
                }
                finally { _loading = false; }
                if (found.Count == 0)
                {
                    _discoverState.ForeColor = auto ? Theme.Muted : Theme.Warn;
                    _discoverState.Text = auto ? "Cable connected - waiting for a host to start streaming..." : "No host found. Start streaming on the host, or type its address.";
                }
                else
                {
                    _discoverState.ForeColor = Theme.Good;
                    _discoverState.Text = found.Count == 1 ? "Found 1 host - select it, then press Connect." : "Found " + found.Count + " hosts - select one, then press Connect.";
                    if (_txtHost.Text.Trim().Length == 0 && _hostList.Items.Count > 0) _hostList.SelectedIndex = 0;
                }
                if (auto && _settings.AutoConnectCable && !_engine.IsRunning && !_busy)
                {
                    // one host (by name) on the cable: connect to it without asking. IPv4 entry preferred when both exist.
                    var onCable = found.FindAll(f => IsCableAddress(f.Address));
                    var names = new HashSet<string>();
                    foreach (var f in onCable) names.Add(f.Name);
                    if (names.Count == 1)
                    {
                        KnownHost pick = onCable[0];
                        foreach (var f in onCable) if (f.Address.IndexOf(':') < 0) { pick = f; break; }
                        string target = pick.Port == _settings.Port ? pick.Address : (pick.Address.IndexOf(':') >= 0 ? "[" + pick.Address + "]:" + pick.Port : pick.Address + ":" + pick.Port);
                        AppLog.Write("found '" + pick.Name + "' on the cable (" + pick.Address + ") - connecting");
                        _txtHost.Text = target;
                        _cableSearchUntil = DateTime.MinValue;
                        await ConnectAsync(target);
                    }
                }
            }
            catch (Exception ex)
            {
                _discoverState.ForeColor = Theme.Bad;
                _discoverState.Text = "Search failed: " + ex.Message;
            }
            finally { _discoverBtn.Enabled = true; }
        }

        async void OnClientToggle()
        {
            if (_busy) return;
            if (_engine.IsRunning && _engine.Mode == AppMode.Client)
            {
                _busy = true;
                _clientBtn.Enabled = false;
                _clientBtn.Text = "Disconnecting...";
                try { await Task.Run(() => _engine.Stop()); }
                finally { _busy = false; RefreshButtons(); }
                return;
            }
            await ConnectAsync(_txtHost.Text.Trim());
        }

        async Task ConnectAsync(string address)
        {
            if (address.Length == 0)
            {
                MessageBox.Show(this, "Enter the host's address first, or press Discover hosts and pick one.", "DualSync", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            _busy = true;
            _clientBtn.Enabled = false;
            _clientBtn.Text = "Connecting...";
            try
            {
                ReadSettings();
                int port = _settings.Port;
                string host = address;
                ParseHostPort(address, ref host, ref port);
                _settings.LastMode = "Client";
                _settings.ManualHost = address;
                SettingsStore.Save(_settings);
                await Task.Run(() => _engine.StartClient(host, port, _settings));
                Remember(host, port);
            }
            catch (Exception ex)
            {
                AppLog.Write("connect failed: " + ex.Message);
                MessageBox.Show(this, FriendlyError(ex), "DualSync", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            finally
            {
                _busy = false;
                RefreshButtons();
            }
        }

        /// <summary>"name", "ip", "ip:port", "[ipv6]:port" or a bare IPv6 address (which may end in %scope).</summary>
        static void ParseHostPort(string text, ref string host, ref int port)
        {
            host = text.Trim();
            if (host.StartsWith("["))
            {
                int close = host.IndexOf(']');
                if (close > 0)
                {
                    string inner = host.Substring(1, close - 1);
                    string rest = host.Substring(close + 1);
                    int p;
                    if (rest.StartsWith(":") && int.TryParse(rest.Substring(1), out p)) port = p;
                    host = inner;
                    return;
                }
            }
            int first = host.IndexOf(':');
            if (first >= 0 && first == host.LastIndexOf(':'))
            {
                int p;
                if (int.TryParse(host.Substring(first + 1), out p)) { port = p; host = host.Substring(0, first); }
            }
        }

        void Remember(string host, int port)
        {
            var existing = _settings.KnownHosts.Find(k => k.Address == host && k.Port == port);
            if (existing == null)
            {
                string name = host;
                foreach (var h in _listItems) if (h.Address == host && h.Port == port && !string.IsNullOrEmpty(h.Name)) name = h.Name;
                _settings.KnownHosts.Add(new KnownHost { Name = name, Address = host, Port = port });
                if (_settings.KnownHosts.Count > 12) _settings.KnownHosts.RemoveAt(0);
            }
            SettingsStore.Save(_settings);
            RebuildHostList();
        }

        void OnVolumeChanged()
        {
            _volLabel.Text = _volume.Value + "%";
            if (_loading) return;
            _engine.SetVolume(_volume.Value);
            _settings.VolumePercent = _volume.Value;
            SettingsStore.Save(_settings);
        }

        // ---------------------------------------------------------------------------------------------------------
        // Settings page
        // ---------------------------------------------------------------------------------------------------------

        static NumericUpDown AddNumberSetting(Card card, string caption, string hint, int min, int max, int value)
        {
            var row = new TableLayoutPanel {
                ColumnCount = 3, RowCount = 1, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Margin = new Padding(0, 0, 0, 10), BackColor = Theme.Card
            };
            row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            row.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            var title = RowLabel(caption);
            title.Anchor = AnchorStyles.Left;
            title.Margin = new Padding(0, 0, 10, 0);
            // Align all five numeric inputs using the widest caption at the current text scale.
            EventHandler align = delegate
            {
                int width = TextRenderer.MeasureText("Capture buffer (ms)", title.Font).Width;
                title.MinimumSize = new Size(Math.Max(width, Theme.Pixels(title, 132)), Theme.Pixels(title, 26));
            };
            title.HandleCreated += align;
            title.DpiChangedAfterParent += align;
            title.FontChanged += align;
            var number = Theme.Number(min, max, value, 90);
            number.AccessibleName = caption;
            number.Anchor = AnchorStyles.Left;
            number.Margin = new Padding(0, 0, 16, 0);
            var help = Hint(hint);
            help.Margin = Padding.Empty;
            help.Dock = DockStyle.Fill;
            help.TextAlign = ContentAlignment.MiddleLeft;
            row.Controls.Add(title, 0, 0);
            row.Controls.Add(number, 1, 0);
            row.Controls.Add(help, 2, 0);
            Theme.Wrap(help, row, number);
            card.Add(row, true);
            return number;
        }

        Control BuildSettingsPage()
        {
            var page = NewPage();
            Header(page, "Settings", "Changes are saved automatically. Network settings apply the next time you start or connect.");

            var c1 = new Card("Network and audio");
            _setPort = AddNumberSetting(c1, "Port (UDP)", "Use the same port on both laptops.", 1024, 65535, 47800);
            _setPacket = AddNumberSetting(c1, "Packet size (ms)", "Smaller packets reduce delay and increase the number sent per second.", 2, 7, 5);
            _setCapture = AddNumberSetting(c1, "Capture buffer (ms)", "Raise this on the host if the log shows capture problems.", 10, 100, 10);
            _setDevBuf = AddNumberSetting(c1, "Device buffer (ms)", "Raise this if the audio crackles.", 10, 200, 20);
            AddRow(page, c1);

            var c2 = new Card("Behaviour");
            _chkSync = Theme.Check("Clock-synchronized playback (recommended)");
            _chkStartup = Theme.Check("Start DualSync when I sign in to Windows");
            _chkMinimized = Theme.Check("Start minimized to the system tray");
            _chkTray = Theme.Check("Closing the window keeps DualSync running in the tray");
            _chkAuto = Theme.Check("Resume streaming or reconnect to the last host when DualSync opens");
            _chkAutoConnect = Theme.Check("Connect automatically when a host is found on a direct cable");
            c2.Add(_chkSync, false);
            c2.Add(_chkStartup, false);
            c2.Add(_chkMinimized, false);
            c2.Add(_chkTray, false);
            c2.Add(_chkAuto, false);
            c2.Add(_chkAutoConnect, false);
            _setJitter = AddNumberSetting(c2, "Simple buffer (ms)", "Used only when clock-synchronized playback is off.", 20, 1000, 60);
            AddRow(page, c2);

            var c3 = new Card("Tools");
            var fw = Theme.Button("Allow through Windows Firewall...", false, 290, 38);
            fw.Click += delegate { OnFirewall(); };
            var diag = Theme.Button("Copy diagnostics", false, 190, 38);
            diag.Click += delegate { OnCopyDiagnostics(); };
            var logf = Theme.Button("Open log folder", false, 170, 38);
            logf.Click += delegate { OnOpenLogFolder(); };
            var tools = Flow();
            fw.Margin = new Padding(0, 0, 12, 6); diag.Margin = new Padding(0, 0, 12, 6); logf.Margin = new Padding(0, 0, 0, 6);
            tools.Controls.Add(fw); tools.Controls.Add(diag); tools.Controls.Add(logf);
            c3.Add(tools, false);
            c3.Add(Hint("The firewall rule allows DualSync only from your local network (Wi-Fi, router, or a direct cable) and asks for administrator permission once. " +
                        "It is needed on the host laptop if Windows did not already ask you."), false);
            AddRow(page, c3);

            var ver = Theme.Label("DualSync " + Application.ProductVersion, Theme.Small, Theme.Muted);
            AddRow(page, ver);

            EventHandler save = delegate { if (!_loading) { ReadSettings(); SettingsStore.Save(_settings); } };
            _setPort.ValueChanged += save;
            _setPacket.ValueChanged += save;
            _setCapture.ValueChanged += save;
            _setDevBuf.ValueChanged += save;
            _setJitter.ValueChanged += save;
            _chkSync.CheckedChanged += save;
            _chkMinimized.CheckedChanged += save;
            _chkTray.CheckedChanged += save;
            _chkAuto.CheckedChanged += save;
            _chkAutoConnect.CheckedChanged += save;
            _chkStartup.CheckedChanged += delegate
            {
                if (_loading) return;
                ReadSettings();
                SettingsStore.Save(_settings);
                StartupRegistration.Set(_settings.StartWithWindows);
            };
            return page;
        }

        async void OnFirewall()
        {
            ReadSettings();
            int port = _settings.Port;
            bool ok = await Task.Run(() => FirewallHelper.TryOpen(port));
            MessageBox.Show(this,
                ok ? "Done. Windows now allows DualSync on UDP port " + port + " (private and domain networks)."
                   : "The firewall rule was not added (the administrator prompt was declined or failed).\r\nSee the Log page for details. If your Wi-Fi is set to \"Public\", switch it to \"Private\" in Windows network settings.",
                "DualSync", MessageBoxButtons.OK, ok ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
        }

        async void OnCopyDiagnostics()
        {
            ReadSettings();
            string text = await Task.Run(() => _engine.BuildDiagnostics(_settings));
            try { Clipboard.SetText(text); MessageBox.Show(this, "Diagnostics copied to the clipboard. Paste them into a message.", "DualSync", MessageBoxButtons.OK, MessageBoxIcon.Information); }
            catch (Exception ex) { MessageBox.Show(this, "Could not use the clipboard: " + ex.Message, "DualSync", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        }

        void OnOpenLogFolder()
        {
            try
            {
                System.IO.Directory.CreateDirectory(AppLog.Folder);
                Process.Start(new ProcessStartInfo("explorer.exe", "\"" + AppLog.Folder + "\"") { UseShellExecute = true });
            }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "DualSync"); }
        }

        // ---------------------------------------------------------------------------------------------------------
        // Log page
        // ---------------------------------------------------------------------------------------------------------

        Control BuildLogPage()
        {
            var page = new Panel();
            page.BackColor = Theme.Bg;
            page.Padding = new Padding(30, 22, 30, 20);

            _logBox = new TextBox();
            _logBox.Multiline = true;
            _logBox.ReadOnly = true;
            _logBox.ScrollBars = ScrollBars.Vertical;
            _logBox.BorderStyle = BorderStyle.None;
            _logBox.BackColor = Theme.Card;
            _logBox.ForeColor = Theme.Text;
            _logBox.Font = Theme.Mono;
            _logBox.Dock = DockStyle.Fill;

            var top = new Panel();
            top.Dock = DockStyle.Top;
            top.Height = 70;
            var t = Theme.Label("Log", Theme.Title, Theme.Text);
            t.Location = new Point(0, 0);
            var copy = Theme.Button("Copy", false, 90, 34);
            copy.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            copy.Location = new Point(top.Width - 90, 4);
            copy.Click += delegate { try { Clipboard.SetText(_logBox.Text); } catch { } };
            top.Resize += delegate { copy.Left = top.Width - copy.Width; };
            top.Controls.Add(t);
            top.Controls.Add(copy);

            page.Controls.Add(_logBox);
            page.Controls.Add(top);
            return page;
        }

        void RefreshLog()
        {
            _logBox.Text = string.Join(Environment.NewLine, AppLog.Recent());
            _logBox.SelectionStart = _logBox.TextLength;
            _logBox.ScrollToCaret();
        }

        void OnLogLine(string line)
        {
            if (!IsHandleCreated || IsDisposed) return;
            try
            {
                BeginInvoke(new Action(delegate
                {
                    if (_logBox.TextLength > 60000) _logBox.Text = _logBox.Text.Substring(_logBox.TextLength - 30000);
                    _logBox.AppendText(line + Environment.NewLine);
                }));
            }
            catch { }
        }

        // ---------------------------------------------------------------------------------------------------------
        // settings <-> controls
        // ---------------------------------------------------------------------------------------------------------

        void LoadSettingsIntoControls()
        {
            _loading = true;
            try
            {
                _setPort.Value = _settings.Port;
                _setPacket.Value = _settings.PacketMs;
                _setCapture.Value = _settings.CaptureMs;
                _setDevBuf.Value = _settings.DeviceBufferMs;
                _setJitter.Value = _settings.JitterBufferMs;
                _volume.Value = _settings.VolumePercent;
                _volLabel.Text = _settings.VolumePercent + "%";
                _txtHost.Text = _settings.ManualHost;
                _chkSync.Checked = _settings.SyncEnabled;
                _chkStartup.Checked = _settings.StartWithWindows;
                _chkMinimized.Checked = _settings.StartMinimized;
                _chkTray.Checked = _settings.CloseToTray;
                _chkAuto.Checked = _settings.AutoStart;
                _chkAutoConnect.Checked = _settings.AutoConnectCable;
                _chkAutoDelay.Checked = _settings.AutoDelay;
                _cmbLinkMode.SelectedIndex = _settings.LinkMode == "Cable" ? 1 : (_settings.LinkMode == "Wireless" ? 2 : 0);
                _profileCable = LinkProfile.IsCable(_settings, _link);
                _numDelay.Value = _profileCable ? _settings.SyncDelayCableMs : _settings.SyncDelayWirelessMs;
                _delayCap.Text = _profileCable ? "Delay (cable)" : "Delay (wireless)";
                _chkLocal.Checked = _settings.HostPlaysLocally;
                _cmbTest.SelectedIndex = _settings.TestSignal == "Tone" ? 1 : (_settings.TestSignal == "Clicks" ? 2 : 0);
                int hr = Array.IndexOf(RoleValues, _settings.HostRole);
                _cmbHostRole.SelectedIndex = hr < 0 ? 0 : hr;
                int cr = Array.IndexOf(RoleValues, _settings.ClientRole);
                _cmbRole.SelectedIndex = cr < 0 ? 0 : cr + 1;
                _adjust.Value = Math.Max(_adjust.Minimum, Math.Min(_adjust.Maximum, _settings.ClientAdjustMs));
                _adjustLabel.Text = (_adjust.Value > 0 ? "+" : "") + _adjust.Value + " ms";
            }
            finally { _loading = false; }
            RefreshDevices();
            UpdateLocalRows();
            OnHostRoleChanged();
            RebuildHostList();
        }

        void ReadSettings()
        {
            _settings.Port = (int)_setPort.Value;
            _settings.PacketMs = (int)_setPacket.Value;
            _settings.CaptureMs = (int)_setCapture.Value;
            _settings.DeviceBufferMs = (int)_setDevBuf.Value;
            _settings.JitterBufferMs = (int)_setJitter.Value;
            _settings.VolumePercent = _volume.Value;
            _settings.SyncEnabled = _chkSync.Checked;
            _settings.StartWithWindows = _chkStartup.Checked;
            _settings.StartMinimized = _chkMinimized.Checked;
            _settings.CloseToTray = _chkTray.Checked;
            _settings.AutoStart = _chkAuto.Checked;
            _settings.AutoConnectCable = _chkAutoConnect.Checked;
            _settings.AutoDelay = _chkAutoDelay.Checked;
            _settings.LinkMode = _cmbLinkMode.SelectedIndex == 1 ? "Cable" : (_cmbLinkMode.SelectedIndex == 2 ? "Wireless" : "Auto");
            if (_profileCable) _settings.SyncDelayCableMs = (int)_numDelay.Value; else _settings.SyncDelayWirelessMs = (int)_numDelay.Value;
            _settings.HostPlaysLocally = _chkLocal.Checked;
            _settings.TestSignal = _cmbTest.SelectedIndex == 1 ? "Tone" : (_cmbTest.SelectedIndex == 2 ? "Clicks" : "Off");
            _settings.HostRole = RoleValues[Math.Max(0, _cmbHostRole.SelectedIndex)];
            _settings.ClientRole = _cmbRole.SelectedIndex <= 0 ? "Auto" : RoleValues[_cmbRole.SelectedIndex - 1];
            _settings.ClientAdjustMs = _adjust.Value;
            _settings.CaptureDeviceId = DeviceId(_cmbCapture);
            _settings.OutputDeviceId = DeviceId(_cmbOutHost);
        }

        void AutoStartIfConfigured()
        {
            if (!_settings.AutoStart) return;
            if (_settings.LastMode == "Host") OnHostToggle();
            else if (_settings.ManualHost.Length > 0) { var t = ConnectAsync(_settings.ManualHost); }
        }

        // ---------------------------------------------------------------------------------------------------------
        // live updates
        // ---------------------------------------------------------------------------------------------------------

        void RefreshButtons()
        {
            bool running = _engine.IsRunning;
            AppMode mode = _engine.Mode;
            bool hostRun = running && mode == AppMode.Host;
            bool clientRun = running && mode == AppMode.Client;

            _hostBtn.Text = hostRun ? "Stop Streaming" : "Start Streaming";
            SetPrimary(_hostBtn, hostRun);
            _hostBtn.Enabled = !_busy && !clientRun;
            _cmbTest.Enabled = !hostRun;
            _chkLocal.Enabled = !hostRun;
            _cmbCapture.Enabled = !hostRun;
            _cmbOutHost.Enabled = !hostRun;

            _clientBtn.Text = clientRun ? "Disconnect" : "Connect";
            SetPrimary(_clientBtn, clientRun);
            _clientBtn.Enabled = !_busy && !hostRun;
            _txtHost.Enabled = !clientRun;
            _hostList.Enabled = !clientRun;
            _discoverBtn.Enabled = !_busy && !clientRun;
            _cmbOut.Enabled = !clientRun;
            _setPort.Enabled = !running;
            _setPacket.Enabled = !running;
            _setCapture.Enabled = !running;
            _setDevBuf.Enabled = !running;
            _setJitter.Enabled = !running;
            _chkSync.Enabled = !running;
        }

        bool _lastRunning;
        AppMode _lastMode;

        void OnTick(object sender, EventArgs e)
        {
            _tick++;
            bool running = _engine.IsRunning;
            AppMode mode = _engine.Mode;
            if (running != _lastRunning || mode != _lastMode)
            {
                _lastRunning = running;
                _lastMode = mode;
                if (!_busy) RefreshButtons();
            }

            if (running && mode == AppMode.Host) UpdateHost();
            else if (running && mode == AppMode.Client) UpdateClient();
            else UpdateIdle();

            if (_tick % 10 == 1 || !_profileInit) RefreshLink();
            if (!_autoSearching && !_busy && !_engine.IsRunning && _link.Kind == "DirectCable" && DateTime.Now < _cableSearchUntil && DateTime.Now >= _nextCableSearch)
            {
                _nextCableSearch = DateTime.Now.AddSeconds(4);
                AutoSearchCable();
            }
            if (_tick % 10 == 0 && Visible) UpdateAddresses();
        }

        void UpdateAddresses()
        {
            if (_pages[0].Visible && !_busy)
            {
                var addrs = _engine.GetLocalAddresses();
                for (int i = 0; i < addrs.Count; i++)
                    if (addrs[i].StartsWith("169.254.")) addrs[i] = addrs[i] + "   <- direct cable";
                string text = addrs.Count == 0 ? "(no network connection found)" : string.Join(Environment.NewLine, addrs);
                if (_hostAddr.Text != text) _hostAddr.Text = text;
            }
        }

        void UpdateIdle()
        {
            _hostMeter.SetPeak(0f);
            _clientMeter.SetPeak(0f);
            if (!_busy)
            {
                _hostState.Text = _engine.IsRunning ? "" : "Not streaming";
                _hostState.ForeColor = Theme.Muted;
                _clientState.Text = "Not connected";
                _clientState.ForeColor = Theme.Muted;
            }
            _tClients.Set("-", Theme.Muted); _tKbps.Set("-", Theme.Muted); _tPackets.Set("-", Theme.Muted); _tCapBuf.Set("-", Theme.Muted);
            _cState.Set("-", Theme.Muted); _cOffset.Set("-", Theme.Muted); _cRtt.Set("-", Theme.Muted); _cError.Set("-", Theme.Muted);
            _cSpeed.Set("-", Theme.Muted); _cAhead.Set("-", Theme.Muted); _cLost.Set("-", Theme.Muted); _cLate.Set("-", Theme.Muted);
            _cUnder.Set("-", Theme.Muted); _cSkips.Set("-", Theme.Muted);
            if (_hostClientsSig != "") { _hostClients.Items.Clear(); _hostClientsSig = ""; }
            _hostDevice.Text = "";
            _delayNow.Text = "";
            _clientRoleNow.Text = "";
            SetPill("Idle", Theme.Muted);
        }

        void UpdateHost()
        {
            HostStatus h = _engine.GetHostStatus();
            _hostMeter.SetPeak(h.Peak);
            _clientMeter.SetPeak(0f);
            int n = h.Clients.Count;
            if (!_busy)
            {
                _hostState.Text = n == 0 ? "Streaming - waiting for a device to connect" : "Streaming to " + n + (n == 1 ? " device" : " devices");
                _hostState.ForeColor = Theme.Good;
            }
            _tClients.Set(n.ToString(), n > 0 ? Theme.Good : Theme.Text);
            _tKbps.Set(h.Kbps.ToString("N0") + " kbit/s", Theme.Text);
            _tPackets.Set(h.PacketsSent.ToString("N0"), Theme.Text);
            if (h.PlaysLocally)
            {
                bool bad = h.LocalLost + h.LocalLate + h.LocalUnderruns > 0;
                _tCapBuf.Set(bad ? "glitches " + (h.LocalLost + h.LocalLate + h.LocalUnderruns) : "in sync", bad ? Theme.Warn : Theme.Good);
            }
            else _tCapBuf.Set("direct", Theme.Text);
            _delayNow.Text = "Now: " + h.SyncDelayMs + " ms" + (h.AutoDelay ? "  (automatic" + (double.IsNaN(h.HeadroomMs) ? "" : ", headroom " + h.HeadroomMs.ToString("F0") + " ms") + ")" : "");
            if (h.AutoDelay && (int)_numDelay.Value != h.SyncDelayMs && (DateTime.Now - _lastDelaySave).TotalSeconds > 5)
            {
                // remember what the automatic mode found, so the next start begins there
                _lastDelaySave = DateTime.Now;
                _loading = true;
                try { _numDelay.Value = Math.Max(_numDelay.Minimum, Math.Min(_numDelay.Maximum, h.SyncDelayMs)); }
                finally { _loading = false; }
                ReadSettings();
                SettingsStore.Save(_settings);
            }
            string dev = h.Device.Length == 0 ? "" : "Capturing: " + h.Device + (h.Format.Length > 0 ? "   (" + h.Format + ")" : "");
            if (h.PlaysLocally) dev += "\r\nPlaying delayed copy on: " + h.OutputDevice + "   (" + h.OutputLatency + ")";
            if (_hostDevice.Text != dev) _hostDevice.Text = dev;

            var sig = new System.Text.StringBuilder();
            foreach (var c in h.Clients) sig.Append(c.Endpoint).Append('|').Append((int)c.ConnectedSec / 5).Append(';');
            if (sig.ToString() != _hostClientsSig)
            {
                _hostClientsSig = sig.ToString();
                _hostClients.BeginUpdate();
                _hostClients.Items.Clear();
                foreach (var c in h.Clients) _hostClients.Items.Add(c);
                _hostClients.EndUpdate();
            }
            SetPill(n == 0 ? "Streaming" : "Streaming to " + n, Theme.Good);
        }

        void UpdateClient()
        {
            ClientStatus c = _engine.GetClientStatus();
            _clientMeter.SetPeak(c.Peak);
            _hostMeter.SetPeak(0f);
            string state;
            Color col;
            if (!c.Connected) { state = "Waiting for host"; col = Theme.Warn; }
            else if (c.SyncMode && !c.ClockLocked) { state = "Syncing clocks"; col = Theme.Warn; }
            else if (!c.Playing) { state = c.SyncMode ? "Waiting for audio" : "Buffering"; col = Theme.Warn; }
            else { state = "Playing"; col = Theme.Good; }
            if (!_busy)
            {
                _clientState.Text = c.Connected ? "Connected" : "Connecting... (will keep trying)";
                if (!c.Connected && _txtHost.Text.StartsWith("169.254.") && _link.Kind != "DirectCable") _clientState.Text = "Cable not connected - plug it in";
                _clientState.ForeColor = c.Connected ? Theme.Good : Theme.Warn;
            }
            _cState.Set(state, col);
            if (c.SyncMode)
            {
                _cOffset.Set(c.ClockLocked ? c.OffsetMs.ToString("F1") + " ms" : "-", Theme.Text);
                _cRtt.Set(c.ClockLocked ? c.RttMs.ToString("F2") + " ms" : "-", c.RttMs > 15 ? Theme.Warn : Theme.Text);
                _cError.Set(c.Playing ? c.SyncErrorMs.ToString("F2") + " ms" : "-", Math.Abs(c.SyncErrorMs) > 3 ? Theme.Warn : Theme.Good);
                _cSpeed.Set(c.Playing ? c.SpeedPpm.ToString("F0") + " ppm" : "-", Theme.Text);
                _cAhead.Set(c.Playing && !double.IsNaN(c.HeadroomMs) ? c.HeadroomMs.ToString("F0") + " ms" : "-", c.Playing && !double.IsNaN(c.HeadroomMs) && c.HeadroomMs < 6 ? Theme.Warn : Theme.Text);
                _clientRoleNow.Text = c.Role.Length == 0 ? "" : "This laptop is playing: " + c.Role + (c.HostDelayMs > 0 ? "     Sync delay set by the host: " + c.HostDelayMs + " ms" : "");
            }
            else
            {
                _cOffset.Set("off", Theme.Muted); _cRtt.Set("off", Theme.Muted); _cError.Set("off", Theme.Muted); _cSpeed.Set("off", Theme.Muted);
                _cAhead.Set(c.BufferedMs.ToString("F0") + " ms", Theme.Text);
                _clientRoleNow.Text = "Simple buffering mode: the laptops are not aligned (turn on clock-synchronized playback in Settings).";
            }
            _cLost.Set(c.Lost.ToString("N0"), c.Lost > 0 ? Theme.Warn : Theme.Good);
            _cLate.Set(c.Late.ToString("N0"), c.Late > 0 ? Theme.Warn : Theme.Good);
            _cUnder.Set(c.Underruns.ToString("N0"), c.Underruns > 0 ? Theme.Warn : Theme.Good);
            _cSkips.Set(c.Skips.ToString("N0"), Theme.Text);
            SetPill(c.Connected ? (c.Playing ? "Playing" : "Syncing") : "Waiting for host", col);
            if (c.Error.Length > 0) _discoverState.Text = c.Error;
        }

        void SetPill(string text, Color color)
        {
            string t = "\u25CF  " + text;
            if (_pill.Text != t) _pill.Text = t;
            if (_pill.ForeColor != color) _pill.ForeColor = color;
            if (_tray != null && _tick % 10 == 0) _tray.Text = ("DualSync - " + text).Substring(0, Math.Min(60, ("DualSync - " + text).Length));
        }

        static string FriendlyError(Exception ex)
        {
            SocketException se = ex as SocketException;
            if (se == null) se = ex.InnerException as SocketException;
            if (se != null)
            {
                switch (se.SocketErrorCode)
                {
                    case SocketError.AddressAlreadyInUse:
                        return "The network port is already in use. Is DualSync already running (check the system tray), or is another program using this port?\r\n\r\nYou can pick another port under Settings.";
                    case SocketError.HostNotFound:
                    case SocketError.NoData:
                        return "That host name could not be found. Check the address (or use the host's IP address).";
                    case SocketError.AddressFamilyNotSupported:
                        return "IPv6 is not available on this PC, so an IPv6 (fe80::) address cannot be used. Use the host's IPv4 address instead.";
                    case SocketError.AccessDenied:
                        return "Windows blocked the network access. Allow DualSync in the firewall prompt, or use Settings > Allow through Windows Firewall.";
                }
            }
            return ex.Message;
        }
    }
}
