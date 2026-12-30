using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using DualSync.Audio;
using DualSync.Core;
using NAudio.CoreAudioApi;

namespace DualSync.Gui
{
    /// <summary>
    /// One session at a time: either Host (capture + stream) or Client (receive + play).
    /// Start/Stop can take a second or two (threads are joined), so the window calls them on a background task.
    /// The status getters never take the long-held lock, so the window never freezes while a session is stopping.
    /// </summary>
    public sealed partial class Engine : IEngine
    {
        readonly object _gate = new object();

        volatile HostStreamer _host;
        volatile LoopbackCapture _capture;
        volatile ToneGenerator _tone;
        volatile AudioPlayer _testPlayer;
        volatile NativeBus _bus;
        volatile TabBridge _bridge;
        internal NativeBus Native => _bus;
        internal string BrowserUrl => _bridge?.LaunchUrl;
        /// <summary>Test hook: use the in-process generator instead of a real sound device (lets the engine run without audio hardware).</summary>
        public static bool UseInternalTestGenerator;
        volatile DefaultDeviceWatcher _watcher;
        volatile ClientReceiver _rx;
        volatile AudioPlayer _player;
        volatile JitterBuffer _jb;
        volatile SyncPlayout _po;          // client playout (sync mode)
        volatile SyncPlayout _hostPo;      // host's own delayed playout (cable mode)
        volatile AudioPlayer _hostPlayer;
        volatile bool _clientAuto = true;
        System.Threading.Timer _tunerTimer;
        DelayTuner _tuner;
        volatile bool _autoDelay;
        volatile bool _hostLocal;
        string AudioProblem => _capture?.Problem ?? _hostPlayer?.Problem ?? _testPlayer?.Problem ?? _player?.Problem ?? "";
        volatile bool _running;
        volatile bool _toneMode;
        AppMode _mode;

        long _lastBytes;
        long _lastStamp = Stopwatch.GetTimestamp();
        double _kbps;

        [DllImport("winmm.dll")] static extern uint timeBeginPeriod(uint ms);
        [DllImport("winmm.dll")] static extern uint timeEndPeriod(uint ms);
        bool _timerRaised;

        // --- network link (read-only information; DualSync never changes any network setting) ---
        volatile bool _linkDirty = true;
        LinkStatus _link = new LinkStatus();
        long _linkStamp;
        readonly NetworkAddressChangedEventHandler _addrChanged;
        readonly NetworkAvailabilityChangedEventHandler _availChanged;

        public Engine()
        {
            _addrChanged = (s, e) => _linkDirty = true;
            _availChanged = (s, e) => _linkDirty = true;
            try
            {
                NetworkChange.NetworkAddressChanged += _addrChanged;
                NetworkChange.NetworkAvailabilityChanged += _availChanged;
            }
            catch { /* polling below still keeps the status fresh */ }
        }

        public LinkStatus GetLink()
        {
            long now = Stopwatch.GetTimestamp();
            if (_linkDirty || Stopwatch.GetElapsedTime(_linkStamp, now).TotalSeconds > 2)
            {
                _linkDirty = false;
                _linkStamp = now;
                try
                {
                    var snap = NetLink.Current();
                    _link = new LinkStatus { Kind = snap.Kind.ToString(), Adapter = snap.Adapter, Address = snap.Address, IcsSuspected = snap.IcsSuspected, IcsAdapter = snap.IcsAdapter, IcsAddress = NetLink.IcsAddress.ToString() };
                }
                catch (Exception ex) { AppLog.Write("could not read network adapters: " + ex.Message); }
            }
            return _link;
        }

        void RaiseTimerResolution()
        {
            // 1 ms timers keep the audio threads regular; released again when the session stops so other programs and battery life are unaffected
            if (_timerRaised) return;
            try { timeBeginPeriod(1); _timerRaised = true; } catch { }
        }

        void ReleaseTimerResolution()
        {
            if (!_timerRaised) return;
            try { timeEndPeriod(1); } catch { }
            _timerRaised = false;
        }

        public bool IsRunning { get { return _running; } }
        public AppMode Mode { get { return _mode; } }

        public void StartHost(AppSettings s, bool testTone)
        {
            lock (_gate)
            {
                StopLocked();
                ChannelMode role = ParseRole(s.HostRole);
                int delay = LinkProfile.Delay(s, GetLink());
                RaiseTimerResolution();
                var host = new HostStreamer(s.Port, Math.Max(2, Math.Min(7, s.PacketMs)) * Protocol.SampleRate / 1000);
                host.SyncDelayMs = delay;
                host.SuggestedClientRole = Complement(role);
                host.ClientConnected += n => AppLog.Write("client connected: " + n);
                host.ClientDisconnected += n => AppLog.Write("client disconnected: " + n);
                try { host.Start(); }
                catch { host.Dispose(); ReleaseTimerResolution(); throw; }
                _host = host;
                _mode = AppMode.Host;
                _toneMode = testTone;
                _lastBytes = 0;
                _lastStamp = Stopwatch.GetTimestamp();
                try
                {
                    string captureId = "";
                    bool local = s.Native || s.HostPlaysLocally;
                    if (local)
                    {
                        if (!s.Native) captureId = ResolveId(s.CaptureDeviceId);
                        string outId = s.Native ? NativeOutput(s.NativeDeviceId) : ResolveId(s.OutputDeviceId);
                        if (captureId == outId)
                            throw new InvalidOperationException("Capture and playback are the same device, which would create a feedback loop.\r\nChoose the virtual cable as the capture device and your real speakers as the playback device in Routing.");
                        var po = new SyncPlayout { DelayMs = delay, Mode = role };
                        ApplyDrift(po, s);
                        po.SetOffset(true, 0);
                        _hostPo = po;
                        host.LocalSink = (in AudioHeader h, ReadOnlySpan<short> pcm) => po.Push(h, pcm);
                        var hp = new AudioPlayer(po, s.DeviceBufferMs, outId) { RequireSelectedDevice = true };
                        _hostPlayer = hp;
                        hp.Log += m => AppLog.Write(m);
                        hp.Start();
                        AppLog.Write("host plays locally on '" + hp.DeviceName + "' as " + role + " (" + hp.LatencyText + ")");
                    }

                    if (s.Native)
                    {
                        var bus = new NativeBus(host, s.SourceMode == "Tab",
                            testTone ? new TestSignalSource(s.TestSignal == "Clicks") : null);
                        _bus = bus;
                        if (bus.Tab != null && !testTone) _bridge = new TabBridge(bus.Tab);
                        bus.Start();
                        AppLog.Write($"Native {s.SourceMode} on UDP {s.Port}, scheduled delay {delay} ms. Windows output unchanged.");
                    }
                    else if (testTone && UseInternalTestGenerator)
                    {
                        _tone = new ToneGenerator(host, 440, 0.25, s.TestSignal == "Clicks");
                        _tone.Start();
                        AppLog.Write("host started on UDP port " + s.Port + " (internal test generator)");
                    }
                    else
                    {
                        var cap = new LoopbackCapture(host, s.CaptureMs, captureId)
                            { RequireSelectedDevice = s.HostPlaysLocally };
                        _capture = cap;
                        cap.Log += m => AppLog.Write(m);
                        cap.Start();
                        if (!s.HostPlaysLocally)
                        {
                            var w = new DefaultDeviceWatcher();
                            w.DefaultRenderDeviceChanged += () => { AppLog.Write("default playback device changed"); cap.RequestRestart(); };
                            _watcher = w;
                        }
                        AppLog.Write("host started on UDP port " + s.Port + ", capturing '" + cap.DeviceName + "' (" + cap.FormatText + "), capture buffer " + cap.CaptureBufferMs + " ms, sync delay " + delay + " ms (" + (LinkProfile.IsCable(s, GetLink()) ? "cable" : "wireless") + " profile)");
                        if (testTone)
                        {
                            // played like any app, on the device that is being captured, so it is streamed (and, in direct mode, heard here) like real audio
                            var tp = new AudioPlayer(new TestSignalSource(s.TestSignal == "Clicks"), 30, captureId) { RequireSelectedDevice = s.HostPlaysLocally };
                            _testPlayer = tp;
                            tp.Log += m => AppLog.Write(m);
                            tp.Start();
                            AppLog.Write("test " + (s.TestSignal == "Clicks" ? "clicks" : "tone") + " playing on '" + tp.DeviceName + "'");
                        }
                    }
                    _running = true;
                    _hostLocal = local;
                    _autoDelay = s.AutoDelay;
                    if (s.AutoDelay)
                    {
                        // cable mode may go down to the true floor; in direct mode the user's calibrated delay is the floor (it may only be raised)
                        _tuner = new DelayTuner(delay, local ? 12 : delay);
                        _tunerTimer = new System.Threading.Timer(_ => TunerTick(host), null, 1000, 1000);
                    }
                }
                catch
                {
                    StopLocked();
                    throw;
                }
            }
        }

        void TunerTick(HostStreamer host)
        {
            try
            {
                lock (_gate)
                {
                    var tuner = _tuner;
                    if (_host != host || tuner == null || _measuring || AudioProblem.Length != 0) return;
                    var reports = host.GetReports();
                    if (_bus != null && (reports.Count == 0 || reports.Any(r => !double.IsFinite(r.HeadroomMs)))) return;
                    var local = _hostPo?.GetStats();
                    double localMs = local?.HeadroomMs ?? double.NaN;
                    double remoteMs = reports.Select(r => r.HeadroomMs).Where(double.IsFinite).DefaultIfEmpty(double.NaN).Min();
                    double worst = double.IsNaN(localMs) ? remoteMs : double.IsNaN(remoteMs) ? localMs : Math.Min(localMs, remoteMs);
                    long bad = reports.Sum(r => (long)r.Late + r.Lost) + (local?.Late ?? 0) + (local?.Lost ?? 0);
                    if (!tuner.Update(worst, bad)) return;
                    host.SyncDelayMs = tuner.DelayMs;
                    if (_hostPo != null) _hostPo.DelayMs = tuner.DelayMs;
                    static string Format(double ms) => double.IsFinite(ms) ? $"{ms:F0} ms" : "n/a";
                    AppLog.Write($"Automatic delay {tuner.DelayMs} ms (host headroom {Format(localMs)}, receiver minimum {Format(remoteMs)}, late + lost {bad})");
                }
            }
            catch (Exception ex) { AppLog.Write("Delay adjustment failed. " + ex.Message); }
        }

        static string NativeOutput(string selected)
        {
            if (!string.IsNullOrEmpty(selected)) return ResolveId(selected);
            var options = AudioDevices.ListRender().Where(x => !AudioDevices.LooksVirtual(x.Name)).ToList();
            var device = options.FirstOrDefault(x => x.IsDefault);
            if (device == null && options.Count == 1) device = options[0];
            if (device == null) throw new InvalidOperationException("Choose the host speakers in Routing → Play on before sharing.");
            return device.Id;
        }

        static string ResolveId(string id)
        {
            using var en = new MMDeviceEnumerator();
            using var device = en.GetDevice(id);
            if (device.DataFlow != DataFlow.Render || device.State != DeviceState.Active)
                throw new InvalidOperationException("Choose two active playback devices in Routing.");
            return device.ID;
        }

        public static ChannelMode ParseRole(string role)
        {
            switch (role)
            {
                case "Left": return ChannelMode.Left;
                case "Right": return ChannelMode.Right;
                case "Mono": return ChannelMode.Mono;
                default: return ChannelMode.Stereo;
            }
        }

        /// <summary>Left pairs with Right; Mono and Stereo pair with themselves.</summary>
        public static ChannelMode Complement(ChannelMode m)
        {
            if (m == ChannelMode.Left) return ChannelMode.Right;
            if (m == ChannelMode.Right) return ChannelMode.Left;
            return m;
        }

        public void StartClient(string hostName, int port, AppSettings s)
        {
            lock (_gate)
            {
                StopLocked();
                RaiseTimerResolution();
                IPacketSink sink;
                IPcmSource source;
                SyncPlayout po = null;
                JitterBuffer jb = null;
                if (s.SyncEnabled)
                {
                    po = new SyncPlayout { DelayMs = LinkProfile.Delay(s, GetLink()) };
                    ApplyDrift(po, s);
                    _clientAuto = s.ClientRole == "Auto";
                    po.Mode = _clientAuto ? ChannelMode.Stereo : ParseRole(s.ClientRole);
                    sink = po; source = po;
                }
                else
                {
                    jb = new JitterBuffer(s.JitterBufferMs);
                    sink = jb; source = jb;
                }
                var rx = new ClientReceiver(hostName, port, sink);
                rx.ConnectionChanged += c => AppLog.Write(c ? "connected to host" : "connection to host lost - will keep trying");
                var player = new AudioPlayer(source, s.DeviceBufferMs, s.OutputDeviceId);
                if (po != null) player.EndpointOpened += id =>
                {
                    po.AdjustMs = 0;
                    rx.Speaker = SpeakerTiming.Id(Environment.MachineName, id);
                };
                player.Volume = s.VolumePercent / 100f;
                player.Log += m => AppLog.Write(m);
                _jb = jb;
                _po = po;
                _rx = rx;
                _player = player;
                _mode = AppMode.Client;
                try
                {
                    rx.Start();
                    player.Start();
                    var w = new DefaultDeviceWatcher();
                    w.DefaultRenderDeviceChanged += () => { AppLog.Write("default playback device changed"); player.RequestRestart(); };
                    _watcher = w;
                    _running = true;
                    AppLog.Write("client started: " + hostName + ":" + port + ", playing on '" + player.DeviceName + "' (" + player.LatencyText + "), " +
                                 (s.SyncEnabled ? "clock-synchronized playout" : "simple buffering, jitter buffer " + s.JitterBufferMs + " ms"));
                }
                catch
                {
                    StopLocked();
                    throw;
                }
            }
        }

        public void Stop()
        {
            lock (_gate) StopLocked();
        }

        void StopLocked()
        {
            bool was = _running;
            _running = false;
            _routeSignature = "";
            _learning.Clear();
            var watcher = _watcher; _watcher = null;
            var capture = _capture; _capture = null;
            var tone = _tone; _tone = null;
            var bus = _bus; _bus = null;
            var bridge = _bridge; _bridge = null;
            var host = _host; _host = null;
            var rx = _rx; _rx = null;
            var player = _player; _player = null;
            var hostPlayer = _hostPlayer; _hostPlayer = null;
            var testPlayer = _testPlayer; _testPlayer = null;
            var tt = _tunerTimer; _tunerTimer = null; _tuner = null;
            try { if (tt != null) tt.Dispose(); } catch { }
            _hostPo = null;
            _po = null;
            _jb = null;
            try { if (watcher != null) watcher.Dispose(); } catch { }
            try { if (capture != null) capture.Dispose(); } catch { }
            try { if (tone != null) tone.Dispose(); } catch { }
            try { bridge?.Dispose(); } catch (Exception ex) { AppLog.Write(ex.Message); }
            try { bus?.Dispose(); } catch (Exception ex) { AppLog.Write(ex.Message); }
            try { if (host != null) host.Dispose(); } catch { }
            try { if (rx != null) rx.Dispose(); } catch { }
            try { if (player != null) player.Dispose(); } catch { }
            try { if (hostPlayer != null) hostPlayer.Dispose(); } catch { }
            try { if (testPlayer != null) testPlayer.Dispose(); } catch { }
            ReleaseTimerResolution();
            if (was) AppLog.Write("stopped");
        }

        public void SetVolume(int percent)
        {
            var p = _player;
            if (p != null) p.Volume = Math.Max(0, Math.Min(200, percent)) / 100f;
        }

        public void SetClientAdjust(int ms)
        {
            var po = _po;
            if (po != null) po.AdjustMs = ms;
        }

        public void SetClientRole(string role)
        {
            _clientAuto = role == "Auto";
            var po = _po;
            if (po != null && !_clientAuto) po.Mode = ParseRole(role);
        }

        public void SetHostRole(string role)
        {
            var h = _host;
            ChannelMode m = ParseRole(role);
            if (h != null) h.SuggestedClientRole = Complement(m);
            var hp = _hostPo;
            if (hp != null) hp.Mode = m;
        }

        public void SetSyncDelay(int ms)
        {
            lock (_gate)
            {
                var h = _host;
                if (h != null) h.SyncDelayMs = ms;
                var hp = _hostPo;
                if (hp != null) hp.DelayMs = ms;
                _tuner?.Reset(ms, _hostLocal ? 12 : ms);
            }
        }

        public List<DeviceItem> GetDevices()
        {
            var list = new List<DeviceItem>();
            try
            {
                foreach (var d in AudioDevices.ListRender())
                    list.Add(new DeviceItem { Id = d.Id, Name = d.Name, IsDefault = d.IsDefault, IsVirtual = AudioDevices.LooksVirtual(d.Name) });
            }
            catch (Exception ex) { AppLog.Write("could not list audio devices: " + ex.Message); }
            return list;
        }

        public void SetJitterBufferMs(int ms)
        {
            var jb = _jb;
            if (jb != null) jb.TargetMs = ms;
        }

        public HostStatus GetHostStatus()
        {
            var h = _host;
            var st = new HostStatus();
            if (h == null) return st;
            st.Running = _running;
            st.TestTone = _toneMode;
            var cap = _capture;
            var bus = _bus;
            st.Native = bus?.Status;
            st.Device = bus != null ? (bus.Tab == null ? "File player" : "Browser tab") : cap != null ? cap.DeviceName : "Test generator";
            st.Format = bus != null ? "Native audio · 48 kHz stereo" : cap != null ? cap.FormatText : "";
            st.CaptureBufferMs = cap != null ? cap.CaptureBufferMs : 0;
            st.Peak = h.TakePeak();
            st.SyncDelayMs = h.SyncDelayMs;
            st.AutoDelay = _autoDelay;
            st.AudioProblem = AudioProblem;
            var hp = _hostPlayer;
            var hpo = _hostPo;
            st.PlaysLocally = hp != null;
            if (hp != null) { st.OutputDevice = hp.DeviceName; st.OutputLatency = hp.LatencyText; }
            if (hpo != null)
            {
                var ls = hpo.GetStats();
                st.LocalLost = ls.Lost; st.LocalLate = ls.Late; st.LocalUnderruns = ls.Underruns;
                st.LocalHeadroomMs = ls.HeadroomMs;
            }
            st.HeadroomMs = h.GetReports().Select(x => x.HeadroomMs).Append(st.LocalHeadroomMs)
                .Where(double.IsFinite).DefaultIfEmpty(double.NaN).Min();
            var tuner = _tuner;
            st.BufferLimited = tuner != null && st.SyncDelayMs >= tuner.CeilingMs && st.HeadroomMs < tuner.LowHeadroomMs;
            st.PacketsSent = h.PacketsSent;
            long bytes = h.BytesSent;
            long now = Stopwatch.GetTimestamp();
            double dt = Stopwatch.GetElapsedTime(_lastStamp, now).TotalSeconds;
            if (dt >= 0.5)
            {
                _kbps = (bytes - _lastBytes) * 8.0 / 1000.0 / dt;
                _lastBytes = bytes;
                _lastStamp = now;
            }
            st.Kbps = _kbps;
            foreach (var c in h.GetClients())
                st.Clients.Add(new ClientRow { Name = c.Name, Endpoint = c.Endpoint, ConnectedSec = c.ConnectedForSec });
            return st;
        }

        public ClientStatus GetClientStatus()
        {
            var rx = _rx;
            var jb = _jb;
            var po = _po;
            var p = _player;
            var st = new ClientStatus();
            if (rx == null || (jb == null && po == null)) return st;
            var rs = rx.GetStats();
            st.Running = _running;
            st.Connected = rs.Connected;
            st.AudioProblem = AudioProblem;
            st.Received = rs.PacketsReceived;
            st.Missing = rs.PacketsMissing;
            st.JitterMs = rs.JitterMs;
            st.Peak = p != null ? p.TakePeak() : 0f;
            st.Device = p != null ? p.DeviceName : "";
            st.OutputLatency = p != null ? p.LatencyText : "";
            st.Error = rx.LastError ?? "";
            if (po != null)
            {
                if (_clientAuto && po.Mode != rx.HostSuggestedRole) po.Mode = rx.HostSuggestedRole;   // follow the host's suggestion
                var ss = po.GetStats();
                st.SyncMode = true;
                st.ClockLocked = rs.ClockValid;
                st.OffsetMs = rs.OffsetUs / 1000.0;
                st.RttMs = rs.RttUs / 1000.0;
                st.Playing = ss.Locked;
                st.SyncErrorMs = ss.ErrorMs;
                st.SpeedPpm = ss.SpeedPpm;
                st.AheadMs = ss.AheadMs;
                st.HeadroomMs = ss.HeadroomMs;
                st.BufferedMs = ss.AheadMs;
                st.Lost = ss.Lost; st.Late = ss.Late; st.Underruns = ss.Underruns; st.Skips = ss.HardResyncs;
                st.HostDelayMs = rx.HostSyncDelayMs;
                st.Role = po.Mode.ToString();
            }
            else
            {
                var js = jb.GetStats();
                st.Playing = js.Playing;
                st.BufferedMs = js.BufferedMs;
                st.Lost = js.Lost; st.Late = js.Late; st.Underruns = js.Underruns; st.Skips = js.OverflowSkips;
            }
            return st;
        }

        public List<string> GetLocalAddresses()
        {
            var res = new List<string>();
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                        if (ua.Address.AddressFamily == AddressFamily.InterNetwork)
                            res.Add(ua.Address + "   (" + ni.Name + ")");
                }
            }
            catch (Exception ex) { AppLog.Write("could not list network addresses: " + ex.Message); }
            try
            {
                foreach (var a in NetLink.ReadAdapters())
                    if (a.IsUp && a.IsWired && !a.IsVirtual && !a.HasGateway && a.IPv6LinkLocal != null)
                        foreach (var v6 in a.IPv6LinkLocal)
                            if (v6.Preferred) res.Add(v6.Address + "   (" + a.Name + ", instant link - the other laptop finds it with Discover)");
            }
            catch { }
            return res;
        }

        public List<KnownHost> DiscoverHosts(int port)
        {
            var list = new List<KnownHost>();
            try
            {
                foreach (var d in HostDiscovery.Scan(port, 1500))
                    list.Add(new KnownHost { Name = d.Name, Address = d.Address.ToString(), Port = d.Port });
            }
            catch (Exception ex) { AppLog.Write("discovery failed: " + ex.Message); }
            return list.OrderBy(h => h.Name).ToList();
        }

        public string BuildDiagnostics(AppSettings settings)
        {
            var sb = new StringBuilder();
            sb.AppendLine("DualSync diagnostics  " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            sb.AppendLine("version: " + typeof(Engine).Assembly.GetName().Version);
            sb.AppendLine("os: " + RuntimeInformation.OSDescription + "   runtime: " + RuntimeInformation.FrameworkDescription);
            sb.AppendLine("sync: clock-synchronized scheduled playout (turn off Clock sync in Settings for simple buffering)");
            sb.AppendLine();
            sb.AppendLine("settings:");
            sb.AppendLine(JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true }));
            sb.AppendLine("local addresses:");
            foreach (var a in GetLocalAddresses()) sb.AppendLine("  " + a);
            sb.AppendLine("network adapters (read-only; DualSync does not change any network setting):");
            try
            {
                sb.Append(NetLink.Describe(NetLink.ReadAdapters()));
                var l = GetLink();
                sb.AppendLine("  link: " + l.Kind + (l.Address.Length > 0 ? " " + l.Address : "") + (l.IcsSuspected ? "   WARNING: " + l.IcsAddress + " (Windows Internet Connection Sharing) on '" + l.IcsAdapter + "'" : ""));
            }
            catch (Exception ex) { sb.AppendLine("  (could not read adapters: " + ex.Message + ")"); }
            sb.AppendLine("playback devices (* = default):");
            try
            {
                using (var en = new MMDeviceEnumerator())
                {
                    string def = "";
                    try { using (var d = en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia)) def = d.ID; } catch { }
                    foreach (var d in en.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
                    {
                        string mix = "";
                        try { mix = d.AudioClient.MixFormat.ToString(); } catch { }
                        sb.AppendLine("  " + (d.ID == def ? "*" : " ") + " " + d.FriendlyName + "   [" + mix + "]");
                        d.Dispose();
                    }
                }
            }
            catch (Exception ex) { sb.AppendLine("  (could not list devices: " + ex.Message + ")"); }
            sb.AppendLine();
            sb.AppendLine("running: " + _running + (_running ? "  mode: " + _mode : ""));
            if (_running && _mode == AppMode.Client)
            {
                var c = GetClientStatus();
                sb.AppendLine("client: connected=" + c.Connected + " playing=" + c.Playing + " buffer=" + c.BufferedMs.ToString("F0") + "ms received=" + c.Received +
                              " missing=" + c.Missing + " lost=" + c.Lost + " late=" + c.Late + " underruns=" + c.Underruns + " skips=" + c.Skips + " jitter=" + c.JitterMs.ToString("F1") + "ms");
            }
            if (_running && _mode == AppMode.Host)
            {
                var h = GetHostStatus();
                sb.AppendLine("host: device=" + h.Device + " format=" + h.Format + " clients=" + h.Clients.Count + " sent=" + h.PacketsSent + " kbit/s=" + h.Kbps.ToString("F0"));
            }
            sb.AppendLine();
            sb.AppendLine("recent log:");
            foreach (var l in AppLog.Recent()) sb.AppendLine("  " + l);
            return sb.ToString();
        }

        public void Dispose()
        {
            try
            {
                NetworkChange.NetworkAddressChanged -= _addrChanged;
                NetworkChange.NetworkAvailabilityChanged -= _availChanged;
            }
            catch { }
            Stop();
        }
    }
}
