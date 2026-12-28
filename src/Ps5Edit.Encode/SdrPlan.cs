using Ps5Edit.Core.Export;
using Ps5Edit.Core.Webm;

namespace Ps5Edit.Encode;

/// <summary>
/// An independent piece of the output: some whole groups of pictures from one kept range. Pieces are encoded side by side.
/// It fills the output frames from <see cref="FirstFrame"/> up to, not including, <see cref="EndFrame"/>.
/// </summary>
internal sealed record Piece(WebmFile File, int FirstGop, int EndGop, long FirstFrame, long EndFrame, long EndMs /* of the range, in the source */,
    long RangeMs, long RangeFrame, int RateNum, int RateDen)
{
    /// <summary>
    /// Which output frame shows the picture recorded at this time. Counted from the start of the range, so that the rounding of
    /// the recording's millisecond times can never make it waver between two frames.
    /// </summary>
    public long FrameAt(long sourceMs) => RangeFrame + SdrPlan.Nearest(sourceMs - RangeMs, RateNum, RateDen);
}

/// <summary>
/// The edit on an even frame rate, cut into <see cref="Piece"/>s. Each range starts at the output frame nearest to its place in the
/// edit, so the picture is never more than half a frame from the sound, however many joins there are.
/// </summary>
internal sealed class SdrPlan
{
    /// <summary>Groups of half a second. A new piece starts with a keyframe; longer pieces waste less time on starting and draining the encoder.</summary>
    private const int GopsPerPiece = 16;

    public IReadOnlyList<KeepRange> Ranges { get; }
    public List<Piece> Pieces { get; } = [];
    public long Frames { get; }
    public int RateNum { get; }
    public int RateDen { get; }

    public SdrPlan(IReadOnlyList<KeepRange> ranges)
    {
        Ranges = Stitcher.Prepare(ranges);
        (RateNum, RateDen) = FrameRate(Ranges[0].File);
        long at = 0;
        foreach (var (file, start, end) in Ranges)
        {
            long rangeFrame = Nearest(at, RateNum, RateDen), rangeEnd = Nearest(at + end - start, RateNum, RateDen);
            int first = file.GopAt(start), last = file.GopFrom(end);   // exclusive
            Piece Make(int from, int to, long begin, long until) => new(file, from, to, begin, until, end, start, rangeFrame, RateNum, RateDen);
            long begin = rangeFrame;
            for (int g = first; g < last;)
            {
                // No tiny piece at the end: it joins the one before.
                int to = last - g < GopsPerPiece * 3 / 2 ? last : g + GopsPerPiece;
                long until = to == last ? rangeEnd : Math.Min(rangeEnd, Make(0, 0, 0, 0).FrameAt(file.Gops[to].TimeMs));
                if (until > begin) Pieces.Add(Make(g, to, begin, until));
                (g, begin) = (to, until);
            }
            at += end - start;
        }
        Frames = Nearest(at, RateNum, RateDen);
        if (Frames == 0) throw new InvalidOperationException("There is nothing to export.");
    }

    /// <summary>The output frame nearest to a time.</summary>
    public static long Nearest(long ms, int rateNum, int rateDen) => (long)Math.Round(ms * (double)rateNum / rateDen / 1000);
    /// <summary>When an output frame is shown.</summary>
    public double Ms(long frame) => frame * 1000.0 * RateDen / RateNum;

    /// <summary>The exact rate behind the recording's millisecond times.</summary>
    private static (int Num, int Den) FrameRate(WebmFile f)
    {
        long first = -1, last = 0, count = 0;
        // 10 seconds tell 59.94 from 60 with a margin of 10 ms against 1 ms of rounding.
        for (int g = 0; g < f.Gops.Count && last - first < 10_000; g++)
        {
            using var gop = f.ReadGop(g);
            foreach (var p in gop.Packets)
            {
                if (!p.IsVideo) continue;
                if (first < 0) first = p.TimeMs;
                last = Math.Max(last, p.TimeMs);
                count++;
            }
        }
        double measured = last > first ? (count - 1) * 1000.0 / (last - first) : 60;
        (int Num, int Den)[] common = [(24000, 1001), (24, 1), (25, 1), (30000, 1001), (30, 1), (50, 1), (60000, 1001), (60, 1), (120000, 1001), (120, 1)];
        return common.MinBy(r => Math.Abs((double)r.Num / r.Den - measured));
    }
}
