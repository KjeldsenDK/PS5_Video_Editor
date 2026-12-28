using Ps5Edit.Core.Detection;
using Ps5Edit.Core.Export;
using Ps5Edit.Core.Project;
using Ps5Edit.Core.Webm;
using Xunit;

namespace Ps5Edit.Tests;

public sealed class StitchTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("ps5edit").FullName;
    private readonly List<WebmFile> _open = [];
    private WebmFile Open(string path) { var f = WebmFile.Open(path); _open.Add(f); return f; }
    private WebmFile Make(string name, int gops, byte tag, int width = 3840, bool cues = true, int transfer = 16) => Open(TestWebm.Create(_dir, name, gops, tag, width, cues, transfer));
    public void Dispose() { _open.ForEach(f => f.Dispose()); Directory.Delete(_dir, true); }

    private static List<(bool Video, bool Key, long Time, string Data)> All(WebmFile f)
    {
        var res = new List<(bool, bool, long, string)>();
        for (int i = 0; i < f.Gops.Count; i++)
        {
            using var g = f.ReadGop(i);
            foreach (var p in g.Packets) res.Add((p.IsVideo, p.IsKey, p.TimeMs, Convert.ToHexString(g.Payload(p))));
        }
        return res;
    }

    [Fact]
    public void Sorts_by_recording_date()
    {
        // Different games, so the file names alone would give the wrong order. The renamed one was finished at 14:00:02 and is 2 s long.
        string[] names = ["Zelda-like_20261220120000_1.webm", "GTA VI_20261220141738_10.webm", "Astro_20261221080000_1.webm", "GTA VI_20261220141738_2.webm", "boss fight.webm"];
        var recordings = names.Select(n => new Recording(Make(n, 4, 1))).ToList();
        File.SetLastWriteTime(recordings[^1].File.Path, new DateTime(2026, 12, 20, 14, 0, 2));
        recordings[^1] = new Recording(recordings[^1].File);

        Assert.Equal([names[0], names[4], names[3], names[1], names[2]], recordings.Order(Recording.ByDate).Select(r => r.Name + ".webm"));
        Assert.Equal(new DateTime(2026, 12, 20, 14, 17, 38), recordings[1].RecordedAt);
        Assert.Equal(("GTA VI", "boss fight"), (recordings[1].Title, recordings[4].Title));
    }

    [Theory, InlineData(true), InlineData(false)]
    public void Reads_index_or_scans_without_one(bool cues)
    {
        var f = Make("a.webm", 12, 1, cues: cues);
        Assert.Equal(12, f.Gops.Count);
        Assert.Equal([.. Enumerable.Range(0, 12).Select(i => i * 500L)], f.Gops.Select(g => g.TimeMs).ToArray());
        Assert.InRange(f.DurationMs, 5999, 6001);
        Assert.True(f.Video.IsHdr);
        Assert.False(f.Video.IsFullRange);
        Assert.Equal((3, 3, 4, 0), (f.GopAt(1999), f.GopFrom(1500), f.GopFrom(1501), f.GopAt(-5)));
        byte[] buf = [];
        int n = f.ReadKeyframe(7, ref buf);
        using var g7 = f.ReadGop(7);
        Assert.True(g7.Payload(g7.Packets.First(p => p.IsVideo)).SequenceEqual(buf.AsSpan(0, n)));
    }

    [Fact]
    public async Task Whole_file_survives_unchanged()
    {
        var f = Make("a.webm", 20, 1);
        await Stitcher.ExportAsync([new KeepRange(f, 0, f.DurationMs)], Path.Combine(_dir, "o.webm"));
        var o = Open(Path.Combine(_dir, "o.webm"));
        Assert.Equal(All(f), All(o));
        Assert.Equal(f.TracksElement, o.TracksElement);
        Assert.Equal(f.DurationMs, o.DurationMs);
    }

    [Fact]
    public async Task Cuts_keep_packets_identical_and_audio_in_sync()
    {
        var a = Make("a.webm", 60, 1); var b = Make("b.webm", 30, 2);
        // Ends deliberately off the frame and audio grid; many joins, to expose accumulating drift.
        var ranges = new List<KeepRange> { new(a, 0, 1234), new(a, 2500, 2507), new(a, 3000, 7777) };
        for (int i = 0; i < 25; i++) ranges.Add(new(a, 8000 + i * 500, 8000 + i * 500 + 333));
        ranges.Add(new(b, 5000, b.DurationMs));
        var r = await Stitcher.ExportAsync(ranges, Path.Combine(_dir, "o.webm"));
        var o = Open(r.Path);
        var got = All(o);
        var src = new Dictionary<string, long>();
        foreach (var p in All(a).Concat(All(b))) src.TryAdd(p.Data, p.Time);

        var video = got.Where(p => p.Video).ToList(); var audio = got.Where(p => !p.Video).ToList();
        var wanted = ranges.SelectMany(k => All(k.File).Where(p => p.Video && p.Time >= k.StartMs && p.Time < k.EndMs).Select(p => p.Data)).ToList();
        Assert.Equal(wanted, video.Select(p => p.Data));
        Assert.All(video.Zip(video.Skip(1)), z => Assert.InRange(z.Second.Time - z.First.Time, 16, 17));  // even rhythm, also over joins
        Assert.All(audio.Zip(audio.Skip(1)), z => Assert.Equal(20, z.Second.Time - z.First.Time));        // gapless sound, also over joins
        // Every audio packet must be shifted as much as the video that plays with it, give or take half a packet.
        var shifts = video.Select(p => (p.Time, Shift: p.Time - src[p.Data])).ToList();
        foreach (var p in audio)
        {
            long s = p.Time - src[p.Data];
            Assert.Contains(shifts, v => Math.Abs(v.Shift - s) <= 10 && Math.Abs(v.Time - p.Time) <= 30);
        }
        Assert.InRange(audio.Count * 20 - r.DurationMs, -20, 20);
        Assert.Equal(r.DurationMs, o.DurationMs);
        Assert.All(o.Gops.Select((g, i) => i), i => { using var g = o.ReadGop(i); Assert.True(g.Packets[0] is { IsVideo: true, IsKey: true }); });
    }

    [Fact]
    public async Task Sound_of_an_edit_equals_that_of_the_exported_file()
    {
        var a = Make("a.webm", 30, 1); var b = Make("b.webm", 20, 2);
        KeepRange[] ranges = [new(a, 0, 1234), new(a, 5000, 9000), new(b, 500, 7001)];
        var r = await Stitcher.ExportAsync(ranges, Path.Combine(_dir, "o.webm"));
        var file = All(Open(r.Path)).Where(p => !p.Video).Select(p => (p.Time, p.Data));
        Assert.Equal(file, Stitcher.Sound(ranges).Select(p => (p.TimeMs, Convert.ToHexString(p.Data.Span))));
        Assert.Single(Stitcher.Sound(ranges).Take(1));   // stopping early releases what was read ahead
    }

    [Fact]
    public async Task Failing_output_reports_the_real_error()
    {
        var a = Make("a.webm", 60, 1);
        int n = 0;
        var e = await Assert.ThrowsAsync<IOException>(() => Stitcher.CopyClustersAsync(new Stitcher.Plan([new KeepRange(a, 0, a.DurationMs)]), 0, 6,
            (_, _, _) => Interlocked.Increment(ref n) < 5 ? ValueTask.CompletedTask : throw new IOException("disk full"), null, new(), default));
        Assert.Equal("disk full", e.Message);
    }

    [Fact]
    public async Task Damaged_recording_is_named_in_the_error()
    {
        string path = TestWebm.Create(_dir, "broken.webm", 20, 1);
        long hole;
        using (var ok = WebmFile.Open(path)) hole = ok.Gops[7].Offset;
        using (var fs = File.OpenWrite(path)) { fs.Position = hole; fs.Write(new byte[2000]); }
        var f = Open(path);
        var e = await Assert.ThrowsAsync<InvalidDataException>(() => Stitcher.ExportAsync([new KeepRange(f, 0, f.DurationMs)], Path.Combine(_dir, "o.webm")));
        Assert.Contains("broken.webm is damaged around 0:00:03", e.Message);
        await Stitcher.ExportAsync([new KeepRange(f, 0, 3400), new KeepRange(f, 4000, f.DurationMs)], Path.Combine(_dir, "o.webm"));
    }

    [Fact]
    public async Task Refuses_what_cannot_be_lossless()
    {
        var a = Make("a.webm", 4, 1); var small = Make("s.webm", 4, 2, width: 1920); var sdr = Make("d.webm", 4, 3, transfer: 1);
        Assert.Contains("resolutions", Stitcher.CheckCompatible([a, small]));
        Assert.Contains("HDR", Stitcher.CheckCompatible([a, sdr]));
        Assert.Null(Stitcher.CheckCompatible([a, Make("b.webm", 4, 4)]));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Stitcher.ExportAsync([new KeepRange(a, 100, 900)], Path.Combine(_dir, "o.webm")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Stitcher.ExportAsync([new KeepRange(a, 0, 900)], a.Path));
        Assert.Equal(4, Open(a.Path).Gops.Count);
    }

    [Fact]
    public async Task Cancel_leaves_no_file_behind()
    {
        var a = Make("a.webm", 50, 1);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Stitcher.ExportAsync([new KeepRange(a, 0, a.DurationMs)], Path.Combine(_dir, "o.webm"), null, cts.Token));
        Assert.Equal(["a.webm"], Directory.GetFiles(_dir).Select(p => Path.GetFileName(p)!));
    }

    [Fact]
    public void Cuts_snap_merge_and_invert()
    {
        var r = new Recording(Make("a.webm", 20, 1));
        r.Add(new Cut(1210, 3120, CutReason.PauseMenu, true));
        Assert.Equal((1210, 3000), (r.Cuts[0].StartMs, r.Cuts[0].EndMs));                       // end on a keyframe, start exact
        Assert.Equal([(0L, 1210L), (3000L, r.File.DurationMs)], r.Kept().Select(k => (k.StartMs, k.EndMs)));
        r.Add(new Cut(2000, 5000, CutReason.Manual, true));                                      // overlap: older one is trimmed
        Assert.Equal([(1210L, 2000L), (2000L, 5000L)], r.Cuts.Select(c => (c.StartMs, c.EndMs)));
        Assert.Equal([(0L, 1210L), (5000L, r.File.DurationMs)], r.Kept().Select(k => (k.StartMs, k.EndMs)));
        r.Update(r.Cuts[1], r.Cuts[1] with { Enabled = false });
        Assert.Equal([(0L, 1210L), (2000L, r.File.DurationMs)], r.Kept().Select(k => (k.StartMs, k.EndMs)));
        r.Add(new Cut(0, r.File.DurationMs, CutReason.Manual, true));
        Assert.Empty(r.Kept());
    }

    [Fact]
    public void Project_round_trips()
    {
        var p = new EditProject();
        p.Recordings.Add(new Recording(Make("a.webm", 10, 1)));
        p.Recordings[0].Add(new Cut(700, 2000, CutReason.TaughtMenu, false, 0.55, "Inventory"));
        string file = Path.Combine(_dir, "x.ps5edit");
        p.Save(file);
        var q = EditProject.Load(file);
        _open.AddRange(q.Recordings.Select(x => x.File));
        Assert.Equal(p.Recordings[0].Cuts, q.Recordings[0].Cuts);
        Assert.Equal(p.Recordings[0].File.Path, q.Recordings[0].File.Path);
    }
}
