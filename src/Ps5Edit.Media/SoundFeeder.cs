using Ps5Edit.Core.Webm;

namespace Ps5Edit.Media;

/// <summary>
/// Turns the Opus packets of a run into samples placed exactly where the picture needs them: every run produces exactly as many
/// samples as it is long, so sound and picture cannot drift apart however many cuts there are.
/// </summary>
/// <param name="output">Receives (generation, interleaved stereo samples).</param>
internal sealed class SoundFeeder(Action<int, float[]> output) : IDisposable
{
    private const int Rate = OpusDecoder.SampleRate, Fade = Rate / 400;   // 2.5 ms
    /// <summary>Opus needs some packets before its output is right after a jump; they are decoded and thrown away.</summary>
    public const int PrerollMs = 80;

    private readonly float[] _pcm = new float[OpusDecoder.MaxFrames * 2];
    private OpusDecoder? _opus;
    private AudioTrack? _track;
    private bool _unavailable, _afterReset;     // _unavailable: the sound of _track cannot be decoded
    private int _generation;
    private long _inMs, _length, _done, _next;   // samples: length of the run, already delivered, end of the previous packet

    /// <summary>Starts a run. <paramref name="jumped"/>: playback was restarted, so older decoder state means nothing.</summary>
    public void Begin(int generation, Run run, bool jumped)
    {
        (_generation, _inMs, _done, _next) = (generation, run.InMs, 0, long.MinValue);
        SetEnd(run);
        if (jumped && _opus is not null) { _opus.Reset(); _afterReset = true; }
    }

    /// <summary>An edit may move the end of a run while it is being played.</summary>
    public void SetEnd(Run run) => _length = (run.OutMs - run.InMs) * Rate / 1000;

    /// <summary>Decodes the packet and delivers the part of it that lies within the run. Packets must come in order.</summary>
    public void Add(AudioTrack track, ReadOnlySpan<byte> packet, long timeMs)
    {
        if (!ReferenceEquals(track, _track))
        {
            if (_track is null || track.CodecId != _track.CodecId || !track.CodecPrivate.AsSpan().SequenceEqual(_track.CodecPrivate))
            {
                _opus?.Dispose();
                (_opus, _unavailable) = (null, false);
            }
            _track = track;
        }
        if (_unavailable) return;
        int frames;
        try
        {
            if (_opus is null) { _opus = new OpusDecoder(track); _afterReset = true; }
            frames = _opus.Decode(packet, timeMs, _pcm);
        }
        catch (Exception e) when (e is MediaException or DllNotFoundException or EntryPointNotFoundException)
        {
            _unavailable = true;   // a silent video is better than no video
            return;
        }
        double delayMs = track.CodecDelayNs / 1e6;
        long start = (long)Math.Round((timeMs - delayMs - _inMs) * (Rate / 1000.0));
        // After a reset the decoder swallows the codec delay itself, so its first packet comes out that much shorter and later.
        if (_afterReset) start += (long)Math.Round(delayMs * (Rate / 1000.0));
        _afterReset = false;
        // Timestamps are rounded to whole ms; packets that belong together are joined without a gap.
        if (_next != long.MinValue && Math.Abs(start - _next) <= Rate / 100) start = _next;
        _next = start + frames;
        int skip = (int)Math.Clamp(_done - start, 0, frames);
        if (skip < frames) Deliver(start + skip, _pcm.AsSpan(skip * 2, (frames - skip) * 2));
    }

    /// <summary>
    /// Fills missing sound (no track, unknown format, damaged packets) with silence up to a moment of the source. The clock runs on
    /// samples, so without this it would wait for sound while the decoder waits for room in the picture queue.
    /// </summary>
    public void FillTo(long sourceMs) => Deliver((sourceMs - _inMs) * Rate / 1000, default);

    private void Deliver(long start, ReadOnlySpan<float> samples)
    {
        long end = Math.Min(start + samples.Length / 2, _length);
        if (end <= _done) return;
        var chunk = new float[(end - _done) * 2];   // starts with silence if there is a gap before the packet
        int gap = (int)(Math.Min(start, end) - _done);
        samples[..(chunk.Length - gap * 2)].CopyTo(chunk.AsSpan(gap * 2));
        if (_done < Fade || end > _length - Fade)
            for (int i = 0; i < chunk.Length; i++)
            {
                long at = _done + i / 2;
                chunk[i] *= Math.Clamp(Math.Min(at + 0.5f, _length - at - 0.5f) / Fade, 0, 1);
            }
        output(_generation, chunk);
        _done = end;
    }

    public void Dispose() => _opus?.Dispose();
}
