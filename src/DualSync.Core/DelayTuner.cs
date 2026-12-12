namespace DualSync.Core;

/// <summary>
/// Finds the smallest sync delay that is still safe, once a second, from what the clients report.
///  - Any new late/lost packet, or headroom below LowHeadroomMs: raise the delay by StepUpMs at once.
///  - Headroom above HighHeadroomMs for CalmSecondsToLower seconds: lower it by half of the surplus (2..10 ms).
///  - In between: leave it alone.
/// After every change it waits CooldownSeconds so the (5 s) headroom measurement can catch up before judging again.
/// MinMs is the floor: about 12 ms in cable mode; in direct mode it is the user's calibrated delay, so the tuner may only raise
/// it (lowering it would play the other laptop before this laptop's own un-delayed sound).
/// </summary>
public sealed class DelayTuner
{
    public int MinMs { get; set; } = 12;
    public int MaxMs { get; set; } = 400;
    public int StepUpMs { get; set; } = 8;
    public double LowHeadroomMs { get; set; } = 6;
    public double TargetHeadroomMs { get; set; } = 14;
    public double HighHeadroomMs { get; set; } = 22;
    public int CalmSecondsToLower { get; set; } = 12;
    public int CooldownSeconds { get; set; } = 6;
    public int DelayMs { get; private set; }

    long _lastBad;
    bool _haveLast;
    int _calm, _cool;

    public DelayTuner(int startMs, int minMs = 12) { DelayMs = Math.Max(minMs, startMs); MinMs = minMs; }

    public void Reset(int startMs, int minMs)
    {
        MinMs = minMs;
        DelayMs = Math.Max(minMs, startMs);
        _calm = 0; _cool = CooldownSeconds; _haveLast = false;
    }

    /// <param name="worstHeadroomMs">smallest headroom of all clients, NaN if unknown</param>
    /// <param name="totalBad">sum of the late + lost counters of all clients</param>
    /// <returns>true if DelayMs changed</returns>
    public bool Update(double worstHeadroomMs, long totalBad)
    {
        bool grew = _haveLast && totalBad > _lastBad;
        _lastBad = totalBad; _haveLast = true;
        if (_cool > 0) { _cool--; if (!grew) return false; }

        int old = DelayMs;
        bool known = !double.IsNaN(worstHeadroomMs);
        if (grew || (known && worstHeadroomMs < LowHeadroomMs))
        {
            DelayMs = Math.Min(MaxMs, DelayMs + StepUpMs);
            _calm = 0;
        }
        else if (known && worstHeadroomMs > HighHeadroomMs)
        {
            if (++_calm >= CalmSecondsToLower)
            {
                int step = (int)Math.Clamp(Math.Round((worstHeadroomMs - TargetHeadroomMs) / 2), 2, 10);
                DelayMs = Math.Max(MinMs, DelayMs - step);
                _calm = 0;
            }
        }
        else _calm = 0;

        if (DelayMs != old) _cool = CooldownSeconds;
        return DelayMs != old;
    }
}
