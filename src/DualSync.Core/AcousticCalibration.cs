namespace DualSync.Core;

/// <summary>
/// A short audible sweep travels through the same loopback, transport and playout as music.
/// During this test only, the network copy follows the host copy by a known number of FRAMES.
/// Subtracting that spacing cancels the microphone's latency, including any startup delay.
/// </summary>
public sealed class AcousticProbe : IPcmSource
{
    public const int SeparationMs = 650;
    public const int DurationMs = 9000;
    public const int MaxGapMs = 350;
    public const int Rate = Protocol.SampleRate / 1000;
    static readonly int[] Starts = { 450, 2120, 4030, 5850 };
    static readonly short[] Sweep = MakeSweep();
    int _position, _burst;

    static short[] MakeSweep()
    {
        var result = new short[Rate * 36];
        for (int i = 0; i < result.Length; i++)
        {
            double t = (double)i / Protocol.SampleRate;
            double phase = 2 * Math.PI * (750 * t + 0.5 * (4350 - 750) * t * t / 0.036);
            double edge = Math.Min(1, Math.Min(i, result.Length - 1 - i) / (4.0 * Rate));
            result[i] = (short)Math.Round(6100 * Math.Sin(phase) * edge);
        }
        return result;
    }

    public void Read(Span<short> dst, int frames, long heardAtUs)
    {
        dst[..(frames * 2)].Clear();
        for (int f = 0; f < frames && _burst < Starts.Length; f++, _position++)
        {
            int i = _position - Starts[_burst] * Rate;
            if (i < 0) continue;
            dst[2 * f] = dst[2 * f + 1] = Sweep[i];
            if (i == Sweep.Length - 1) _burst++;
        }
    }

    public sealed record Result(double GapMs, int Pairs, double SpreadMs);
    readonly record struct Hit(double At, double Score);

    // Analyze 48 kHz mono, in memory only. A normalized matched filter rejects loud
    // unrelated sounds and works at different speaker gains and either polarity.
    public static Result Measure(ReadOnlySpan<short> mono, CancellationToken cancel = default)
    {
        const int decimate = 4, samplesPerMs = Rate / decimate;
        static double[] Reduce(ReadOnlySpan<short> samples)
        {
            var output = new double[samples.Length / decimate];
            for (int j = 0, i = 0; j < output.Length; j++, i += decimate)
                output[j] = (samples[i] + samples[i+1] + samples[i+2] + samples[i+3]) / 4d;
            return output;
        }
        if (mono.Length < 5000 * Rate) throw new InvalidOperationException("Too little microphone audio. Check Windows microphone access and retry.");
        double[] audio = Reduce(mono[..Math.Min(mono.Length, DurationMs * Rate)]);
        double[] probe = Reduce(Sweep);
        double norm = probe.Sum(x => x*x), energy = audio.Take(probe.Length).Sum(x => x*x);
        var hits = new List<Hit>();
        for (int i = 0; i + probe.Length <= audio.Length; i++)
        {
            if ((i & 1023) == 0) cancel.ThrowIfCancellationRequested();
            if (i > 0)
            {
                double old = audio[i-1], next = audio[i+probe.Length-1];
                energy += next*next - old*old;
            }
            if (energy < probe.Length * 16) continue;
            double dot = 0;
            for (int j = 0; j < probe.Length; j++) dot += audio[i+j] * probe[j];
            double score = Math.Abs(dot) / Math.Sqrt(norm * energy);
            if (score < 0.21) continue;
            var hit = new Hit(i / (double)samplesPerMs, score);
            if (hits.Count == 0 || hit.At - hits[^1].At > 65) hits.Add(hit);
            else if (score > hits[^1].Score) hits[^1] = hit;
        }

        // Search for the non-uniform four-pair pattern. Require at least three
        // independent measurements. Never infer a correction from a single echo.
        Result? best = null;
        double quality = 0;
        foreach (var a in hits)
        foreach (var b in hits)
        {
            double gap = b.At - a.At - SeparationMs;
            if (Math.Abs(gap) > MaxGapMs) continue;
            for (int origin = 0; origin < 2; origin++)
            {
                double start = a.At - Starts[origin];
                if (start < -250 || start > 2300) continue;
                var offsets = new List<double>();
                double confidence = 0;
                foreach (int when in Starts)
                {
                    var host = hits.Where(h => Math.Abs(h.At - start - when) < 14).OrderByDescending(h => h.Score).FirstOrDefault();
                    if (host.Score == 0) continue;
                    var guest = hits.Where(h => Math.Abs(h.At - host.At - SeparationMs - gap) <= 4).OrderByDescending(h => h.Score).FirstOrDefault();
                    if (guest.Score == 0) continue;
                    offsets.Add(guest.At - host.At - SeparationMs);
                    confidence += Math.Min(host.Score, guest.Score);
                }
                if (offsets.Count < 3) continue;
                offsets.Sort();
                double spread = offsets[^1] - offsets[0];
                if (spread > 5 || confidence <= quality) continue;
                double median = (offsets[(offsets.Count - 1) / 2] + offsets[offsets.Count / 2]) / 2;
                if (Math.Abs(median) > MaxGapMs) continue;
                best = new Result(Math.Round(median, 2), offsets.Count, Math.Round(spread, 2));
                quality = confidence;
            }
        }
        return best ?? throw new InvalidOperationException("Couldn’t hear three consistent pairs. Check both volumes, turn off mic noise suppression and retry in a quiet room.");
    }
}

/// <summary>Exact, packet-size independent delay on the transmitted copy only.</summary>
public sealed class ProbeDelay
{
    readonly short[] _ring = new short[AcousticProbe.SeparationMs * AcousticProbe.Rate * 2];
    readonly short[] _block = new short[Protocol.MaxPacketFrames * 2];
    int _cursor;
    public ReadOnlySpan<short> Process(ReadOnlySpan<short> pcm)
    {
        for (int i = 0; i < pcm.Length; i++)
        {
            _block[i] = _ring[_cursor];
            _ring[_cursor] = pcm[i];
            if (++_cursor == _ring.Length) _cursor = 0;
        }
        return _block.AsSpan(0, pcm.Length);
    }
}
