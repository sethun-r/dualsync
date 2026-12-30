using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using DualSync.Core;

// Self-test for the transport layer. No audio hardware needed; runs on Windows, Linux or macOS:
//   dotnet run --project tests/DualSync.SelfTest -c Release
// Exit code 0 = every check passed.

static class H
{
    public static int Checks, Failures;
    public static void Check(bool ok, string what)
    {
        Checks++;
        if (!ok) Failures++;
        Console.WriteLine($"  {(ok ? "ok  " : "FAIL")}  {what}");
    }
    public static void Section(string s) => Console.WriteLine($"\n== {s}");
    public static void Info(string s) => Console.WriteLine($"        {s}");
}

static partial class Program
{
    const int PF = Protocol.DefaultPacketFrames; // 240

    // On Windows, Thread.Sleep(1) would otherwise sleep ~15 ms; ask for 1 ms timers like the real app does.
    [System.Runtime.InteropServices.DllImport("winmm.dll")] static extern uint timeBeginPeriod(uint ms);

    static bool skipAdapters;
    static int Main(string[] args)
    {
        skipAdapters = args.Contains("--skip-adapter-enumeration");
        if (skipAdapters) H.Info("Skipping two live adapter enumeration checks in a restricted environment.");
        TestCalibration();
        TestSpeakers();
        TestNative();
        TestDelayTuner();
        TestBufferRecovery();
        TestEndpointRecovery();
        if (args.Contains("--timing-only")) return H.Failures;
        try { timeBeginPeriod(1); } catch { }
        var sw = Stopwatch.StartNew();
        TestProtocol();
        TestConverter();
        TestJitterBuffer();
        TestEndToEnd();
        TestLossyNetwork();
        TestReconnect();
        TestClientTimeout();
        TestDiscovery();
        TestClockSync();
        TestSyncPlayout();
        TestChannelModes();
        TestSignalSource();
        TestNetHelpers();
        TestNetLink();
        TestIPv6();
        TestNetworkSafety();
        TestSyncEndToEnd();
        Console.WriteLine($"\n{H.Checks - H.Failures}/{H.Checks} checks passed in {sw.Elapsed.TotalSeconds:F1}s");
        return H.Failures == 0 ? 0 : 1;
    }

    // ------------------------------------------------------------------------------------------------------------

    static void TestProtocol()
    {
        H.Section("Protocol");
        var pcm = new short[PF * 2];
        for (int i = 0; i < pcm.Length; i++) pcm[i] = (short)(i * 7 - 1000);
        var buf = new byte[1500];
        var hdr = new AudioHeader(0xAABBCCDD, 123456, 987654321UL, 5_000_000_123L, PF, 2, 0);
        int len = Protocol.WriteAudio(buf, hdr, pcm);
        H.Check(len == 32 + PF * 4 && len <= 1472, $"audio packet is {len} bytes (fits one Ethernet frame)");
        bool ok = Protocol.TryParseAudio(buf.AsSpan(0, len), out var h2, out var payload);
        H.Check(ok && h2 == hdr, "audio header round-trips");
        var back = new short[PF * 2];
        Protocol.ReadPcm(payload, back);
        H.Check(back.AsSpan().SequenceEqual(pcm), "audio payload round-trips bit-exactly");
        H.Check(!Protocol.TryParseAudio(buf.AsSpan(0, len - 1), out _, out _), "truncated audio packet rejected");
        var bad = buf.AsSpan(0, len).ToArray(); bad[0] ^= 0xFF;
        H.Check(!Protocol.TryParseAudio(bad, out _, out _), "wrong magic rejected");
        H.Check(!Protocol.TryParseAudio(new byte[] { 1, 2, 3 }, out _, out _), "garbage rejected");

        int hl = Protocol.WriteHello(buf, 42, "Laptop-2 ünï");
        H.Check(Protocol.TryParseHello(buf.AsSpan(0, hl), out var id, out var name) && id == 42 && name == "Laptop-2 ünï", "hello round-trips (UTF-8 name)");
        var info = new HelloAckInfo(7, 48000, 2, 16, PF, 99);
        int al = Protocol.WriteHelloAck(buf, info);
        H.Check(Protocol.TryParseHelloAck(buf.AsSpan(0, al), out var info2) && info2 == info, "hello-ack round-trips");
        int hl2 = Protocol.WriteHello(buf, 7, "L2", 37, 5, 9);
        H.Check(Protocol.TryParseHello(buf.AsSpan(0, hl2), out var hid, out var hname) && hid == 7 && hname == "L2" &&
                Protocol.TryParseHelloReport(buf.AsSpan(0, hl2), out var hh, out var hlate, out var hlost) && hh == 37 && hlate == 5 && hlost == 9, "hello carries the client's headroom and late/lost counts");
        int dl = Protocol.WriteDiscover(buf, 777);
        H.Check(Protocol.TryParseDiscover(buf.AsSpan(0, dl), out var nonce) && nonce == 777, "discover round-trips");
        var ackIn = new HelloAckInfo(5, 48000, 2, 16, PF, 77, 150, (byte)ChannelMode.Right);
        int al2 = Protocol.WriteHelloAck(buf, ackIn);
        H.Check(al2 == 28 && Protocol.TryParseHelloAck(buf.AsSpan(0, al2), out var ackOut) && ackOut == ackIn, "hello-ack carries sync delay and suggested channel role");
        int pgl = Protocol.WritePing(buf, 9, 123456789L);
        int pol = Protocol.WritePong(buf, 9, 123456789L, 222L, 333L);
        H.Check(pgl == 16 && pol == 32 && Protocol.TryParsePong(buf.AsSpan(0, pol), out var pq, out var q1, out var q2, out var q3) && pq == 9 && q1 == 123456789L && q2 == 222L && q3 == 333L, "ping / pong round-trip");
        int ol = Protocol.WriteOffer(buf, 47800, 99, "Büro-PC");
        H.Check(Protocol.TryParseOffer(buf.AsSpan(0, ol), out var op, out var osid, out var oname) && op == 47800 && osid == 99 && oname == "Büro-PC", "offer round-trips");
    }

    // ------------------------------------------------------------------------------------------------------------

    static void TestConverter()
    {
        H.Section("Format conversion");
        // float32 stereo 48k -> exact int16
        var floats = new float[] { 0f, 0f, 0.5f, -0.5f, 1f, -1f, 2f, -2f, float.NaN, 0.25f };
        var bytes = new byte[floats.Length * 4];
        Buffer.BlockCopy(floats, 0, bytes, 0, bytes.Length);
        var c = new PcmConverter(48000, 2, SampleKind.Float32);
        var o = c.Convert(bytes).ToArray();
        H.Check(o.Length == 10 && o[2] == 16384 && o[3] == -16384 && o[4] == 32767 && o[5] == -32767, "float32 48k stereo -> int16");
        H.Check(o[6] == 32767 && o[7] == -32767 && o[8] == 0, "out-of-range floats clip, NaN becomes 0");

        // mono -> stereo
        var mono = new short[] { 1000, -2000, 3000 };
        var mb = new byte[6]; Buffer.BlockCopy(mono, 0, mb, 0, 6);
        var o2 = new PcmConverter(48000, 1, SampleKind.Int16).Convert(mb).ToArray();
        H.Check(o2.Length == 6 && o2[0] == o2[1] && o2[2] == o2[3] && Math.Abs(o2[2] - (-2000)) <= 1, "mono duplicated to both channels");

        // 24-bit sign handling: -0.5 = 0xC00000
        var b24 = new byte[] { 0x00, 0x00, 0xC0, 0x00, 0x00, 0x40 }; // L=-0.5, R=+0.5 (one stereo frame)
        var o3 = new PcmConverter(48000, 2, SampleKind.Int24).Convert(b24).ToArray();
        H.Check(Math.Abs(o3[0] + 16384) <= 1 && Math.Abs(o3[1] - 16384) <= 1, "24-bit PCM decoded with correct sign");

        // 6-channel input: first two channels used
        var six = new float[12]; six[0] = 0.1f; six[1] = 0.2f; six[2] = 0.9f; six[6] = 0.3f; six[7] = 0.4f;
        var sb = new byte[48]; Buffer.BlockCopy(six, 0, sb, 0, 48);
        var o4 = new PcmConverter(48000, 6, SampleKind.Float32).Convert(sb).ToArray();
        H.Check(o4.Length == 4 && Math.Abs(o4[0] - 3277) <= 1 && Math.Abs(o4[1] - 6553) <= 1 && Math.Abs(o4[2] - 9830) <= 1, "multichannel input -> front L/R");

        // 44.1 kHz -> 48 kHz, 1 kHz tone, fed in 10 ms chunks
        var conv = new PcmConverter(44100, 2, SampleKind.Float32);
        var outAll = new List<short>();
        int inFrames = 0;
        for (int chunk = 0; chunk < 100; chunk++)
        {
            var fb = new float[441 * 2];
            for (int i = 0; i < 441; i++)
            {
                float v = (float)(0.5 * Math.Sin(2 * Math.PI * 1000.0 * (inFrames + i) / 44100.0));
                fb[i * 2] = v; fb[i * 2 + 1] = v;
            }
            inFrames += 441;
            var bb = new byte[fb.Length * 4]; Buffer.BlockCopy(fb, 0, bb, 0, bb.Length);
            outAll.AddRange(conv.Convert(bb).ToArray());
        }
        int outFrames = outAll.Count / 2;
        H.Check(Math.Abs(outFrames - 48000) <= 3, $"44.1k->48k yields {outFrames} frames for 1.000 s of input");
        double maxErr = 0;
        for (int k = 8; k < outFrames - 8; k++)
        {
            double ideal = 0.5 * Math.Sin(2 * Math.PI * 1000.0 * k / 48000.0) * 32767;
            maxErr = Math.Max(maxErr, Math.Abs(outAll[k * 2] - ideal));
        }
        H.Check(maxErr < 16, $"resampled 1 kHz tone matches the ideal sine (max error {maxErr:F1} LSB of 16384 peak)");
    }

    // ------------------------------------------------------------------------------------------------------------

    static short[] Packet(int index, int frames = PF)
    {
        var p = new short[frames * 2];
        for (int f = 0; f < frames; f++)
        {
            short v = (short)((index * frames + f) % 30000);
            p[f * 2] = v; p[f * 2 + 1] = (short)-v;
        }
        return p;
    }

    static short[] ReadAll(JitterBuffer jb, int frames)
    {
        var res = new short[frames * 2];
        int[] sizes = { 100, 137, 480, 1 };
        int done = 0, k = 0;
        while (done < frames)
        {
            int n = Math.Min(sizes[k++ % sizes.Length], frames - done);
            jb.Read(res.AsSpan(done * 2, n * 2), n);
            done += n;
        }
        return res;
    }

    static bool Expect(short[] o, int fromFrame, int toFrame, int globalStart)
    {
        for (int g = fromFrame; g < toFrame; g++)
        {
            short v = (short)((globalStart + g) % 30000);
            if (o[g * 2] != v || o[g * 2 + 1] != -v) return false;
        }
        return true;
    }

    static bool Zeros(short[] o, int fromFrame, int toFrame)
    {
        for (int g = fromFrame; g < toFrame; g++) if (o[g * 2] != 0 || o[g * 2 + 1] != 0) return false;
        return true;
    }

    static void TestJitterBuffer()
    {
        H.Section("Jitter buffer (deterministic)");
        // in order
        var jb = new JitterBuffer(20);
        for (uint s = 0; s < 10; s++) jb.Push(1, s, Packet((int)s), PF);
        var o = ReadAll(jb, 10 * PF);
        H.Check(Expect(o, 0, 10 * PF, 0), "in-order packets play back bit-exactly (odd read sizes)");

        // loss concealment
        jb = new JitterBuffer(20);
        for (uint s = 0; s < 10; s++) if (s != 4) jb.Push(1, s, Packet((int)s), PF);
        o = ReadAll(jb, 10 * PF);
        var st = jb.GetStats();
        H.Check(Expect(o, 0, 4 * PF, 0) && Zeros(o, 4 * PF, 5 * PF) && Expect(o, 5 * PF, 10 * PF, 0) && st.Lost == 1 && st.ConcealedFrames == PF,
            "one lost packet -> exactly 5 ms of silence, rest stays aligned");

        // reorder
        jb = new JitterBuffer(20);
        foreach (uint s in new uint[] { 0, 2, 1, 4, 3, 6, 5, 8, 7, 9 }) jb.Push(1, s, Packet((int)s), PF);
        o = ReadAll(jb, 10 * PF);
        H.Check(Expect(o, 0, 10 * PF, 0), "reordered packets are put back in order");

        // late
        jb = new JitterBuffer(20);
        for (uint s = 0; s < 8; s++) jb.Push(1, s, Packet((int)s), PF);
        ReadAll(jb, 2 * PF);
        jb.Push(1, 1, Packet(1), PF);
        H.Check(jb.GetStats().Late == 1, "packet arriving after its slot was played is counted late and dropped");

        // duplicate
        jb = new JitterBuffer(20);
        foreach (uint s in new uint[] { 0, 1, 2, 2, 3 }) jb.Push(1, s, Packet((int)s), PF);
        H.Check(jb.GetStats().Duplicates == 1, "duplicate packet ignored");

        // underrun & rebuffer
        jb = new JitterBuffer(20);
        for (uint s = 0; s < 6; s++) jb.Push(1, s, Packet((int)s), PF);
        o = ReadAll(jb, 6 * PF + 100);
        st = jb.GetStats();
        H.Check(Expect(o, 0, 6 * PF, 0) && Zeros(o, 6 * PF, 6 * PF + 100) && st.Underruns == 1 && !st.Playing, "underrun -> silence, state returns to buffering");
        for (uint s = 6; s < 9; s++) jb.Push(1, s, Packet((int)s), PF);
        o = ReadAll(jb, 200);
        H.Check(Zeros(o, 0, 200), "stays silent until the target (20 ms) is queued again");
        jb.Push(1, 9, Packet(9), PF);
        o = ReadAll(jb, 4 * PF);
        H.Check(Expect(o, 0, 4 * PF, 6 * PF), "resumes seamlessly with the next unplayed packet");

        // overflow
        jb = new JitterBuffer(20);
        for (uint s = 0; s < 40; s++) jb.Push(1, s, Packet((int)s), PF);
        st = jb.GetStats();
        var first = new short[2]; jb.Read(first, 1);
        H.Check(st.OverflowSkips >= 1 && st.BufferedMs <= 120.5 && first[0] > 0 && first[0] % PF == 0,
            $"queue beyond target+100 ms is trimmed (buffered {st.BufferedMs:F0} ms, skips {st.OverflowSkips})");

        // stream restart
        jb = new JitterBuffer(20);
        for (uint s = 0; s < 5; s++) jb.Push(1, s, Packet((int)s), PF);
        ReadAll(jb, PF);
        for (uint s = 0; s < 4; s++) jb.Push(2, 100 + s, Packet((int)s), PF);
        o = ReadAll(jb, PF);
        H.Check(Expect(o, 0, PF, 0), "new stream id (host restarted) resets the buffer");

        // sequence wrap-around
        jb = new JitterBuffer(20);
        uint b = 0xFFFFFFFE;
        for (uint i = 0; i < 10; i++) jb.Push(1, unchecked(b + i), Packet((int)i), PF);
        o = ReadAll(jb, 10 * PF);
        H.Check(Expect(o, 0, 10 * PF, 0), "sequence numbers wrap past 2^32 correctly");
    }

    // ------------------------------------------------------------------------------------------------------------

    static int FreePort()
    {
        using var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        s.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)s.LocalEndPoint!).Port;
    }

    /// <summary>Plays the role of the audio device: pulls 10 ms from the jitter buffer every 10 ms.</summary>
    sealed class Sink : IDisposable
    {
        readonly JitterBuffer _jb;
        readonly Thread _t;
        volatile bool _run = true;
        public readonly List<short> Data = new();
        public Sink(JitterBuffer jb) { _jb = jb; _t = new Thread(Run) { IsBackground = true }; _t.Start(); }
        void Run()
        {
            var buf = new short[480 * 2];
            long t0 = Stopwatch.GetTimestamp(); long n = 0;
            while (_run)
            {
                long due = n * 10_000;
                long now = Stopwatch.GetElapsedTime(t0).Ticks / 10;
                if (now < due) { Thread.Sleep(1); continue; }
                _jb.Read(buf, 480);
                lock (Data) Data.AddRange(buf);
                n++;
            }
        }
        public short[] Stop() { _run = false; _t.Join(); lock (Data) return Data.ToArray(); }
        public void Dispose() { _run = false; }
    }

    /// <summary>Checks a 1 kHz tone (period = 48 samples): every frame must equal the one 48 frames earlier, except around silence gaps.</summary>
    static (int first, int bad, int gaps, int frames) AnalyzeTone(short[] pcm)
    {
        int frames = pcm.Length / 2, first = -1;
        for (int f = 0; f < frames; f++) if (Math.Abs(pcm[f * 2]) > 100) { first = f; break; }
        if (first < 0) return (-1, 0, 0, frames);
        var exempt = new bool[frames];
        int gaps = 0, i = first;
        while (i < frames)
        {
            if (pcm[i * 2] == 0 && pcm[i * 2 + 1] == 0)
            {
                int s = i;
                while (i < frames && pcm[i * 2] == 0 && pcm[i * 2 + 1] == 0) i++;
                if (i - s >= 100) { gaps++; for (int k = s; k < Math.Min(frames, i + 48); k++) exempt[k] = true; }
            }
            else i++;
        }
        int bad = 0;
        for (int f = first + 48; f < frames; f++)
            if (!exempt[f] && Math.Abs(pcm[f * 2] - pcm[(f - 48) * 2]) > 2) bad++;
        return (first, bad, gaps, frames - first);
    }

    static void TestEndToEnd()
    {
        H.Section("End-to-end over real UDP on 127.0.0.1 (3 s, 1 kHz tone)");
        int port = FreePort();
        using var host = new HostStreamer(port);
        host.Start();
        var jb = new JitterBuffer(40);
        using var client = new ClientReceiver("127.0.0.1", port, jb, "selftest");
        client.Start();
        using var tone = new ToneGenerator(host, 1000, 0.5);
        tone.Start();
        var sink = new Sink(jb);
        Thread.Sleep(3000);
        var data = sink.Stop();
        var rs = client.GetStats();
        var js = jb.GetStats();
        var (first, bad, gaps, frames) = AnalyzeTone(data);

        H.Check(host.ClientCount == 1 && rs.Connected, "client registered with host and is connected");
        H.Check(rs.PacketsReceived > 450 && rs.PacketsMissing == 0, $"received {rs.PacketsReceived} packets, {rs.PacketsMissing} missing");
        H.Check(first >= 0 && frames > 2 * 48000, $"playback started after {first / 48.0:F0} ms and produced {frames / 48000.0:F2} s of audio");
        H.Check(bad == 0 && gaps <= 1, $"tone is continuous across packet boundaries ({bad} bad frames, {gaps} gaps)");
        H.Check(js.Underruns <= 1 && js.Late == 0 && js.Duplicates == 0, $"underruns {js.Underruns}, late {js.Late}, duplicates {js.Duplicates}");
        H.Info($"jitter-buffer level {js.BufferedMs:F1} ms (target 40), measured network jitter {rs.JitterMs:F3} ms, {host.BytesSent * 8 / 3.0 / 1000:F0} kbit/s");
    }

    // ------------------------------------------------------------------------------------------------------------

    sealed class LossyRelay : IDisposable
    {
        readonly Socket _front, _back;
        readonly IPEndPoint _host;
        readonly Random _rng = new(1234);
        readonly PriorityQueue<byte[], long> _q = new();
        readonly object _qLock = new();
        volatile bool _run = true;
        IPEndPoint? _client;
        readonly double _loss; readonly int _maxDelayMs;
        public int Dropped, AudioSeen;
        public int Port => ((IPEndPoint)_front.LocalEndPoint!).Port;

        public LossyRelay(int hostPort, double loss, int maxDelayMs)
        {
            _loss = loss; _maxDelayMs = maxDelayMs;
            _host = new IPEndPoint(IPAddress.Loopback, hostPort);
            _front = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            _front.Bind(new IPEndPoint(IPAddress.Loopback, 0)); _front.ReceiveTimeout = 200;
            _back = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            _back.Bind(new IPEndPoint(IPAddress.Loopback, 0)); _back.ReceiveTimeout = 200;
            new Thread(FrontRx) { IsBackground = true }.Start();
            new Thread(BackRx) { IsBackground = true }.Start();
            new Thread(Sender) { IsBackground = true }.Start();
        }

        void FrontRx()
        {
            var buf = new byte[4096];
            while (_run)
            {
                try
                {
                    EndPoint r = new IPEndPoint(IPAddress.Any, 0);
                    int n = _front.ReceiveFrom(buf, ref r);
                    _client = (IPEndPoint)r;
                    _back.SendTo(buf, 0, n, SocketFlags.None, _host);
                }
                catch (SocketException) { }
                catch (ObjectDisposedException) { return; }
            }
        }

        void BackRx()
        {
            var buf = new byte[4096];
            while (_run)
            {
                try
                {
                    EndPoint r = new IPEndPoint(IPAddress.Any, 0);
                    int n = _back.ReceiveFrom(buf, ref r);
                    var copy = buf.AsSpan(0, n).ToArray();
                    long delayUs = 0;
                    if (n > 3 && copy[3] == (byte)PacketType.Audio)
                    {
                        Interlocked.Increment(ref AudioSeen);
                        lock (_rng)
                        {
                            if (_rng.NextDouble() < _loss) { Interlocked.Increment(ref Dropped); continue; }
                            delayUs = (long)(_rng.NextDouble() * _maxDelayMs * 1000);
                        }
                    }
                    lock (_qLock) _q.Enqueue(copy, MonoClock.NowUs + delayUs);
                }
                catch (SocketException) { }
                catch (ObjectDisposedException) { return; }
            }
        }

        void Sender()
        {
            while (_run)
            {
                byte[]? p = null;
                lock (_qLock)
                    if (_q.TryPeek(out var item, out var due) && due <= MonoClock.NowUs) p = _q.Dequeue();
                if (p == null) { Thread.Sleep(1); continue; }
                var c = _client;
                if (c != null) try { _front.SendTo(p, c); } catch { }
            }
        }

        public void Dispose() { _run = false; Thread.Sleep(250); _front.Dispose(); _back.Dispose(); }
    }

    static void TestLossyNetwork()
    {
        H.Section("Impaired network: 5% random loss + 0-15 ms random delay (reordering), 4 s");
        int port = FreePort();
        using var host = new HostStreamer(port);
        host.Start();
        using var relay = new LossyRelay(port, 0.05, 15);
        var jb = new JitterBuffer(60);
        using var client = new ClientReceiver("127.0.0.1", relay.Port, jb, "selftest-lossy");
        client.Start();
        using var tone = new ToneGenerator(host, 1000, 0.5);
        tone.Start();
        var sink = new Sink(jb);
        Thread.Sleep(4000);
        var data = sink.Stop();
        var rs = client.GetStats();
        var js = jb.GetStats();
        var (first, bad, gaps, frames) = AnalyzeTone(data);
        double lossPct = 100.0 * relay.Dropped / Math.Max(1, relay.AudioSeen);

        H.Check(lossPct > 2 && lossPct < 9, $"relay dropped {relay.Dropped} of {relay.AudioSeen} packets ({lossPct:F1}%)");
        H.Check(js.Lost >= relay.Dropped - 4 && js.Lost <= relay.Dropped + 2, $"jitter buffer concealed {js.Lost} packets (= dropped {relay.Dropped}); reordered packets were repaired, not counted as loss");
        H.Check(js.Late <= 2, $"late packets after reordering: {js.Late} (delay 15 ms < buffer 60 ms)");
        H.Check(bad == 0, $"every non-gap frame of the tone is still correct ({bad} bad frames over {frames / 48000.0:F2} s)");
        H.Check(js.Underruns <= 1, $"underruns: {js.Underruns}");
        H.Info($"measured network jitter {rs.JitterMs:F2} ms; buffer level {js.BufferedMs:F1} ms; silence gaps in output: {gaps} (long ones; isolated lost packets are 5 ms)");
    }

    // ------------------------------------------------------------------------------------------------------------

    static void TestReconnect()
    {
        H.Section("Host restart: client reconnects by itself");
        int port = FreePort();
        var jb = new JitterBuffer(40);
        var host1 = new HostStreamer(port);
        host1.Start();
        using var client = new ClientReceiver("127.0.0.1", port, jb, "selftest-reconnect");
        client.Start();
        var tone1 = new ToneGenerator(host1, 1000, 0.5);
        tone1.Start();
        var sink = new Sink(jb);
        Thread.Sleep(1200);
        H.Check(client.IsConnected && jb.GetStats().Playing, "connected and playing from host #1");

        tone1.Dispose();
        host1.Dispose();
        Thread.Sleep(600);
        H.Check(!client.IsConnected, "client notices the host is gone");

        using var host2 = new HostStreamer(port);
        host2.Start();
        using var tone2 = new ToneGenerator(host2, 1000, 0.5);
        tone2.Start();
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 4000 && !(client.IsConnected && client.GetStats().StreamId == host2.StreamId && jb.GetStats().Playing))
            Thread.Sleep(50);
        bool back = client.IsConnected && client.GetStats().StreamId == host2.StreamId && jb.GetStats().Playing;
        H.Check(back, $"reconnected to the new host session and resumed playing after {sw.ElapsedMilliseconds} ms");
        sink.Stop();
    }

    static void TestClientTimeout()
    {
        H.Section("Host drops a client that stops sending keep-alives (waits ~6 s)");
        int port = FreePort();
        using var host = new HostStreamer(port);
        host.Start();
        using var u = new UdpClient();
        var buf = new byte[64];
        int len = Protocol.WriteHello(buf, 5, "ghost");
        u.Send(buf, len, "127.0.0.1", port);
        Thread.Sleep(300);
        H.Check(host.ClientCount == 1 && host.GetClients().Count == 1 && host.GetClients()[0].Name == "ghost", "host registered the client");
        Thread.Sleep(6000);
        H.Check(host.ClientCount == 0, "host removed the silent client after the 5 s timeout");
    }

    static void TestDiscovery()
    {
        H.Section("Host discovery");
        int port = FreePort();
        using var host = new HostStreamer(port) { HostName = "Living-Room-PC" };
        host.Start();
        var found = HostDiscovery.Scan(port, 900, new[] { IPAddress.Loopback });
        H.Check(found.Count == 1 && found[0].Name == "Living-Room-PC" && found[0].Port == port && found[0].Address.Equals(IPAddress.Loopback),
            "scan finds the running host with its name and port");
        var none = HostDiscovery.Scan(FreePort(), 400, new[] { IPAddress.Loopback });
        H.Check(none.Count == 0, "scan of a port with no host returns nothing");
        if (skipAdapters) return;
        var targets = HostDiscovery.DefaultTargets();
        H.Check(targets.Contains(IPAddress.Broadcast), $"default targets include the limited broadcast address ({targets.Count} total)");
    }

    // ------------------------------------------------------------------------------------------------------------
    // Clock synchronization and scheduled playout (simulated time, so minutes of audio run in milliseconds)
    // ------------------------------------------------------------------------------------------------------------

    static void TestClockSync()
    {
        H.Section("Clock offset estimation (simulated network, host clock = client clock + 123.456789 s)");
        long trueOff = 123_456_789;
        double worstA = 0, worstB = 0;
        foreach (var driftPpm in new[] { 0.0, 100.0 })
        {
            var cs = new ClockSync();
            var rng = new Random(5);
            double clientNow = 1_000_000;
            for (int i = 0; i < 480; i++)   // 60 s at 8 probes per second
            {
                long fwd = 800 + rng.Next(0, 4000), back = 800 + rng.Next(0, 4000);
                if (i % 9 == 0) fwd += 15000;            // queueing spikes
                long t1 = (long)clientNow;
                long offNow = trueOff + (long)(driftPpm * 1e-6 * (clientNow - 1_000_000));
                long t2 = t1 + fwd + offNow, t3 = t2 + 30, t4 = t1 + fwd + 30 + back;
                cs.AddSample(t1, t2, t3, t4);
                if (i == 20 && driftPpm == 0) H.Check(cs.Valid && Math.Abs(cs.OffsetUs - trueOff) < 2500, $"locks within 2.5 s (error {Math.Abs(cs.OffsetUs - trueOff)} us)");
                clientNow += 125_000;
            }
            double err = Math.Abs(cs.OffsetUs - (trueOff + driftPpm * 1e-6 * 59_000_000));
            if (driftPpm == 0) worstA = err; else worstB = err;
        }
        H.Check(worstA < 1500, $"stable estimate after 60 s with 0.8-4.8 ms random path delays and spikes: error {worstA:F0} us");
        H.Check(worstB < 1500, $"tracks a 100 ppm clock drift for 60 s: error {worstB:F0} us");
        var step = new ClockSync();
        for (int i = 0; i < 10; i++) step.AddSample(i * 125000, i * 125000 + 1000 + trueOff, i * 125000 + 1030 + trueOff, i * 125000 + 2030);
        long before = step.OffsetUs;
        for (int i = 10; i < 20; i++) step.AddSample(i * 125000, i * 125000 + 1000 + trueOff + 500_000, i * 125000 + 1030 + trueOff + 500_000, i * 125000 + 2030);
        H.Check(Math.Abs(step.OffsetUs - (before + 500_000)) < 2500, "a clock step (e.g. after sleep) is followed");
    }

    static AudioHeader Hdr(int k, double anchorUs, int pf) =>
        new AudioHeader(1, (uint)k, (ulong)((long)k * pf), (long)(anchorUs + (double)k * pf / 0.048), (ushort)pf, 2, 0);

    static short[] ClickPacket(int k, int pf)
    {
        var p = new short[pf * 2];
        for (int f = 0; f < pf; f++)
        {
            long g = (long)k * pf + f;
            short v = (g % 48000) < 24 ? (short)20000 : (short)0;
            p[f * 2] = v; p[f * 2 + 1] = v;
        }
        return p;
    }

    /// <summary>
    /// Virtual host + network + sound card. Returns the error, in microseconds, between when each 1-second click was heard and when it
    /// should be heard (host capture time + sync delay + adjust).
    /// </summary>
    static (List<double> errors, SyncStats stats) Simulate(double devPpm, int seconds, int delayMs, Action<int, SyncPlayout>? hook = null,
        Func<int, bool>? drop = null, Func<int, double>? extraDelayUs = null)
    {
        const int pf = 240;
        double anchor = 2_000_000, L = 30_000, theta = 9_876_543;   // host clock - client clock
        var po = new SyncPlayout { DelayMs = delayMs };
        po.SetOffset(true, (long)theta);
        var rng = new Random(7);
        int nPk = seconds * 48000 / pf + 20;
        var arrive = new double[nPk];
        for (int k = 0; k < nPk; k++) arrive[k] = anchor + (k + 1) * pf / 0.048 + 1500 + rng.NextDouble() * 3000 + (extraDelayUs?.Invoke(k) ?? 0);
        double dtCb = 480 / (48000.0 * (1 + devPpm * 1e-6)) * 1e6, dtFrame = dtCb / 480;
        double c0 = anchor + 300_000;
        int next = 0;
        var buf = new short[480 * 2];
        var errs = new List<double>();
        double lastClick = -1e12;
        for (int m = 0; c0 + m * dtCb < anchor + seconds * 1e6; m++)
        {
            double real = c0 + m * dtCb;
            hook?.Invoke(m, po);
            var order = Enumerable.Range(next, Math.Min(nPk - next, 400)).Where(k => arrive[k] <= real).OrderBy(k => arrive[k]).ToList();
            foreach (int k in order)
            {
                if (drop == null || !drop(k)) po.Push(Hdr(k, anchor, pf), ClickPacket(k, pf));
            }
            while (next < nPk && arrive[next] <= real) next++;
            // packets that were delayed beyond the 400-packet scan window are not an issue here
            po.Read(buf, 480, (long)(real + L - theta));
            for (int j = 0; j < 480; j++)
            {
                if (Math.Abs((int)buf[j * 2]) >= 5000)
                {
                    double heard = real + L + j * dtFrame;
                    if (heard - lastClick > 500_000)
                    {
                        lastClick = heard;
                        long n = (long)Math.Round((heard - anchor - delayMs * 1000.0 - po.AdjustMs * 1000.0) / 1e6);
                        errs.Add(heard - (anchor + n * 1e6 + delayMs * 1000.0 + po.AdjustMs * 1000.0));
                    }
                }
            }
        }
        return (errs, po.GetStats());
    }

    static void TestSyncPlayout()
    {
        H.Section("Scheduled playout (simulated host, network and sound card; 40 s each)");
        foreach (var ppm in new[] { 0.0, 100.0, -100.0 })
        {
            var (errs, st) = Simulate(ppm, 40, 100);
            var steady = errs.Skip(4).ToList();
            double worst = steady.Count == 0 ? 1e9 : steady.Max(Math.Abs);
            H.Check(steady.Count >= 30 && worst < (ppm == 0 ? 300 : 600) && st.Lost == 0 && st.Late == 0 && st.Underruns == 0,
                $"sound-card clock {ppm:+0;-0;0} ppm: {steady.Count} clicks heard within {worst:F0} us of schedule, lost {st.Lost}, late {st.Late}, underruns {st.Underruns}, speed adjust {st.SpeedPpm:F0} ppm");
        }

        var (e2, s2) = Simulate(0, 60, 100, (m, po) => { if (m == 3000) po.AdjustMs = 60; });
        var after = e2.Where((e, i) => i >= 36).ToList();   // clicks well after the +60 ms calibration change at 30 s
        H.Check(s2.HardResyncs >= 1 && after.Count > 10 && after.Max(Math.Abs) < 400, $"changing the calibration by +60 ms re-aligns immediately (hard resyncs {s2.HardResyncs}, residual {after.Max(Math.Abs):F0} us)");

        var (e3, s3) = Simulate(0, 20, 100, null, k => k == 1000);
        H.Check(s3.Lost == 1 && e3.Skip(2).All(e => Math.Abs(e) < 300), $"one lost packet is concealed without losing alignment (lost {s3.Lost})");

        var (e4, s4) = Simulate(0, 20, 100, null, null, k => k == 1000 ? 400_000 : 0);
        H.Check(s4.Late >= 1 && e4.Skip(2).All(e => Math.Abs(e) < 300), $"a packet 400 ms late is dropped, playback stays aligned (late {s4.Late})");

        var (_, sHr) = Simulate(0, 20, 100);
        H.Check(sHr.HeadroomMs > 48 && sHr.HeadroomMs < 62, $"headroom of a healthy 100 ms stream is {sHr.HeadroomMs:F0} ms (delay minus the 30 ms sound-card latency, the network and one callback)");
        var (_, sTight) = Simulate(0, 20, 20);
        H.Check(sTight.HeadroomMs < 0, $"a delay shorter than the sound card's latency shows negative headroom ({sTight.HeadroomMs:F0} ms): the data cannot arrive in time");

        var (_, s5) = Simulate(0, 10, 3);
        H.Check(s5.Underruns > 0 || s5.Lost > 0, $"a sync delay shorter than the network delay is detected (lost {s5.Lost}, underruns {s5.Underruns})");
    }

    static void TestSignalSource()
    {
        H.Section("Test signal source");
        var clicks = new TestSignalSource(true);
        var buf = new short[48000 * 2 + 960];
        clicks.Read(buf.AsSpan(0, 48000 * 2), 48000, 0);
        clicks.Read(buf.AsSpan(48000 * 2, 480 * 2), 480, 0);
        int first = Array.FindIndex(buf, v => Math.Abs((int)v) > 5000) / 2;
        int second = Array.FindIndex(buf, 48000 * 2, v => Math.Abs((int)v) > 5000) / 2;
        bool silentBetween = true;
        for (int i = 60; i < 47990; i++) if (buf[i * 2] != 0) silentBetween = false;
        H.Check(first < 12 && second - first == 48000 && silentBetween, $"clicks repeat exactly once per second (at frames {first} and {second}), silence in between");
        var tone = new TestSignalSource(false);
        var tb = new short[960];
        tone.Read(tb, 480, 0);
        H.Check(tb.Max() > 7000 && tb.Max() < 9000, $"tone has the expected level (peak {tb.Max()})");
    }

    static void TestNetHelpers()
    {
        H.Section("Address helpers (IPv4, IPv6, ports, scopes)");
        H.Check(Net.SplitHostPort("192.168.1.5") == ("192.168.1.5", null) && Net.SplitHostPort("192.168.1.5:48000") == ("192.168.1.5", 48000), "IPv4 with and without a port");
        H.Check(Net.SplitHostPort("laptop-one:47800") == ("laptop-one", 47800), "host name with a port");
        H.Check(Net.SplitHostPort("fe80::1c2b:3d4e%12") == ("fe80::1c2b:3d4e%12", null), "bare IPv6 address (with scope) has no port");
        H.Check(Net.SplitHostPort("[fe80::1c2b:3d4e%12]:47801") == ("fe80::1c2b:3d4e%12", 47801), "bracketed IPv6 address with a port");
        var v4 = new IPEndPoint(IPAddress.Parse("169.254.31.7"), 47800);
        var mapped = new IPEndPoint(IPAddress.Parse("169.254.31.7").MapToIPv6(), 47800);
        var scoped1 = new IPEndPoint(IPAddress.Parse("fe80::1%3"), 47800);
        var scoped2 = new IPEndPoint(IPAddress.Parse("fe80::1%9"), 47800);
        H.Check(Net.SameEndpoint(v4, mapped) && Net.SameEndpoint(scoped1, scoped2) && !Net.SameEndpoint(v4, new IPEndPoint(v4.Address, 1)), "endpoint comparison ignores IPv4-mapping and IPv6 scope ids");
        H.Check(Net.Format(mapped) == "169.254.31.7:47800" && Net.Format(scoped1).StartsWith("[fe80::1"), "endpoints print the way people read them");
        H.Check(Net.IsLinkLocal(IPAddress.Parse("169.254.1.2")) && Net.IsLinkLocal(IPAddress.Parse("fe80::5")) && !Net.IsLinkLocal(IPAddress.Parse("192.168.1.2")), "link-local detection (169.254 and fe80::)");
    }

    static void TestIPv6()
    {
        H.Section("IPv6 transport (instant cable link)");
        if (!Net.V6Available) { H.Info("IPv6 is not available in this environment - skipped"); return; }
        bool loopback = false;
        try { using var t = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp); t.Bind(new IPEndPoint(IPAddress.IPv6Loopback, 0)); loopback = true; } catch { }
        if (!loopback) { H.Info("no IPv6 loopback here - skipped"); return; }
        int port = FreePort();
        using var host = new HostStreamer(port);
        host.Start();
        var jb = new JitterBuffer(40);
        using var client = new ClientReceiver("::1", port, jb, "v6-test");
        client.Start();
        using var tone = new ToneGenerator(host, 1000, 0.5);
        tone.Start();
        var sink = new Sink(jb);
        Thread.Sleep(1800);
        var data = sink.Stop();
        var (first, bad, gaps, frames) = AnalyzeTone(data);
        H.Check(client.GetStats().Connected && host.ClientCount == 1 && client.GetStats().PacketsReceived > 200, $"client reaches the host over IPv6 ::1 ({client.GetStats().PacketsReceived} packets)");
        H.Check(first >= 0 && bad == 0, "audio arrives intact over IPv6");
        var found = HostDiscovery.Scan(port, 900, new[] { IPAddress.IPv6Loopback });
        H.Check(found.Count == 1 && found[0].Address.Equals(IPAddress.IPv6Loopback), "discovery works over IPv6");
        H.Check(host.GetClients().Count == 1 && host.GetClients()[0].Endpoint.StartsWith("[::1]"), "client endpoint shows as [::1]:port");
    }

    static void TestDelayTuner()
    {
        H.Section("Automatic lowest-safe delay");
        // closed loop: reported headroom = delay - 14 ms (what the real engine measures: delay minus path and callback time)
        var t = new DelayTuner(100, 12);
        long bad = 0; int sec = 0; int changes = 0;
        for (; sec < 600; sec++) if (t.Update(t.DelayMs - 14, bad)) changes++;
        H.Check(t.DelayMs >= 28 && t.DelayMs <= 38, $"starting at 100 ms it settles at {t.DelayMs} ms (headroom {t.DelayMs - 14} ms) after {changes} changes");
        int before = t.DelayMs;
        bad += 3;
        bool raised = t.Update(t.DelayMs - 14, bad);
        H.Check(raised && t.DelayMs == before + 8, "late/lost packets raise the delay at once (+8 ms)");
        for (int i = 0; i < 5; i++) t.Update(t.DelayMs - 14, bad);
        H.Check(t.DelayMs == before + 8, "a cooldown stops it chasing its own measurement");
        var directMode = new DelayTuner(40, 40);
        for (int i = 0; i < 300; i++) directMode.Update(directMode.DelayMs - 14 + 60, 0);
        H.Check(directMode.DelayMs == 40, "direct mode: never lowered below the user's calibrated delay");
        var low = new DelayTuner(30, 12);
        low.Update(2, 0); low.Update(2, 0);
        H.Check(low.DelayMs == 38, "very low headroom raises the delay before any packet is lost");
        var unknown = new DelayTuner(60, 12);
        for (int i = 0; i < 100; i++) unknown.Update(double.NaN, 0);
        H.Check(unknown.DelayMs == 60, "no information from clients -> no change");
    }

    static AdapterInfo Ad(string name, string desc, bool up, bool wired, bool wifi, bool virt, string ip = "", bool preferred = true, bool gateway = false, string ip6 = "", bool pref6 = true) =>
        new AdapterInfo(name, desc, up, wired, wifi, virt,
            ip.Length == 0 ? new List<(IPAddress, bool)>() : new List<(IPAddress, bool)> { (IPAddress.Parse(ip), preferred) }, gateway,
            ip6.Length == 0 ? new List<(IPAddress, bool)>() : new List<(IPAddress, bool)> { (IPAddress.Parse(ip6), pref6) });

    static void TestNetLink()
    {
        H.Section("Network link detection (read-only): direct cable vs Wi-Fi");
        var wifi = Ad("Wi-Fi", "Intel(R) Wi-Fi 6 AX201", true, false, true, false, "192.168.1.20", true, true);
        var cable = Ad("Ethernet", "Realtek PCIe GbE Family Controller", true, true, false, false, "169.254.31.7");
        var s = NetLink.Classify(new[] { wifi });
        H.Check(s.Kind == LinkKind.WiFi && s.Address == "192.168.1.20" && !s.IcsSuspected, "Wi-Fi only -> wireless");
        s = NetLink.Classify(new[] { wifi, cable });
        H.Check(s.Kind == LinkKind.DirectCable && s.Address == "169.254.31.7" && s.Adapter == "Ethernet", "cable plugged in (no gateway) -> direct cable, Wi-Fi stays as it is");
        s = NetLink.Classify(new[] { wifi, cable with { IsUp = false } });
        H.Check(s.Kind == LinkKind.WiFi, "cable unplugged -> back to wireless");
        s = NetLink.Classify(new[] { wifi, Ad("Ethernet", "Realtek", true, true, false, false) });
        H.Check(s.Kind == LinkKind.CablePending, "cable link up but no address yet -> 'cable detected, waiting for address'");
        s = NetLink.Classify(new[] { wifi, Ad("Ethernet", "Realtek", true, true, false, false, "169.254.31.7", preferred: false) });
        H.Check(s.Kind == LinkKind.CablePending, "tentative 169.254 address (still being checked) -> waiting");
        s = NetLink.Classify(new[] { wifi, Ad("Ethernet", "Realtek", true, true, false, false, "192.168.1.30", true, true) });
        H.Check(s.Kind == LinkKind.WiredNetwork, "Ethernet into a router (has a gateway) is a wired network, not a direct cable");
        s = NetLink.Classify(new[] { wifi, Ad("vEthernet (WSL)", "Hyper-V Virtual Ethernet Adapter", true, true, false, true, "172.20.0.1") });
        H.Check(s.Kind == LinkKind.WiFi, "virtual adapters (WSL / Hyper-V / VPN) are ignored");
        s = NetLink.Classify(new[] { Ad("Wi-Fi", "Intel(R) Wi-Fi 6 AX201", true, false, true, false, "192.168.137.1") });
        H.Check(s.IcsSuspected && s.IcsAdapter == "Wi-Fi", "192.168.137.1 on a real adapter (Windows Internet Connection Sharing) is reported");
        s = NetLink.Classify(new[] { wifi, Ad("Local Area Connection* 10", "Microsoft Wi-Fi Direct Virtual Adapter", true, false, true, true, "192.168.137.1") });
        H.Check(!s.IcsSuspected, "a Mobile Hotspot's own virtual adapter is not reported");
        s = NetLink.Classify(new[] { wifi, Ad("Ethernet", "Realtek", true, true, false, false, ip6: "fe80::1c2b:3d4e:5f60:7182%12") });
        H.Check(s.Kind == LinkKind.DirectCable && s.Address.StartsWith("fe80::"), "cable with only an IPv6 link-local address (instant, before any 169.254 address) -> direct cable at once");
        s = NetLink.Classify(new[] { wifi, Ad("Ethernet", "Realtek", true, true, false, false, ip6: "fe80::1c2b:3d4e:5f60:7182%12", pref6: false) });
        H.Check(s.Kind == LinkKind.CablePending, "IPv6 address still being checked -> still pending");
        s = NetLink.Classify(new[] { wifi, Ad("Ethernet", "Realtek", true, true, false, false, "192.168.1.30", true, true, ip6: "fe80::1%12") });
        H.Check(s.Kind == LinkKind.WiredNetwork, "router Ethernet with an IPv6 link-local address is still a wired network, not a direct cable");
        H.Check(NetLink.Classify(Array.Empty<AdapterInfo>()).Kind == LinkKind.None, "no adapters -> none");
        H.Check(!NetLink.LooksVirtual("Ethernet 2", "Realtek PCIe GbE Family Controller") && NetLink.LooksVirtual("Ethernet", "VirtualBox Host-Only Ethernet Adapter"), "virtual-adapter name check");
        if (!skipAdapters) H.Check(NetLink.ReadAdapters() != null, "reading this machine's real adapters works");
    }

    /// <summary>
    /// Permanent guard: DualSync must never change adapters, IP/DNS/DHCP, routes or connection sharing. This scans the program source,
    /// scripts and workflow and fails if code that could do so is ever added. The only allowed system change is its own firewall rule.
    /// </summary>
    static void TestNetworkSafety()
    {
        H.Section("Network safety: the source must contain nothing that changes network settings");
        string? dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "DualSync.sln"))) dir = Path.GetDirectoryName(dir);
        if (dir == null) { H.Info("repository root not found (running outside the source tree) - scan skipped"); return; }

        var files = new List<string>();
        foreach (var sub in new[] { "src", "scripts", ".github" })
            if (Directory.Exists(Path.Combine(dir, sub)))
                files.AddRange(Directory.EnumerateFiles(Path.Combine(dir, sub), "*.*", SearchOption.AllDirectories)
                    .Where(f => !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar) && !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar))
                    .Where(f => f.EndsWith(".cs") || f.EndsWith(".ps1") || f.EndsWith(".yml") || f.EndsWith(".csproj")));
        files.Add(Path.Combine(dir, "Install-DualSync.bat"));

        var forbidden = new System.Text.RegularExpressions.Regex(
            @"ipconfig|netsh\s+(interface|int\b|wlan|ics|winhttp|winsock|ip\b)|hostednetwork|\broute\s+(add|delete|-f|change)|" +
            @"New-NetIPAddress|Set-NetIPAddress|Remove-NetIPAddress|Set-NetIPInterface|New-NetRoute|Remove-NetRoute|Set-NetRoute|Set-DnsClient|" +
            @"Set-NetAdapter|Enable-NetAdapter|Disable-NetAdapter|Restart-NetAdapter|Rename-NetAdapter|Set-NetConnectionProfile|Set-NetFirewallProfile|" +
            @"HNetCfg|SharedAccess|INetSharing|EnableSharing|SharingEnabled|Win32_NetworkAdapterConfiguration|EnableStatic|SetGateways|SetDNSServerSearchOrder|" +
            @"EnableDHCP|RenewDHCP|ReleaseDHCP|SetIpForwardEntry|CreateIpForwardEntry|SetIpInterfaceEntry|SetUnicastIpAddressEntry|CreateUnicastIpAddressEntry|" +
            @"Mobile.?hotspot.*(start|enable)|StartTetheringAsync|NetworkOperatorTetheringManager|192\.168\.137",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        var netsh = new System.Text.RegularExpressions.Regex(@"netsh\s+advfirewall\s+firewall\s+(add|delete)\s+rule\s+name=", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        string[] mustCatch = { "netsh interface ip set address name=Wi-Fi dhcp", "Set-NetIPInterface -Dhcp Enabled", "New-NetRoute -DestinationPrefix 0.0.0.0/0", "ipconfig /renew",
            "var m = new HNetCfg.HNetShare();", "ip = \"192.168.137.1\";", "netsh wlan set hostednetwork mode=allow", "Disable-NetAdapter -Name Ethernet", "Set-DnsClientServerAddress" };
        string[] mustAllow = { "netsh advfirewall firewall add rule name=DualSync-UDP-47800 dir=in action=allow protocol=UDP localport=47800 profile=any remoteip=localsubnet" };
        H.Check(mustCatch.All(l => forbidden.IsMatch(l)) && mustAllow.All(l => !forbidden.IsMatch(l) && netsh.IsMatch(l)), "the scanner itself catches 9 sample network-changing commands and allows the firewall rule");

        var offenders = new List<string>();
        int scanned = 0;
        foreach (var f in files.Where(File.Exists))
        {
            scanned++;
            int ln = 0;
            foreach (var line in File.ReadLines(f))
            {
                ln++;
                string rel = Path.GetRelativePath(dir, f);
                // the NetLink class mentions the ICS address on purpose (it only DETECTS it)
                if (rel.EndsWith("NetLink.cs") && line.Contains("192.168.137")) continue;
                if (forbidden.IsMatch(line)) offenders.Add($"{rel}:{ln}: {line.Trim()}");
                if (line.Contains("netsh", StringComparison.OrdinalIgnoreCase) && !netsh.IsMatch(line)) offenders.Add($"{rel}:{ln}: unexpected netsh use: {line.Trim()}");
            }
        }
        foreach (var o in offenders) H.Info("FOUND: " + o);
        H.Check(scanned >= 15 && offenders.Count == 0, $"{scanned} source/script files scanned: no code that changes IP, DNS, DHCP, routes, adapters or connection sharing (only the DualSync firewall rule)");
    }

    static void TestChannelModes()
    {
        H.Section("Channel modes (this laptop plays Left / Right / Mono / Stereo)");
        foreach (var (mode, el, er) in new[] { (ChannelMode.Stereo, 1000, -3000), (ChannelMode.Left, 1000, 1000), (ChannelMode.Right, -3000, -3000), (ChannelMode.Mono, -1000, -1000) })
        {
            var po = new SyncPlayout { DelayMs = 50, Mode = mode };
            po.SetOffset(true, 0);
            for (int k = 0; k < 30; k++)
            {
                var p = new short[PF * 2];
                for (int f = 0; f < PF; f++) { p[f * 2] = 1000; p[f * 2 + 1] = -3000; }
                po.Push(Hdr(k, 0, PF), p);
            }
            var o = new short[PF * 2];
            po.Read(o, PF, 75_000);
            H.Check(Math.Abs(o[100] - el) <= 1 && Math.Abs(o[101] - er) <= 1, $"{mode}: left speaker {o[100]}, right speaker {o[101]} (expected {el} / {er})");
        }
    }

    sealed class DeviceSim : IDisposable
    {
        readonly SyncPlayout _po; readonly Func<long> _clock; readonly int _latencyUs; readonly Func<long, long> _toCommon;
        readonly Thread _t; volatile bool _run = true;
        public readonly List<double> ClickTimes = new();
        public DeviceSim(SyncPlayout po, Func<long> localClock, int latencyUs, Func<long, long> toCommon)
        {
            _po = po; _clock = localClock; _latencyUs = latencyUs; _toCommon = toCommon;
            _t = new Thread(Run) { IsBackground = true }; _t.Start();
        }
        void Run()
        {
            var buf = new short[480 * 2];
            long start = _clock(); long m = 0; double last = -1e12;
            while (_run)
            {
                long sched = start + m * 10_000;               // an ideal device: exactly 480 frames every 10 ms
                if (_clock() < sched) { Thread.Sleep(1); continue; }
                long heardLocal = sched + _latencyUs;
                _po.Read(buf, 480, heardLocal);
                for (int j = 0; j < 480; j++)
                    if (Math.Abs((int)buf[j * 2]) >= 5000)
                    {
                        double t = _toCommon(heardLocal) + j * (1e6 / 48000.0);
                        if (t - last > 500_000) { last = t; lock (ClickTimes) ClickTimes.Add(t); }
                    }
                m++;
            }
        }
        public void Dispose() { _run = false; _t.Join(); }
    }

    static void TestSyncEndToEnd()
    {
        H.Section("Two virtual laptops over real UDP: host-local playout vs a client whose clock is 7.65 s off (6 s)");
        const long clientClockOffset = 7_654_321;
        int port = FreePort();
        using var host = new HostStreamer(port) { SyncDelayMs = 150, SuggestedClientRole = ChannelMode.Right };
        var hostPo = new SyncPlayout { DelayMs = 150 };
        hostPo.SetOffset(true, 0);
        host.LocalSink = (in AudioHeader h, ReadOnlySpan<short> pcm) => hostPo.Push(h, pcm);
        host.Start();

        var clientPo = new SyncPlayout { DelayMs = 20 };     // the host's 150 ms must override this
        Func<long> clientClock = () => MonoClock.NowUs + clientClockOffset;
        using var client = new ClientReceiver("127.0.0.1", port, clientPo, "sync-test", clientClock);
        client.Start();
        using var clicks = new ToneGenerator(host, 0, 0, true);
        clicks.Start();

        var hostDev = new DeviceSim(hostPo, () => MonoClock.NowUs, 30_000, t => t);                         // host sound card: 30 ms
        var clientDev = new DeviceSim(clientPo, clientClock, 50_000, t => t - clientClockOffset);           // client sound card: 50 ms
        Thread.Sleep(6200);
        hostDev.Dispose(); clientDev.Dispose();

        var cs = client.GetStats();
        H.Check(cs.ClockValid && Math.Abs(cs.OffsetUs + clientClockOffset) < 1000, $"client measured the clock offset to within {Math.Abs(cs.OffsetUs + clientClockOffset)} us (link round trip {cs.RttUs} us)");
        var rep = host.GetReports();
        H.Check(rep.Count == 1 && !double.IsNaN(rep[0].HeadroomMs) && rep[0].HeadroomMs > 60 && rep[0].HeadroomMs < 120 && rep[0].Late + rep[0].Lost <= 2,
            rep.Count == 1 ? $"the host receives the client's status report (headroom {rep[0].HeadroomMs:F0} ms, late {rep[0].Late}, lost {rep[0].Lost})" : "the host receives the client's status report");
        H.Check(clientPo.DelayMs == 150 && client.HostSuggestedRole == ChannelMode.Right, "host's sync delay (150 ms) and suggested role (Right) reached the client");
        List<double> h = hostDev.ClickTimes, c = clientDev.ClickTimes;
        int n = Math.Min(h.Count, c.Count);
        double worst = 0; int compared = 0;
        for (int i = 0; i < n; i++)
        {
            // pair each host click with the nearest client click (they are 1 s apart)
            double best = c.OrderBy(x => Math.Abs(x - h[i])).First();
            if (i == 0) continue;                                    // first click happens while the controller is still locking
            worst = Math.Max(worst, Math.Abs(best - h[i])); compared++;
        }
        H.Check(compared >= 3 && worst < 1500, $"clicks leave the two virtual laptops within {worst:F0} us of each other ({compared} clicks compared, different device latencies and clocks)");
        H.Info($"host heard {h.Count} clicks, client heard {c.Count}; client stats: lost {clientPo.GetStats().Lost}, late {clientPo.GetStats().Late}, underruns {clientPo.GetStats().Underruns}");
    }
}
