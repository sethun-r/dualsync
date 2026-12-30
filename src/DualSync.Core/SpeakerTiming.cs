using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace DualSync.Core;

public enum DriftMode { Adaptive, Gentle, Responsive }

public sealed record SpeakerProfile(string Key, string Label, double TrimMs, DateTime UpdatedUtc,
    double? LastGapMs = null, int Pairs = 0, double? PreviousTrimMs = null,
    int? LearnedMs = null, int? SelectedMs = null);

public static class SpeakerTiming
{
    // Raw endpoint names and IDs remain local. Windows' default is resolved to
    // the real endpoint before hashing so plugging in a headset changes profile.
    public static ulong Id(string machine, string? endpoint) => string.IsNullOrWhiteSpace(endpoint) ? 0 :
        BinaryPrimitives.ReadUInt64LittleEndian(SHA256.HashData(Encoding.UTF8.GetBytes(machine + "\n" + endpoint)));

    public static string ClientKey(ulong output) => $"speaker-{output:X16}";
    public static string PairKey(ulong host, ulong guest, bool local, bool cable) =>
        $"pair-{host:X16}-{guest:X16}-{(local ? "buffered" : "direct")}-{(cable ? "cable" : "network")}";

    // Signed trim is relative to the host. Delay the faster path. With no
    // delayed host path the client can only advance into its unused buffer.
    public static double Cushion(IEnumerable<double> trims, bool local) =>
        local ? Math.Max(0, -trims.DefaultIfEmpty(0).Min()) : 0;

    public static double Correct(double current, double gap, bool local, double headroom, int delay)
    {
        if (!double.IsFinite(gap) || Math.Abs(gap) > AcousticProbe.MaxGapMs)
            throw new ArgumentOutOfRangeException(nameof(gap));
        double trim = Math.Round(current - gap, 1, MidpointRounding.AwayFromZero);
        if (!local && trim < current)
        {
            int safe = double.IsFinite(headroom) ? (int)Math.Clamp(Math.Floor(headroom - 10), 0, 600) : 0;
            trim = Math.Max(trim, Math.Max(current - safe, 10 - delay));
        }
        return Math.Round(Math.Clamp(trim, -300, 300), 1);
    }

    // Feedback gain is low near lock, increases for persistent displacement
    // and backs off when callback jitter dominates the filtered error.
    public static double Rate(DriftMode mode, double errorMs, double jitterMs, int limitPpm)
    {
        if (Math.Abs(errorMs) < 0.0625) return 1;
        double tau = mode switch
        {
            DriftMode.Gentle => 2.8,
            DriftMode.Responsive => 0.6,
            _ => 0.65 + 1.35 / (1 + Math.Abs(errorMs) * 2) + Math.Clamp(jitterMs, 0, 1.5)
        };
        double max = Math.Clamp(limitPpm, 500, 4000) / 1e6;
        return 1 - Math.Clamp(errorMs / (1000 * tau), -max, max);
    }
}
