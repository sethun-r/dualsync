using DualSync.Core;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;

namespace DualSync.Audio;

/// <summary>Raises an event when the Windows default playback device changes (headphones plugged in, Bluetooth connected, ...).</summary>
public sealed class DefaultDeviceWatcher : IMMNotificationClient, IDisposable
{
    readonly MMDeviceEnumerator _enumerator = new();
    public event Action? DefaultRenderDeviceChanged;

    public DefaultDeviceWatcher() => _enumerator.RegisterEndpointNotificationCallback(this);

    // These callbacks arrive on COM threads: only raise the event, never do audio work here.
    public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
    {
        if (flow == DataFlow.Render && role == Role.Multimedia) DefaultRenderDeviceChanged?.Invoke();
    }
    public void OnDeviceAdded(string pwstrDeviceId) { }
    public void OnDeviceRemoved(string deviceId) { }
    public void OnDeviceStateChanged(string deviceId, DeviceState newState) { }
    public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }

    public void Dispose()
    {
        try { _enumerator.UnregisterEndpointNotificationCallback(this); } catch { }
        _enumerator.Dispose();
    }
}

/// <summary>Endless stream of digital silence in a given format.</summary>
sealed class SilenceWaveProvider : IWaveProvider
{
    public WaveFormat WaveFormat { get; }
    public SilenceWaveProvider(WaveFormat format) => WaveFormat = format;
    public int Read(byte[] buffer, int offset, int count)
    {
        Array.Clear(buffer, offset, count);
        return count;
    }
}

/// <summary>
/// NAudio's WasapiLoopbackCapture hard-codes a 100 ms buffer polled every ~50 ms, i.e. up to 50 ms of capture latency and
/// bursts of ten packets at once. This is the same loopback capture with a configurable (small) buffer.
/// </summary>
sealed class LowLatencyLoopbackCapture : WasapiCapture
{
    public LowLatencyLoopbackCapture(MMDevice device, int bufferMs) : base(device, false, bufferMs) { }
    protected override AudioClientStreamFlags GetAudioClientStreamFlags() => AudioClientStreamFlags.Loopback | base.GetAudioClientStreamFlags();
}

/// <summary>
/// Captures whatever Windows is sending to the default playback device (WASAPI loopback, no virtual cable needed),
/// converts it to 48 kHz stereo int16 and pushes it into a HostStreamer.
///
/// Two practical details that matter:
///  1. WASAPI loopback delivers no data while nothing is playing. To keep the stream (and its timeline) continuous,
///     a silent stream is rendered on the same device. It is inaudible and costs almost nothing.
///  2. If the default device changes or the device goes away, capture is restarted automatically on the new default.
/// </summary>
public sealed class LoopbackCapture : IDisposable
{
    readonly HostStreamer _streamer;
    readonly object _gate = new();
    readonly MMDeviceEnumerator _enumerator = new();
    WasapiCapture? _capture;
    WasapiOut? _keeper;
    MMDevice? _device;
    PcmConverter? _converter;
    volatile bool _disposed;
    int _restartPending;

    readonly int _captureBufferMs;

    public string DeviceName { get; private set; } = "";
    public string EndpointId { get; private set; } = "";
    public bool RequireSelectedDevice { get; init; }
    public string FormatText { get; private set; } = "";
    /// <summary>Capture buffer actually in use (the requested size, or a larger fallback if the driver refused it).</summary>
    public int CaptureBufferMs { get; private set; }
    public event Action<string>? Log;

    readonly string? _deviceId;

    /// <param name="deviceId">Endpoint whose playback is captured; null = the default playback device.</param>
    public LoopbackCapture(HostStreamer streamer, int captureBufferMs = 10, string? deviceId = null)
    {
        _streamer = streamer;
        _captureBufferMs = Math.Clamp(captureBufferMs, 10, 200);
        _deviceId = string.IsNullOrWhiteSpace(deviceId) ? null : deviceId;
    }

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

            // Keep the render endpoint "awake" so loopback keeps delivering (silent) packets.
            var mix = _device.AudioClient.MixFormat;
            var keeper = new WasapiOut(_device, AudioClientShareMode.Shared, true, 100);
            keeper.Init(new SilenceWaveProvider(mix.AsStandardWaveFormat()));
            keeper.Play();
            _keeper = keeper;

            // Try the requested buffer first, then larger ones if the driver rejects it.
            Exception? last = null;
            foreach (int ms in new[] { _captureBufferMs, 50, 100 }.Distinct())
            {
                var capture = new LowLatencyLoopbackCapture(_device, ms);
                try
                {
                    var wf = capture.WaveFormat;   // the device's shared-mode mix format
                    SampleKind kind = (wf.Encoding, wf.BitsPerSample) switch
                    {
                        (WaveFormatEncoding.IeeeFloat, 32) => SampleKind.Float32,
                        (WaveFormatEncoding.Pcm, 16) => SampleKind.Int16,
                        (WaveFormatEncoding.Pcm, 24) => SampleKind.Int24,
                        (WaveFormatEncoding.Pcm, 32) => SampleKind.Int32,
                        _ => throw new NotSupportedException($"Unsupported mix format: {wf}")
                    };
                    _converter = new PcmConverter(wf.SampleRate, wf.Channels, kind);
                    FormatText = $"{wf.SampleRate} Hz, {wf.Channels} ch, {wf.BitsPerSample}-bit {wf.Encoding}";
                    capture.DataAvailable += OnData;
                    capture.RecordingStopped += OnStopped;
                    _streamer.ResetTimeline();
                    capture.StartRecording();
                    _capture = capture;
                    CaptureBufferMs = ms;
                    return;
                }
                catch (NotSupportedException) { capture.Dispose(); throw; }
                catch (Exception ex)
                {
                    last = ex;
                    capture.DataAvailable -= OnData;
                    capture.RecordingStopped -= OnStopped;
                    try { capture.Dispose(); } catch { }
                    Log?.Invoke($"capture buffer {ms} ms rejected ({ex.Message}); trying a larger one");
                }
            }
            throw last ?? new InvalidOperationException("capture failed");
        }
        catch
        {
            StopLocked();
            throw;
        }
    }

    void StopLocked()
    {
        var cap = _capture; var keeper = _keeper;
        _capture = null; _keeper = null; _converter = null;
        if (cap != null)
        {
            cap.DataAvailable -= OnData;
            cap.RecordingStopped -= OnStopped;
            try { cap.StopRecording(); } catch { }
            try { cap.Dispose(); } catch { }
        }
        if (keeper != null)
        {
            try { keeper.Stop(); } catch { }
            try { keeper.Dispose(); } catch { }
        }
        try { _device?.Dispose(); } catch { }
        _device = null;
    }

    void OnData(object? sender, WaveInEventArgs e)
    {
        var conv = _converter;
        if (conv == null || e.BytesRecorded <= 0) return;
        try
        {
            var pcm = conv.Convert(e.Buffer.AsSpan(0, e.BytesRecorded));
            if (pcm.Length > 0) _streamer.PushPcm(pcm);
        }
        catch (Exception ex) { Log?.Invoke($"capture callback error: {ex.Message}"); }
    }

    void OnStopped(object? sender, StoppedEventArgs e)
    {
        if (_disposed) return;
        Log?.Invoke($"capture stopped unexpectedly ({e.Exception?.Message ?? "no error"}); restarting");
        RequestRestart();
    }

    /// <summary>Restart capture on the current default device (debounced, retries until it works).</summary>
    public void RequestRestart()
    {
        if (_disposed || Interlocked.Exchange(ref _restartPending, 1) == 1) return;
        Task.Run(async () =>
        {
            try
            {
                while (!_disposed)
                {
                    await Task.Delay(700);
                    try
                    {
                        lock (_gate) { if (_disposed) return; StartLocked(); }
                        Log?.Invoke($"capture running on '{DeviceName}' ({FormatText})");
                        return;
                    }
                    catch (Exception ex)
                    {
                        Log?.Invoke($"capture restart failed: {ex.Message}; retrying in 2 s");
                        await Task.Delay(2000);
                    }
                }
            }
            finally { Interlocked.Exchange(ref _restartPending, 0); }
        });
    }

    public void Dispose()
    {
        _disposed = true;
        lock (_gate) StopLocked();
        _enumerator.Dispose();
    }
}

public sealed record AudioDeviceInfo(string Id, string Name, bool IsDefault);

public static class AudioDevices
{
    public static List<AudioDeviceInfo> ListRender()
    {
        var res = new List<AudioDeviceInfo>();
        using var en = new MMDeviceEnumerator();
        string def = "";
        try { using var d = en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia); def = d.ID; } catch { }
        foreach (var d in en.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
        {
            res.Add(new AudioDeviceInfo(d.ID, d.FriendlyName, d.ID == def));
            d.Dispose();
        }
        return res;
    }

    /// <summary>Virtual audio cables (VB-CABLE, Voicemeeter, ...) used to route a PC's apps into DualSync.</summary>
    public static bool LooksVirtual(string name) =>
        name.Contains("CABLE", StringComparison.OrdinalIgnoreCase) || name.Contains("VB-Audio", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("Voicemeeter", StringComparison.OrdinalIgnoreCase) || name.Contains("Virtual", StringComparison.OrdinalIgnoreCase);

    /// <summary>Opens the device with the given id, or the default playback device if the id is empty or no longer exists.</summary>
    public static MMDevice Open(MMDeviceEnumerator en, string? id, Action<string>? log)
    {
        if (!string.IsNullOrWhiteSpace(id))
        {
            try { return en.GetDevice(id); }
            catch (Exception ex) { log?.Invoke($"selected audio device not available ({ex.Message}); using the default device"); }
        }
        return en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
    }
}
