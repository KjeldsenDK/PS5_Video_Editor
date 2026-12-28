using Ps5Edit.Core.Webm;

namespace Ps5Edit.Media;

/// <summary>Immutable segment list with the start time of each segment. Pure calculation, no I/O.</summary>
internal sealed class Timeline
{
    public static readonly Timeline Empty = new([]);
    private readonly long[] _starts;

    public IReadOnlyList<PlaySegment> Segments { get; }
    public long DurationMs { get; }

    public Timeline(IEnumerable<PlaySegment> segments)
    {
        var list = segments.Where(s => s.OutMs > s.InMs).ToArray();
        Segments = list;
        _starts = new long[list.Length];
        for (int i = 0; i < list.Length; i++)
        {
            _starts[i] = DurationMs;
            DurationMs += list[i].OutMs - list[i].InMs;
        }
    }

    /// <summary>The segment and source time at a timeline position; positions outside are clamped to the first or last ms.</summary>
    public (int Segment, long SourceMs) Locate(long timelineMs)
    {
        timelineMs = Math.Clamp(timelineMs, 0, Math.Max(0, DurationMs - 1));
        int i = Array.BinarySearch(_starts, timelineMs);
        if (i < 0) i = ~i - 1;
        return (i, Segments[i].InMs + timelineMs - _starts[i]);
    }

    /// <summary>Timeline position of a source time in a segment. A frame that starts just before its segment counts as the segment's start.</summary>
    public long ToTimeline(int segment, long sourceMs)
    {
        var s = Segments[segment];
        return _starts[segment] + Math.Clamp(sourceMs, s.InMs, s.OutMs) - s.InMs;
    }

    /// <summary>The segment holding a moment of a file, preferring one near <paramref name="hint"/>; -1 if it is gone.</summary>
    public int Find(WebmFile file, long sourceMs, int hint)
    {
        int best = -1;
        for (int i = 0; i < Segments.Count; i++)
        {
            var s = Segments[i];
            if (ReferenceEquals(s.File, file) && sourceMs >= s.InMs && sourceMs < s.OutMs && (best < 0 || Math.Abs(i - hint) < Math.Abs(best - hint))) best = i;
        }
        return best;
    }

    /// <summary>
    /// What will actually be played from a position on: uninterrupted source stretches, touching segments joined into one.
    /// </summary>
    /// <param name="review">The user moved into a skipped segment on purpose: play that one to its end before skipping again.</param>
    public List<Run> Plan(int segment, long sourceMs, bool skipCuts, bool review)
    {
        var runs = new List<Run>();
        for (int i = segment; i < Segments.Count; i++)
        {
            var s = Segments[i];
            if (s.Skip && skipCuts && !(i == segment && review)) continue;
            long from = i == segment ? sourceMs : s.InMs;
            if (runs.Count > 0 && ReferenceEquals(runs[^1].File, s.File) && runs[^1].OutMs == from) runs[^1] = runs[^1] with { OutMs = s.OutMs };
            else runs.Add(new Run(s.File, from, s.OutMs, i));
        }
        return runs;
    }
}

/// <summary>An uninterrupted stretch of one file to play. <paramref name="Segment"/> is the first segment it covers.</summary>
internal sealed record Run(WebmFile File, long InMs, long OutMs, int Segment)
{
    /// <summary>First GOP to decode: the one containing InMs.</summary>
    public int FirstGop => File.GopAt(InMs);

    /// <summary>One past the last GOP that has a frame before OutMs.</summary>
    public int EndGop => Math.Max(FirstGop + 1, File.GopFrom(OutMs));
}
