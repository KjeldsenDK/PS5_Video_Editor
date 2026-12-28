using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Ps5Edit.Core.Detection;
using Ps5Edit.Core.Export;
using Ps5Edit.Core.Webm;

namespace Ps5Edit.Core.Project;

/// <summary>A stretch of a recording that is marked for removal. Disabled cuts stay visible as suggestions but are kept in the export.</summary>
public sealed record Cut(long StartMs, long EndMs, CutReason Reason, bool Enabled, double Confidence = 1, string Label = "")
{
    [JsonIgnore] public long LengthMs => EndMs - StartMs;
}

/// <summary>A piece of a recording that stays in the edit: everything from one removed part to the next.</summary>
public sealed record Clip(KeepRange Range, string? Name)
{
    public long StartMs => Range.StartMs;
    public long EndMs => Range.EndMs;
    public long LengthMs => EndMs - StartMs;
}

/// <summary>A name for a clip, stored with the stretch the clip covered when it was named. See <see cref="Recording.Clips"/>.</summary>
public sealed record ClipName(long StartMs, long EndMs, string Name);

/// <summary>One recording on the timeline with its cuts (sorted, never overlapping) and the names of its clips.</summary>
public sealed partial class Recording
{
    public Recording(WebmFile file)
    {
        File = file;
        // PS5 names are "Game_yyyyMMddHHmmss_n".
        if (PsName().Match(Name) is { Success: true } m
            && DateTime.TryParseExact(m.Groups[2].Value, "yyyyMMddHHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var began))
            (Title, RecordedAt) = (m.Groups[1].Value, began);
        else
            // A renamed file still has the date of its last write, which copying preserves. That was when the recording ended.
            (Title, RecordedAt) = (Name, System.IO.File.GetLastWriteTime(file.Path).AddMilliseconds(-file.DurationMs));
    }

    public WebmFile File { get; }
    public string Name => Path.GetFileNameWithoutExtension(File.Path);
    /// <summary>The game, or the file name when it was not named by a PS5.</summary>
    public string Title { get; }
    /// <summary>When the recording began.</summary>
    public DateTime RecordedAt { get; }

    [GeneratedRegex(@"^(.+)_(\d{14})_\d+$")] private static partial Regex PsName();

    /// <summary>Oldest first. Files with the same time are told apart by their number (_2 before _10).</summary>
    public static readonly IComparer<Recording> ByDate = Comparer<Recording>.Create((a, b) =>
        a.RecordedAt != b.RecordedAt ? a.RecordedAt.CompareTo(b.RecordedAt)
        : a.Name.Length != b.Name.Length ? a.Name.Length.CompareTo(b.Name.Length)
        : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));

    public IReadOnlyList<Cut> Cuts { get; private set { field = value; _clips = null; } } = [];
    public IReadOnlyList<ClipName> Names { get; private set { field = value; _clips = null; } } = [];
    private IReadOnlyList<Clip>? _clips;

    /// <summary>
    /// What remains, in order, with names. Clips come and go with the cuts around them, so a name follows the clip that has most of the
    /// stretch it was given to. When cuts disappear and two named clips become one, the larger one's name shows; the other returns with the cut.
    /// </summary>
    public IReadOnlyList<Clip> Clips
    {
        get
        {
            if (_clips is not null) return _clips;
            var kept = Kept().ToList();
            var best = new (string? Name, long Overlap)[kept.Count];
            foreach (var n in Names)
                if (Home(n, kept) is { Index: >= 0 } h && h.Overlap > best[h.Index].Overlap) best[h.Index] = (n.Name, h.Overlap);
            return _clips = [.. kept.Select((k, i) => new Clip(k, best[i].Name))];
        }
    }

    private static (int Index, long Overlap) Home(ClipName n, IReadOnlyList<KeepRange> kept)
    {
        var res = (Index: -1, Overlap: 0L);
        for (int i = 0; i < kept.Count; i++)
        {
            long overlap = Math.Min(n.EndMs, kept[i].EndMs) - Math.Max(n.StartMs, kept[i].StartMs);
            if (overlap > res.Overlap) res = (i, overlap);
        }
        return res;
    }

    /// <summary>The clip at a time in this recording, or null inside a removed part.</summary>
    public Clip? ClipAt(long ms) => Clips.FirstOrDefault(c => ms >= c.StartMs && ms < c.EndMs);

    /// <summary>Names a clip; an empty name removes it. Replaces every name that belongs to this clip, also one that is hidden behind another.</summary>
    public void Rename(Clip clip, string? name)
    {
        KeepRange[] kept = [.. Clips.Select(c => c.Range)];
        int index = Array.IndexOf(kept, clip.Range);
        if (index < 0) return;
        var others = Names.Where(n => Home(n, kept).Index != index);
        Names = name?.Trim() is { Length: > 0 } text ? [.. others, new ClipName(clip.StartMs, clip.EndMs, text)] : [.. others];
    }

    public void ReplaceNames(IEnumerable<ClipName> names) => Names = [.. names];

    /// <summary>The whole recording in order: every clip, and what is removed in between (no clip).</summary>
    public IEnumerable<(long StartMs, long EndMs, Clip? Clip)> Pieces()
    {
        long pos = 0;
        foreach (var c in Clips)
        {
            if (c.StartMs > pos) yield return (pos, c.StartMs, null);
            yield return (c.StartMs, c.EndMs, c);
            pos = c.EndMs;
        }
        if (pos < File.DurationMs) yield return (pos, File.DurationMs, null);
    }

    /// <summary>
    /// Adds a cut. Its end is moved to a keyframe, because that is where the video can start again without re-encoding.
    /// An enabled cut wins over what it overlaps; neighbours are trimmed or removed.
    /// </summary>
    public void Add(Cut cut)
    {
        cut = Normalize(cut);
        if (cut.LengthMs <= 0) return;
        var list = new List<Cut> { cut };
        foreach (var c in Cuts)
        {
            if (c.EndMs <= cut.StartMs || c.StartMs >= cut.EndMs) { list.Add(c); continue; }
            if (c.StartMs < cut.StartMs) list.Add(Normalize(c with { EndMs = cut.StartMs }, limit: cut.StartMs));
            if (c.EndMs > cut.EndMs) list.Add(c with { StartMs = cut.EndMs });
        }
        Replace(list);
    }

    public void Replace(IEnumerable<Cut> cuts) => Cuts = [.. cuts.Where(c => c.LengthMs > 0).OrderBy(c => c.StartMs)];
    public void Remove(Cut cut) => Replace(Cuts.Where(c => c != cut));
    public void Update(Cut old, Cut now) { Remove(old); Add(now); }

    private Cut Normalize(Cut c, long limit = long.MaxValue)
    {
        long start = Math.Clamp(c.StartMs, 0, File.DurationMs), end = Math.Clamp(c.EndMs, 0, File.DurationMs);
        // When another cut follows directly there is no playback start in between, so no keyframe is needed.
        if (end < limit) end = NearestStart(end);
        return c with { StartMs = start, EndMs = end };
    }

    /// <summary>The nearest time where kept video can begin: a keyframe, or the end of the recording.</summary>
    public long NearestStart(long ms)
    {
        int g = File.GopAt(ms);
        long a = File.Gops[g].TimeMs, b = g + 1 < File.Gops.Count ? File.Gops[g + 1].TimeMs : File.DurationMs;
        return ms - a <= b - ms ? a : b;
    }

    /// <summary>What remains, in order. Starts are guaranteed keyframes.</summary>
    public IEnumerable<KeepRange> Kept()
    {
        long pos = 0;
        foreach (var c in Cuts.Where(c => c.Enabled))
        {
            if (Range(pos, c.StartMs) is { } r) yield return r;
            pos = Math.Max(pos, c.EndMs);
        }
        if (Range(pos, File.DurationMs) is { } last) yield return last;
    }

    private KeepRange? Range(long from, long to)
    {
        int g = File.GopFrom(from);
        if (g >= File.Gops.Count) return null;
        from = File.Gops[g].TimeMs;
        return to > from ? new KeepRange(File, from, to) : null;
    }
}

/// <summary>The edit: recordings in order. Saved as a small JSON file next to nothing else; the recordings themselves are never modified.</summary>
public sealed class EditProject
{
    public List<Recording> Recordings { get; } = [];
    public IEnumerable<KeepRange> Kept() => Recordings.SelectMany(r => r.Kept());
    public long DurationMs => Recordings.Sum(r => r.File.DurationMs);
    public long KeptMs => Kept().Sum(k => k.EndMs - k.StartMs);

    private sealed record Dto(int Version, List<RecordingDto> Recordings);
    private sealed record RecordingDto(string Path, List<Cut> Cuts, List<ClipName>? Names = null);   // no names in files from before they existed
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    public void Save(string path)
    {
        string dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
        // Relative when the recordings are nearby, so a project folder can be moved as a whole.
        var dto = new Dto(1, [.. Recordings.Select(r => new RecordingDto(Path.GetRelativePath(dir, r.File.Path), [.. r.Cuts], [.. r.Names]))]);
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(dto, Json));
        File.Move(tmp, path, overwrite: true);
    }

    public static EditProject Load(string path)
    {
        string dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
        var dto = JsonSerializer.Deserialize<Dto>(File.ReadAllText(path), Json) ?? throw new InvalidDataException("The project file is empty.");
        var project = new EditProject();
        foreach (var r in dto.Recordings)
        {
            string file = Path.GetFullPath(Path.Combine(dir, r.Path));
            if (!File.Exists(file)) throw new FileNotFoundException($"The recording {file} no longer exists.", file);
            var rec = new Recording(WebmFile.Open(file));
            rec.Replace(r.Cuts);
            rec.ReplaceNames(r.Names ?? []);
            project.Recordings.Add(rec);
        }
        return project;
    }
}
