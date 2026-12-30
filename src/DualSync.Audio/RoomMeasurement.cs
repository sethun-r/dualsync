using DualSync.Core;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace DualSync.Audio;

public static class RoomMeasurement
{
    public static List<AudioDeviceInfo> Inputs()
    {
        using var devices = new MMDeviceEnumerator();
        var items = new List<AudioDeviceInfo>();
        foreach (var mic in devices.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
        {
            using (mic) items.Add(new(mic.ID, mic.FriendlyName, false));
        }
        return items;
    }

    // Runs off the UI thread. Only the synthetic sweep enters the normal
    // playback path. There is no file writer or network sink for mic samples.
    public static async Task<AcousticProbe.Result> RunAsync(string input, string render, CancellationToken token, NativeBus? native = null)
    {
        using var devices = new MMDeviceEnumerator();
        using var device = string.IsNullOrEmpty(input) ?
            devices.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia) : devices.GetDevice(input);
        if (device.DataFlow != DataFlow.Capture) throw new InvalidOperationException("Select a microphone input.");
        using var mic = new WasapiCapture(device, false, 40);
        var format = mic.WaveFormat.AsStandardWaveFormat();
        var kind = (format.Encoding, format.BitsPerSample) switch
        {
            (WaveFormatEncoding.IeeeFloat, 32) => SampleKind.Float32,
            (WaveFormatEncoding.Pcm, 16) => SampleKind.Int16,
            (WaveFormatEncoding.Pcm, 24) => SampleKind.Int24,
            (WaveFormatEncoding.Pcm, 32) => SampleKind.Int32,
            _ => throw new NotSupportedException($"Microphone format unavailable: {format}")
        };
        var converter = new PcmConverter(format.SampleRate, format.Channels, kind);
        var samples = new short[AcousticProbe.DurationMs * AcousticProbe.Rate];
        int count = 0;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Collect(object? sender, WaveInEventArgs args)
        {
            try
            {
                var data = converter.Convert(args.Buffer.AsSpan(0, args.BytesRecorded));
                for (int i = 0; i < data.Length && count < samples.Length; i += 2)
                    samples[count++] = data[i];
                if (count == samples.Length) done.TrySetResult();
            }
            catch (Exception ex) { done.TrySetException(ex); }
        }
        mic.DataAvailable += Collect;
        mic.RecordingStopped += (_, e) => done.TrySetException(e.Exception ?? new InvalidOperationException("The microphone stopped."));
        try
        {
            using var sound = native == null ? new AudioPlayer(new AcousticProbe(), 30, render) : null;
            token.ThrowIfCancellationRequested();
            mic.StartRecording();
            try
            {
                if (native != null) native.Probe(true);
                else sound!.Start();
                if (sound != null && sound.EndpointId != render) throw new InvalidOperationException("The playback device changed. Retry the test.");
                await done.Task.WaitAsync(TimeSpan.FromSeconds(12), token).ConfigureAwait(false);
            }
            catch (TimeoutException) { throw new InvalidOperationException("No steady microphone signal. Check Windows microphone permissions and retry."); }
            finally
            {
                native?.Probe(false);
                mic.DataAvailable -= Collect;
                mic.StopRecording();
            }
            return AcousticProbe.Measure(samples, token);
        }
        finally { Array.Clear(samples); }
    }
}
