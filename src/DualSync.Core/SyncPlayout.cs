namespace DualSync.Core;

public readonly record struct SyncStats(
    bool Locked, bool HaveData, double ErrorMs, double SpeedPpm, double AheadMs,
    long Received, long Lost, long Late, long Underruns, long HardResyncs, ChannelMode Mode, double HeadroomMs = double.NaN);

/// <summary>
/// Time-scheduled playout. Instead of "buffer N ms then play", every sample is played at a defined moment:
///
///     heard_time(sample) = host_capture_time(sample) - offset + SyncDelay + Adjust        (all on THIS PC's clock)
///
/// where offset = host clock minus this clock (from ClockSync; 0 for the host's own local playout), SyncDelay is chosen on
/// the host and shared with every client, and Adjust is the user's per-laptop fine calibration. Two laptops that obey the
/// same formula play the same sample at the same real moment, up to: (a) the clock-offset estimate error, (b) the error in
/// each laptop's estimate of its own output latency. (b) is why a calibration control exists.
///
/// Mechanics. The packet store is addressed by absolute frame index. The device callback tells us when its first frame will be
/// heard; from that we compute which frame index SHOULD be playing (target). A cursor (pos) tracks what we actually play.
/// Error = pos - target is low-pass filtered and turned into a resampling ratio of at most +-0.4 % (about 7 cents, inaudible
/// on music), which also absorbs the ppm-level mismatch between the sound card's clock and the system clock and between the host's
/// capture clock and the host's system clock. Errors above 25 ms (start, clock step, big setting change) are fixed by an
/// instant jump. A packet that is missing when its time comes is replaced by silence (lost); one that arrives after its time
/// is dropped (late); if the cursor outruns the newest received audio the output is silent (underrun) - raise the sync delay.
/// </summary>
public sealed class SyncPlayout : IPcmSource, IPacketSink
{
    const int Cap = 1024;
    const int MaxPacketFrames = 512;
    const double FramesPerUs = Protocol.SampleRate / 1e6;
    const double HardThresholdFrames = 1200;   // 25 ms
    public volatile DriftMode Response = DriftMode.Adaptive;
    public volatile int LimitPpm = 4000;
    double _jitterMs;

    readonly object _lock = new();
    readonly short[]?[] _slots = new short[Cap][];
    readonly bool[] _used = new bool[Cap];
    readonly uint[] _slotSeq = new uint[Cap];

    bool _have;
    uint _streamId, _seq0, _newestSeq;
    ulong _fi0, _newestEnd;
    int _pf;
    double _anchorUs;

    bool _offsetValid;
    long _offsetUs;

    volatile int _delayTenths = 600;
    volatile int _adjustTenths;
    volatile ChannelMode _mode = ChannelMode.Stereo;

    bool _cursorOk;
    double _pos, _errFilt, _ratio = 1.0;
    long _checkedK;
    long _received, _lost, _late, _under, _hard;
    double _winMin = double.MaxValue, _headroom = double.NaN;
    int _winFrames, _observedDelayTenths;
    float[] _src = new float[(512 + 8) * 2];

    /// <summary>Total delay from capture to speaker, set by the host (milliseconds).</summary>
    public double DelayMs { get => _delayTenths / 10d; set => _delayTenths = (int)Math.Round(Math.Clamp(value, 0, 2000) * 10); }
    /// <summary>User calibration for this laptop. Positive = play later.</summary>
    public double AdjustMs { get => _adjustTenths / 10d; set => _adjustTenths = (int)Math.Round(Math.Clamp(value, -500, 500) * 10); }
    public ChannelMode Mode { get => _mode; set => _mode = value; }

    /// <summary>Tell the playout how this PC's clock relates to the host's (host minus client, microseconds).</summary>
    public void SetOffset(bool valid, long hostMinusClientUs)
    {
        lock (_lock) { _offsetValid = valid; _offsetUs = hostMinusClientUs; }
    }

    public void Reset()
    {
        lock (_lock) { _have = false; _cursorOk = false; Array.Clear(_used); ClearHeadroom(); }
    }

    void StartStream(in AudioHeader h)
    {
        Array.Clear(_used);
        _have = true;
        _cursorOk = false;
        _streamId = h.StreamId;
        _seq0 = h.Seq;
        _fi0 = h.FrameIndex;
        _pf = h.Frames;
        _newestSeq = h.Seq;
        _newestEnd = h.FrameIndex;
        _errFilt = _jitterMs = 0;
        _ratio = 1.0;
        ClearHeadroom();
    }

    void ClearHeadroom()
    {
        _winMin = double.MaxValue;
        _headroom = double.NaN;
        _winFrames = 0;
    }

    public void Push(in AudioHeader h, ReadOnlySpan<short> pcm)
    {
        if (h.Frames == 0 || h.Frames > MaxPacketFrames || pcm.Length < h.Frames * 2) return;
        lock (_lock)
        {
            if (!_have || h.StreamId != _streamId) StartStream(h);
            if (h.Frames != _pf) return;
            if (unchecked((int)(h.Seq - _seq0)) < 0) { _late++; return; }
            ulong end = h.FrameIndex + (ulong)h.Frames;
            if (_cursorOk && (double)end <= Math.Floor(_pos)) { _late++; return; }

            _anchorUs = h.HostTimeUs - (double)h.FrameIndex / FramesPerUs;
            int idx = (int)(h.Seq % Cap);
            if (_used[idx] && _slotSeq[idx] == h.Seq) return;
            var slot = _slots[idx] ??= new short[MaxPacketFrames * 2];
            pcm[..(h.Frames * 2)].CopyTo(slot);
            _slotSeq[idx] = h.Seq;
            _used[idx] = true;
            _received++;
            if (end > _newestEnd) { _newestEnd = end; _newestSeq = h.Seq; }
        }
    }

    bool Present(long k)
    {
        if (k < 0) return false;
        uint seq = unchecked(_seq0 + (uint)k);
        int idx = (int)(seq % Cap);
        return _used[idx] && _slotSeq[idx] == seq;
    }

    void Fetch(long first, int count)
    {
        if (_src.Length < count * 2) _src = new float[count * 2 * 2];
        int i = 0;
        while (i < count)
        {
            long rel = first + i - (long)_fi0;
            if (rel < 0)
            {
                long n = Math.Min(-rel, count - i);
                Array.Clear(_src, i * 2, (int)n * 2);
                i += (int)n;
                continue;
            }
            long k = rel / _pf;
            int off = (int)(rel % _pf);
            int run = Math.Min(_pf - off, count - i);
            uint seq = unchecked(_seq0 + (uint)k);
            int idx = (int)(seq % Cap);
            if (_used[idx] && _slotSeq[idx] == seq)
            {
                var sl = _slots[idx]!;
                int baseIn = off * 2, baseOut = i * 2;
                for (int r = 0; r < run * 2; r++) _src[baseOut + r] = sl[baseIn + r] / 32768f;
            }
            else Array.Clear(_src, i * 2, run * 2);
            i += run;
        }
    }

    public void Read(Span<short> dst, int frames, long heardAtUs)
    {
        lock (_lock)
        {
            if (!_have || !_offsetValid) { dst[..(frames * 2)].Clear(); return; }

            int delay = _delayTenths + _adjustTenths;
            if (delay != _observedDelayTenths)
            {
                ClearHeadroom();
                _observedDelayTenths = delay;
            }
            double hostUs = heardAtUs + _offsetUs - delay * 100.0;
            double target = (hostUs - _anchorUs) * FramesPerUs;

            if (!_cursorOk)
            {
                _pos = target;
                _errFilt = _jitterMs = 0;
                _ratio = 1.0;
                _checkedK = (long)Math.Floor((target - _fi0) / _pf) - 1;
                _cursorOk = true;
            }

            double err = _pos - target;
            if (Math.Abs(err) > HardThresholdFrames)
            {
                _pos = target;
                _errFilt = _jitterMs = 0;
                _hard++;
                ClearHeadroom();
                _checkedK = (long)Math.Floor((target - _fi0) / _pf) - 1;
            }
            else
            {
                // Time-based filtering is invariant to the WASAPI callback size.
                double dt = frames / (double)Protocol.SampleRate;
                _errFilt += (err - _errFilt) * (1 - Math.Exp(-dt / 0.095));
                _jitterMs += (Math.Abs(err - _errFilt) / 48 - _jitterMs) * (1 - Math.Exp(-dt / 0.4));
            }
            _ratio = SpeakerTiming.Rate(Response, _errFilt / 48, _jitterMs, LimitPpm);

            // Keep the current and previous 2.5 s minima. Count audio frames,
            // since a fixed number of callbacks can cover very different times.
            double look = ((double)_newestEnd - (_pos + frames * _ratio)) / 48.0;
            if (look < _winMin) _winMin = look;
            _winFrames += frames;
            if (_winFrames >= Protocol.SampleRate * 5 / 2)
            {
                _headroom = _winMin; _winMin = double.MaxValue; _winFrames = 0;
            }

            long first = (long)Math.Floor(_pos) - 1;
            int count = (int)Math.Ceiling(frames * _ratio) + 5;
            Fetch(first, count);

            var mode = _mode;
            for (int j = 0; j < frames; j++)
            {
                double p = _pos + j * _ratio - first;
                int i0 = (int)p;
                float t = (float)(p - i0);
                float l = Cubic(0, i0, t);
                float r = Cubic(1, i0, t);
                switch (mode)
                {
                    case ChannelMode.Left: r = l; break;
                    case ChannelMode.Right: l = r; break;
                    case ChannelMode.Mono: l = r = (l + r) * 0.5f; break;
                }
                dst[j * 2] = ToShort(l);
                dst[j * 2 + 1] = ToShort(r);
            }
            _pos += frames * _ratio;

            // accounting: packets whose time has now passed
            long kNow = (long)Math.Floor((_pos - _fi0) / _pf);
            long newestK = unchecked((int)(_newestSeq - _seq0));
            for (long k = _checkedK + 1; k < kNow; k++)
                if (k >= 0 && k < newestK && !Present(k)) _lost++;
            if (kNow - 1 > _checkedK) _checkedK = kNow - 1;
            if (_pos > _newestEnd) _under++;
        }
    }

    float Cubic(int ch, int i0, float t)
    {
        float p0 = _src[(i0 - 1) * 2 + ch], p1 = _src[i0 * 2 + ch], p2 = _src[(i0 + 1) * 2 + ch], p3 = _src[(i0 + 2) * 2 + ch];
        return p1 + 0.5f * t * (p2 - p0 + t * (2f * p0 - 5f * p1 + 4f * p2 - p3 + t * (3f * (p1 - p2) + p3 - p0)));
    }

    static short ToShort(float v)
    {
        if (float.IsNaN(v)) return 0;
        return (short)MathF.Round(Math.Clamp(v, -1f, 1f) * 32767f);
    }

    double CurrentHeadroom()
    {
        double w = _winMin == double.MaxValue ? double.NaN : _winMin;
        double r = double.IsNaN(_headroom) ? w : (double.IsNaN(w) ? _headroom : Math.Min(_headroom, w));
        return double.IsNaN(r) ? r : Math.Max(-500, r);   // a stream that is entirely late would otherwise report an ever-growing negative number
    }

    public SyncStats GetStats()
    {
        lock (_lock)
            return new SyncStats(_offsetValid && _have && _cursorOk, _have, _errFilt / 48.0, (_ratio - 1.0) * 1e6,
                _have ? ((double)_newestEnd - _pos) / 48.0 : 0, _received, _lost, _late, _under, _hard, _mode, CurrentHeadroom());
    }
}
