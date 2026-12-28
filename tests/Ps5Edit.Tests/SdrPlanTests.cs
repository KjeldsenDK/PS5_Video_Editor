using Ps5Edit.Core.Export;
using Ps5Edit.Core.Webm;
using Ps5Edit.Encode;
using Xunit;

namespace Ps5Edit.Tests;

public sealed class SdrPlanTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("ps5edit").FullName;
    private readonly List<WebmFile> _open = [];
    private WebmFile Make(string name, int gops, byte tag) { var f = WebmFile.Open(TestWebm.Create(_dir, name, gops, tag)); _open.Add(f); return f; }
    public void Dispose() { _open.ForEach(f => f.Dispose()); Directory.Delete(_dir, true); }

    [Fact]
    public void Pieces_fill_the_whole_output_and_begin_on_keyframes()
    {
        var a = Make("a.webm", 120, 1); var b = Make("b.webm", 60, 2);
        // Short, long and odd ranges; ends off the frame grid.
        var plan = new SdrPlan([new(a, 0, 1234), new(a, 2500, 2507), new(a, 3000, 47_777), new(b, 500, 30_000), new(b, 0, 13_010)]);
        Assert.Equal((60, 1), (plan.RateNum, plan.RateDen));

        long next = 0;
        foreach (var p in plan.Pieces)
        {
            Assert.Equal(next, p.FirstFrame);
            Assert.True(p.EndFrame > p.FirstFrame && p.EndGop > p.FirstGop);
            Assert.Equal(p.FirstFrame, p.FrameAt(p.File.Gops[p.FirstGop].TimeMs));   // the keyframe is the first picture of the piece
            next = p.EndFrame;
        }
        Assert.Equal(plan.Frames, next);
        Assert.InRange(plan.Ms(plan.Frames) - plan.Ranges.Sum(r => r.EndMs - r.StartMs), -9, 9);
    }

    [Fact]
    public void Every_recorded_picture_gets_its_own_frame_close_to_its_time()
    {
        var a = Make("a.webm", 90, 1);
        var ranges = Enumerable.Range(0, 20).Select(i => new KeepRange(a, i * 2000, i * 2000 + 700 + i * 37)).ToList();
        var plan = new SdrPlan(ranges);
        var used = new HashSet<long>();
        int dropped = 0;
        long outBase = 0;
        foreach (var r in plan.Ranges)
        {
            foreach (var p in plan.Pieces.Where(p => p.RangeMs == r.StartMs))
                for (int g = p.FirstGop; g < p.EndGop; g++)
                {
                    using var gop = a.ReadGop(g);
                    foreach (var pic in gop.Packets.Where(x => x.IsVideo && x.TimeMs < p.EndMs))
                    {
                        long f = p.FrameAt(pic.TimeMs);
                        if (f >= p.EndFrame) { dropped++; continue; }
                        Assert.True(used.Add(f), $"frame {f} is used twice");
                        Assert.InRange(plan.Ms(f) - (outBase + pic.TimeMs - r.StartMs), -10, 10);   // half a frame, plus the recording's rounding
                    }
                }
            outBase += r.EndMs - r.StartMs;
        }
        // At a join at most one picture is left out or shown twice, to stay on the even rhythm.
        Assert.InRange(dropped, 0, ranges.Count);
        Assert.InRange(plan.Frames - used.Count, 0, ranges.Count);
    }

    [Fact]
    public void Splits_a_stream_at_its_start_codes()
    {
        byte[] stream = [0, 0, 0, 1, 0x40, 1, 2, 0, 0, 1, 0x42, 3, 0, 0, 0, 1, 0x44, 0, 0, 3, 1];
        var units = new List<string>();
        foreach (var u in EncodedVideo.Units(stream)) units.Add(Convert.ToHexString(u));
        Assert.Equal(["400102", "4203", "4400000301"], units);
    }
}
