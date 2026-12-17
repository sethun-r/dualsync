using System.Reflection;
using DualSync.Core;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace DualSync.Audio;

/// <summary>
/// Plays the jitter buffer's output on the default Windows playback device (WASAPI shared mode, event driven).
/// The stream is declared as 48 kHz / 16-bit / stereo; Windows' shared-mode engine converts it to the device format
/// if the device runs at something else.
/// </summary>
public sealed class AudioPlayer : IDisposable
{
    sealed class BufferProvider : IWaveProvider
    {
        readonly IPcmSource _source;
        short[] _scratch = new short[2048 * 2];
        int _peak;
        bool _prioritySet;
        double _anchorUs;
        long _framesOut;
        bool _anchored;
        public volatile float Volume = 1f;
        /// <summary>Size of the device buffer in frames and the engine/driver latency, probed after Init (0 = unknown).</summary>
        public int BufferFrames;
        public long StreamLatencyUs;
        public int FallbackBufferFrames;
        public WaveFormat WaveFormat { get; } = new WaveFormat(Protocol.SampleRate, 16, Protocol.Channels);

        public BufferProvider(IPcmSource source) => _source = source;

        public void InvalidatePlayback()
        {
            // Stop reporting a stale clock lock and headroom while WASAPI is down.
            if (_source is SyncPlayout scheduled) scheduled.Reset();
        }

        public void ResetClock()
        {
            _framesOut = 0;
            _anchored = _prioritySet = false;
            BufferFrames = 0;
            StreamLatencyUs = 0;
        }

        public float TakePeak() { int p = _peak; _peak = 0; return p / 32768f; }

        public int Read(byte[] buffer, int offset, int count)
        {
            if (!_prioritySet)
            {
                _prioritySet = true;
                try { Thread.CurrentThread.Priority = ThreadPriority.Highest; } catch { }
            }
            int frames = count / 4;
            if (_scratch.Length < frames * 2) _scratch = new short[frames * 2];

            // When will the first frame we write now leave the speaker?  now + (audio already queued in the device buffer) + engine latency.
            // NAudio asks for exactly the free part of the buffer, so queued = bufferFrames - frames.
            int bufFrames = BufferFrames > 0 ? BufferFrames : FallbackBufferFrames;
            long streamLat = BufferFrames > 0 ? StreamLatencyUs : 10_000;
            double queuedUs = Math.Max(0, bufFrames - frames) * 1e6 / Protocol.SampleRate;
            double raw = MonoClock.NowUs + queuedUs + streamLat;
            // Callbacks arrive with timing jitter; the sound card, however, consumes audio at a steady rate. Follow the steady
            // timeline (frames written so far) and let it creep toward the measurements slowly (this also tracks the card's clock drift).
            double predicted = _anchorUs + _framesOut * 1e6 / Protocol.SampleRate;
            if (!_anchored || Math.Abs(raw - predicted) > 40_000)
            {
                _anchorUs = raw - _framesOut * 1e6 / Protocol.SampleRate;
                _anchored = true;
            }
            else _anchorUs += (raw - predicted) * 0.02;
            long heardAt = (long)(_anchorUs + _framesOut * 1e6 / Protocol.SampleRate);

            _source.Read(_scratch, frames, heardAt);
            _framesOut += frames;

            float vol = Volume;
            int peak = 0;
            for (int i = 0; i < frames * 2; i++)
            {
                int s = _scratch[i];
                if (vol != 1f) { s = (int)Math.Clamp(s * vol, short.MinValue, short.MaxValue); _scratch[i] = (short)s; }
                int a = Math.Abs(s);
                if (a > peak) peak = a;
            }
            if (peak > _peak) _peak = peak;
            Buffer.BlockCopy(_scratch, 0, buffer, offset, frames * 4);
            return frames * 4;
        }
    }

    readonly BufferProvider _provider;
    readonly int _latencyMs;
    readonly object _gate = new();
    readonly MMDeviceEnumerator _enumerator = new();
    volatile WasapiOut? _out;
    MMDevice? _device;
    volatile bool _disposed;
    readonly EndpointRecovery _recovery;
    public string? Problem => _recovery.Problem;

    public string DeviceName { get; private set; } = "";
    public string EndpointId { get; private set; } = "";
    public bool RequireSelectedDevice { get; init; }
    public event Action<string>? EndpointOpened;
    public event Action<string>? Log;

    readonly string? _deviceId;

    /// <param name="source">SyncPlayout (scheduled playout) or JitterBuffer.</param>
    /// <param name="deviceId">Windows endpoint id of the output device; null or unknown = the default playback device.</param>
    public AudioPlayer(IPcmSource source, int latencyMs = 40, string? deviceId = null)
    {
        _provider = new BufferProvider(source);
        _provider.FallbackBufferFrames = latencyMs * Protocol.SampleRate / 1000;
        _latencyMs = latencyMs;
        _deviceId = string.IsNullOrWhiteSpace(deviceId) ? null : deviceId;
        _recovery = new EndpointRecovery(() =>
        {
            lock (_gate)
            {
                if (_disposed) return null;
                StartLocked();
                return $"Playback resumed on '{DeviceName}'.";
            }
        }, message => Log?.Invoke(message));
    }

    /// <summary>Output buffer and engine latency actually in use, for diagnostics.</summary>
    public string LatencyText { get; private set; } = "";

    /// <summary>Software gain, 0..2 (1 = unchanged). Windows' own volume still applies on top.</summary>
    public float Volume { get => _provider.Volume; set => _provider.Volume = Math.Clamp(value, 0f, 2f); }

    /// <summary>Peak output level (0..1) since the previous call.</summary>
    public float TakePeak() => _provider.TakePeak();

    public void Start()
    {
        lock (_gate) StartLocked();
    }

    void StartLocked()
    {
        StopLocked();
        try
        {
            _device = AudioDevices.Open(_enumerator, _deviceId, msg => Log?.Invoke(msg));
            if (RequireSelectedDevice && _device.ID != _deviceId)
                throw new InvalidOperationException("The selected audio device disconnected. Reconnect it or choose a different device.");
            DeviceName = _device.FriendlyName;
            EndpointId = _device.ID;
            _provider.ResetClock();
            // Take ownership before Init so a failed open also releases IAudioClient.
            var o = _out = new WasapiOut(_device, AudioClientShareMode.Shared, true, _latencyMs);
            o.PlaybackStopped += OnStopped;
            o.Init(_provider);
            ProbeLatency(o);
            EndpointOpened?.Invoke(EndpointId);
            o.Play();
        }
        catch (Exception ex)
        {
            StopLocked();
            throw new InvalidOperationException(EndpointRecovery.Explain("Playback", DeviceName, ex), ex);
        }
    }

    void ProbeLatency(WasapiOut o)
    {
        try
        {
            // NAudio keeps its AudioClient private; read buffer size and stream latency from it so the playout can know exactly
            // when audio leaves the speaker. If this ever fails the configured buffer plus a 10 ms guess is used instead.
            var f = typeof(WasapiOut).GetField("audioClient", BindingFlags.NonPublic | BindingFlags.Instance);
            if (f?.GetValue(o) is AudioClient ac)
            {
                _provider.BufferFrames = ac.BufferSize;
                _provider.StreamLatencyUs = ac.StreamLatency / 10;
                LatencyText = $"device buffer {_provider.BufferFrames * 1000.0 / Protocol.SampleRate:F0} ms, engine latency {_provider.StreamLatencyUs / 1000.0:F0} ms";
                return;
            }
        }
        catch (Exception ex) { Log?.Invoke("could not read output latency: " + ex.Message); }
        LatencyText = $"device buffer {_latencyMs} ms (estimated), engine latency assumed 10 ms";
    }

    void StopLocked()
    {
        var o = _out;
        _out = null;
        if (o != null)
        {
            o.PlaybackStopped -= OnStopped;
            try { o.Stop(); } catch { }
            try { o.Dispose(); } catch { }
        }
        try { _device?.Dispose(); } catch { }
        _device = null;
    }

    void OnStopped(object? sender, StoppedEventArgs e)
    {
        if (_disposed || !ReferenceEquals(sender, _out)) return;
        _provider.InvalidatePlayback();
        _recovery.Request(EndpointRecovery.Explain("Playback", DeviceName, e.Exception));
    }

    public void RequestRestart() => _recovery.Request();

    public void Dispose()
    {
        _disposed = true;
        _recovery.Dispose();
        lock (_gate) StopLocked();
        _enumerator.Dispose();
    }
}
