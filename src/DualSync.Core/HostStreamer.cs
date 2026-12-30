using System.Net;
using System.Net.Sockets;

namespace DualSync.Core;

public sealed record ClientSnapshot(string Name, string Endpoint, double LastSeenAgoSec, double ConnectedForSec,
    PeerTelemetry? Telemetry = null, double HeadroomMs = double.NaN, uint Late = 0, uint Lost = 0);

/// <summary>Latest status a client sent with its Hello: headroom (ms, NaN = unknown) and cumulative late/lost packet counts.</summary>
public sealed record ClientReport(string Name, double HeadroomMs, uint Late, uint Lost, double AgeSec);

/// <summary>
/// Host side of DualSync. Owns one UDP socket. Clients announce themselves with Hello packets (sent every second),
/// the host registers their endpoint and sends them Audio packets. A client that is silent for 5 s is dropped.
/// PushPcm() is called by the capture thread with 48 kHz stereo int16 and may be called with any chunk size;
/// it is cut into fixed packets of PacketFrames frames.
/// </summary>
public sealed class HostStreamer : IDisposable
{
    sealed class ClientInfo
    {
        public required IPEndPoint Endpoint;
        public required Socket Via;
        public string Name = "";
        public long LastSeenUs;
        public long ConnectedUs;
        public short Headroom = Protocol.HeadroomUnknown;
        public uint Late, Lost;
        public long ReportUs;
        public PeerTelemetry? Telemetry;
    }

    readonly record struct Target(IPEndPoint Ep, Socket Via);

    const long ClientTimeoutUs = 5_000_000;

    readonly int _port, _packetFrames;
    readonly Func<long> _captureClock;
    uint _streamId = NewStreamId();
    static uint NewStreamId() => (uint)Random.Shared.NextInt64(1, uint.MaxValue);
    volatile int _syncDelayMs = 60;
    volatile byte _clientRole;
    volatile ProbeDelay? _probeDelay;
    sealed record Offsets(double Cushion, IReadOnlyDictionary<ulong,double> Speakers);
    volatile Offsets _offsets = new(0, new Dictionary<ulong,double>());

    public void SetSpeakerOffsets(double cushion, IReadOnlyDictionary<ulong,double> speakers) =>
        _offsets = new(Math.Clamp(cushion, 0, 300), new Dictionary<ulong,double>(speakers));

    public double TargetFor(ulong speaker)
    {
        var offsets = _offsets;
        double trim = Math.Clamp(offsets.Speakers.GetValueOrDefault(speaker), -300, 300);
        return Math.Round(Math.Clamp(_syncDelayMs + offsets.Cushion + trim, 10, 2000), 1);
    }

    public void SetProbeDelay(bool enabled) => _probeDelay = enabled ? new ProbeDelay() : null;
    readonly object _clientLock = new();
    readonly Dictionary<IPEndPoint, ClientInfo> _clients = new();
    volatile Target[] _targets = Array.Empty<Target>();

    // The IPv4 socket is the proven path and is never touched by the IPv6 code. IPv6 (link-local, instant on a cable) uses a second,
    // IPv6-only socket on the same port; if it cannot be created the host simply runs IPv4-only.
    Socket? _socket;
    Socket? _socket6;
    Thread? _rxThread, _rxThread6;
    volatile bool _running;

    // audio state (guarded by _audioLock)
    readonly object _audioLock = new();
    short[] _pending = new short[Protocol.DefaultPacketFrames * 2 * 8];
    int _pendingFrames;
    uint _seq;
    ulong _frameIndex;
    long _anchorUs, _windowMinUs;
    ulong _windowStart;
    ulong _totalFrames;
    bool _anchored;
    readonly byte[] _packet = new byte[Protocol.AudioHeaderSize + Protocol.MaxPacketFrames * 4];

    long _packetsSent, _bytesSent;
    volatile float _peak;

    public event Action<string>? ClientConnected;
    public event Action<string>? ClientDisconnected;

    public HostStreamer(int port = Protocol.DefaultPort, int packetFrames = Protocol.DefaultPacketFrames,
        Func<long>? captureClock = null)
    {
        if (packetFrames < 48 || packetFrames > Protocol.MaxPacketFrames)
            throw new ArgumentOutOfRangeException(nameof(packetFrames), $"must be 48..{Protocol.MaxPacketFrames}");
        _port = port;
        _packetFrames = packetFrames;
        _captureClock = captureClock ?? (() => MonoClock.NowUs);
    }

    /// <summary>Called for every audio packet the host produces (also when nobody is connected) - used for the host's own delayed playback.</summary>
    public delegate void PacketSink(in AudioHeader header, ReadOnlySpan<short> pcm);
    public PacketSink? LocalSink { get; set; }

    /// <summary>Total capture-to-speaker delay (ms) that every client (and the host's own playback) aims for. Sent to clients once a second.</summary>
    public int SyncDelayMs { get => _syncDelayMs; set => _syncDelayMs = Math.Clamp(value, 0, 2000); }
    /// <summary>Channel mode the host suggests to clients (normally the complement of its own).</summary>
    public ChannelMode SuggestedClientRole { get => (ChannelMode)_clientRole; set => _clientRole = (byte)value; }

    /// <summary>Name shown to clients that discover this host.</summary>
    public string HostName { get; set; } = Environment.MachineName;
    public uint StreamId => _streamId;
    public int Port => _port;
    public int ClientCount => _targets.Length;
    public long PacketsSent => Interlocked.Read(ref _packetsSent);
    public long BytesSent => Interlocked.Read(ref _bytesSent);

    /// <summary>Highest sample magnitude (0..1) pushed since the previous call.</summary>
    public float TakePeak() { var p = _peak; _peak = 0; return p; }

    public void Start()
    {
        var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            s.Bind(new IPEndPoint(IPAddress.Any, _port));
        }
        catch { s.Dispose(); throw; }
        DisableConnReset(s);
        s.ReceiveTimeout = 500;
        s.SendBufferSize = 512 * 1024;
        _socket = s;

        if (Net.V6Available)
        {
            try
            {
                var s6 = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp);
                try
                {
                    s6.DualMode = false;
                    s6.Bind(new IPEndPoint(IPAddress.IPv6Any, _port));
                    DisableConnReset(s6);
                    s6.ReceiveTimeout = 500;
                    s6.SendBufferSize = 512 * 1024;
                    _socket6 = s6;
                }
                catch { s6.Dispose(); }
            }
            catch { /* IPv6 not usable: IPv4 only */ }
        }

        _running = true;
        _rxThread = new Thread(() => RxLoop(s)) { IsBackground = true, Name = "DualSync host rx" };
        _rxThread.Start();
        if (_socket6 != null)
        {
            var s6 = _socket6;
            _rxThread6 = new Thread(() => RxLoop(s6)) { IsBackground = true, Name = "DualSync host rx (IPv6)" };
            _rxThread6.Start();
        }
    }

    internal static void DisableConnReset(Socket s)
    {
        // Windows reports ICMP "port unreachable" as a socket error on the next receive (WSAECONNRESET) - turn that off.
        try { s.IOControl((IOControlCode)(-1744830452), new byte[] { 0 }, null); } catch { /* not Windows */ }
    }

    /// <summary>Forget the sample clock; the next PushPcm starts a fresh timeline. Call when capture restarts.</summary>
    public void ResetTimeline()
    {
        lock (_audioLock) { _anchored = false; _pendingFrames = 0; _totalFrames = 0; _streamId = NewStreamId(); }
    }

    public IReadOnlyList<ClientSnapshot> GetClients()
    {
        long now = MonoClock.NowUs;
        lock (_clientLock)
            return _clients.Values.Select(c => new ClientSnapshot(c.Name, Net.Format(c.Endpoint),
                (now - c.LastSeenUs) / 1e6, (now - c.ConnectedUs) / 1e6,
                now - c.ReportUs < 3_000_000 ? c.Telemetry : null,
                c.Headroom == Protocol.HeadroomUnknown ? double.NaN : c.Headroom, c.Late, c.Lost)).ToList();
    }

    public IReadOnlyList<ClientReport> GetReports()
    {
        long now = MonoClock.NowUs;
        lock (_clientLock)
            return _clients.Values.Where(c => c.ReportUs != 0 && now - c.ReportUs < 3_000_000)
                .Select(c => new ClientReport(c.Name, c.Headroom == Protocol.HeadroomUnknown ? double.NaN : c.Headroom, c.Late, c.Lost, (now - c.ReportUs) / 1e6)).ToList();
    }

    // ---- audio in --------------------------------------------------------------------------------------------------

    public void PushPcm(ReadOnlySpan<short> stereo)
    {
        int frames = stereo.Length / 2;
        if (frames == 0) return;

        float peak = 0;
        for (int i = 0; i < frames * 2; i++) { int a = Math.Abs((int)stereo[i]); if (a > peak) peak = a; }
        peak /= 32768f;
        if (peak > _peak) _peak = peak;

        lock (_audioLock)
        {
            // Estimate frame zero from the earliest callback in each quarter
            // second of captured audio. A single late callback is usually
            // followed by extra samples. A missing block leaves a lasting gap.
            _totalFrames += (ulong)frames;
            long rawAnchor = _captureClock() - FramesToUs(_totalFrames);
            if (!_anchored)
            {
                _anchorUs = _windowMinUs = rawAnchor;
                _windowStart = 0;
                _frameIndex = 0;
                _anchored = true;
            }
            else
            {
                _anchorUs = Math.Min(_anchorUs, rawAnchor);
                _windowMinUs = Math.Min(_windowMinUs, rawAnchor);
                if (_totalFrames - _windowStart >= Protocol.SampleRate / 4)
                {
                    long gapUs = _windowMinUs - _anchorUs;
                    if (gapUs > 25_000)
                    {
                        // A discontinuity beyond the playout correction range
                        // needs a new stream so even a fully starved receiver
                        // accepts the new timeline. Drop any partial old packet.
                        _streamId = NewStreamId();
                        _pendingFrames = 0;
                        _frameIndex = 0;
                        _anchorUs = _windowMinUs + FramesToUs(_totalFrames - (ulong)frames);
                        _totalFrames = (ulong)frames;
                    }
                    else
                    {
                        // Slew at up to 4000 ppm regardless of callback size.
                        _anchorUs += Math.Min(gapUs, FramesToUs(_totalFrames - _windowStart) / 250);
                    }
                    _windowStart = _totalFrames;
                    _windowMinUs = long.MaxValue;
                }
            }
            if (_pending.Length < (_pendingFrames + frames) * 2)
                Array.Resize(ref _pending, (_pendingFrames + frames) * 2 * 2);
            stereo.CopyTo(_pending.AsSpan(_pendingFrames * 2));
            _pendingFrames += frames;

            int pos = 0;
            while (_pendingFrames - pos >= _packetFrames)
            {
                SendPacket(_pending.AsSpan(pos * 2, _packetFrames * 2));
                pos += _packetFrames;
            }
            if (pos > 0)
            {
                Array.Copy(_pending, pos * 2, _pending, 0, (_pendingFrames - pos) * 2);
                _pendingFrames -= pos;
            }
        }
    }

    static long FramesToUs(ulong frames) => (long)(frames * 1_000_000UL / Protocol.SampleRate);

    void SendPacket(ReadOnlySpan<short> pcm)
    {
        var targets = _targets;
        uint seq = _seq++;
        ulong fi = _frameIndex;
        _frameIndex += (ulong)_packetFrames;

        var hdr = new AudioHeader(_streamId, seq, fi, _anchorUs + FramesToUs(fi), (ushort)_packetFrames, Protocol.Channels, 0);
        LocalSink?.Invoke(hdr, pcm);
        if (targets.Length == 0) return;

        var delay = _probeDelay;
        int len = Protocol.WriteAudio(_packet, hdr, delay == null ? pcm : delay.Process(pcm));
        foreach (var t in targets)
        {
            try
            {
                t.Via.SendTo(_packet, 0, len, SocketFlags.None, t.Ep);
                Interlocked.Increment(ref _packetsSent);
                Interlocked.Add(ref _bytesSent, len);
            }
            catch (SocketException) { /* client vanished / network down: ignore, it will time out */ }
            catch (ObjectDisposedException) { return; }
        }
    }

    // ---- control in ------------------------------------------------------------------------------------------------

    void RxLoop(Socket sock)
    {
        var buf = new byte[2048];
        var ack = new byte[64];
        long lastPrune = 0;
        while (_running)
        {
            try
            {
                EndPoint remote = new IPEndPoint(sock.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0);
                int n = sock.ReceiveFrom(buf, ref remote);
                long rxUs = MonoClock.NowUs;
                HandleControl(buf.AsSpan(0, n), (IPEndPoint)remote, ack, rxUs, sock);
            }
            catch (SocketException ex) when (ex.SocketErrorCode is SocketError.TimedOut or SocketError.ConnectionReset or SocketError.MessageSize) { }
            catch (SocketException) { if (!_running) break; Thread.Sleep(50); }
            catch (ObjectDisposedException) { break; }

            long now = MonoClock.NowUs;
            if (now - lastPrune > 500_000) { lastPrune = now; Prune(now); }
        }
    }

    void HandleControl(ReadOnlySpan<byte> d, IPEndPoint from, byte[] ackBuf, long rxUs, Socket via)
    {
        if (!Protocol.TryGetType(d, out var type)) return;
        long now = MonoClock.NowUs;

        if (type == PacketType.Hello && Protocol.TryParseHello(d, out _, out var name))
        {
            bool isNew = false;
            var telemetry = PeerTelemetry.Read(d);
            lock (_clientLock)
            {
                if (!_clients.TryGetValue(from, out var c))
                {
                    c = new ClientInfo { Endpoint = from, Via = via, ConnectedUs = now };
                    _clients[from] = c;
                    isNew = true;
                }
                c.Name = name;
                c.Telemetry = telemetry;
                c.LastSeenUs = now;
                if (Protocol.TryParseHelloReport(d, out var hr, out var rl, out var rls)) { c.Headroom = hr; c.Late = rl; c.Lost = rls; c.ReportUs = now; }
                if (isNew) _targets = _clients.Values.Select(x => new Target(x.Endpoint, x.Via)).ToArray();
            }
            int targetTenths = (int)Math.Round(TargetFor(telemetry?.Speaker ?? 0) * 10);
            var info = new HelloAckInfo(_streamId, Protocol.SampleRate, Protocol.Channels, 16, (ushort)_packetFrames, now, (ushort)(targetTenths / 10), _clientRole, (byte)(targetTenths % 10));
            int len = Protocol.WriteHelloAck(ackBuf, info);
            try { via.SendTo(ackBuf, 0, len, SocketFlags.None, from); } catch (SocketException) { }
            if (isNew) ClientConnected?.Invoke($"{name} ({Net.Format(from)})");
        }
        else if (type == PacketType.Bye)
        {
            RemoveClient(from);
        }
        else if (type == PacketType.Ping && Protocol.TryParsePing(d, out var pseq, out var t1))
        {
            // t2 = when the datagram was received, t3 = just before the reply is sent
            int len = Protocol.WritePong(ackBuf, pseq, t1, rxUs, MonoClock.NowUs);
            try { via.SendTo(ackBuf, 0, len, SocketFlags.None, from); } catch (SocketException) { }
        }
        else if (type == PacketType.Discover && Protocol.TryParseDiscover(d, out _))
        {
            int len = Protocol.WriteOffer(ackBuf, (ushort)_port, _streamId, HostName);
            try { via.SendTo(ackBuf, 0, len, SocketFlags.None, from); } catch (SocketException) { }
        }
    }

    void RemoveClient(IPEndPoint ep)
    {
        string? label = null;
        lock (_clientLock)
        {
            if (_clients.Remove(ep, out var c))
            {
                _targets = _clients.Values.Select(x => new Target(x.Endpoint, x.Via)).ToArray();
                label = $"{c.Name} ({Net.Format(ep)})";
            }
        }
        if (label != null) ClientDisconnected?.Invoke(label);
    }

    void Prune(long now)
    {
        List<IPEndPoint>? dead = null;
        lock (_clientLock)
            foreach (var c in _clients.Values)
                if (now - c.LastSeenUs > ClientTimeoutUs) (dead ??= new()).Add(c.Endpoint);
        if (dead != null) foreach (var ep in dead) RemoveClient(ep);
    }

    public void Dispose()
    {
        if (!_running && _socket == null) return;
        _running = false;
        try
        {
            var bye = new byte[8];
            int len = Protocol.WriteBye(bye, 0);
            foreach (var t in _targets) try { t.Via.SendTo(bye, 0, len, SocketFlags.None, t.Ep); } catch { }
        }
        catch { }
        try { _socket?.Close(); } catch { }
        try { _socket6?.Close(); } catch { }
        _rxThread?.Join(1500);
        _rxThread6?.Join(1500);
        _socket = null;
        _socket6 = null;
    }
}
