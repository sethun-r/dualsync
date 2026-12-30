using System.Diagnostics;

namespace DualSync.Core;

/// <summary>Decoded 48 kHz interleaved stereo. Positions are frames, never bytes.</summary>
public interface IAudioTrack : IDisposable
{
    string Name { get; }
    long Position { get; }
    long Length { get; }
    int Read(Span<short> output);
    void Seek(long frame);
}

public sealed record NativeStatus(string Name, bool Playing, double Position, double Duration,
    bool TabActive, int BufferedMs, int Dropouts, string? Error);

/// <summary>One bounded queue between the browser's audio clock and the host clock.
/// A lagging browser gets silence and a short refill, never an unbounded backlog.</summary>
public sealed class TabQueue
{
    const int SamplesPerMs = Protocol.SampleRate / 1000 * 2;
    const int Prime = 32 * SamplesPerMs;
    readonly short[] _samples = new short[120 * SamplesPerMs];
    readonly object _gate = new();
    int _read, _count, _dropouts;
    bool _primed, _active;

    public (bool Active, int Buffered, int Dropouts) Status
    {
        get { lock (_gate) return (_active, _count / SamplesPerMs, _dropouts); }
    }

    public void Reset(bool active)
    {
        lock (_gate)
        {
            _read = _count = _dropouts = 0;
            _primed = false;
            _active = active;
            Array.Clear(_samples);
        }
    }

    public void Push(ReadOnlySpan<short> block)
    {
        if (block.IsEmpty || block.Length % 2 != 0 || block.Length > _samples.Length) return;
        lock (_gate)
        {
            if (!_active) return;
            if (_count + block.Length > _samples.Length)
            {
                // Skip old frames after browser scheduling stalls.
                _read = (_read + _count - Prime) % _samples.Length;
                _count = Prime;
                if (_count + block.Length > _samples.Length) _count = 0;
                _dropouts++;
            }
            int end = (_read + _count) % _samples.Length;
            int n = Math.Min(block.Length, _samples.Length - end);
            block[..n].CopyTo(_samples.AsSpan(end));
            block[n..].CopyTo(_samples);
            _count += block.Length;
        }
    }

    public void Read(Span<short> dst)
    {
        lock (_gate)
        {
            if (!_primed && _count < Prime) { dst.Clear(); return; }
            int n = Math.Min(dst.Length, _count);
            int first = Math.Min(n, _samples.Length - _read);
            _samples.AsSpan(_read, first).CopyTo(dst);
            _samples.AsSpan(0, n - first).CopyTo(dst[first..]);
            dst[n..].Clear();
            _read = (_read + n) % _samples.Length;
            _count -= n;
            _primed = n == dst.Length;
            if (!_primed) _dropouts++;
        }
    }
}

/// <summary>Single injection point for audio, test clicks and microphone calibration.
/// The same PCM frames go to the scheduled local speaker and the network.</summary>
public sealed class NativeBus : IDisposable
{
    readonly object _gate = new();
    readonly IPcmSource? _test;
    readonly HostStreamer _host;
    readonly Thread _thread;
    IAudioTrack? _track;
    AcousticProbe? _probe;
    volatile bool _stop;
    bool _playing;
    string? _error;
    public TabQueue? Tab { get; }

    public NativeBus(HostStreamer host, bool tab, IPcmSource? test = null)
    {
        _host = host;
        Tab = tab ? new TabQueue() : null;
        _test = test;
        _thread = new Thread(Run) { IsBackground = true, Name = "DualSync native audio", Priority = ThreadPriority.AboveNormal };
    }

    public void Start() => _thread.Start();

    public NativeStatus Status
    {
        get
        {
            lock (_gate)
            {
                var q = Tab?.Status ?? default;
                return new(_track?.Name ?? "", _playing, (_track?.Position ?? 0) / 48000d,
                    (_track?.Length ?? 0) / 48000d, q.Active, q.Buffered, q.Dropouts, _error);
            }
        }
    }

    public void Load(IAudioTrack track)
    {
        IAudioTrack? previous;
        lock (_gate)
        {
            if (_stop || Tab != null || _test != null || _probe != null)
            {
                track.Dispose();
                throw new InvalidOperationException("Choose the file player and turn off the test signal first.");
            }
            previous = _track;
            _track = track;
            _playing = false;
            _error = null;
        }
        previous?.Dispose();
    }

    public void SetPlaying(bool play)
    {
        lock (_gate)
        {
            if (_track == null || _stop || _probe != null) throw new InvalidOperationException("Choose a track before playing.");
            if (play && _track.Position >= _track.Length) _track.Seek(0);
            _playing = play;
            _error = null;
        }
    }

    public void Seek(double seconds)
    {
        lock (_gate)
        {
            if (_stop || _probe != null || _track == null || !double.IsFinite(seconds)) return;
            _track.Seek((long)Math.Clamp(seconds * Protocol.SampleRate, 0, _track.Length));
        }
    }

    public void Probe(bool enable)
    {
        lock (_gate)
        {
            if (enable && (_playing || _test != null)) throw new InvalidOperationException("Pause playback before calibration.");
            _probe = enable ? new AcousticProbe() : null;
        }
    }

    public void Fill(Span<short> samples)
    {
        lock (_gate)
        {
            if (Tab != null) Tab.Read(samples);
            else samples.Clear();
            var signal = (IPcmSource?)_probe ?? _test;
            if (signal != null) signal.Read(samples, samples.Length / 2, 0);
            else if (_playing && _track != null)
            {
                try
                {
                    int got = _track.Read(samples);
                    samples[(got * 2)..].Clear();
                    if (got < samples.Length / 2 || _track.Position >= _track.Length) _playing = false;
                }
                catch (Exception)
                {
                    _playing = false;
                    samples.Clear();
                    _error = "Could not decode this track. Check the file or try a PCM WAV.";
                }
            }
        }
    }

    void Run()
    {
        // Keep time flowing even before Play. The receiver can lock and fill
        // its buffer with silence before either speaker hears the first note.
        var block = new short[240 * 2];
        var clock = Stopwatch.StartNew();
        long due = 0;
        while (!_stop)
        {
            long now = clock.Elapsed.Ticks / 10;
            if (now < due) { Thread.Sleep(1); continue; }
            if (now - due > 100_000) { _host.ResetTimeline(); due = now; }
            Fill(block);
            if (!_stop) _host.PushPcm(block);
            due += 5000;
        }
    }

    public void Dispose()
    {
        _stop = true;
        if (_thread.IsAlive) _thread.Join();
        lock (_gate) { _track?.Dispose(); _track = null; }
        Tab?.Reset(false);
    }
}
