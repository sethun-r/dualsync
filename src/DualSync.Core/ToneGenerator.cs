using System.Diagnostics;

namespace DualSync.Core;

/// <summary>
/// Real-time paced sine source that feeds a HostStreamer. Used for `host --tone` (to test the network path without
/// touching the audio hardware) and by the self-test.
/// </summary>
public sealed class ToneGenerator : IDisposable
{
    readonly HostStreamer _streamer;
    readonly double _hz, _amp;
    readonly bool _clicks;
    readonly Thread _thread;
    volatile bool _run = true;

    /// <param name="clicks">Send a short click once per second instead of a tone (used to check the alignment of two laptops by ear).</param>
    public ToneGenerator(HostStreamer streamer, double hz = 440, double amplitude = 0.25, bool clicks = false)
    {
        _streamer = streamer; _hz = hz; _amp = amplitude; _clicks = clicks;
        _thread = new Thread(Run) { IsBackground = true, Name = "DualSync tone" };
    }

    public void Start() => _thread.Start();

    void Run()
    {
        const int chunk = 480; // 10 ms
        var buf = new short[chunk * 2];
        double phase = 0, step = 2 * Math.PI * _hz / Protocol.SampleRate;
        long start = Stopwatch.GetTimestamp();
        long produced = 0;
        while (_run)
        {
            long dueUs = produced * 1_000_000L / Protocol.SampleRate;
            long nowUs = Stopwatch.GetElapsedTime(start).Ticks / 10;
            if (nowUs < dueUs) { Thread.Sleep(1); continue; }
            if (nowUs - dueUs > 200_000) { produced = nowUs * Protocol.SampleRate / 1_000_000L; } // fell far behind: skip ahead

            for (int i = 0; i < chunk; i++)
            {
                short v;
                if (_clicks)
                {
                    long g = produced + i;
                    v = (g % Protocol.SampleRate) < 48 ? (short)(0.8 * 32767 * Math.Sin(2 * Math.PI * 2000.0 * (g % Protocol.SampleRate) / Protocol.SampleRate) * (1.0 - (g % Protocol.SampleRate) / 48.0)) : (short)0;
                    buf[i * 2] = v; buf[i * 2 + 1] = v;
                    continue;
                }
                v = (short)Math.Round(Math.Sin(phase) * _amp * 32767);
                buf[i * 2] = v; buf[i * 2 + 1] = v;
                phase += step;
                if (phase > 2 * Math.PI) phase -= 2 * Math.PI;
            }
            _streamer.PushPcm(buf);
            produced += chunk;
        }
    }

    public void Dispose() { _run = false; if (_thread.IsAlive) _thread.Join(500); }
}
