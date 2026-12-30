using System.Net;
using DualSync.Core;

static partial class Program
{
    sealed class FixtureTrack(long length) : IAudioTrack
    {
        public string Name => "test.wav";
        public long Position { get; private set; }
        public long Length => length;
        public bool Disposed, Broken;
        public void Seek(long frame) => Position = frame;
        public void Dispose() => Disposed = true;
        public int Read(Span<short> output)
        {
            if (Broken) throw new IOException();
            int n = (int)Math.Min(Length - Position, output.Length / 2);
            for (int i = 0; i < n; i++)
            {
                output[i * 2] = (short)(Position % 8192 + 1);
                output[i * 2 + 1] = (short)-output[i * 2];
                Position++;
            }
            return n;
        }
    }

    sealed class CaptureSink : IPacketSink
    {
        public volatile short[]? First;
        public volatile bool Silence;
        public void Push(in AudioHeader header, ReadOnlySpan<short> pcm)
        {
            if (pcm[0] == 0) Silence = true;
            else First ??= pcm.ToArray();
        }
    }

    static void TestNative()
    {
        H.Section("Native playout and fractional speaker timing");
        var history = new BufferLearning();
        H.Check(history.Observe("pair", 100, 100, 70, 0, false, true).Restore &&
            !history.Observe("pair", 100, 100, 70, 0, false, true).Restore, "only one restore attempt during pre-roll");
        bool saved = false;
        for (int i = 0; i < 30; i++) saved |= history.Observe("pair", 100, 50, 14, 0, true, true).Save;
        for (int i = 0; i < 30; i++) saved |= history.Observe("pair", 100, 50, 14, 1, true, true).Save;
        H.Check(!saved && history.Observe("pair", 100, 50, 14, 1, true, true).Save,
            "learning requires a fresh 30 seconds after packet loss");
        H.Check(!history.Observe("new", 100, 50, 15, 0, true, true).Restore &&
            !history.Observe("new", 100, 50, 15, 0, false, true).Restore, "no mid-playback or pause-time restore");
        var adaptive = new DelayTuner(100);
        H.Check(!adaptive.Restore(50, 40) && !adaptive.Restore(190, 140) && adaptive.Restore(50, 70) &&
            adaptive.DelayMs == 50 && adaptive.CeilingMs == 164, "learned delay respects live headroom and the original ceiling");
        int port = FreePort();
        using var host = new HostStreamer(port) { SyncDelayMs = 60 };
        using var bus = new NativeBus(host, false);
        var track = new FixtureTrack(48000);
        var block = new short[480];
        bus.Load(track);
        bus.Fill(block);
        H.Check(!bus.Status.Playing && track.Position == 0 && block.All(x => x == 0), "a selected track starts paused");
        bus.SetPlaying(true);
        bus.Fill(block);
        H.Check(block[0] == 1 && block[479] == -240 && bus.Status.Position == .005, "stereo frame cursor advances by 5 ms");
        bus.SetPlaying(false);
        bus.Fill(block);
        H.Check(track.Position == 240 && block.All(x => x == 0), "pause emits silence without consuming samples");
        bus.Probe(true);
        bool probe = false;
        for (int i = 0; i < 110; i++) { bus.Fill(block); probe |= block.Any(x => x != 0); }
        bus.Probe(false);
        H.Check(probe && track.Position == 240, "microphone sweep uses the same audio path without advancing the file");
        bus.Seek(47900 / 48000d);
        bus.SetPlaying(true);
        bus.Fill(block);
        H.Check(!bus.Status.Playing && block[198] != 0 && block.Skip(200).All(x => x == 0), "end of file pads the last partial block");
        bus.SetPlaying(true);
        bus.Fill(block);
        H.Check(track.Position == 240, "play after end restarts the track");
        track.Broken = true;
        bus.Fill(block);
        H.Check(!bus.Status.Playing && bus.Status.Error != null && block.All(x => x == 0), "decoder errors silence both speakers");
        bus.Load(new FixtureTrack(48000 * 5));
        H.Check(track.Disposed && bus.Status.Error == null, "file replacement releases the previous decoder");

        using var browser = new NativeBus(host, true);
        var q = browser.Tab!;
        var samples = Enumerable.Repeat((short)101, 2048).ToArray();
        q.Reset(true);
        q.Push(samples); browser.Fill(block);
        H.Check(block.All(x => x == 0), "tab queue waits for initial buffer");
        q.Push(samples); browser.Fill(block);
        H.Check(block.All(x => x == 101), "tab frames reach the native bus");
        for (int i = 0; i < 12; i++) browser.Fill(block);
        H.Check(q.Status.Dropouts == 1 && block.All(x => x == 0), "starvation plays silence while the tab refills");
        for (int i = 0; i < 100; i++) q.Push(samples);
        H.Check(q.Status.Buffered <= 120 && q.Status.Dropouts > 1, "a stalled tab cannot build an unbounded backlog");
        q.Reset(false); q.Push(samples); q.Push(samples); browser.Fill(block);
        H.Check(q.Status == (false,0,0) && block.All(x => x == 0), "disconnection discards buffered and stale tab audio");

        var p = new PeerTelemetry(1, true, 2, .2, .1, 4, -.1, 60.8, 2);
        var wire = new byte[128];
        int len = p.Append(wire, Protocol.WriteHello(wire, 1, "test", 20, 0, 0));
        H.Check(PeerTelemetry.Read(wire.AsSpan(0,len)) == p, "fractional targets and negative trims survive the telemetry round trip");
        wire[len - 25] = 0xff;
        H.Check(PeerTelemetry.Read(wire.AsSpan(0,len)) == null, "invalid fractional feedback is ignored");
        var offsets = new Dictionary<ulong,double> { [1] = -.1, [2] = .7 };
        double cushion = SpeakerTiming.Cushion(offsets.Values, true);
        host.SetSpeakerOffsets(cushion, offsets);
        H.Check(cushion == .1 && host.TargetFor(1) == 60 && host.TargetFor(2) == 60.8 &&
            SpeakerTiming.Correct(1, .7, true, 20, 60) == .3, "tenths survive calibration and a shared host cushion");
        var local = new CaptureSink();
        host.LocalSink = local.Push;
        host.Start();
        using var receiver = new ClientReceiver(IPAddress.Loopback.ToString(), port, new SyncPlayout()) { Speaker = 2 };
        receiver.Start();
        H.Check(SpinWait.SpinUntil(() => receiver.HostSyncDelayMs == 60.8, 3000), "UDP receiver gets the fractional playout deadline");
        var remote = new CaptureSink();
        using var other = new ClientReceiver(IPAddress.Loopback.ToString(), port, remote);
        other.Start();
        bus.Start();
        H.Check(SpinWait.SpinUntil(() => local.Silence && remote.Silence, 3500), "native pre-roll reaches both host and UDP listener");
        bus.SetPlaying(true);
        H.Check(SpinWait.SpinUntil(() => local.First != null && remote.First != null, 2000) &&
            local.First!.SequenceEqual(remote.First!), "host and network receive identical first stereo samples");
    }
}
