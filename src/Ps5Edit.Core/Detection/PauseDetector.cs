using Ps5Edit.Core.Webm;

namespace Ps5Edit.Core.Detection;

/// <summary>
/// Finds pauses, menus and still pictures from the keyframes of one recording.
/// Feed every keyframe to <see cref="Add"/>, then call <see cref="Finish"/>. About 5.5 KB per keyframe is kept (40 MB per hour of
/// recording), so options and templates can be changed afterwards without decoding again. Not thread safe.
/// </summary>
public sealed class PauseDetector
{
    // Still pictures. In 35 minutes of footage at least 4.4 % of the cells changed between two keyframes of the calmest gameplay
    // (standing still in the dark included); a paused picture stays below 0.4 %.
    private const int MaxChangedCells = CellGrid.Count * 5 / 200;
    /// <summary>The changes must be in a few places (cursor, spinner, clock). A tile counts from 4 changed cells on; fewer is noise.</summary>
    private const int MaxChangedTiles = 5, CellsPerTile = 4;
    /// <summary>Average pixel difference (10-bit codes) that counts as a change. Compression noise stays below it.</summary>
    private const int ChangeLevel = 3;

    /// <summary>Two cuts with less than this between them become one; 500 ms of gameplay between two menus is only a flash.</summary>
    private const int MergeGapMs = 900;
    /// <summary>How many keyframes next to a menu may be fade. The game fades for about half a second on each side.</summary>
    private const int MaxFadeKeyframes = 3;
    private const double MinConfidence = 0.3;
    /// <summary>Assumed blank colour (8-bit cell value, a dark grey) while no blank frame was seen next to any menu.</summary>
    private const int DefaultFadeLevel = 64;

    private sealed class Entry
    {
        public required long TimeMs;
        public required byte[] Cells;
        /// <summary>Darkest pixels (10 bit). A veil lifts them, however dark the scene is.</summary>
        public required int Floor;
        public required float Contrast;
        /// <summary>Compared with the previous keyframe.</summary>
        public int ChangedCells = CellGrid.Count, ChangedTiles = CellGrid.Tiles, StaticDetail;
        public float[] Votes = [];
    }

    private readonly DetectorOptions _options;
    private readonly List<Entry> _frames = [];
    private readonly ushort[] _previous = new ushort[SmallFrame.AnalysisWidth * SmallFrame.AnalysisHeight];
    private readonly float[] _patterns = new float[CellGrid.Count];
    private MenuTemplate[] _templates;

    public PauseDetector(DetectorOptions options, IReadOnlyList<MenuTemplate> templates)
    {
        _options = options;
        _templates = [.. templates];
    }

    /// <summary>Adds the next keyframe (480x270). The frame is not kept.</summary>
    public void Add(SmallFrame keyframe)
    {
        CellGrid.Check(keyframe);
        if (_frames.Count > 0 && keyframe.TimeMs <= _frames[^1].TimeMs) throw new ArgumentException("Keyframes must be added in time order.");
        Span<ushort> sum = stackalloc ushort[CellGrid.Count], min = stackalloc ushort[CellGrid.Count], max = stackalloc ushort[CellGrid.Count];
        CellGrid.Reduce(keyframe.Y, sum, min, max);
        var cells = CellGrid.ToBytes(sum);
        var e = new Entry { TimeMs = keyframe.TimeMs, Cells = cells, Floor = NthSmallest(min, 8), Contrast = CellGrid.StdDev(cells) };
        if (_frames.Count > 0) Compare(keyframe.Y, min, max, e);
        keyframe.Y.CopyTo(_previous.AsSpan());
        CellGrid.Patterns(cells, _patterns);
        e.Votes = Array.ConvertAll(_templates, t => t.Votes(_patterns));
        _frames.Add(e);
    }

    /// <summary>Replaces the menu templates, e.g. after the user taught one. Works on the kept features, nothing is decoded again.</summary>
    public void SetTemplates(IReadOnlyList<MenuTemplate> templates)
    {
        _templates = [.. templates];
        Parallel.ForEach(_frames, () => new float[CellGrid.Count], (e, _, patterns) =>
        {
            CellGrid.Patterns(e.Cells, patterns);
            e.Votes = Array.ConvertAll(_templates, t => t.Votes(patterns));
            return patterns;
        }, _ => { });
    }

    /// <summary>Votes of template <paramref name="t"/> on every keyframe, for measuring margins.</summary>
    internal float[] VotesOf(int t) => [.. _frames.Select(f => f.Votes[t])];

    /// <summary>
    /// Learns a menu from the keyframes in [startMs, endMs) that were already added, using all other keyframes as counter-examples.
    /// Same as <see cref="MenuTemplate.Learn(string, IReadOnlyList{SmallFrame}, IReadOnlyList{SmallFrame})"/> without decoding anything.
    /// </summary>
    public MenuTemplate Learn(string name, long startMs, long endMs)
    {
        var marked = _frames.ToLookup(f => f.TimeMs >= startMs && f.TimeMs < endMs, f => (f.TimeMs, f.Cells));
        return MenuTemplate.Learn(name, [.. marked[true]], [.. marked[false]]);
    }

    /// <summary>The ranges for the options given to the constructor: sorted, not overlapping.</summary>
    public IReadOnlyList<DetectedRange> Finish(long durationMs) => Evaluate(_options, durationMs);

    /// <summary>The ranges for other options, from the features collected so far.</summary>
    public IReadOnlyList<DetectedRange> Evaluate(DetectorOptions options, long durationMs)
    {
        var res = new List<DetectedRange>();
        if (options.DetectMenus) res.AddRange(Menus(options, durationMs));
        if (options.DetectStill) res.AddRange(Stills(options, durationMs, [.. res]));
        res.Sort((a, b) => a.StartMs.CompareTo(b.StartMs));
        return res;
    }

    /// <summary>
    /// Moves the start of a detected range from the first menu keyframe back to the exact frame the menu or its fade begins.
    /// Decodes one GOP. The end stays: it is a keyframe already.
    /// </summary>
    /// <param name="gopFrames">Returns all frames of GOP i, small, in order.</param>
    public DetectedRange Refine(DetectedRange range, WebmFile file, Func<int, IReadOnlyList<SmallFrame>> gopFrames)
    {
        int gop = file.GopAt(range.StartMs);
        if (gop == 0 || file.Gops[gop].TimeMs != range.StartMs) return range;
        var frames = gopFrames(gop - 1);
        if (frames.Count < 2) return range;
        int known = _frames.FindIndex(f => f.TimeMs == range.StartMs);
        var first = known >= 0 ? Array.ConvertAll(_frames[known].Cells, c => (float)c * CellGrid.Unit) : CellGrid.Means(gopFrames(gop)[0]);
        int start = StartFinder.Find([.. frames.Select(CellGrid.Means)], first, range.Reason == CutReason.Still);
        return start < frames.Count ? range with { StartMs = frames[start].TimeMs } : range;
    }

    // ---- features ----

    private void Compare(ReadOnlySpan<ushort> y, ReadOnlySpan<ushort> min, ReadOnlySpan<ushort> max, Entry e)
    {
        const int limit = ChangeLevel * CellGrid.Px * CellGrid.Px, detail = 24;
        Span<ushort> diff = stackalloc ushort[CellGrid.Count];
        Span<int> tile = stackalloc int[CellGrid.Tiles];
        CellGrid.Difference(y, _previous, diff);
        tile.Clear();
        e.ChangedCells = 0; e.ChangedTiles = 0;
        for (int i = 0; i < diff.Length; i++)
        {
            if (diff[i] > limit)
            {
                e.ChangedCells++;
                tile[i / CellGrid.W / CellGrid.TileH * CellGrid.TilesX + i % CellGrid.W / CellGrid.TileW]++;
            }
            else if (max[i] - min[i] > detail) e.StaticDetail++;
        }
        foreach (int n in tile) if (n >= CellsPerTile) e.ChangedTiles++;
    }

    private static int NthSmallest(ReadOnlySpan<ushort> v, int n)
    {
        Span<int> hist = stackalloc int[1024];
        hist.Clear();
        foreach (ushort x in v) hist[Math.Min(x, (ushort)1023)]++;
        int i = 0;
        for (int acc = hist[0]; acc < n; acc += hist[i]) i++;
        return i;
    }

    private long EndOf(int frame, long durationMs) => frame + 1 < _frames.Count ? _frames[frame + 1].TimeMs : Math.Max(durationMs, _frames[frame].TimeMs + 1);

    // ---- menus ----

    private sealed record Run(int First, int Last, int Frames, double Confidence, MenuTemplate Template);

    private List<DetectedRange> Menus(DetectorOptions o, long durationMs)
    {
        var runs = MenuRuns(o, durationMs);
        int fade = FadeLevel(runs);
        // The fades belong to the menu; then join visits with next to nothing between them.
        var joined = new List<Run>();
        foreach (var r in runs)
        {
            int blanks = 0;
            var x = r with { First = r.First - FadeLength(r.First, -1, fade, ref blanks), Last = r.Last + FadeLength(r.Last, 1, fade, ref blanks) };
            if (blanks > 0) x = x with { Confidence = Math.Min(x.Confidence + 0.1, 0.99) };
            if (joined.Count > 0 && _frames[x.First].TimeMs - EndOf(joined[^1].Last, durationMs) < MergeGapMs)
            {
                var p = joined[^1];
                joined[^1] = new Run(p.First, Math.Max(p.Last, x.Last), p.Frames + x.Frames, Math.Max(p.Confidence, x.Confidence), p.Frames >= x.Frames ? p.Template : x.Template);
            }
            else joined.Add(x);
        }
        return [.. joined.Select(r => new DetectedRange(_frames[r.First].TimeMs, EndOf(r.Last, durationMs), r.Template.Reason, Math.Round(r.Confidence, 2), r.Template.Name))];
    }

    /// <summary>Stretches of keyframes on which a template matches, without fades.</summary>
    private List<Run> MenuRuns(DetectorOptions o, long durationMs)
    {
        var runs = new List<Run>();
        for (int i = 0; i < _frames.Count; i++)
        {
            if (Excess(i, out _) < 0) continue;
            // One vote less is enough next to a frame that matches: the menu is still fading in.
            int a = i, b = i;
            while (a > 0 && (runs.Count == 0 || a - 1 > runs[^1].Last) && Excess(a - 1, out _) >= -1) a--;
            while (b + 1 < _frames.Count && Excess(b + 1, out _) >= -1) b++;
            float best = 0; var template = _templates[0];
            for (int k = a; k <= b; k++) if (Excess(k, out var t) is var x && x >= best) { best = x; template = t; }
            // A bare match (4 tiles) is a suggestion only; 6 tiles and more are safe.
            double confidence = Math.Min(0.6 + 0.1 * best, 0.98);
            if (EndOf(b, durationMs) - _frames[a].TimeMs >= o.MinMenuSeconds * 1000) runs.Add(new Run(a, b, b - a + 1, confidence, template));
            i = b;
        }
        return runs;
    }

    /// <summary>Votes above the number needed for a match, for the template that fits best.</summary>
    private float Excess(int frame, out MenuTemplate template)
    {
        float best = float.MinValue; template = null!;
        var votes = _frames[frame].Votes;
        for (int t = 0; t < votes.Length; t++)
            if (votes[t] - _templates[t].MinVotes > best) { best = votes[t] - _templates[t].MinVotes; template = _templates[t]; }
        return best;
    }

    /// <summary>The colour the game fades through: seen next to the menus of this recording, else remembered by the template.</summary>
    private int FadeLevel(List<Run> runs)
    {
        var seen = new List<int>();
        foreach (var r in runs)
            foreach (int f in (int[])[r.First - 1, r.First - 2, r.Last + 1, r.Last + 2])
                if (f >= 0 && f < _frames.Count && CellGrid.IsFlat(_frames[f].Cells, out int level)) seen.Add(level);
        seen.Sort();
        return seen.Count > 0 ? seen[seen.Count / 2] : runs.Select(r => r.Template.FadeLevel).FirstOrDefault(l => l is not null) ?? DefaultFadeLevel;
    }

    /// <summary>Number of keyframes from <paramref name="edge"/> outwards that are still part of the fade.</summary>
    private int FadeLength(int edge, int step, int level, ref int blanks)
    {
        int n = 0;
        for (int k = 1; k <= MaxFadeKeyframes; k++)
        {
            int f = edge + k * step, outer = f + step;
            if (f < 0 || f >= _frames.Count) break;
            if (CellGrid.IsFlat(_frames[f].Cells, out _)) { n = k; blanks++; continue; }
            // Compare with the frame further out, which is gameplay - unless the fade spans two keyframes, so look one further once.
            bool veiled = outer >= 0 && outer < _frames.Count &&
                          (n == k - 1 && IsVeiled(_frames[f], _frames[outer], level) || k <= 2 && IsCovered(_frames[f].Cells, _frames[outer].Cells, level));
            if (veiled) n = k;
            else if (k >= 2) break;
        }
        return n;
    }

    /// <summary>
    /// The blank colour lies thinly over the game: the darkest pixels are lifted towards it and the contrast drops.
    /// Works although the game moved half a second between the two frames.
    /// </summary>
    private static bool IsVeiled(Entry f, Entry game, int level)
    {
        int room = level * CellGrid.Unit - game.Floor;
        return room >= 60 && f.Floor - game.Floor >= 0.12 * room && f.Contrast <= 0.95 * game.Contrast;
    }

    /// <summary>At least a third of the way to the blank colour nearly everywhere. Letterbox bars, which stay black, are left out.</summary>
    private static bool IsCovered(byte[] f, byte[] game, int level)
    {
        const int black = 18;
        var move = new List<float>(f.Length);
        double sf = 0, qf = 0, sg = 0, qg = 0;
        for (int i = 0; i < f.Length; i++)
        {
            int a = f[i], b = game[i];
            if (Math.Abs(level - b) < 10 || a < black && b < black) continue;
            move.Add((a - b) / (float)(level - b));
            sf += a; qf += a * a; sg += b; qg += b * b;
        }
        int n = move.Count;
        if (n < 400) return false;
        double vf = qf / n - sf / n * (sf / n), vg = qg / n - sg / n * (sg / n);
        if (vf > 0.95 * 0.95 * vg) return false;
        move.Sort();
        return move[n / 4] >= 0.3 && move[n / 2] >= 0.5;
    }

    // ---- still pictures ----

    private IEnumerable<DetectedRange> Stills(DetectorOptions o, long durationMs, DetectedRange[] menus)
    {
        for (int first = 0; first + 1 < _frames.Count;)
        {
            int last = first, changed = 0;
            while (last + 1 < _frames.Count && IsStill(first, last + 1) && !InMenu(menus, last) && !InMenu(menus, last + 1))
                changed = Math.Max(changed, _frames[++last].ChangedCells);
            double seconds = (_frames[last].TimeMs - _frames[first].TimeMs) / 1000.0;
            if (last > first && seconds >= o.MinStillSeconds)
            {
                // Sure only when there is something to see that stays the same: a black or empty picture proves little.
                double detail = Enumerable.Range(first + 1, last - first).Average(i => (double)_frames[i].StaticDetail) / CellGrid.Count;
                double c = Math.Min(detail / 0.01, 1) * (0.78 + 0.17 * Math.Clamp((seconds - 2) / 4, 0, 1)) * (1 - 0.1 * changed / MaxChangedCells);
                if (seconds >= 8) c = Math.Max(c, 0.5);
                if (c >= MinConfidence) yield return new DetectedRange(_frames[first].TimeMs, EndOf(last, durationMs), CutReason.Still, Math.Round(c, 2), "Still picture");
            }
            first = Math.Max(last, first + 1);
        }
    }

    private static bool InMenu(DetectedRange[] menus, long timeMs) => Array.Exists(menus, m => timeMs >= m.StartMs && timeMs < m.EndMs);
    private bool InMenu(DetectedRange[] menus, int frame) => InMenu(menus, _frames[frame].TimeMs);

    /// <summary>Same picture as the previous keyframe, and as the first one of the stretch (a slow fade changes little per step).</summary>
    private bool IsStill(int first, int frame)
    {
        var e = _frames[frame];
        if (e.ChangedCells > MaxChangedCells || e.ChangedTiles > MaxChangedTiles) return false;
        byte[] a = _frames[first].Cells, b = e.Cells;
        int moved = 0;
        for (int i = 0; i < a.Length; i++) if (Math.Abs(a[i] - b[i]) > 2) moved++;
        return moved <= 2 * MaxChangedCells;
    }
}
