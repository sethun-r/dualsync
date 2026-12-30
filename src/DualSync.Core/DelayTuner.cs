namespace DualSync.Core;

/// <summary>
/// Runs once a second. Give each change time to reach the receivers and age out
/// the previous headroom window. More delay cannot restore a lost datagram.
/// Treat rising loss as a reason to increase delay only when spare audio is low.
/// </summary>
public sealed class DelayTuner
{
    public int MinMs { get; set; } = 12;
    public int MaxMs { get; set; } = 400;
    public const int MaxExtraMs = 64;
    public int CeilingMs => Math.Max(_selected, Math.Min(MaxMs, _selected + MaxExtraMs));
    public int StepUpMs { get; set; } = 8;
    public double LowHeadroomMs { get; set; } = 6;
    public double TargetHeadroomMs { get; set; } = 14;
    public double HighHeadroomMs { get; set; } = 22;
    public int CalmSecondsToLower { get; set; } = 12;
    public int CooldownSeconds { get; set; } = 6;
    public int DelayMs { get; private set; }

    long _lastBad;
    bool _haveLast;
    int _calm, _cool, _selected;

    public DelayTuner(int startMs, int minMs = 12)
    {
        Reset(startMs, minMs);
        _cool = 0;
    }

    public void Reset(int startMs, int minMs)
    {
        MinMs = minMs;
        _selected = DelayMs = Math.Max(minMs, startMs);
        _calm = 0; _cool = CooldownSeconds; _haveLast = false;
    }

    // Preserve the user's ceiling. A saved delay can only take as much
    // time away as the new link has available above the target headroom.
    public bool Restore(int learnedMs, double headroom)
    {
        if (DelayMs != _selected || learnedMs < MinMs || learnedMs > CeilingMs ||
            learnedMs == DelayMs || !double.IsFinite(headroom) ||
            (learnedMs < DelayMs && headroom - (DelayMs - learnedMs) < TargetHeadroomMs)) return false;
        DelayMs = learnedMs;
        _calm = 0; _cool = CooldownSeconds; _haveLast = false;
        return true;
    }

    /// <param name="worstHeadroomMs">smallest headroom of all clients, NaN if unknown</param>
    /// <param name="totalBad">sum of the late + lost counters of all clients</param>
    /// <returns>true if DelayMs changed</returns>
    public bool Update(double worstHeadroomMs, long totalBad)
    {
        bool grew = _haveLast && totalBad > _lastBad;
        _lastBad = totalBad; _haveLast = true;
        if (_cool > 0) { _cool--; return false; }
        if (!double.IsFinite(worstHeadroomMs)) { _calm = 0; return false; }

        int old = DelayMs;
        if (worstHeadroomMs < LowHeadroomMs || (grew && worstHeadroomMs <= HighHeadroomMs))
        {
            DelayMs = Math.Min(CeilingMs, DelayMs + StepUpMs);
            _calm = 0;
        }
        else if (!grew && worstHeadroomMs > HighHeadroomMs)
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
