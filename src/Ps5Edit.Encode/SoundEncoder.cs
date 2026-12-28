using System.Runtime.InteropServices;
using Ps5Edit.Core.Webm;
using Ps5Edit.Media;

namespace Ps5Edit.Encode;

/// <summary>Turns the edit's Opus packets into AAC, with the encoder built into Windows at its highest rate. Used by one thread.</summary>
internal sealed class SoundEncoder : IDisposable
{
    public const int BitRate = 192_000, Rate = AudioTransform.SampleRate;

    private static readonly Guid Clsid = new("93af0c51-2275-45d2-a35b-f2ba21caed00");
    private readonly OpusDecoder _opus;
    private readonly AudioTransform _aac;
    private readonly float[] _pcm = new float[OpusDecoder.MaxFrames * 2];
    private readonly short[] _pcm16 = new short[OpusDecoder.MaxFrames * 2];
    private List<byte[]> _frames = [];
    private uint _noise = 1;

    /// <summary>Samples taken in so far.</summary>
    public long Samples { get; private set; }

    public SoundEncoder(AudioTrack track)
    {
        _opus = new OpusDecoder(track);
        try
        {
            _aac = new AudioTransform("AAC sound encoder", Clsid, new SoundFormat(SoundFormat.Pcm, Bits: 16), new SoundFormat(SoundFormat.Aac, BytesPerSecond: BitRate / 8), 8192);
        }
        catch { _opus.Dispose(); throw; }
    }

    /// <param name="timeMs">Where the packet belongs in the edit. The packets of an edit follow each other without gaps, except where a recording itself has a hole.</param>
    public void Add(ReadOnlySpan<byte> packet, long timeMs)
    {
        long hole = timeMs * Rate / 1000 - Samples;
        // The decoder swallows the codec's start-up delay from the very first packet, so a few milliseconds are normal.
        if (hole > Rate / 50) Silence(hole);
        int n = _opus.Decode(packet, timeMs, _pcm);
        for (int i = 0; i < n * 2; i++)
        {
            // Two independent random numbers of half a step each: rounding noise that does not depend on the sound.
            float dither = (Next() - Next()) / (float)uint.MaxValue;
            _pcm16[i] = (short)Math.Clamp(MathF.Round(_pcm[i] * 32767 + dither), short.MinValue, short.MaxValue);
        }
        Encode(n);
    }

    private float Next() => _noise = _noise * 1664525 + 1013904223;

    private void Silence(long samples)
    {
        Array.Clear(_pcm16);
        for (; samples > 0; samples -= OpusDecoder.MaxFrames) Encode((int)Math.Min(samples, OpusDecoder.MaxFrames));
    }

    private void Encode(int samples)
    {
        if (samples == 0) return;
        _aac.Push(MemoryMarshal.AsBytes(_pcm16.AsSpan(0, samples * 2)), Samples * 1000 / Rate);
        Samples += samples;
        while (_aac.Pull(out var frame)) _frames.Add(frame.ToArray());
    }

    public void Finish()
    {
        _aac.Drain();
        while (_aac.Pull(out var frame)) _frames.Add(frame.ToArray());
    }

    /// <summary>The AAC frames finished since the last call.</summary>
    public List<byte[]> Take()
    {
        var res = _frames;
        _frames = [];
        return res;
    }

    public void Dispose()
    {
        _opus.Dispose();
        _aac.Dispose();
    }
}
