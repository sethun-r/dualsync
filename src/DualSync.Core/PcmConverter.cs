using System.Buffers.Binary;

namespace DualSync.Core;

public enum SampleKind { Float32, Int16, Int24, Int32 }

/// <summary>
/// Streaming 4-point (Catmull-Rom) cubic resampler for interleaved stereo float audio.
/// Ratio = input frames consumed per output frame (srcRate / dstRate). Ratio may be changed between calls;
/// Stage 3 uses that to steer playback speed by a few parts-per-million to absorb clock drift.
/// The returned span points at an internal buffer and is valid until the next call.
/// </summary>
public sealed class StreamResampler
{
    float[] _buf = new float[8192 * 2];
    int _frames = 1;          // buffered frames; frame 0 is a zero "priming" frame
    double _pos = 1.0;        // fractional read position inside _buf (in frames)
    float[] _out = new float[4096 * 2];

    public double Ratio { get; set; }

    public StreamResampler(double ratio) => Ratio = ratio;

    public ReadOnlySpan<float> Process(ReadOnlySpan<float> input, int inFrames)
    {
        int need = (_frames + inFrames) * 2;
        if (need > _buf.Length) Array.Resize(ref _buf, Math.Max(need, _buf.Length * 2));
        input[..(inFrames * 2)].CopyTo(_buf.AsSpan(_frames * 2));
        _frames += inFrames;

        double ratio = Ratio;
        int maxOut = (int)((_frames - _pos) / ratio) + 4;
        if (maxOut * 2 > _out.Length) _out = new float[maxOut * 2 * 2];

        int n = 0;
        while (true)
        {
            int i0 = (int)_pos;
            if (i0 + 2 >= _frames) break;
            float t = (float)(_pos - i0);
            for (int ch = 0; ch < 2; ch++)
            {
                float p0 = _buf[(i0 - 1) * 2 + ch];
                float p1 = _buf[i0 * 2 + ch];
                float p2 = _buf[(i0 + 1) * 2 + ch];
                float p3 = _buf[(i0 + 2) * 2 + ch];
                _out[n * 2 + ch] = p1 + 0.5f * t * (p2 - p0 + t * (2f * p0 - 5f * p1 + 4f * p2 - p3 + t * (3f * (p1 - p2) + p3 - p0)));
            }
            _pos += ratio;
            n++;
        }

        int keep = (int)_pos - 1;
        if (keep > 0)
        {
            Array.Copy(_buf, keep * 2, _buf, 0, (_frames - keep) * 2);
            _frames -= keep;
            _pos -= keep;
        }
        return _out.AsSpan(0, n * 2);
    }
}

/// <summary>
/// Converts raw capture bytes (any channel count, 16/24/32-bit int or 32-bit float, any sample rate) into
/// 48 kHz stereo int16, the format that goes on the wire. When the device already runs at 48 kHz (the Windows
/// default) no resampling happens. Channels beyond the first two are ignored in Stage 1.
/// </summary>
public sealed class PcmConverter
{
    readonly int _channels, _bytesPerSample;
    readonly SampleKind _kind;
    readonly StreamResampler? _resampler;
    float[] _stereo = new float[4096];
    short[] _out = new short[4096];

    public PcmConverter(int sourceRate, int sourceChannels, SampleKind kind)
    {
        if (sourceChannels < 1) throw new ArgumentOutOfRangeException(nameof(sourceChannels));
        if (sourceRate < 8000) throw new ArgumentOutOfRangeException(nameof(sourceRate));
        _channels = sourceChannels;
        _kind = kind;
        _bytesPerSample = kind switch { SampleKind.Int16 => 2, SampleKind.Int24 => 3, _ => 4 };
        if (sourceRate != Protocol.SampleRate)
            _resampler = new StreamResampler((double)sourceRate / Protocol.SampleRate);
    }

    public ReadOnlySpan<short> Convert(ReadOnlySpan<byte> input)
    {
        int frameBytes = _channels * _bytesPerSample;
        int frames = input.Length / frameBytes;
        if (frames == 0) return ReadOnlySpan<short>.Empty;
        if (_stereo.Length < frames * 2) _stereo = new float[frames * 2 * 2];

        for (int f = 0; f < frames; f++)
        {
            int o = f * frameBytes;
            float l = Decode(input, o);
            float r = _channels > 1 ? Decode(input, o + _bytesPerSample) : l;
            _stereo[f * 2] = l;
            _stereo[f * 2 + 1] = r;
        }

        ReadOnlySpan<float> stereo = _stereo.AsSpan(0, frames * 2);
        int outFrames = frames;
        if (_resampler != null)
        {
            stereo = _resampler.Process(stereo, frames);
            outFrames = stereo.Length / 2;
        }

        if (_out.Length < outFrames * 2) _out = new short[outFrames * 2 * 2];
        for (int i = 0; i < outFrames * 2; i++)
        {
            float v = stereo[i];
            if (float.IsNaN(v)) v = 0f;
            v = Math.Clamp(v, -1f, 1f);
            _out[i] = (short)MathF.Round(v * 32767f);
        }
        return _out.AsSpan(0, outFrames * 2);
    }

    float Decode(ReadOnlySpan<byte> b, int o)
    {
        switch (_kind)
        {
            case SampleKind.Float32: return BinaryPrimitives.ReadSingleLittleEndian(b[o..]);
            case SampleKind.Int16: return BinaryPrimitives.ReadInt16LittleEndian(b[o..]) / 32768f;
            case SampleKind.Int24:
                int v24 = b[o] | (b[o + 1] << 8) | ((sbyte)b[o + 2] << 16);
                return v24 / 8388608f;
            default: return BinaryPrimitives.ReadInt32LittleEndian(b[o..]) / 2147483648f;
        }
    }
}
