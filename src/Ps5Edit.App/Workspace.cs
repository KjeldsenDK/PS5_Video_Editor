using System.ComponentModel;
using System.IO;
using System.Windows.Media;
using System.Windows.Threading;
using Ps5Edit.Core;
using Ps5Edit.Core.Detection;
using Ps5Edit.Core.Project;
using Ps5Edit.Core.Webm;
using Ps5Edit.Media;

namespace Ps5Edit.App;

/// <summary>A recording on the timeline plus everything the app derives from it.</summary>
public sealed class RecordingItem(Recording rec) : INotifyPropertyChanged
{
    public Recording Rec { get; } = rec;
    public WebmFile File => Rec.File;
    public ThumbStore Thumbs { get; } = new(rec.File);
    public PauseDetector? Detector { get; set; }
    public string Name => Rec.Name;
    public string Title => Rec.Title;
    public string Recorded => Rec.RecordedAt.ToString("d MMM yyyy, HH:mm");
    public string HelpText => $"{File.Path}\nClick to select it for the buttons below. Right-click to find the file in Explorer.";
    /// <summary>From the middle of its longest clip, so it is never a pause menu once those are found.</summary>
    public ImageSource? Picture
    {
        get
        {
            var (start, end) = Rec.Clips.MaxBy(c => c.LengthMs) is { } c ? (c.StartMs, c.EndMs) : (0, File.DurationMs);
            return field = PictureAt((start + end) / 2, start, end) ?? field;   // the old one stays until the new one is there
        }
    }
    public void RefreshPicture() => Raise(nameof(Picture));

    /// <summary>A picture for a time in a clip or removed part, always from within that piece.</summary>
    public ImageSource? PictureAt(long ms, long startMs, long endMs)
    {
        int g = File.GopAt(ms);
        if (File.Gops[g].TimeMs < startMs && g + 1 < File.Gops.Count && File.Gops[g + 1].TimeMs < endMs) g++;
        return Thumbs.Get(g, File.GopFrom(startMs), File.GopAt(endMs - 1));
    }

    public string Info => $"{Format.Time(File.DurationMs)}  ·  {File.Video.Width}×{File.Video.Height}{(File.Video.IsHdr ? "  ·  HDR" : "")}";
    public event PropertyChangedEventHandler? PropertyChanged;

    private double _progress;
    public double Progress { get => _progress; set { _progress = value; Raise(nameof(Progress)); Raise(nameof(IsBusy)); } }
    public bool IsBusy => _progress is > 0 and < 1;
    private string _status = "";
    public string Status { get => _status; set { _status = value; Raise(nameof(Status)); } }
    private void Raise(string name) => PropertyChanged?.Invoke(this, new(name));
}

/// <summary>A clip on the timeline. Numbers count from 1 over all recordings.</summary>
public sealed record ClipRef(RecordingItem Item, Clip Clip, int Number);

/// <summary>The open project: recordings, cuts, undo history and background analysis. Lives on the UI thread.</summary>
public sealed class Workspace
{
    private sealed record Snapshot(List<(RecordingItem Item, IReadOnlyList<Cut> Cuts, IReadOnlyList<ClipName> Names)> State);

    private readonly Stack<Snapshot> _undo = new(), _redo = new();
    private readonly SemaphoreSlim _analysisTurn = new(1);  // one at a time: the hardware decoder is the bottleneck
    private CancellationTokenSource _cancel = new();
    private readonly Dispatcher _ui = Dispatcher.CurrentDispatcher;

    public List<RecordingItem> Items { get; private set { field = value; _clips = null; } } = [];
    public List<MenuTemplate> Taught { get; } = [];
    public DetectorOptions Options { get; set; } = new();
    public string? ProjectPath { get; private set; }
    public bool IsDirty { get; private set; }

    /// <summary>Recordings, cuts or names changed.</summary>
    public event Action? Changed;
    /// <summary>New thumbnails or analysis progress.</summary>
    public event Action? Progressed;
    public event Action<string>? Failed;

    public long DurationMs => Items.Sum(i => i.File.DurationMs);
    public long KeptMs => Items.Sum(i => i.Rec.Kept().Sum(k => k.EndMs - k.StartMs));

    public static string AppFolder => Directory.CreateDirectory(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PS5 Video Editor")).FullName;
    private static string MenusFolder => Directory.CreateDirectory(Path.Combine(AppFolder, "Menus")).FullName;

    public Workspace()
    {
        foreach (var f in Directory.GetFiles(MenusFolder, "*.json"))
            try { Taught.Add(MenuTemplate.FromJson(File.ReadAllText(f))); }
            catch (Exception e) when (e is IOException or FormatException) { /* a damaged taught menu must not stop the app from starting */ }
    }

    // ---- timeline geometry: recordings back to back, cuts included ----

    public long OffsetOf(RecordingItem item)
    {
        long o = 0;
        foreach (var i in Items) { if (i == item) return o; o += i.File.DurationMs; }
        return o;
    }

    public (RecordingItem Item, long SourceMs)? At(long timelineMs)
    {
        foreach (var i in Items)
        {
            if (timelineMs < i.File.DurationMs || i == Items[^1]) return (i, Math.Clamp(timelineMs, 0, i.File.DurationMs));
            timelineMs -= i.File.DurationMs;
        }
        return null;
    }

    /// <summary>What the player plays: exactly the ranges the export writes, with the removed parts in between marked as skipped.</summary>
    public List<PlaySegment> Segments() => [.. Items.SelectMany(i => i.Rec.Pieces().Select(p => new PlaySegment(i.File, p.StartMs, p.EndMs, p.Clip is null)))];

    private List<ClipRef>? _clips;
    /// <summary>Everything that stays, in order.</summary>
    public IReadOnlyList<ClipRef> Clips => _clips ??= [.. Items.SelectMany(i => i.Rec.Clips.Select(c => (i, c))).Select((x, n) => new ClipRef(x.i, x.c, n + 1))];

    /// <summary>The clip at a time on the timeline, or null in a removed part.</summary>
    public ClipRef? ClipAt(long timelineMs)
    {
        if (At(timelineMs) is not { } at) return null;
        long ms = Math.Min(at.SourceMs, at.Item.File.DurationMs - 1);   // the very end still belongs to the last clip
        return Clips.FirstOrDefault(c => c.Item == at.Item && ms >= c.Clip.StartMs && ms < c.Clip.EndMs);
    }

    // ---- edits ----

    /// <summary>Runs an edit as one undoable step.</summary>
    public void Edit(Action change)
    {
        _undo.Push(Capture());
        _redo.Clear();
        change();
        IsDirty = true;
        RaiseChanged();
    }

    private void RaiseChanged() { _clips = null; Changed?.Invoke(); }

    public void Undo() => Travel(_undo, _redo);
    public void Redo() => Travel(_redo, _undo);

    private void Travel(Stack<Snapshot> from, Stack<Snapshot> to)
    {
        if (!from.TryPop(out var s)) return;
        to.Push(Capture());
        Items = [.. s.State.Select(x => x.Item)];
        foreach (var (item, cuts, names) in s.State) { item.Rec.Replace(cuts); item.Rec.ReplaceNames(names); }
        IsDirty = true;
        RaiseChanged();
    }

    private Snapshot Capture() => new([.. Items.Select(i => (i, i.Rec.Cuts, i.Rec.Names))]);

    /// <summary>Names a clip; an empty name removes it. Returns false when the clip no longer exists.</summary>
    public bool Rename(ClipRef clip, string name)
    {
        // The search for pauses may have moved the clip's ends while the user was typing.
        var now = clip.Item.Rec.Clips.FirstOrDefault(c => c.Range == clip.Clip.Range) ?? clip.Item.Rec.ClipAt((clip.Clip.StartMs + clip.Clip.EndMs) / 2);
        if (now is null || !Items.Contains(clip.Item)) return false;
        if (name != (now.Name ?? "")) Edit(() => clip.Item.Rec.Rename(now, name));
        return true;
    }

    public void Move(RecordingItem item, int delta)
    {
        int a = Items.IndexOf(item), b = a + delta;
        if (a < 0 || b < 0 || b >= Items.Count) return;
        Edit(() => { Items = [.. Items]; (Items[a], Items[b]) = (Items[b], Items[a]); });
    }

    /// <summary>Puts the oldest recording first. Returns false when they already are in that order.</summary>
    public bool SortByDate()
    {
        List<RecordingItem> sorted = [.. Items.OrderBy(i => i.Rec, Recording.ByDate)];
        if (sorted.SequenceEqual(Items)) return false;
        Edit(() => Items = sorted);
        return true;
    }

    public void RemoveRecording(RecordingItem item) => Edit(() => Items = [.. Items.Where(i => i != item)]);

    // ---- files ----

    /// <summary>Adds recordings after those already there, oldest first, and starts looking for pauses.</summary>
    public void AddFiles(IEnumerable<string> paths)
    {
        var added = new List<RecordingItem>();
        foreach (var p in paths)
        {
            if (Items.Any(i => string.Equals(i.File.Path, p, StringComparison.OrdinalIgnoreCase))) continue;
            try { added.Add(NewItem(new Recording(WebmFile.Open(p)))); }
            catch (Exception e) when (e is IOException or InvalidDataException or NotSupportedException or UnauthorizedAccessException)
            { Failed?.Invoke($"{Path.GetFileName(p)} could not be opened. {e.Message}"); }
        }
        if (added.Count == 0) return;
        added = [.. added.OrderBy(i => i.Rec, Recording.ByDate)];
        Edit(() => Items = [.. Items, .. added]);
        foreach (var i in added) _ = AnalyzeAsync(i, applyCuts: true);
    }

    private RecordingItem NewItem(Recording rec)
    {
        var item = new RecordingItem(rec);
        item.Thumbs.Arrived += () => { if (Items.Contains(item)) Progressed?.Invoke(); };
        return item;
    }

    public void Open(string path)
    {
        var p = EditProject.Load(path);
        Reset();
        Items = [.. p.Recordings.Select(NewItem)];
        ProjectPath = path;
        IsDirty = false;
        RaiseChanged();
        foreach (var i in Items) _ = AnalyzeAsync(i, applyCuts: false);  // thumbnails only; the saved cuts stand
    }

    public void Save(string path)
    {
        var p = new EditProject();
        p.Recordings.AddRange(Items.Select(i => i.Rec));
        p.Save(path);
        ProjectPath = path;
        IsDirty = false;
    }

    /// <summary>Closes the project. Whatever still runs in the background is cancelled and reports nothing any more.</summary>
    public void Reset()
    {
        _cancel.Cancel();
        _cancel = new CancellationTokenSource();
        _undo.Clear(); _redo.Clear();
        Items = [];
    }

    // ---- detection ----

    /// <summary>Decodes all keyframes of a recording once: thumbnails and pause detection in the same pass.</summary>
    public async Task AnalyzeAsync(RecordingItem item, bool applyCuts)
    {
        var ct = _cancel.Token;
        item.Status = "Waiting…";
        try
        {
            await _analysisTurn.WaitAsync(ct);
            try
            {
                item.Status = "Looking for pauses…";
                item.Progress = 0.001;
                var detector = new PauseDetector(Options, MenuTemplate.BuiltIn);
                int total = item.File.Gops.Count;
                long lastReport = 0;
                await Task.Run(() => KeyframeScanner.Scan(item.File, 0, total, f =>
                {
                    detector.Add(f);
                    item.Thumbs.Add(f);
                    if (Environment.TickCount64 - lastReport < 80) return;
                    lastReport = Environment.TickCount64;
                    double done = (f.GopIndex + 1.0) / total * 0.95;
                    _ui.BeginInvoke(() => { if (ct.IsCancellationRequested) return; item.Progress = done; Progressed?.Invoke(); });
                }, ct), ct);
                item.Detector = detector;
                if (applyCuts) await ApplyDetectionAsync(item, ct);
                item.Status = "";
            }
            finally { item.Progress = 1; _analysisTurn.Release(); }
        }
        catch (Exception) when (ct.IsCancellationRequested) { return; }
        catch (Exception e)
        {
            item.Status = "Analysis failed";
            Failed?.Invoke($"{item.Name} could not be analysed. {e.Message}");
        }
        Progressed?.Invoke();
    }

    /// <summary>Applies the current settings and menus to everything that was already analysed. Nothing is decoded again.</summary>
    public async Task ReevaluateAsync()
    {
        var ct = _cancel.Token;
        try
        {
            await _analysisTurn.WaitAsync(ct);   // a detector must not be used from two threads
            try { foreach (var i in Items.Where(i => i.Detector is not null).ToList()) await ApplyDetectionAsync(i, ct); }
            finally { _analysisTurn.Release(); }
        }
        catch (Exception) when (ct.IsCancellationRequested) { /* the project was closed meanwhile */ }
    }

    private async Task ApplyDetectionAsync(RecordingItem item, CancellationToken ct)
    {
        var options = Options;
        var detector = item.Detector!;
        MenuTemplate[] menus = [.. MenuTemplate.BuiltIn, .. Taught];
        var found = await Task.Run(() =>
        {
            detector.SetTemplates(menus);
            return detector.Evaluate(options, item.File.DurationMs)
                .Select(r => { ct.ThrowIfCancellationRequested(); return detector.Refine(r, item.File, g => KeyframeScanner.DecodeGop(item.File, g, ct)); }).ToList();
        }, ct);
        if (!Items.Contains(item)) return;
        Edit(() =>
        {
            var before = item.Rec.Cuts;
            var manual = before.Where(c => c.Reason == CutReason.Manual).ToList();
            item.Rec.Replace([]);
            foreach (var r in found)
            {
                // Searching again must not undo what the user already switched on or off.
                var known = before.FirstOrDefault(c => c.Reason == r.Reason && Math.Abs(c.StartMs - r.StartMs) < 600 && Math.Abs(c.EndMs - r.EndMs) < 600);
                item.Rec.Add(new Cut(r.StartMs, r.EndMs, r.Reason, known?.Enabled ?? r.Confidence >= options.AutoCutConfidence, r.Confidence, r.Label));
            }
            foreach (var m in manual) item.Rec.Add(m);   // what the user did by hand always wins
        });
    }

    /// <summary>
    /// Learns a menu from a marked stretch and removes it from all recordings. Returns the number of places it was found.
    /// Throws InvalidOperationException with a readable reason when the stretch does not look like a menu.
    /// </summary>
    public async Task<int> TeachAsync(string name, RecordingItem item, long startMs, long endMs)
    {
        if (item.Detector is not { } detector) throw new InvalidOperationException("This recording is still being analysed. Try again in a moment.");
        await _analysisTurn.WaitAsync(_cancel.Token);
        MenuTemplate template;
        try { template = await Task.Run(() => detector.Learn(name, startMs, endMs)); }
        finally { _analysisTurn.Release(); }
        await File.WriteAllTextAsync(MenuFile(name), template.ToJson());
        Taught.RemoveAll(t => t.Name == name);
        Taught.Add(template);
        await ReevaluateAsync();
        return CountOf(name);
    }

    public async Task ForgetAsync(MenuTemplate menu)
    {
        Taught.Remove(menu);
        File.Delete(MenuFile(menu.Name));
        await ReevaluateAsync();
    }

    public int CountOf(string menu) => Items.Sum(i => i.Rec.Cuts.Count(c => c.Reason == CutReason.TaughtMenu && c.Label == menu));
    private static string MenuFile(string name) => Path.Combine(MenusFolder, Format.FileName(name) + ".json");
}

internal static class Format
{
    /// <summary>A text as (part of) a file name.</summary>
    public static string FileName(string text) => string.Concat(text.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));

    public static string Time(long ms, bool tenths = false)
    {
        var t = TimeSpan.FromMilliseconds(Math.Max(0, ms));
        string s = t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";
        return tenths ? s + System.Globalization.CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator + t.Milliseconds / 100 : s;
    }
}
