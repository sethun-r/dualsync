using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using System.Windows.Forms;
using DualSync.Audio;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace DualSync.Gui;

// The desktop app owns audio, settings, discovery and the tray. The dashboard
// runs entirely from assembly resources, without a listener or external pages.
public sealed partial class MainForm : Form
{
    const string Dashboard = "https://dualsync.invalid/";
    readonly Engine _engine;
    readonly bool _checkUi;
    internal bool CheckPassed { get; private set; }
    readonly AppSettings _settings;
    readonly WebView2 _view = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.FromArgb(14,16,19) };
    readonly Timer _timer = new() { Interval = 125 };
    readonly NotifyIcon _tray;
    readonly ContextMenuStrip _menu = new();
    readonly JsonSerializerOptions _json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, IncludeFields = true,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
    };
    string _mediaPath;
    bool _busy, _exiting, _ready, _hidden, _initialized, _scanning;
    int _ticks;
    System.Threading.CancellationTokenSource _measurement;
    List<KnownHost> _found = new();
    LinkStatus _link;
    DateTime _searchUntil, _searchAfter;
    string[] _addresses = Array.Empty<string>();
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr window, int attr, ref int value, int size);

    public MainForm(Engine engine, AppSettings settings, bool startHidden, bool checkUi = false)
    {
        _engine = engine;
        _checkUi = checkUi;
        _settings = settings;
        _hidden = startHidden;
        Text = "DualSync";
        BackColor = _view.DefaultBackgroundColor;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96, 96);
        ClientSize = new Size(1180, 792);
        MinimumSize = new Size(640, 450);
        StartPosition = FormStartPosition.CenterScreen;
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        Controls.Add(_view);
        _menu.Items.Add("Open DualSync", null, (_, _) => ShowWindow());
        _menu.Items.Add("Exit", null, (_, _) => ExitApp());
        _tray = new NotifyIcon { Text = "DualSync", Icon = Icon, ContextMenuStrip = _menu, Visible = true };
        _tray.DoubleClick += (_, _) => ShowWindow();
        _timer.Tick += (_, _) => TickSession();
        AppLog.Line += LogLine;
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        int on = 1;
        try { DwmSetWindowAttribute(Handle, 20, ref on, sizeof(int)); } catch { }
        if (_initialized) return;
        _initialized = true;
        BeginInvoke(new Action(Initialize));
    }

    static string Asset(string name)
    {
        using var source = typeof(MainForm).Assembly.GetManifestResourceStream("DualSync.Gui.Studio." + name)
            ?? throw new FileNotFoundException("Dashboard resource missing", name);
        using var reader = new StreamReader(source);
        return reader.ReadToEnd();
    }

    async void Initialize()
    {
        try
        {
            if (_checkUi) AppLog.Write("Opening packaged dashboard");
            var bounds = Screen.FromControl(this).WorkingArea;
            MinimumSize = new Size(Math.Min(bounds.Width, MinimumSize.Width), Math.Min(bounds.Height, MinimumSize.Height));
            Size = new Size(Math.Min(bounds.Width, Width), Math.Min(bounds.Height, Height));
            CenterToScreen();
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DualSync", "WebView");
            var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: folder);
            if (_checkUi) AppLog.Write("WebView2 " + environment.BrowserVersionString);
            if (_exiting || IsDisposed) return;
            await _view.EnsureCoreWebView2Async(environment);
            var browser = _view.CoreWebView2;
            browser.Settings.AreDefaultContextMenusEnabled = false;
            browser.Settings.AreDevToolsEnabled = false;
            browser.Settings.AreBrowserAcceleratorKeysEnabled = false;
            browser.Settings.AreHostObjectsAllowed = false;
            browser.Settings.IsStatusBarEnabled = false;
            browser.Settings.IsZoomControlEnabled = false;
            // A reserved in-memory origin gives messages a stable, verifiable
            // source. Intercept all requests. Nothing is fetched from the web.
            var markup = Asset("index.html").Replace("/*studio.css*/", Asset("studio.css"))
                .Replace("/*studio.js*/", Asset("studio.js"));
            var bytes = System.Text.Encoding.UTF8.GetBytes(markup);
            browser.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
            browser.WebResourceRequested += (_, evt) =>
            {
                evt.Response = evt.Request.Uri == Dashboard && evt.ResourceContext == CoreWebView2WebResourceContext.Document
                    ? environment.CreateWebResourceResponse(new MemoryStream(bytes, false), 200, "OK",
                        "Content-Type: text/html; charset=utf-8\r\nCache-Control: no-store")
                    : environment.CreateWebResourceResponse(null, 404, "Not Found", "");
            };
            browser.NavigationStarting += (_, evt) => evt.Cancel = evt.Uri != Dashboard;
            browser.NavigationCompleted += async (_, evt) =>
            {
                if (evt.IsSuccess && !_checkUi) return;
                AppLog.Write($"Navigation completed: {evt.IsSuccess} ({evt.WebErrorStatus})");
                if (!evt.IsSuccess) { if (_checkUi) ExitApp(); return; }
                try
                {
                    string state = await browser.ExecuteScriptAsync("JSON.stringify([document.readyState,location.href,typeof window.chrome.webview,typeof render,document.title])");
                    AppLog.Write("Dashboard state " + state);
                }
                catch (Exception e) { AppLog.Write(e.Message); }
            };
            browser.ProcessFailed += (_, evt) => AppLog.Write("Dashboard stopped: " + evt.ProcessFailedKind);
            browser.NewWindowRequested += (_, evt) => evt.Handled = true;
            browser.PermissionRequested += (_, evt) => evt.State = CoreWebView2PermissionState.Deny;
            browser.WebMessageReceived += Receive;
            if (_checkUi) AppLog.Write("Opening local dashboard document");
            browser.Navigate(Dashboard);
            _timer.Start();
            if (_settings.AutoStart && (_settings.LastMode == "Host" ? !_settings.Native : _settings.ManualHost != ""))
                await Start(_settings.ManualHost);
        }
        catch (Exception ex)
        {
            if (IsDisposed) return;
            AppLog.Write(ex.ToString());
            if (!_checkUi) MessageBox.Show("DualSync could not open the dashboard. Check Microsoft Edge WebView2 Runtime.\r\n\r\n" + ex.Message, "DualSync");
            ExitApp();
        }
    }

    void Send(string type, object data)
    {
        if (!_ready || _exiting || IsDisposed) return;
        _view.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(new { type, data }, _json));
    }
    void Config() => Send("config", _settings);

    void Devices()
    {
        var inputs = new List<AudioDeviceInfo>();
        try { inputs = RoomMeasurement.Inputs(); } catch (Exception ex) { AppLog.Write(ex.Message); }
        Send("devices", new { outputs = _engine.GetDevices(), inputs });
    }
    void LogLine(string line)
    {
        if (!_ready || _exiting || !IsHandleCreated) return;
        try { BeginInvoke(new Action(() => Send("log", line))); } catch (InvalidOperationException) { }
    }

    void TickSession()
    {
        if (_exiting) return;
        if (_ticks++ % 8 == 0)
        {
            var old = _link;
            _link = _engine.GetLink();
            if (_link.Kind == "DirectCable" && old?.Kind != _link.Kind) _searchUntil = DateTime.UtcNow.AddMinutes(2);
            if (old != null && LinkProfile.IsCable(_settings, old) != LinkProfile.IsCable(_settings, _link))
                _engine.SetSyncDelay(LinkProfile.Delay(_settings, _link));
            if (!_busy && !_scanning && !_engine.IsRunning && _settings.AutoConnectCable && _link.Kind == "DirectCable" &&
                DateTime.UtcNow < _searchUntil && DateTime.UtcNow >= _searchAfter)
            {
                _searchAfter = DateTime.UtcNow.AddSeconds(4);
                _ = Scan(true);
            }
            if (Visible && (_ticks % 40 == 1 || old != _link))
                _addresses = _engine.GetLocalAddresses().ToArray();
        }
        if (_busy && _measurement == null) return;
        bool running = _engine.IsRunning;
        bool sharing = running && _engine.Mode == AppMode.Host;
        var routes = _engine.Routes(_settings);
        if (sharing && _ticks % 8 == 1 && _engine.Learn(_settings, routes, _link)) Config();
        var receiver = running && !sharing ? _engine.GetClientStatus() : null;
        if (!Visible || WindowState == FormWindowState.Minimized) return;
        HostStatus host = sharing ? _engine.GetHostStatus() : null;
        Send("state", new
        {
            running, sharing, host, receiver, routes, link = _link, addresses = _addresses,
            trackName = Path.GetFileName(_mediaPath) ?? "",
            cable = LinkProfile.IsCable(_settings, _link), cushion = _engine.HostCushion,
            measuring = _measurement != null, blocker = _engine.TestBlocker(routes)
        });
    }

    public void RequestShow()
    {
        if (IsHandleCreated) BeginInvoke(new Action(ShowWindow));
    }

    void ShowWindow()
    {
        _hidden = false;
        Show();
        WindowState = FormWindowState.Normal;
        Activate();
        BringToFront();
    }
    protected override void SetVisibleCore(bool value)
    {
        if (_hidden)
        {
            value = false;
            if (!IsHandleCreated) CreateHandle();
        }
        base.SetVisibleCore(value);
    }
    void ExitApp() { _exiting = true; Close(); }
    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        _measurement?.Cancel();
        if (!_exiting && e.CloseReason == CloseReason.UserClosing && _settings.CloseToTray)
        {
            e.Cancel = true;
            Hide();
            if (!_settings.TrayHintShown)
            {
                _settings.TrayHintShown = true;
                SettingsStore.Save(_settings);
                _tray.ShowBalloonTip(3500, "DualSync is still running", "Open it or exit from the system tray.", ToolTipIcon.Info);
            }
            return;
        }
        _exiting = true;
        base.OnFormClosing(e);
    }
    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _timer.Dispose();
        AppLog.Line -= LogLine;
        _tray.Dispose();
        _menu.Dispose();
        _engine.Dispose();
        base.OnFormClosed(e);
    }
}
