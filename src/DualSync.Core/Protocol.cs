using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;

namespace DualSync.Core;

public enum PacketType : byte
{
    Hello = 1,     // client -> host, repeated every second (doubles as keep-alive)
    HelloAck = 2,  // host -> client, reply to every Hello
    Audio = 3,     // host -> client
    Bye = 4,       // either direction, courtesy goodbye
    Ping = 5,      // client -> host: clock-offset probe
    Pong = 6,      // host -> client: reply carrying the host's receive/send timestamps
    Discover = 7,  // client -> host (broadcast or unicast): "who is a DualSync host?"
    Offer = 8,     // host -> client: "I am, here is my name and port"
}

public readonly record struct AudioHeader(
    uint StreamId, uint Seq, ulong FrameIndex, long HostTimeUs, ushort Frames, byte Channels, byte Flags);

/// <summary>Which part of the stereo signal a laptop plays. Left/Right/Mono send that signal to BOTH of the laptop's speakers.</summary>
public enum ChannelMode : byte { Stereo = 0, Left = 1, Right = 2, Mono = 3 }

public readonly record struct HelloAckInfo(
    uint StreamId, uint SampleRate, byte Channels, byte BitsPerSample, ushort PacketFrames, long HostTimeUs,
    ushort SyncDelayMs = 0, byte ClientRole = 0, byte Fraction = 0);

/// <summary>Monotonic microsecond clock. Each machine has its own epoch; Stage 2 estimates the offset between them.</summary>
public static class MonoClock
{
    static readonly long Start = Stopwatch.GetTimestamp();
    public static long NowUs => Stopwatch.GetElapsedTime(Start).Ticks / 10; // 1 tick = 100 ns
}

/// <summary>
/// Wire format, all little-endian.
///   common header (4 B): magic 'D''S' (u16) | version (u8) | type (u8)
///   Audio (32 B header + PCM): streamId u32 | seq u32 | frameIndex u64 | hostTimeUs i64 | frames u16 | channels u8 | flags u8 | int16 PCM
///   Hello: clientId u32 | nameLen u8 | name (UTF-8, max 32) | headroomMs i16 | late u32 | lost u32
///   HelloAck (28 B): streamId u32 | sampleRate u32 | channels u8 | bits u8 | packetFrames u16 | hostTimeUs i64 | syncDelayMs u16 | suggestedClientRole u8 | fractionalDelayTenths u8
///   Ping (16 B): seq u32 | t1 i64 (client clock)      Pong (32 B): seq u32 | t1 i64 | t2 i64 (host rx time) | t3 i64 (host tx time)
///   Bye: clientId u32
///   Discover: nonce u32
///   Offer: port u16 | streamId u32 | nameLen u8 | name (UTF-8, max 32)
/// hostTimeUs is the host MonoClock time at which the first frame of the packet was captured. It is derived from the
/// running sample count (not from the jittery timing of capture callbacks), so it advances at exactly 48 kHz.
/// </summary>
public static class Protocol
{
    public const int DefaultPort = 47800;
    public const byte Version = 1;
    public const ushort Magic = 0x5344;
    public const int SampleRate = 48000;
    public const int Channels = 2;
    public const int DefaultPacketFrames = 240;   // 5 ms -> 992-byte datagrams, below the 1500-byte MTU (no IP fragmentation)
    public const int MaxPacketFrames = 360;       // 360 * 4 + 32 = 1472 bytes
    public const int MaxFramesAccepted = 512;
    public const int AudioHeaderSize = 32;
    public const int HelloAckSize = 28;
    public const int MaxNameBytes = 32;
    public const short HeadroomUnknown = short.MinValue;

    public static bool TryGetType(ReadOnlySpan<byte> d, out PacketType type)
    {
        type = 0;
        if (d.Length < 4) return false;
        if (BinaryPrimitives.ReadUInt16LittleEndian(d) != Magic || d[2] != Version) return false;
        type = (PacketType)d[3];
        return true;
    }

    static void WriteCommon(Span<byte> d, PacketType t)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(d, Magic);
        d[2] = Version;
        d[3] = (byte)t;
    }

    // ---- Audio ---------------------------------------------------------------------------------------------------

    public static int WriteAudio(Span<byte> d, in AudioHeader h, ReadOnlySpan<short> pcmInterleaved)
    {
        int samples = h.Frames * h.Channels;
        if (pcmInterleaved.Length < samples) throw new ArgumentException("pcm too short");
        int total = AudioHeaderSize + samples * 2;
        if (d.Length < total) throw new ArgumentException("destination too small");
        WriteCommon(d, PacketType.Audio);
        BinaryPrimitives.WriteUInt32LittleEndian(d[4..], h.StreamId);
        BinaryPrimitives.WriteUInt32LittleEndian(d[8..], h.Seq);
        BinaryPrimitives.WriteUInt64LittleEndian(d[12..], h.FrameIndex);
        BinaryPrimitives.WriteInt64LittleEndian(d[20..], h.HostTimeUs);
        BinaryPrimitives.WriteUInt16LittleEndian(d[28..], h.Frames);
        d[30] = h.Channels;
        d[31] = h.Flags;
        var body = d[AudioHeaderSize..];
        for (int i = 0; i < samples; i++)
            BinaryPrimitives.WriteInt16LittleEndian(body[(i * 2)..], pcmInterleaved[i]);
        return total;
    }

    public static bool TryParseAudio(ReadOnlySpan<byte> d, out AudioHeader h, out ReadOnlySpan<byte> payload)
    {
        h = default; payload = default;
        if (d.Length < AudioHeaderSize || !TryGetType(d, out var t) || t != PacketType.Audio) return false;
        var frames = BinaryPrimitives.ReadUInt16LittleEndian(d[28..]);
        byte ch = d[30];
        if (ch != Channels || frames == 0 || frames > MaxFramesAccepted) return false;
        if (d.Length != AudioHeaderSize + frames * ch * 2) return false;
        h = new AudioHeader(
            BinaryPrimitives.ReadUInt32LittleEndian(d[4..]),
            BinaryPrimitives.ReadUInt32LittleEndian(d[8..]),
            BinaryPrimitives.ReadUInt64LittleEndian(d[12..]),
            BinaryPrimitives.ReadInt64LittleEndian(d[20..]),
            frames, ch, d[31]);
        payload = d[AudioHeaderSize..];
        return true;
    }

    public static void ReadPcm(ReadOnlySpan<byte> payload, Span<short> dst)
    {
        int n = payload.Length / 2;
        for (int i = 0; i < n; i++) dst[i] = BinaryPrimitives.ReadInt16LittleEndian(payload[(i * 2)..]);
    }

    // ---- Hello / Ack / Bye -----------------------------------------------------------------------------------------

    /// <summary>
    /// Hello doubles as a once-a-second status report: after the name come headroom (ms of audio that was in hand beyond what the
    /// sound card needed, minimum over the last seconds), and the cumulative late and lost packet counts. The host uses these to find
    /// the smallest safe sync delay.
    /// </summary>
    public static int WriteHello(Span<byte> d, uint clientId, string name, short headroomMs = HeadroomUnknown, uint late = 0, uint lost = 0)
    {
        var nb = Encoding.UTF8.GetBytes(name ?? "");
        int n = Math.Min(nb.Length, MaxNameBytes);
        WriteCommon(d, PacketType.Hello);
        BinaryPrimitives.WriteUInt32LittleEndian(d[4..], clientId);
        d[8] = (byte)n;
        nb.AsSpan(0, n).CopyTo(d[9..]);
        int o = 9 + n;
        BinaryPrimitives.WriteInt16LittleEndian(d[o..], headroomMs);
        BinaryPrimitives.WriteUInt32LittleEndian(d[(o + 2)..], late);
        BinaryPrimitives.WriteUInt32LittleEndian(d[(o + 6)..], lost);
        return o + 10;
    }

    public static bool TryParseHelloReport(ReadOnlySpan<byte> d, out short headroomMs, out uint late, out uint lost)
    {
        headroomMs = HeadroomUnknown; late = 0; lost = 0;
        if (d.Length < 9 || !TryGetType(d, out var t) || t != PacketType.Hello) return false;
        int o = 9 + d[8];
        if (d[8] > MaxNameBytes || d.Length < o + 10) return false;
        headroomMs = BinaryPrimitives.ReadInt16LittleEndian(d[o..]);
        late = BinaryPrimitives.ReadUInt32LittleEndian(d[(o + 2)..]);
        lost = BinaryPrimitives.ReadUInt32LittleEndian(d[(o + 6)..]);
        return true;
    }

    public static bool TryParseHello(ReadOnlySpan<byte> d, out uint clientId, out string name)
    {
        clientId = 0; name = "";
        if (d.Length < 9 || !TryGetType(d, out var t) || t != PacketType.Hello) return false;
        int n = d[8];
        if (n > MaxNameBytes || d.Length < 9 + n) return false;
        clientId = BinaryPrimitives.ReadUInt32LittleEndian(d[4..]);
        name = Encoding.UTF8.GetString(d.Slice(9, n));
        return true;
    }

    public static int WriteHelloAck(Span<byte> d, in HelloAckInfo a)
    {
        WriteCommon(d, PacketType.HelloAck);
        BinaryPrimitives.WriteUInt32LittleEndian(d[4..], a.StreamId);
        BinaryPrimitives.WriteUInt32LittleEndian(d[8..], a.SampleRate);
        d[12] = a.Channels;
        d[13] = a.BitsPerSample;
        BinaryPrimitives.WriteUInt16LittleEndian(d[14..], a.PacketFrames);
        BinaryPrimitives.WriteInt64LittleEndian(d[16..], a.HostTimeUs);
        BinaryPrimitives.WriteUInt16LittleEndian(d[24..], a.SyncDelayMs);
        d[26] = a.ClientRole;
        d[27] = a.Fraction; // tenths of a millisecond, reserved as zero by v2
        return HelloAckSize;
    }

    public static bool TryParseHelloAck(ReadOnlySpan<byte> d, out HelloAckInfo a)
    {
        a = default;
        if (d.Length < HelloAckSize || !TryGetType(d, out var t) || t != PacketType.HelloAck || d[27] > 9) return false;
        a = new HelloAckInfo(
            BinaryPrimitives.ReadUInt32LittleEndian(d[4..]),
            BinaryPrimitives.ReadUInt32LittleEndian(d[8..]),
            d[12], d[13],
            BinaryPrimitives.ReadUInt16LittleEndian(d[14..]),
            BinaryPrimitives.ReadInt64LittleEndian(d[16..]),
            BinaryPrimitives.ReadUInt16LittleEndian(d[24..]),
            d[26], d[27]);
        return true;
    }

    public static int WriteBye(Span<byte> d, uint clientId)
    {
        WriteCommon(d, PacketType.Bye);
        BinaryPrimitives.WriteUInt32LittleEndian(d[4..], clientId);
        return 8;
    }

    // ---- Discovery -------------------------------------------------------------------------------------------------

    public static int WriteDiscover(Span<byte> d, uint nonce)
    {
        WriteCommon(d, PacketType.Discover);
        BinaryPrimitives.WriteUInt32LittleEndian(d[4..], nonce);
        return 8;
    }

    public static bool TryParseDiscover(ReadOnlySpan<byte> d, out uint nonce)
    {
        nonce = 0;
        if (d.Length < 8 || !TryGetType(d, out var t) || t != PacketType.Discover) return false;
        nonce = BinaryPrimitives.ReadUInt32LittleEndian(d[4..]);
        return true;
    }

    public static int WriteOffer(Span<byte> d, ushort port, uint streamId, string name)
    {
        var nb = Encoding.UTF8.GetBytes(name ?? "");
        int n = Math.Min(nb.Length, MaxNameBytes);
        WriteCommon(d, PacketType.Offer);
        BinaryPrimitives.WriteUInt16LittleEndian(d[4..], port);
        BinaryPrimitives.WriteUInt32LittleEndian(d[6..], streamId);
        d[10] = (byte)n;
        nb.AsSpan(0, n).CopyTo(d[11..]);
        return 11 + n;
    }

    public static bool TryParseOffer(ReadOnlySpan<byte> d, out ushort port, out uint streamId, out string name)
    {
        port = 0; streamId = 0; name = "";
        if (d.Length < 11 || !TryGetType(d, out var t) || t != PacketType.Offer) return false;
        int n = d[10];
        if (n > MaxNameBytes || d.Length < 11 + n) return false;
        port = BinaryPrimitives.ReadUInt16LittleEndian(d[4..]);
        streamId = BinaryPrimitives.ReadUInt32LittleEndian(d[6..]);
        name = Encoding.UTF8.GetString(d.Slice(11, n));
        return true;
    }

    // ---- Clock probes ----------------------------------------------------------------------------------------------

    public const int PingSize = 16, PongSize = 32;

    public static int WritePing(Span<byte> d, uint seq, long t1)
    {
        WriteCommon(d, PacketType.Ping);
        BinaryPrimitives.WriteUInt32LittleEndian(d[4..], seq);
        BinaryPrimitives.WriteInt64LittleEndian(d[8..], t1);
        return PingSize;
    }

    public static bool TryParsePing(ReadOnlySpan<byte> d, out uint seq, out long t1)
    {
        seq = 0; t1 = 0;
        if (d.Length < PingSize || !TryGetType(d, out var t) || t != PacketType.Ping) return false;
        seq = BinaryPrimitives.ReadUInt32LittleEndian(d[4..]);
        t1 = BinaryPrimitives.ReadInt64LittleEndian(d[8..]);
        return true;
    }

    public static int WritePong(Span<byte> d, uint seq, long t1, long t2, long t3)
    {
        WriteCommon(d, PacketType.Pong);
        BinaryPrimitives.WriteUInt32LittleEndian(d[4..], seq);
        BinaryPrimitives.WriteInt64LittleEndian(d[8..], t1);
        BinaryPrimitives.WriteInt64LittleEndian(d[16..], t2);
        BinaryPrimitives.WriteInt64LittleEndian(d[24..], t3);
        return PongSize;
    }

    public static bool TryParsePong(ReadOnlySpan<byte> d, out uint seq, out long t1, out long t2, out long t3)
    {
        seq = 0; t1 = t2 = t3 = 0;
        if (d.Length < PongSize || !TryGetType(d, out var t) || t != PacketType.Pong) return false;
        seq = BinaryPrimitives.ReadUInt32LittleEndian(d[4..]);
        t1 = BinaryPrimitives.ReadInt64LittleEndian(d[8..]);
        t2 = BinaryPrimitives.ReadInt64LittleEndian(d[16..]);
        t3 = BinaryPrimitives.ReadInt64LittleEndian(d[24..]);
        return true;
    }
}
