using System.Net;
using System.Net.Sockets;

namespace DualSync.Core;

public readonly record struct ReceiverStats(
    bool Connected, long PacketsReceived, long BytesReceived, long PacketsMissing, double JitterMs, uint StreamId, long BadPackets,
    bool ClockValid = false, long OffsetUs = 0, long RttUs = 0);

/// <summary>
/// Client side of DualSync. Sends a Hello every second (every 250 ms until the host answers), receives Audio packets
/// and hands them to the JitterBuffer. Because the Hello never stops, reconnecting after a host restart, a Wi-Fi drop or
/// a sleeping laptop needs no special code: the first Hello that gets through re-registers this client.
/// </summary>
public sealed class ClientReceiver : IDisposable
{
    readonly string _hostName;
    readonly int _port;
    readonly IPacketSink _sink;
    readonly SyncPlayout? _sync;
    readonly Func<long> _clock;
    uint _pingSeq;
    readonly string _clientName;
    readonly uint _clientId = (uint)Random.Shared.NextInt64(1, uint.MaxValue);

    Socket? _socket;
    IPEndPoint? _hostEp;
    Thread? _rx, _tx;
    volatile bool _running;
    long _lastRxUs = long.MinValue / 2;
    bool _wasConnected;

    long _packets, _bytes, _missing, _bad;
    uint _curStream;
    bool _haveSeq;
    uint _expectedSeq;
    long _prevArrivalUs, _prevHostUs;
    bool _havePrev;
    double _jitterUs;
    volatile uint _streamId;

    public event Action<bool>? ConnectionChanged;
    long _speaker;
    public ulong Speaker { get => (ulong)Interlocked.Read(ref _speaker); set => Interlocked.Exchange(ref _speaker, (long)value); }
    public string? LastError { get; private set; }
    public HelloAckInfo? HostInfo { get; private set; }
    public IPEndPoint? HostEndpoint => _hostEp;

    /// <param name="sink">SyncPlayout (clock-synchronized playout) or JitterBuffer (simple buffering).</param>
    /// <param name="clock">Local microsecond clock; defaults to MonoClock. Tests inject an offset clock to prove the sync works.</param>
    public ClientReceiver(string host, int port, IPacketSink sink, string? clientName = null, Func<long>? clock = null)
    {
        _hostName = host;
        _port = port;
        _sink = sink;
        _sync = sink as SyncPlayout;
        _clock = clock ?? (() => MonoClock.NowUs);
        _clientName = clientName ?? Environment.MachineName;
    }

    /// <summary>Estimated clock relationship to the host (updated ~8 times per second).</summary>
    public ClockSync Clock { get; } = new();
    /// <summary>Channel mode the host suggests for this client (complement of the host's own).</summary>
    public ChannelMode HostSuggestedRole { get; private set; }
    public double HostSyncDelayMs { get; private set; }

    public bool IsConnected => _clock() - Interlocked.Read(ref _lastRxUs) < 3_000_000;

    public ReceiverStats GetStats()
    {
        lock (this)
            return new ReceiverStats(IsConnected, _packets, _bytes, _missing, _jitterUs / 1000.0, _streamId, _bad, Clock.Valid, Clock.OffsetUs, Clock.BestRttUs);
    }

    public void Start()
    {
        if (!IPAddress.TryParse(_hostName, out var ip))
        {
            var all = Dns.GetHostAddresses(_hostName);
            ip = all.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
                 ?? all.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetworkV6 && Net.V6Available)
                 ?? throw new SocketException((int)SocketError.HostNotFound);
        }
        bool v6 = ip.AddressFamily == AddressFamily.InterNetworkV6;
        if (v6 && !Net.V6Available) throw new SocketException((int)SocketError.AddressFamilyNotSupported);

        // IPv4 hosts use the IPv4 socket exactly as before; an IPv6 host (e.g. fe80:: on a direct cable) gets an IPv6-only socket.
        var s = new Socket(v6 ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        if (v6) s.DualMode = false;
        s.Bind(new IPEndPoint(v6 ? IPAddress.IPv6Any : IPAddress.Any, 0));
        _hostEp = new IPEndPoint(ip, _port);
        HostStreamer.DisableConnReset(s);
        s.ReceiveTimeout = 500;
        s.ReceiveBufferSize = 512 * 1024;
        _socket = s;
        _running = true;
        _rx = new Thread(RxLoop) { IsBackground = true, Name = "DualSync client rx", Priority = ThreadPriority.AboveNormal };
        _tx = new Thread(TxLoop) { IsBackground = true, Name = "DualSync client hello" };
        _rx.Start();
        _tx.Start();
    }

    void TxLoop()
    {
        var buf = new byte[96];
        int sinceHello = int.MaxValue;
        while (_running)
        {
            try
            {
                bool conn0 = IsConnected;
                if (sinceHello >= (conn0 ? 1000 : 250))
                {
                    short hr = Protocol.HeadroomUnknown; uint late = 0, lost = 0;
                    if (_sync != null)
                    {
                        var ss = _sync.GetStats();
                        if (!double.IsNaN(ss.HeadroomMs)) hr = (short)Math.Clamp(Math.Round(ss.HeadroomMs), -2000, 2000);
                        late = (uint)Math.Min(ss.Late, uint.MaxValue); lost = (uint)Math.Min(ss.Lost, uint.MaxValue);
                    }
                    int len = Protocol.WriteHello(buf, _clientId, _clientName, hr, late, lost);
                    ulong speaker = Speaker;
                    if (_sync != null && speaker != 0)
                    {
                        var stats = _sync.GetStats();
                        var link = GetStats();
                        var telemetry = new PeerTelemetry(speaker, stats.Locked && link.ClockValid, link.RttUs / 1000d,
                            link.JitterMs, stats.ErrorMs, (int)Math.Round(stats.SpeedPpm), _sync.AdjustMs,
                            _sync.DelayMs, (uint)Math.Min(stats.Underruns, uint.MaxValue));
                        len = telemetry.Append(buf, len);
                    }
                    _socket!.SendTo(buf, 0, len, SocketFlags.None, _hostEp!);
                    sinceHello = 0;
                }
                // clock probe, 8 per second
                int pl = Protocol.WritePing(buf, _pingSeq++, _clock());
                _socket!.SendTo(buf, 0, pl, SocketFlags.None, _hostEp!);
            }
            catch (SocketException ex) { LastError = ex.SocketErrorCode.ToString(); }
            catch (ObjectDisposedException) { return; }

            bool conn = IsConnected;
            if (conn != _wasConnected) { _wasConnected = conn; ConnectionChanged?.Invoke(conn); }
            Thread.Sleep(125);
            sinceHello += 125;
        }
    }

    void RxLoop()
    {
        var buf = new byte[4096];
        var pcm = new short[Protocol.MaxFramesAccepted * 2];
        while (_running)
        {
            int n;
            EndPoint remote = new IPEndPoint(_socket!.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0);
            try { n = _socket!.ReceiveFrom(buf, ref remote); }
            catch (SocketException ex) when (ex.SocketErrorCode is SocketError.TimedOut or SocketError.ConnectionReset or SocketError.MessageSize) { continue; }
            catch (SocketException) { if (!_running) break; Thread.Sleep(50); continue; }
            catch (ObjectDisposedException) { break; }

            long now = _clock();
            if (!Net.SameEndpoint(remote, _hostEp)) continue;   // only accept datagrams from the host we asked
            var span = buf.AsSpan(0, n);
            if (!Protocol.TryGetType(span, out var type)) { lock (this) _bad++; continue; }

            switch (type)
            {
                case PacketType.Audio:
                    if (!Protocol.TryParseAudio(span, out var h, out var payload)) { lock (this) _bad++; break; }
                    Interlocked.Exchange(ref _lastRxUs, now);
                    Protocol.ReadPcm(payload, pcm);
                    _sink.Push(h, pcm.AsSpan(0, h.Frames * h.Channels));
                    OnAudioStats(h, n, now);
                    break;

                case PacketType.HelloAck:
                    if (Protocol.TryParseHelloAck(span, out var ack))
                    {
                        Interlocked.Exchange(ref _lastRxUs, now);
                        HostInfo = ack;
                        HostSuggestedRole = (ChannelMode)ack.ClientRole;
                        HostSyncDelayMs = ack.SyncDelayMs + ack.Fraction / 10d;
                        if (_sync != null && ack.SyncDelayMs > 0) _sync.DelayMs = HostSyncDelayMs;
                        LastError = (ack.SampleRate != Protocol.SampleRate || ack.Channels != Protocol.Channels)
                            ? $"Unsupported stream format {ack.SampleRate} Hz / {ack.Channels} ch" : null;
                    }
                    break;

                case PacketType.Pong:
                    if (Protocol.TryParsePong(span, out _, out var t1, out var t2, out var t3))
                    {
                        if (Clock.AddSample(t1, t2, t3, now)) _sync?.SetOffset(Clock.Valid, Clock.OffsetUs);
                    }
                    break;

                case PacketType.Bye:
                    Interlocked.Exchange(ref _lastRxUs, long.MinValue / 2);
                    break;
            }
        }
    }

    void OnAudioStats(in AudioHeader h, int bytes, long arrivalUs)
    {
        lock (this)
        {
            _packets++;
            _bytes += bytes;
            _streamId = h.StreamId;
            if (h.StreamId != _curStream) { _curStream = h.StreamId; _haveSeq = false; _havePrev = false; }

            int d = _haveSeq ? unchecked((int)(h.Seq - _expectedSeq)) : 0;
            if (d > 0) _missing += d;
            if (d >= 0)
            {
                _expectedSeq = h.Seq + 1;
                _haveSeq = true;
                // RFC 3550 style interarrival jitter: needs no synchronised clocks, only that the host timestamps advance steadily
                if (_havePrev)
                {
                    double dv = (arrivalUs - _prevArrivalUs) - (h.HostTimeUs - _prevHostUs);
                    _jitterUs += (Math.Abs(dv) - _jitterUs) / 16.0;
                }
                _prevArrivalUs = arrivalUs;
                _prevHostUs = h.HostTimeUs;
                _havePrev = true;
            }
        }
    }

    public void Dispose()
    {
        if (!_running && _socket == null) return;
        _running = false;
        try
        {
            var bye = new byte[8];
            int len = Protocol.WriteBye(bye, _clientId);
            _socket?.SendTo(bye, 0, len, SocketFlags.None, _hostEp!);
        }
        catch { }
        try { _socket?.Close(); } catch { }
        _rx?.Join(1500);
        _tx?.Join(1500);
        _socket = null;
    }
}
