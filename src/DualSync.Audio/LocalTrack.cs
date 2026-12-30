using DualSync.Core;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace DualSync.Audio;

/// <summary>Decode one user-selected local file on demand. The audio never
/// reaches a Windows output until DualSync schedules it.</summary>
public sealed class LocalTrack : IAudioTrack
{
    readonly WaveStream _reader;
    ISampleProvider _stereo;
    readonly float[] _buffer = new float[4096];
    public string Name { get; }
    public long Position { get; private set; }
    public long Length { get; }

    public LocalTrack(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path))
            throw new FileNotFoundException("Choose an available audio file.");
        Name = Path.GetFileName(path);
        _reader = Path.GetExtension(path).Equals(".wav", StringComparison.OrdinalIgnoreCase)
            ? new WaveFileReader(path)
            : new MediaFoundationReader(path, new MediaFoundationReader.MediaFoundationReaderSettings
                { SingleReaderObject = true, RepositionInRead = true });
        try
        {
            Length = (long)Math.Round(_reader.TotalTime.TotalSeconds * Protocol.SampleRate);
            if (Length <= 0) throw new InvalidDataException("The selected file has no playable audio.");
            _stereo = ConvertSource();
        }
        catch { _reader.Dispose(); throw; }
    }

    ISampleProvider ConvertSource()
    {
        var samples = _reader.ToSampleProvider();
        if (samples.WaveFormat.Channels == 1) samples = new MonoToStereoSampleProvider(samples);
        if (samples.WaveFormat.Channels != 2) throw new NotSupportedException("Choose mono or stereo audio.");
        return samples.WaveFormat.SampleRate == Protocol.SampleRate ? samples :
            new WdlResamplingSampleProvider(samples, Protocol.SampleRate);
    }

    public int Read(Span<short> output)
    {
        int needed = (int)Math.Min(output.Length / 2, Length - Position) * 2;
        int count = 0;
        while (count < needed)
        {
            int n = _stereo.Read(_buffer, 0, Math.Min(_buffer.Length, needed - count));
            if (n == 0) { Position = Length; return count / 2; }
            for (int i = 0; i < n; i++)
            {
                float x = _buffer[i];
                output[count++] = float.IsFinite(x) ? (short)Math.Clamp((int)MathF.Round(x * 32768), -32768, 32767) : (short)0;
            }
        }
        Position += count / 2;
        return count / 2;
    }

    public void Seek(long frame)
    {
        frame = Math.Clamp(frame, 0, Length);
        long block = (long)(frame * (double)_reader.WaveFormat.SampleRate / Protocol.SampleRate);
        _reader.Position = block * _reader.WaveFormat.BlockAlign;
        _stereo = ConvertSource();
        Position = frame;
    }

    public void Dispose() => _reader.Dispose();
}
