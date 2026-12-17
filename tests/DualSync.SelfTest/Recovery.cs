using System.Runtime.InteropServices;
using DualSync.Audio;
using DualSync.Core;

static partial class Program
{
    static void TestBufferRecovery()
    {
        H.Section("Buffer and capture recovery");
        var tuner = new DelayTuner(100);
        tuner.Update(-28, 1);
        for (int i = 1; i <= 6; i++) tuner.Update(-28, 1 + i);
        H.Check(tuner.DelayMs == 108, $"one low reading with rising late counts only adds one step during cooldown ({tuner.DelayMs} ms)");
        for (int i = 0; i < 110; i++) tuner.Update(-53, 10 + i);
        H.Check(tuner.DelayMs == 164, $"repeated negative headroom stays within 64 ms of the selected 100 ms ({tuner.DelayMs} ms)");
        for (int i = 0; i < 120; i++) tuner.Update(80, 120);
        H.Check(tuner.DelayMs < 164, "the buffer can shrink again after a sustained problem");
        tuner.Reset(140, 12);
        for (int i = 0; i < 180; i++) tuner.Update(-18, i);
        H.Check(tuner.DelayMs == 204, "a manual change resets the automatic ceiling");
        var roomy = new DelayTuner(100);
        var unknown = new DelayTuner(100);
        for (int i = 0; i < 60; i++)
        {
            roomy.Update(70, i);
            unknown.Update(double.NaN, i);
        }
        H.Check(roomy.DelayMs == 100 && unknown.DelayMs == 100, "loss alone cannot inflate a healthy or unmeasured buffer");
        var large = new DelayTuner(650, 650);
        large.Update(-40, 0);
        H.Check(large.DelayMs == 650, "a high manual delay is never cut back to the automatic maximum on starvation");

        // No sockets or sleeps. Drop a 10 ms capture block once every 3 s while
        // continuing to render. Repeated capture gaps used to age every packet.
        long now = 0, endUs = 0;
        using var host = new HostStreamer(captureClock: () => now);
        var player = new SyncPlayout { DelayMs = 100 };
        player.SetOffset(true, 0);
        host.LocalSink = (in AudioHeader h, ReadOnlySpan<short> audio) =>
        {
            endUs = h.HostTimeUs + h.Frames * 1_000_000L / Protocol.SampleRate;
            player.Push(h, audio);
        };
        var block = new short[480 * 2];
        var output = new short[block.Length];
        var auto = new DelayTuner(100);
        for (int i = 1; i <= 12_000; i++)
        {
            now += 10_000;
            if (i % 300 != 0) host.PushPcm(block);
            player.Read(output, 480, now + 22_000);
            if (i % 100 == 0)
            {
                var s = player.GetStats();
                if (auto.Update(s.HeadroomMs, s.Late + s.Lost)) player.DelayMs = auto.DelayMs;
            }
        }
        var result = player.GetStats();
        H.Check(now - endUs < 30_000 && auto.DelayMs <= 100 && result.Underruns == 0,
            $"120 s with repeated capture gaps ends with {(now - endUs) / 1000} ms timestamp age, {auto.DelayMs} ms delay, {result.Underruns} underruns");

        // A late callback followed by queued samples is normal scheduling jitter.
        host.ResetTimeline();
        uint stream = host.StreamId;
        for (int i = 0; i < 100; i++) { now += 10_000; host.PushPcm(block); }
        now += 100_000;
        for (int i = 0; i < 10; i++) host.PushPcm(block);
        H.Check(host.StreamId == stream && Math.Abs(now - endUs) < 100, "a burst that catches up keeps the original timeline");
        now += 350_000;
        for (int i = 0; i < 150; i++)
        {
            now += 10_000;
            host.PushPcm(block);
            player.Read(output, 480, now + 22_000);
        }
        H.Check(host.StreamId != stream && Math.Abs(now - endUs) < 1000 && player.GetStats().AheadMs > 30,
            "a real gap starts a fresh stream and restores playable data without a manual restart");

        // A stale low-water mark should expire in seconds of audio, regardless
        // of whether a driver asks for 10 or 40 ms at a time.
        foreach (int ms in new[] { 10, 40 })
        {
            host.ResetTimeline();
            player.DelayMs = 120;
            var samples = new short[ms * 48 * 2];
            now += ms * 1000;
            host.PushPcm(samples);
            player.Read(samples, ms * 48, now + 22_000);
            for (int elapsed = ms; elapsed < 6000; elapsed += ms)
            {
                now += ms * 1000;
                if (elapsed is < 200 or >= 360) host.PushPcm(samples);
                if (elapsed == 360)
                    for (int j = 0; j < 160 / ms; j++) host.PushPcm(samples);
                player.Read(samples, ms * 48, now + 22_000);
                if (elapsed == 320) H.Check(player.GetStats().HeadroomMs < 0, $"a {ms} ms callback detects the simulated stall");
            }
            H.Check(player.GetStats().HeadroomMs > 45, $"headroom recovers within six seconds at {ms} ms per callback");
        }
        player.Reset();
        H.Check(!player.GetStats().Locked && double.IsNaN(player.GetStats().HeadroomMs),
            "playback interruption clears stale timing and headroom");
    }

    static void TestEndpointRecovery()
    {
        H.Section("Simulated Windows device interruption");
        string lost = EndpointRecovery.Explain("Playback", "Speakers", new COMException("lost", unchecked((int)0x88890004)));
        string busy = EndpointRecovery.Explain("Capture", "Cable", new InvalidOperationException("open",
            new COMException("busy", unchecked((int)0x8889000A))));
        H.Check(lost.Contains("Speakers") && lost.Contains("0x88890004") && lost.Contains("Reconnect"),
            "invalidation identifies the affected playback endpoint");
        H.Check(busy.Contains("Cable") && busy.Contains("0x8889000A") && busy.Contains("exclusive"),
            "a nested busy-device error names the endpoint and explains exclusive control");
        var waits = new List<int>();
        var resumed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int tries = 0, warnings = 0;
        using var retry = new EndpointRecovery(
            () => ++tries < 5 ? throw new InvalidOperationException(busy) : "resumed",
            msg =>
            {
                if (msg.Contains("0x8889000A")) Interlocked.Increment(ref warnings);
                if (msg == "resumed") resumed.TrySetResult(true);
            },
            ms => { waits.Add(ms); return Task.CompletedTask; });
        retry.Request(lost);
        bool ok = resumed.Task.Wait(TimeSpan.FromSeconds(5));
        H.Check(ok && waits.SequenceEqual(new[] { 700, 2000, 4000, 8000, 8000 }) && warnings == 1 && retry.Problem == null,
            "busy devices back off, log once and clear the warning when playback resumes");
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int opens = 0;
        EndpointRecovery? rapid = null;
        using (rapid = new EndpointRecovery(() =>
        {
            if (++opens == 1) rapid!.Request(lost);
            return "ready";
        }, msg => { if (msg == "ready") done.TrySetResult(true); }, _ => Task.CompletedTask))
        {
            rapid.Request();
            H.Check(done.Task.Wait(TimeSpan.FromSeconds(5)) && opens == 2 && rapid.Problem == null,
                "an immediate second device interruption during reopen is handled");
        }
    }
}
