namespace DualSync.Core;

/// <summary>Something an audio device callback can pull 48 kHz stereo int16 from.</summary>
public interface IPcmSource
{
    /// <summary>Fill exactly <paramref name="frames"/> stereo frames. heardAtUs = local MonoClock time at which the first frame will leave the speaker.</summary>
    void Read(Span<short> dst, int frames, long heardAtUs);
}

/// <summary>Something the network thread can hand received audio packets to.</summary>
public interface IPacketSink
{
    void Push(in AudioHeader header, ReadOnlySpan<short> pcm);
}
