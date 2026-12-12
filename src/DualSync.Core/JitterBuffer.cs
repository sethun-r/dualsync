namespace DualSync.Core;

public readonly record struct JitterStats(
    bool Started, bool Playing, double BufferedMs, long Received, long Lost, long Late, long Duplicates,
    long Underruns, long OverflowSkips, long Resyncs, long ConcealedFrames);

/// <summary>
/// Stage 1 jitter buffer. Producer = network thread (Push), consumer = audio device callback (Read).
///  - Packets are stored by sequence number, so reordering inside the window is repaired.
///  - Playback starts once TargetMs of audio is queued ("Buffering" -> "Playing").
///  - A packet that is missing while newer ones exist is treated as lost: its duration is filled with silence.
///  - If nothing is left to play (underrun) the output is silence and the buffer re-fills to TargetMs.
///  - If the queue grows beyond Target+100 ms (the client's clock is slower than the host's), the oldest audio is
///    dropped to get back to Target. Stage 3 replaces this audible skip with inaudible resampling.
/// Read() never blocks on the network and always fills the requested number of frames.
/// </summary>
public sealed class JitterBuffer : IPcmSource, IPacketSink
{
    const int Capacity = 512;          // packets (2.5 s at 5 ms packets)
    const int MaxPacketFrames = 512;
    const int ExtraHeadroomMs = 100;

    readonly object _lock = new();
    readonly short[]?[] _slots = new short[Capacity][];
    readonly int[] _slotFrames = new int[Capacity];
    readonly uint[] _slotSeq = new uint[Capacity];
    readonly bool[] _slotUsed = new bool[Capacity];
    readonly int _rate;

    bool _started, _playing;
    uint _streamId, _nextSeq, _highestSeq;
    int _offset, _packetFrames = Protocol.DefaultPacketFrames;
    int _targetFrames, _maxFrames, _targetMs;
    long _received, _lost, _late, _dups, _underruns, _skips, _resyncs, _concealed;

    public JitterBuffer(int targetMs = 80, int sampleRate = Protocol.SampleRate)
    {
        _rate = sampleRate;
        TargetMs = targetMs;
    }

    public int TargetMs
    {
        get { lock (_lock) return _targetMs; }
        set
        {
            lock (_lock)
            {
                _targetMs = Math.Clamp(value, 20, 1000);
                _targetFrames = _targetMs * _rate / 1000;
                _maxFrames = _targetFrames + ExtraHeadroomMs * _rate / 1000;
            }
        }
    }

    public void Reset()
    {
        lock (_lock) { _started = false; _playing = false; Array.Clear(_slotUsed); _offset = 0; }
    }

    int SpanFrames() => _started ? unchecked((int)(_highestSeq - _nextSeq + 1)) * _packetFrames - _offset : 0;

    void ResetLocked(uint streamId, uint firstSeq, int frames)
    {
        Array.Clear(_slotUsed);
        _started = true;
        _playing = false;
        _streamId = streamId;
        _nextSeq = firstSeq;
        _highestSeq = unchecked(firstSeq - 1);
        _offset = 0;
        _packetFrames = frames;
    }

    /// <summary>Called by the network thread. pcm = interleaved stereo int16, frames = frames in this packet.</summary>
    public void Push(uint streamId, uint seq, ReadOnlySpan<short> pcm, int frames)
    {
        if (frames <= 0 || frames > MaxPacketFrames || pcm.Length < frames * 2) return;
        lock (_lock)
        {
            if (!_started || streamId != _streamId) ResetLocked(streamId, seq, frames);

            int diff = unchecked((int)(seq - _nextSeq));
            if (diff < 0) { _late++; return; }
            if (diff >= Capacity - 1)
            {
                // far ahead of what we can store: the sender jumped (long stall); start over from this packet
                ResetLocked(streamId, seq, frames);
                _resyncs++;
            }

            int idx = (int)(seq % Capacity);
            if (_slotUsed[idx] && _slotSeq[idx] == seq) { _dups++; return; }

            var slot = _slots[idx] ??= new short[MaxPacketFrames * 2];
            pcm[..(frames * 2)].CopyTo(slot);
            _slotFrames[idx] = frames;
            _slotSeq[idx] = seq;
            _slotUsed[idx] = true;
            _received++;
            if (unchecked((int)(seq - _highestSeq)) > 0) _highestSeq = seq;

            if (SpanFrames() > _maxFrames)
            {
                while (SpanFrames() > _targetFrames && unchecked((int)(_highestSeq - _nextSeq)) >= 0)
                {
                    FreeSlot(_nextSeq);
                    _nextSeq++;
                    _offset = 0;
                }
                _skips++;
            }
        }
    }

    void FreeSlot(uint seq)
    {
        int idx = (int)(seq % Capacity);
        if (_slotUsed[idx] && _slotSeq[idx] == seq) _slotUsed[idx] = false;
    }

    /// <summary>Called by the audio thread. Always writes exactly 'frames' stereo frames into dst.</summary>
    public void Read(Span<short> dst, int frames)
    {
        lock (_lock)
        {
            int written = 0;
            if (!_started) { dst[..(frames * 2)].Clear(); return; }

            if (!_playing)
            {
                if (SpanFrames() >= _targetFrames) _playing = true;
                else { dst[..(frames * 2)].Clear(); return; }
            }

            while (written < frames)
            {
                int idx = (int)(_nextSeq % Capacity);
                bool present = _slotUsed[idx] && _slotSeq[idx] == _nextSeq;

                if (present)
                {
                    int pf = _slotFrames[idx];
                    int n = Math.Min(pf - _offset, frames - written);
                    _slots[idx].AsSpan(_offset * 2, n * 2).CopyTo(dst[(written * 2)..]);
                    written += n;
                    _offset += n;
                    if (_offset >= pf) { _slotUsed[idx] = false; _nextSeq++; _offset = 0; }
                }
                else if (unchecked((int)(_highestSeq - _nextSeq)) > 0)
                {
                    // packet lost (or too late) but newer audio exists: play silence for its duration
                    if (_offset == 0) _lost++;
                    int n = Math.Min(_packetFrames - _offset, frames - written);
                    dst.Slice(written * 2, n * 2).Clear();
                    written += n;
                    _offset += n;
                    _concealed += n;
                    if (_offset >= _packetFrames) { _nextSeq++; _offset = 0; }
                }
                else
                {
                    // nothing left: underrun. Output silence and re-buffer.
                    dst.Slice(written * 2, (frames - written) * 2).Clear();
                    _playing = false;
                    _underruns++;
                    return;
                }
            }
        }
    }

    void IPcmSource.Read(Span<short> dst, int frames, long heardAtUs) => Read(dst, frames);
    void IPacketSink.Push(in AudioHeader h, ReadOnlySpan<short> pcm) => Push(h.StreamId, h.Seq, pcm, h.Frames);

    public JitterStats GetStats()
    {
        lock (_lock)
            return new JitterStats(_started, _playing, SpanFrames() * 1000.0 / _rate, _received, _lost, _late, _dups,
                _underruns, _skips, _resyncs, _concealed);
    }
}
