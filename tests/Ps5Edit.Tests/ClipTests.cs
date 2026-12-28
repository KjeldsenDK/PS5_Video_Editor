using Ps5Edit.Core.Detection;
using Ps5Edit.Core.Project;
using Ps5Edit.Core.Webm;
using Xunit;

namespace Ps5Edit.Tests;

public sealed class ClipTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("ps5edit").FullName;
    private readonly List<WebmFile> _open = [];
    private Recording Make(string name, int gops) { var f = WebmFile.Open(TestWebm.Create(_dir, name, gops, 1)); _open.Add(f); return new Recording(f); }
    public void Dispose() { _open.ForEach(f => f.Dispose()); Directory.Delete(_dir, true); }

    private static string Show(Recording r) => string.Join(" | ", r.Clips.Select(c => $"{c.StartMs}-{(c.EndMs == r.File.DurationMs ? "end" : c.EndMs)} {c.Name ?? "?"}"));
    private static Cut Remove(long a, long b) => new(a, b, CutReason.Manual, true);

    [Fact]
    public void Names_follow_their_clip_when_cuts_change()
    {
        var r = Make("a.webm", 40);   // 20 s
        r.Rename(r.Clips[0], "  Everything ");
        Assert.Equal("0-end Everything", Show(r));
        r.Add(Remove(12000, 13000));   // the larger half keeps the name
        Assert.Equal("0-12000 Everything | 13000-end ?", Show(r));
        r.Rename(r.Clips[1], "Boss");
        r.Add(Remove(12000, 14000));   // a changed edge changes nothing
        Assert.Equal("0-12000 Everything | 14000-end Boss", Show(r));

        var cuts = r.Cuts;
        r.Replace([]);                 // joined again: one name shows, and the other is not lost
        Assert.Equal("0-end Everything", Show(r));
        r.Replace(cuts);
        Assert.Equal("0-12000 Everything | 14000-end Boss", Show(r));

        r.Add(Remove(14000, 20000));   // a removed clip takes its name along, and brings it back
        Assert.Equal("0-12000 Everything", Show(r));
        r.Replace(cuts);
        Assert.Equal("0-12000 Everything | 14000-end Boss", Show(r));
    }

    [Fact]
    public void Renaming_replaces_and_an_empty_name_removes()
    {
        var r = Make("a.webm", 40);
        r.Add(Remove(10000, 11000));
        r.Rename(r.Clips[0], "One");
        r.Rename(r.Clips[1], "Two");
        r.Rename(r.Clips[0], "First");
        Assert.Equal("0-10000 First | 11000-end Two", Show(r));
        r.Rename(r.Clips[0], " ");
        Assert.Equal("0-10000 ? | 11000-end Two", Show(r));
        r.Rename(r.Clips[0], "One");
        r.Replace([]);
        r.Rename(r.Clips[0], null);    // must not uncover the name behind it
        Assert.Equal("0-end ?", Show(r));
        Assert.Empty(r.Names);
    }

    [Fact]
    public void Clips_and_pieces_cover_the_recording()
    {
        var r = Make("a.webm", 20);
        r.Add(Remove(0, 1000));
        r.Add(Remove(4210, 6000));
        r.Add(Remove(9000, 10000));
        Assert.Equal(["0-1000 cut", "1000-4210", "4210-6000 cut", "6000-9000", $"9000-{r.File.DurationMs} cut"], r.Pieces().Select(p => $"{p.StartMs}-{p.EndMs}{(p.Clip is null ? " cut" : "")}"));
        Assert.Equal(r.Kept(), r.Clips.Select(c => c.Range));
        Assert.Equal((null, 1000L, 1000L, null, 6000L, null), (r.ClipAt(999), r.ClipAt(1000)?.StartMs, r.ClipAt(4209)?.StartMs, r.ClipAt(4210), r.ClipAt(8999)?.StartMs, r.ClipAt(9000)));
        r.Replace([]);
        Assert.Equal((0L, r.File.DurationMs), (r.Pieces().Single().StartMs, r.Pieces().Single().EndMs));
        r.Replace([Remove(0, r.File.DurationMs)]);
        Assert.Empty(r.Clips);
    }

    [Fact]
    public void Names_are_saved_and_older_projects_still_open()
    {
        var p = new EditProject();
        p.Recordings.Add(Make("a.webm", 20));
        p.Recordings[0].Add(Remove(4000, 5000));
        p.Recordings[0].Rename(p.Recordings[0].Clips[1], "Æbler & \"boss\" 🎮");
        string file = Path.Combine(_dir, "x.ps5edit");
        p.Save(file);
        Assert.Equal(Show(p.Recordings[0]), Show(Load(file).Recordings[0]));

        File.WriteAllText(file, """{ "Version": 1, "Recordings": [ { "Path": "a.webm", "Cuts": [ { "StartMs": 4000, "EndMs": 5000, "Reason": "Manual", "Enabled": true, "Confidence": 1, "Label": "" } ] } ] }""");
        Assert.Equal("0-4000 ? | 5000-end ?", Show(Load(file).Recordings[0]));
    }

    private EditProject Load(string file) { var p = EditProject.Load(file); _open.AddRange(p.Recordings.Select(r => r.File)); return p; }
}
