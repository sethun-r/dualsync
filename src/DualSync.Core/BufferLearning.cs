namespace DualSync.Core;

/// <summary>A single native speaker pair must stay healthy at one base delay
/// for 30 consecutive one-second samples before reusing that delay later.</summary>
public sealed class BufferLearning
{
    string? _pair;
    int _base, _delay, _stable;
    long _loss;
    bool _started;

    public void Clear()
    {
        _pair = null;
        _stable = 0;
        _started = false;
    }

    public (bool Restore, bool Save) Observe(string key, int selected, int delay,
        double headroom, long loss, bool playing, bool settled)
    {
        if (_pair != key || _base != selected)
        {
            Clear();
            _pair = key;
            _base = selected;
        }
        bool ready = settled && double.IsFinite(headroom);
        // Never jump to a remembered delay in the middle of a track.
        bool restore = ready && !playing && !_started;
        if (ready || playing) _started = true;
        if (!playing || !ready || headroom < 8 || delay != _delay || loss != _loss)
            _stable = 0;
        else if (_stable < 31) _stable++;
        _loss = loss;
        _delay = delay;
        return (restore, _stable == 30);
    }
}
