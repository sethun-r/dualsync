namespace DualSync.Core;

/// <summary>
/// Estimates the offset between the host's clock and this (client) clock with the classic NTP exchange over UDP:
///   t1 = client send, t2 = host receive, t3 = host send, t4 = client receive (all MonoClock microseconds)
///   offset = ((t2 - t1) + (t3 - t4)) / 2      (host clock minus client clock)
///   rtt    = (t4 - t1) - (t3 - t2)
/// Samples with the smallest round-trip time are the most trustworthy (least queueing delay, least asymmetry), so the
/// estimate is the median of the four best samples of the last few seconds. Changes are slewed (at most 300 microseconds per
/// sample) so the playout controller never sees a sudden jump; only a clock step above 20 ms is applied at once.
/// The residual error is about half of the asymmetry between the forward and return path delays: ~0.1 ms on a cable, a
/// few ms on busy Wi-Fi. That error is NOT visible to this class, which is why the user-facing calibration exists.
/// </summary>
public sealed class ClockSync
{
    readonly record struct Sample(long AtUs, long RttUs, long OffsetUs);

    const long WindowUs = 6_000_000;
    const long MaxSlewPerSampleUs = 300;
    const long StepThresholdUs = 20_000;

    readonly object _lock = new();
    readonly List<Sample> _samples = new();
    int _deviant;

    public bool Valid { get; private set; }
    /// <summary>host clock minus client clock, microseconds</summary>
    public long OffsetUs { get; private set; }
    public long BestRttUs { get; private set; }
    public int Count { get { lock (_lock) return _samples.Count; } }

    /// <summary>Returns true when the estimate changed or became valid.</summary>
    public bool AddSample(long t1, long t2, long t3, long t4)
    {
        if (t4 < t1 || t3 < t2) return false;
        long rtt = (t4 - t1) - (t3 - t2);
        if (rtt < 0) rtt = 0;
        long offset = ((t2 - t1) + (t3 - t4)) / 2;
        lock (_lock)
        {
            // A sustained jump of the host/client clock relation (e.g. after a suspend): five consecutive probes that all disagree
            // with the current estimate by more than 20 ms mean the old samples are stale, so start collecting afresh.
            if (Valid && Math.Abs(offset - OffsetUs) > StepThresholdUs)
            {
                if (++_deviant >= 5) { _samples.Clear(); _deviant = 0; }
            }
            else _deviant = 0;
            _samples.Add(new Sample(t4, rtt, offset));
            _samples.RemoveAll(s => t4 - s.AtUs > WindowUs);
            if (_samples.Count > 96) _samples.RemoveRange(0, _samples.Count - 96);
            if (_samples.Count < 3) return false;

            var best = _samples.OrderBy(s => s.RttUs).Take(4).Select(s => s.OffsetUs).OrderBy(x => x).ToList();
            long target = best.Count % 2 == 1 ? best[best.Count / 2] : (best[best.Count / 2 - 1] + best[best.Count / 2]) / 2;
            BestRttUs = _samples.Min(s => s.RttUs);

            if (!Valid || Math.Abs(target - OffsetUs) > StepThresholdUs)
            {
                OffsetUs = target;
                Valid = true;
            }
            else
            {
                OffsetUs += Math.Clamp(target - OffsetUs, -MaxSlewPerSampleUs, MaxSlewPerSampleUs);
            }
            return true;
        }
    }

    public void Reset()
    {
        lock (_lock) { _samples.Clear(); Valid = false; OffsetUs = 0; BestRttUs = 0; _deviant = 0; }
    }
}
