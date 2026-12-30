using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DualSync.Audio;
using DualSync.Core;

namespace DualSync.Gui;

public sealed record SpeakerRoute(string Key, string Label, double TrimMs, double TargetMs, double HeadroomMs,
    PeerTelemetry Peer = null, uint Late = 0, uint Lost = 0);
public sealed record TestOutcome(double GapMs, int Pairs, double SpreadMs, double Before, double TrimMs, bool Limited);

public sealed partial class Engine
{
    volatile bool _measuring;
    string _routeSignature = "";
    public double HostCushion => _hostPo?.AdjustMs ?? 0;
    static void ApplyDrift(SyncPlayout po, AppSettings s)
    {
        if (po == null) return;
        po.Response = Enum.Parse<DriftMode>(s.Drift);
        po.LimitPpm = s.DriftLimit;
    }

    // Called on the window thread, including while minimized. The network and
    // audio callbacks never read or mutate the settings collection.
    public List<SpeakerRoute> Routes(AppSettings s)
    {
        var routes = new List<SpeakerRoute>();
        if (!_running) return routes;
        ApplyDrift(_hostPo ?? _po, s);
        if (_mode == AppMode.Client)
        {
            var rx = _rx;
            var po = _po;
            if (po == null || rx == null || rx.Speaker == 0) return routes;
            string key = SpeakerTiming.ClientKey(rx.Speaker);
            string name = _player?.DeviceName ?? "This speaker";
            if (s.ClientAdjustMs != 0)
            {
                // Migrate the 1.x global offset only to the first physical speaker.
                if (!s.Profiles.Any(p => p.Key == key))
                    s.Profiles.Add(new(key, name, s.ClientAdjustMs, DateTime.UtcNow));
                s.ClientAdjustMs = 0;
                SettingsStore.Save(s);
            }
            double trim = s.Profiles.FirstOrDefault(p => p.Key == key)?.TrimMs ?? 0;
            po.AdjustMs = Math.Max(10 - po.DelayMs, trim);
            routes.Add(new(key, name, trim, Math.Round(po.DelayMs + po.AdjustMs, 1), po.GetStats().HeadroomMs));
            return routes;
        }

        var host = _host;
        var local = _hostPlayer;
        if (host == null || (_capture == null && _bus == null)) return routes;
        bool cable = LinkProfile.IsCable(s, GetLink());
        string output = local?.EndpointId ?? _capture.EndpointId;
        ulong reference = SpeakerTiming.Id(Environment.MachineName, output);
        var trims = new Dictionary<ulong, double>();
        foreach (var client in host.GetClients())
        {
            var peer = client.Telemetry;
            if (peer == null || reference == 0) continue;
            string key = SpeakerTiming.PairKey(reference, peer.Speaker, _hostLocal, cable);
            if (_bus != null) key = key.Replace("-buffered-", "-native-");
            string label = (local?.DeviceName ?? _capture.DeviceName) + "  /  " + client.Name + " · " + peer.Speaker.ToString("X16")[^4..];
            double trim = s.Profiles.FirstOrDefault(p => p.Key == key)?.TrimMs ?? 0;
            trims[peer.Speaker] = trim;
            routes.Add(new(key, label, trim, 0, client.HeadroomMs, peer, client.Late, client.Lost));
        }
        string signature = string.Join(",", routes.Select(r => r.Key + "/" + r.TrimMs));
        if (_routeSignature != signature)
        {
            double extra = SpeakerTiming.Cushion(trims.Values, _hostLocal);
            if (_hostPo != null) _hostPo.AdjustMs = extra;
            host.SetSpeakerOffsets(extra, trims);
            _routeSignature = signature;
        }
        return routes.Select(r => r with { TargetMs = host.TargetFor(r.Peer.Speaker) }).ToList();
    }

    readonly BufferLearning _learning = new();

    // Called on the settings-owning UI thread once a second, including in tray mode.
    internal bool Learn(AppSettings s, List<SpeakerRoute> routes, LinkStatus link)
    {
        if (!s.RememberBuffer || !s.AutoDelay || !s.Native || _toneMode) return false;
        if (_measuring || _bus == null || routes.Count != 1 || _host?.ClientCount != 1 || AudioProblem.Length != 0)
        {
            _learning.Clear();
            return false;
        }
        var route = routes[0];
        var source = _bus.Status;
        int selected = LinkProfile.Delay(s, link);
        var profile = s.Profiles.Find(p => p.Key == route.Key);
        int delay;
        lock (_gate)
        {
            if (_tuner == null || _hostPo == null || _host == null) return false;
            var local = _hostPo.GetStats();
            double spare = Math.Min(local.HeadroomMs, route.HeadroomMs);
            long loss = local.Late + local.Lost + local.Underruns + route.Late + route.Lost +
                route.Peer.Underruns + source.Dropouts;
            bool settled = route.Peer.Locked && route.Peer.TargetMs == route.TargetMs &&
                Math.Abs(route.Peer.ErrorMs) < 1 && Math.Abs(local.ErrorMs) < 1;
            delay = _tuner.DelayMs;
            var decision = _learning.Observe(route.Key, selected, delay, spare, loss,
                source.Playing || source.TabActive, settled);
            if (decision.Restore && profile?.SelectedMs == selected && profile.LearnedMs is int learned &&
                _tuner.Restore(learned, spare))
            {
                _host.SyncDelayMs = learned;
                _hostPo.DelayMs = learned;
                AppLog.Write($"Restored stable buffer of {learned} ms for this speaker pair.");
            }
            if (!decision.Save || (profile?.LearnedMs == delay && profile.SelectedMs == selected)) return false;
        }
        profile ??= new SpeakerProfile(route.Key, route.Label, route.TrimMs, DateTime.UtcNow);
        s.Profiles.RemoveAll(p => p.Key == route.Key);
        s.Profiles.Add(profile with { LearnedMs = delay, SelectedMs = selected, UpdatedUtc = DateTime.UtcNow });
        SettingsStore.Save(s);
        AppLog.Write($"Saved stable buffer of {delay} ms for this speaker pair.");
        return true;
    }

    public string TestBlocker(List<SpeakerRoute> routes)
    {
        if (!_running || _mode != AppMode.Host || (_capture == null && _bus == null)) return "Start sharing on the host to measure both speakers.";
        if (AudioProblem.Length != 0) return "Wait for audio to recover before calibrating.";
        if (_bus?.Status.Playing == true) return "Pause the file before measuring the speaker gap.";
        if (_toneMode) return "Stop sharing, turn the test signal off and start sharing again.";
        if (_host.ClientCount != 1) return "Connect exactly one receiver for this test.";
        if (routes.Count != 1) return "Use the same DualSync version on both PCs with clock sync on. Wait for a speaker report.";
        var r = routes[0];
        if (!r.Peer.Locked || r.Peer.TargetMs != r.TargetMs || !double.IsFinite(r.HeadroomMs) ||
            Math.Abs(r.Peer.ErrorMs) > 0.8 || (_hostPo != null && Math.Abs(_hostPo.GetStats().ErrorMs) > 0.8))
            return "Wait for clock lock and the last timing change to settle.";
        if (r.HeadroomMs < 3) return "Increase the sync delay and wait for the buffer to fill.";
        return "";
    }

    public async Task<TestOutcome> MeasureRoom(AppSettings s, CancellationToken token)
    {
        var routes = Routes(s);
        string reason = TestBlocker(routes);
        if (reason != "" || _measuring) throw new InvalidOperationException(reason);
        var host = _host;
        var before = routes.Single();
        int delay = host.SyncDelayMs;
        uint stream = host.StreamId;
        var native = _bus;
        var render = _capture?.EndpointId;
        var mic = s.MicrophoneId;
        _measuring = true;
        try
        {
            host.SetProbeDelay(true);
            var result = await Task.Run(() => RoomMeasurement.RunAsync(mic, render, token, native), token);
            token.ThrowIfCancellationRequested();
            var after = Routes(s);
            if (_host != host || stream != host.StreamId || delay != host.SyncDelayMs ||
                TestBlocker(after) != "" || before.Key != after[0].Key || before.TrimMs != after[0].TrimMs ||
                before.Peer.TrimMs != after[0].Peer.TrimMs || before.Peer.Underruns != after[0].Peer.Underruns ||
                before.Late != after[0].Late || before.Lost != after[0].Lost)
                throw new InvalidOperationException("The audio path changed or dropped packets. Try again when the connection is steady.");
            double trim = SpeakerTiming.Correct(before.TrimMs, result.GapMs, _hostLocal,
                Math.Min(before.HeadroomMs, after[0].HeadroomMs), delay);
            bool limited = Math.Abs(trim - before.TrimMs + result.GapMs) > 0.051;
            s.Profiles.RemoveAll(x => x.Key == before.Key);
            s.Profiles.Add(new(before.Key, before.Label, trim, DateTime.UtcNow, result.GapMs, result.Pairs, before.TrimMs));
            SettingsStore.Save(s);
            Routes(s);
            AppLog.Write($"Microphone test: receiver gap {result.GapMs:F1} ms, {result.Pairs} pairs, trim {trim} ms.");
            return new(result.GapMs, result.Pairs, result.SpreadMs, before.TrimMs, trim, limited);
        }
        finally
        {
            host.SetProbeDelay(false);
            _measuring = false;
        }
    }
}
