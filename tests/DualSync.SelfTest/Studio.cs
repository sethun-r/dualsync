using System.Net;
using DualSync.Core;

static partial class Program
{
    static void TestCalibration()
    {
        H.Section("Acoustic calibration through simulated speaker paths");
        const int rate = AcousticProbe.Rate, frames = AcousticProbe.DurationMs * rate;
        var audio = new short[frames * 2];
        var signal = new AcousticProbe();
        var delay = new ProbeDelay();
        var remote = new short[audio.Length];
        // Seven ms packets deliberately do not divide the artificial 650 ms gap evenly.
        for (int i = 0; i < frames; i += 336)
        {
            int n = Math.Min(336, frames - i);
            var block = audio.AsSpan(i*2, n*2);
            signal.Read(block, n, 0);
            delay.Process(block).CopyTo(remote.AsSpan(i*2));
        }
        H.Check(remote.AsSpan(650 * rate * 2).SequenceEqual(audio.AsSpan(0, (frames - 650*rate)*2)), "network sweep is exactly 650 ms later");
        short[] Capture(int[] gaps, double volume, bool drop = false)
        {
            var mic = new short[frames];
            var rnd = new Random(111);
            for (int i = 0; i < frames; i++)
            {
                int src = i - 420*rate;
                int pair = src < 2000*rate ? 0 : src < 4000*rate ? 1 : src < 6000*rate ? 2 : 3;
                int k = src - gaps[pair]*rate;
                double a = src < 0 ? 0 : audio[2*src];
                double b = k < 0 || (drop && pair == 1) ? 0 : remote[2*k];
                double reflection = src >= rate*13 ? audio[2*(src-rate*13)] * 0.25 : 0;
                mic[i] = (short)(a + reflection - volume*b + rnd.Next(-120,121));
            }
            return mic;
        }
        foreach (int ms in new[] { -215, -1, 0, 1, 73, 305 })
        {
            var m = AcousticProbe.Measure(Capture(Enumerable.Repeat(ms, 4).ToArray(), 0.29, ms == 73));
            H.Check(Math.Abs(m.GapMs - ms) < 0.4 && m.Pairs == (ms == 73 ? 3 : 4), $"detect {ms:+0;-0;0} ms with noise, echo and inverted polarity ({m.Pairs} pairs)");
        }
        foreach (var bad in new[] { new short[frames], Capture(new int[4], 0), Capture(new[] { 15, 36, -59, -44 }, 1) })
        {
            bool rejected = false;
            try { AcousticProbe.Measure(bad); } catch (InvalidOperationException) { rejected = true; }
            H.Check(rejected, "reject absent or unstable second speaker");
        }
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        bool stopped = false;
        try { AcousticProbe.Measure(new short[frames], cancel.Token); } catch (OperationCanceledException) { stopped = true; }
        H.Check(stopped, "cancellation interrupts analysis");
    }

    static void TestSpeakers()
    {
        H.Section("Output profiles, drift and peer reports");
        ulong a = SpeakerTiming.Id("A", "speakers"), b = SpeakerTiming.Id("B", "speakers");
        string key = SpeakerTiming.PairKey(a, b, true, false);
        H.Check(a != b && key != SpeakerTiming.PairKey(b,a,true,false) &&
            key != SpeakerTiming.PairKey(a,b,false,false) && key != SpeakerTiming.PairKey(a,b,true,true)
            && a != SpeakerTiming.Id("A","USB"), "host, output, playback mode and network profile are isolated");
        H.Check(SpeakerTiming.Correct(-5, 30, true, 12, 100) == -35 && SpeakerTiming.Correct(0, -65, false, 5, 40) == 65, "correction direction is relative to current trim");
        H.Check(SpeakerTiming.Correct(0, 70, false, 35, 100) == -25 && SpeakerTiming.Correct(0, 70, false, double.NaN, 100) == 0, "direct mode reserves ten ms of headroom");
        H.Check(SpeakerTiming.Correct(-290, 40, true, 80, 100) == -300, "correction saturates at trim range");
        H.Check(SpeakerTiming.Rate(DriftMode.Adaptive, 0.04, 0, 4000) == 1 &&
            SpeakerTiming.Rate(DriftMode.Adaptive, 1, 1.5, 4000) > SpeakerTiming.Rate(DriftMode.Adaptive, 1, 0, 4000) &&
            SpeakerTiming.Rate(DriftMode.Responsive, 1, 0, 4000) < SpeakerTiming.Rate(DriftMode.Gentle, 1, 0, 4000),
            "drift deadband, noise response and selectable gains");
        H.Check(SpeakerTiming.Rate(DriftMode.Responsive, -20, 0, 500) == 1.0005, "drift cap enforced");
        var wire = new byte[96];
        int len = Protocol.WriteHello(wire, 17, new string('w', 45), 33, 3, 1);
        var value = new PeerTelemetry(b, true, 5.22, 1.11, -0.123, -715, 3, 105, 1);
        int end = value.Append(wire, len);
        H.Check(PeerTelemetry.Read(wire.AsSpan(0,end)) == value && Protocol.TryParseHelloReport(wire, out short hr, out _, out _) && hr == 33, "telemetry round-trip alongside legacy headroom");
        H.Check(Enumerable.Range(0,end).All(k => PeerTelemetry.Read(wire.AsSpan(0,k)) == null), "legacy and truncated telemetry ignored");
        int port = FreePort();
        using var host = new HostStreamer(port) { SyncDelayMs = 90 };
        var trims = new Dictionary<ulong,double> { [a] = -40, [b] = 15 };
        double extra = SpeakerTiming.Cushion(trims.Values, true);
        host.SetSpeakerOffsets(extra, trims);
        H.Check(extra == 40 && host.TargetFor(a) == 90 && host.TargetFor(b) == 145 && host.TargetFor(0) == 130, "delayed host adds the same cushion to every output");
        host.Start();
        using var guest = new ClientReceiver(IPAddress.Loopback.ToString(), port, new SyncPlayout()) { Speaker = b };
        guest.Start();
        H.Check(SpinWait.SpinUntil(() => guest.HostSyncDelayMs == 145 && host.GetClients().FirstOrDefault()?.Telemetry?.Speaker == b, 2300), "real UDP Hello selects the speaker's target");
        guest.Speaker = a;
        H.Check(SpinWait.SpinUntil(() => guest.HostSyncDelayMs == 90, 2600), "live speaker switch changes the target");
    }
}
