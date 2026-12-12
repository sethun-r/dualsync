namespace DualSync.Core;

/// <summary>
/// A test sound played on the host like any other app would: either a steady 440 Hz tone or a short click once per second.
/// Because it travels through the normal Windows playback path it is captured by loopback and streamed exactly like real audio, and
/// (in direct mode) the host's own speakers play it with the same output latency as any program - which makes the clicks a fair
/// reference for lining the other laptop up by ear.
/// </summary>
public sealed class TestSignalSource : IPcmSource
{
    readonly bool _clicks;
    long _frame;
    double _phase;

    public TestSignalSource(bool clicks) => _clicks = clicks;

    public void Read(Span<short> dst, int frames, long heardAtUs)
    {
        for (int i = 0; i < frames; i++)
        {
            short v;
            if (_clicks)
            {
                long g = _frame % Protocol.SampleRate;
                v = g < 48 ? (short)(0.8 * 32767 * Math.Sin(2 * Math.PI * 2000.0 * g / Protocol.SampleRate) * (1.0 - g / 48.0)) : (short)0;
            }
            else
            {
                v = (short)Math.Round(Math.Sin(_phase) * 0.25 * 32767);
                _phase += 2 * Math.PI * 440.0 / Protocol.SampleRate;
                if (_phase > 2 * Math.PI) _phase -= 2 * Math.PI;
            }
            dst[i * 2] = v;
            dst[i * 2 + 1] = v;
            _frame++;
        }
    }
}
