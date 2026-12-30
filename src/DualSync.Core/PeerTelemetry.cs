using System.Buffers.Binary;

namespace DualSync.Core;

/// <summary>Optional versioned Hello suffix. Old receivers ignore it and old senders omit it.</summary>
public sealed record PeerTelemetry(ulong Speaker, bool Locked, double RttMs, double JitterMs,
    double ErrorMs, int RatePpm, double TrimMs, double TargetMs, uint Underruns)
{
    const int Size = 28;
    public int Append(Span<byte> packet, int offset)
    {
        var d = packet[offset..];
        d[0] = 0x53; d[1] = 1; d[2] = Locked ? (byte)1 : (byte)0;
        // The v2 reserved byte carries two decimal digits. Floor for negative
        // trims too, so the fractional remainder always lies in [0,9].
        int trim = (int)Math.Round(Math.Clamp(TrimMs, -300, 300) * 10);
        int target = (int)Math.Round(Math.Clamp(TargetMs, 0, 2000) * 10);
        int wholeTrim = (int)Math.Floor(trim / 10d);
        d[3] = (byte)(((trim - wholeTrim * 10) << 4) | (target % 10));
        BinaryPrimitives.WriteUInt64LittleEndian(d[4..], Speaker);
        BinaryPrimitives.WriteUInt16LittleEndian(d[12..], (ushort)Math.Clamp(Math.Round(RttMs*100), 0, 65535));
        BinaryPrimitives.WriteUInt16LittleEndian(d[14..], (ushort)Math.Clamp(Math.Round(JitterMs*100), 0, 65535));
        BinaryPrimitives.WriteInt16LittleEndian(d[16..], (short)Math.Clamp(Math.Round(ErrorMs*1000), -32767, 32767));
        BinaryPrimitives.WriteInt16LittleEndian(d[18..], (short)Math.Clamp(RatePpm, -4000, 4000));
        BinaryPrimitives.WriteInt16LittleEndian(d[20..], (short)wholeTrim);
        BinaryPrimitives.WriteUInt16LittleEndian(d[22..], (ushort)(target / 10));
        BinaryPrimitives.WriteUInt32LittleEndian(d[24..], Underruns);
        return offset + Size;
    }

    public static PeerTelemetry? Read(ReadOnlySpan<byte> hello)
    {
        if (!Protocol.TryParseHelloReport(hello, out _, out _, out _)) return null;
        var d = hello[(19 + hello[8])..];
        if (d.Length != Size || d[0] != 0x53 || d[1] != 1 || d[2] > 1 || (d[3] >> 4) > 9 || (d[3] & 15) > 9) return null;
        var result = new PeerTelemetry(BinaryPrimitives.ReadUInt64LittleEndian(d[4..]), d[2] != 0,
            BinaryPrimitives.ReadUInt16LittleEndian(d[12..]) / 100d,
            BinaryPrimitives.ReadUInt16LittleEndian(d[14..]) / 100d,
            BinaryPrimitives.ReadInt16LittleEndian(d[16..]) / 1000d,
            BinaryPrimitives.ReadInt16LittleEndian(d[18..]),
            (BinaryPrimitives.ReadInt16LittleEndian(d[20..]) * 10 + (d[3] >> 4)) / 10d,
            (BinaryPrimitives.ReadUInt16LittleEndian(d[22..]) * 10 + (d[3] & 15)) / 10d, BinaryPrimitives.ReadUInt32LittleEndian(d[24..]));
        return result.Speaker != 0 && result.TargetMs <= 2000 && Math.Abs(result.TrimMs) <= 300 &&
               Math.Abs(result.RatePpm) <= 4000 ? result : null;
    }
}
