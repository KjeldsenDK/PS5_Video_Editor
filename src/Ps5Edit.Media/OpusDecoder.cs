using System.Runtime.InteropServices;
using Ps5Edit.Core.Webm;

namespace Ps5Edit.Media;

/// <summary>
/// Opus to 48 kHz float stereo through the decoder built into Windows. One thread at a time.
/// </summary>
internal sealed class OpusDecoder : IDisposable
{
    public const int SampleRate = AudioTransform.SampleRate, Channels = AudioTransform.Channels;
    /// <summary>Longest Opus packet: 120 ms.</summary>
    public const int MaxFrames = 5760;

    private static readonly Guid Clsid = new("63e17c10-2d43-4c42-8fe3-8d8b63e46a6a");
    private readonly AudioTransform _transform;

    public OpusDecoder(AudioTrack track)
    {
        if (track.CodecId != "A_OPUS" || track.Channels > Channels) throw new MediaException($"Sound format {track.CodecId} is not supported.");
        _transform = new AudioTransform("Opus sound decoder", Clsid, new SoundFormat(SoundFormat.Opus, CodecData: track.CodecPrivate), new SoundFormat(SoundFormat.Float),
            MaxFrames * Channels * sizeof(float));
    }

    /// <summary>Decodes one packet into interleaved stereo and returns the number of frames written.</summary>
    /// <param name="timeMs">Only used by the decoder to stamp its output; any increasing value will do.</param>
    public int Decode(ReadOnlySpan<byte> packet, long timeMs, Span<float> dst)
    {
        _transform.Push(packet, timeMs);
        int frames = 0;
        while (_transform.Pull(out var data))
        {
            var src = MemoryMarshal.Cast<byte, float>(data);
            src.CopyTo(dst[(frames * Channels)..]);
            frames += src.Length / Channels;
        }
        return frames;
    }

    /// <summary>Forgets the decoder state; call before continuing somewhere else after a seek.</summary>
    public void Reset() => _transform.Reset();
    public void Dispose() => _transform.Dispose();
}
