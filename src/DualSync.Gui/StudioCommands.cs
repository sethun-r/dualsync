using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Forms;
using DualSync.Core;
using Microsoft.Web.WebView2.Core;

namespace DualSync.Gui;

public sealed partial class MainForm
{
    async void Receive(object sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        if (_checkUi) AppLog.Write("Dashboard message from " + args.Source);
        if (args.Source != Dashboard || _exiting) return;
        try
        {
            using var message = JsonDocument.Parse(args.WebMessageAsJson);
            var o = message.RootElement;
            string type = o.GetProperty("type").GetString();
            if (type == "uiError")
            {
                AppLog.Write("Dashboard script error: " + o.GetProperty("message").GetString());
                if (_checkUi) ExitApp();
                return;
            }
            if (type == "quit") { ExitApp(); return; }
            if (type == "cancel") { _measurement?.Cancel(); return; }
            if (type == "ready")
            {
                _ready = true;
                Config();
                Devices();
                Send("log", string.Join(Environment.NewLine, AppLog.Recent()));
                Send("busy", _busy);
                TickSession();
                if (_checkUi) await VerifyUi();
                return;
            }
            if (_busy) return;
            switch (type)
            {
                case "set":
                    Change(o.GetProperty("key").GetString(), o.GetProperty("value"));
                    break;
                case "devices": Devices(); break;
                case "file": await ChooseFile(); break;
                case "play": _engine.Native?.SetPlaying(o.GetProperty("value").GetBoolean()); break;
                case "seek": _engine.Native?.Seek(o.GetProperty("value").GetDouble()); break;
                case "browser": OpenBrowser(o.GetProperty("value").GetString()); break;
                case "scan": await Scan(false); break;
                case "start": await Start(o.GetProperty("host").GetString()?.Trim() ?? ""); break;
                case "stop":
                    Busy(true);
                    try { await Task.Run(_engine.Stop); _searchUntil = DateTime.MinValue; }
                    finally { Busy(false); }
                    break;
                case "measure":
                    _measurement = new();
                    Busy(true);
                    try { Send("measured", await _engine.MeasureRoom(_settings, _measurement.Token)); }
                    finally { _measurement.Dispose(); _measurement = null; Busy(false); }
                    break;
                case "trim": case "forget": case "undo": EditProfile(type, o); break;
                case "logs":
                    Directory.CreateDirectory(AppLog.Folder);
                    Process.Start(new ProcessStartInfo(AppLog.Folder) { UseShellExecute = true });
                    break;
                case "diagnostics":
                    Clipboard.SetText(_engine.BuildDiagnostics(_settings));
                    Send("notice", "Diagnostics copied to the clipboard.");
                    break;
                case "firewall":
                    if (MessageBox.Show(this, $"Allow incoming DualSync audio on UDP {_settings.Port} from the local subnet?",
                        "Windows Firewall", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                    {
                        bool ok = await Task.Run(() => FirewallHelper.TryOpen(_settings.Port));
                        Send("notice", ok ? "Firewall rule added." : "The firewall rule was not added.");
                    }
                    break;
                default: return;
            }
            if (!IsDisposed) TickSession();
        }
        catch (OperationCanceledException) { Send("notice", "Test cancelled. Your previous timing is unchanged."); }
        catch (Exception ex)
        {
            AppLog.Write(ex.Message);
            Send("error", ex is UnauthorizedAccessException ? "Access denied. Check Windows microphone permissions for desktop apps." : ex.Message);
            Config();
        }
    }

    // CI calls this on the actual single-file build. No session is started.
    async Task VerifyUi()
    {
        try
        {
            var oldSettings = JsonSerializer.Deserialize<AppSettings>(
                """{"HostPlaysLocally":true,"CaptureDeviceId":"cable","OutputDeviceId":"out","Profiles":[{"Key":"pair-old","Label":"Test","TrimMs":-5}]}""");
            SettingsStore.Sanitize(oldSettings);
            if (oldSettings.Native || !oldSettings.HostPlaysLocally || oldSettings.CaptureDeviceId != "cable" ||
                oldSettings.OutputDeviceId != "out" || oldSettings.Profiles.Single().TrimMs != -5)
                throw new InvalidOperationException("Existing Windows route or timing was lost.");
            await Task.Run(async () =>
            {
                using var tab = new TabBridge(new TabQueue());
                using var http = new System.Net.Http.HttpClient(new System.Net.Http.HttpClientHandler { UseProxy = false });
                foreach (string asset in new[] { "/", "/tab.js", "/pcm.js" })
                    if (string.IsNullOrWhiteSpace(await http.GetStringAsync(tab.Origin + asset)))
                        throw new InvalidOperationException("Missing packaged browser resource.");
            });
            foreach (int width in new[] { 1140, 700 })
            {
                ClientSize = new System.Drawing.Size(width, 700);
                await Task.Delay(350);
                string passed = await _view.CoreWebView2.ExecuteScriptAsync("""
                    (() => {
                        const nav = document.querySelectorAll('nav button');
                        if (nav.length !== 6 || document.getElementById('scope').width < 350 ||
                            document.querySelector('[data-set="port"]').value !== '47800') return false;
                        for (const b of nav) {
                            b.click();
                            const section = document.getElementById(b.dataset.page);
                            const main = document.querySelector('main');
                            if (section.hidden || !section.offsetWidth || main.scrollWidth > main.clientWidth + 2) return false;
                        }
                        nav[0].click();
                        const saved = state, oldConfig = config;
                        const warning = document.getElementById('audioWarning');
                        try {
                            const host = {clients:[], playsLocally:true, localHeadroomMs:18, syncDelayMs:164,
                                audioProblem:"Playback on 'Speakers' is busy (0x8889000A). Close apps using exclusive audio."};
                            state = {...saved, running:true, host};
                            render();
                            if (warning.hidden || !warning.textContent.includes('Speakers') ||
                                document.getElementById('badge').textContent !== 'Retrying') return false;
                            host.audioProblem = '';
                            host.bufferLimited = true;
                            render();
                            if (warning.hidden || !warning.textContent.includes('limit') ||
                                !document.getElementById('liveDetails').textContent.includes('Host headroom')) return false;
                            host.bufferLimited = false;
                            render();
                            if (!warning.hidden || $('badge').textContent !== 'On air') return false;
                            config = {...oldConfig, lastMode:'Host',sourceMode:'Player',testSignal:'Off'};
                            host.native = {name:'fixture.wav',playing:true,position:31,duration:60};
                            settings();
                            if ($('fileDeck').hidden || !$('tabDeck').hidden || $('play').disabled ||
                                $('play').textContent !== 'Pause' || $('time').textContent !== '0:31 / 1:00' ||
                                !$('systemPath').hidden || $('nativePath').hidden) return false;
                            config.sourceMode = 'Tab';
                            host.native = {tabActive:true,bufferedMs:42};
                            settings();
                            return !$('tabDeck').hidden && $('fileDeck').hidden &&
                                $('tabStatus').textContent.includes('42 ms') && $('headline').textContent === 'Sharing tab';
                        } finally {
                            state = saved;
                            config = oldConfig;
                            settings();
                        }
                    })()
                    """);
                if (passed != "true") throw new InvalidOperationException($"Dashboard verification failed at {width}px ({passed}).");
            }
            AppLog.Write("Dashboard navigation, audio warnings and recovery verified");
            CheckPassed = true;
        }
        catch (Exception e) { AppLog.Write(e.ToString()); }
        finally { ExitApp(); }
    }

    void Busy(bool value)
    {
        _busy = value;
        Send("busy", value);
        if (!value) Config();
    }

    void Change(string key, JsonElement value)
    {
        bool running = _engine.IsRunning;
        var s = _settings;
        switch (key)
        {
            case "drift": s.Drift = value.GetString(); break;
            case "driftLimit": s.DriftLimit = value.GetInt32(); break;
            case "microphoneId": s.MicrophoneId = value.GetString(); break;
            case "hostRole": s.HostRole = value.GetString(); break;
            case "clientRole": s.ClientRole = value.GetString(); break;
            case "volumePercent": s.VolumePercent = value.GetInt32(); break;
            case "syncDelayCableMs": s.SyncDelayCableMs = value.GetInt32(); break;
            case "syncDelayWirelessMs": s.SyncDelayWirelessMs = value.GetInt32(); break;
            case "linkMode": s.LinkMode = value.GetString(); break;
            case "startWithWindows":
                s.StartWithWindows = value.GetBoolean();
                StartupRegistration.Set(s.StartWithWindows);
                break;
            case "autoStart": s.AutoStart = value.GetBoolean(); break;
            case "startMinimized": s.StartMinimized = value.GetBoolean(); break;
            case "closeToTray": s.CloseToTray = value.GetBoolean(); break;
            case "autoConnectCable": s.AutoConnectCable = value.GetBoolean(); break;
            case "lastMode" when !running: s.LastMode = value.GetString(); break;
            case "port" when !running: s.Port = value.GetInt32(); break;
            case "packetMs" when !running: s.PacketMs = value.GetInt32(); break;
            case "captureMs" when !running: s.CaptureMs = value.GetInt32(); break;
            case "jitterBufferMs" when !running: s.JitterBufferMs = value.GetInt32(); break;
            case "deviceBufferMs" when !running: s.DeviceBufferMs = value.GetInt32(); break;
            case "syncEnabled" when !running: s.SyncEnabled = value.GetBoolean(); break;
            case "rememberBuffer" when !running: s.RememberBuffer = value.GetBoolean(); break;
            case "autoDelay" when !running: s.AutoDelay = value.GetBoolean(); break;
            case "sourceMode" when !running: s.SourceMode = value.GetString(); break;
            case "nativeDeviceId" when !running: s.NativeDeviceId = value.GetString(); break;
            case "hostPlaysLocally" when !running: s.HostPlaysLocally = value.GetBoolean(); break;
            case "captureDeviceId" when !running: s.CaptureDeviceId = value.GetString(); break;
            case "outputDeviceId" when !running: s.OutputDeviceId = value.GetString(); break;
            case "testSignal" when !running: s.TestSignal = value.GetString(); break;
            default: throw new InvalidOperationException("Stop the session before changing that setting.");
        }
        SettingsStore.Save(s);
        if (key == "volumePercent") _engine.SetVolume(s.VolumePercent);
        if (key == "hostRole") _engine.SetHostRole(s.HostRole);
        if (key == "clientRole") _engine.SetClientRole(s.ClientRole);
        if (key is "linkMode" or "syncDelayCableMs" or "syncDelayWirelessMs")
            _engine.SetSyncDelay(LinkProfile.Delay(s, _link));
        Config();
    }

    void EditProfile(string action, JsonElement request)
    {
        string key = request.GetProperty("key").GetString();
        var profiles = _settings.Profiles;
        var saved = profiles.Find(x => x.Key == key);
        var route = _engine.Routes(_settings).Find(x => x.Key == key);
        if (saved == null && route == null) throw new InvalidOperationException("The selected speaker is no longer connected.");
        if (action == "forget") profiles.RemoveAll(x => x.Key == key);
        else
        {
            double trim = action == "undo" ? saved?.PreviousTrimMs ?? 0 : request.GetProperty("value").GetDouble();
            trim = Math.Round(Math.Clamp(trim, -300, 300), 1);
            if (route != null && trim < route.TrimMs && (route.Peer == null || !(_settings.Native || _settings.HostPlaysLocally)))
            {
                double delay = route.Peer == null ? route.TargetMs - route.TrimMs : _engine.GetHostStatus().SyncDelayMs;
                trim = Math.Round(Math.Max(trim, 10 - delay), 1);
            }
            saved ??= new SpeakerProfile(key, route.Label, 0, DateTime.UtcNow);
            profiles.RemoveAll(x => x.Key == key);
            profiles.Add(saved with { TrimMs = trim, UpdatedUtc = DateTime.UtcNow,
                PreviousTrimMs = action == "undo" ? null : saved.PreviousTrimMs });
        }
        SettingsStore.Save(_settings);
        Config();
    }

    static bool Direct(KnownHost h) => h.Address.StartsWith("169.254.") ||
        h.Address.StartsWith("fe80:", StringComparison.OrdinalIgnoreCase);
    async Task Scan(bool auto)
    {
        if (_scanning || _engine.IsRunning) return;
        _scanning = true;
        Send("scanning", true);
        try
        {
            int port = _settings.Port;
            _found = await Task.Run(() => _engine.DiscoverHosts(port));
            if (_exiting) return;
            Send("found", _found);
            if (!auto || _busy || _engine.IsRunning || !_settings.AutoConnectCable || _link.Kind != "DirectCable") return;
            var matches = _found.Where(Direct).OrderBy(h => h.Address.Contains(':')).ToList();
            if (matches.Select(h => h.Name).Distinct().Count() == 1)
            {
                _settings.LastMode = "Client";
                var match = matches[0];
                string host = match.Address.Contains(':') ? "[" + match.Address + "]" : match.Address;
                await Start(host + ":" + match.Port);
            }
        }
        catch (Exception ex) { Send("error", ex.Message); }
        finally { _scanning = false; Send("scanning", false); }
    }

    async Task Start(string address)
    {
        if (_engine.IsRunning || _busy || _exiting) return;
        Busy(true);
        _searchUntil = DateTime.MinValue;
        try
        {
            var s = _settings;
            if (s.LastMode == "Host")
            {
                if (!s.Native && s.HostPlaysLocally && (s.OutputDeviceId == "" || s.CaptureDeviceId == ""))
                    throw new InvalidOperationException("Select the virtual cable and your physical speakers in Routing first.");
                await Task.Run(() => _engine.StartHost(s, s.TestSignal != "Off"));
                if (s.SourceMode == "Player" && s.TestSignal == "Off" && _mediaPath != null)
                {
                    try { await LoadTrack(_mediaPath); }
                    catch { _mediaPath = null; await Task.Run(_engine.Stop); throw; }
                }
            }
            else
            {
                int port = s.Port;
                string host = address;
                if (host.StartsWith("[") && host.Contains(']'))
                {
                    int end = host.IndexOf(']');
                    string suffix = host[(end+1)..];
                    if (suffix.Length > 0 && (!suffix.StartsWith(':') || !int.TryParse(suffix[1..], out port))) port = 0;
                    host = host[1..end];
                }
                else if (host.Count(ch => ch == ':') == 1)
                {
                    var pieces = host.Split(':');
                    host = pieces[0];
                    int.TryParse(pieces[1], out port);
                }
                if (string.IsNullOrWhiteSpace(host) || port is < 1 or > 65535)
                    throw new InvalidOperationException("Choose a host or enter an address with a valid port.");
                await Task.Run(() => _engine.StartClient(host, port, s));
                s.ManualHost = address;
                var known = _found.Concat(s.KnownHosts).FirstOrDefault(h => h.Address == host && h.Port == port);
                s.KnownHosts.RemoveAll(h => h.Address == host && h.Port == port);
                s.KnownHosts.Insert(0, known ?? new KnownHost { Name = host, Address = host, Port = port });
                s.KnownHosts = s.KnownHosts.Take(12).ToList();
            }
            SettingsStore.Save(s);
            Send("started", s.LastMode);
        }
        catch (Exception ex)
        {
            AppLog.Write("Start failed: " + ex.Message);
            Send("error", ex.Message);
        }
        finally { Busy(false); }
    }
}
