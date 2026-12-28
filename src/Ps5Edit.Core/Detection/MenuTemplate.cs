using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ps5Edit.Core.Detection;

/// <summary>
/// Recognises one menu screen by the text and icons that stay in place while it is open.
/// The picture is split in 12x9 tiles; every tile with fine detail that is constant in the examples gets a vote. A frame is this
/// menu when enough tiles agree, so everything that moves (a map being panned, an animated background, another selected row)
/// does not matter, and a template learned from a menu that stood still also finds visits where the rest looks different.
/// </summary>
public sealed class MenuTemplate
{
    /// <summary>Correlation a tile needs to count as the same text or icon.</summary>
    private const float MinCorrelation = 0.7f;
    /// <summary>
    /// Contrast relative to the reference: low while the menu fades in; high for a template learned from an HDR recording on an SDR one,
    /// where the same text covers more code values.
    /// </summary>
    private const float MinContrast = 0.25f, MaxContrast = 4f;
    /// <summary>Detail (RMS, 8-bit units) a tile must have. Below this it is blur or noise.</summary>
    private const float MinDetail = 2f;
    /// <summary>
    /// Votes for a match. Gameplay reached 2 (once 3) in 35 minutes of footage with any template; true visits had 4 or more.
    /// </summary>
    private const float DefaultMinVotes = 4;
    /// <summary>Nobody has a menu open this large a part of a recording, so anything seen that often is HUD.</summary>
    private const double MaxShareOfRecording = 0.4;

    private sealed record Tile(int Index, float Weight, ulong Mask, float Detail, float[] Ref)
    {
        /// <summary>1 for cells that take part, 0 for the others.</summary>
        public float[] Use { get; } = [.. Enumerable.Range(0, CellGrid.TileCells).Select(i => (float)(Mask >> i & 1))];
        /// <summary>1 / number of cells used.</summary>
        public float Norm { get; } = 1f / Math.Max(BitOperations.PopCount(Mask), 1);
    }

    private readonly Tile[] _tiles;

    private MenuTemplate(string name, Tile[] tiles, float minVotes, int? fadeLevel, CutReason reason)
    {
        Name = name; _tiles = tiles; MinVotes = minVotes; FadeLevel = fadeLevel; Reason = reason;
    }

    public string Name { get; }
    /// <summary><see cref="CutReason.PauseMenu"/> for built-in templates, <see cref="CutReason.TaughtMenu"/> for learned ones.</summary>
    public CutReason Reason { get; }
    /// <summary>Tiles that must agree (weighted) before a frame counts as this menu.</summary>
    internal float MinVotes { get; }
    /// <summary>Brightness (8-bit cell value) of the blank picture the game fades through, if one was next to the examples.</summary>
    internal int? FadeLevel { get; }

    /// <summary>Templates shipped with the app: the GTA VI pause menu and its map screen.</summary>
    public static IReadOnlyList<MenuTemplate> BuiltIn { get; } = [.. BuiltInTemplates.Json.Select(j => Parse(j, CutReason.PauseMenu))];

    /// <summary>Weighted number of tiles that show this menu. <paramref name="patterns"/> comes from <see cref="CellGrid.Patterns"/>.</summary>
    internal float Votes(ReadOnlySpan<float> patterns)
    {
        float votes = 0;
        foreach (var t in _tiles)
            if (Matches(t, patterns.Slice(t.Index * CellGrid.TileCells, CellGrid.TileCells))) votes += t.Weight;
        return votes;
    }

    private static bool Matches(Tile t, ReadOnlySpan<float> x)
    {
        Vector<float> dot = default, energy = default;
        ref float px = ref MemoryMarshal.GetReference(x);
        ref float pr = ref MemoryMarshal.GetArrayDataReference(t.Ref);
        ref float pu = ref MemoryMarshal.GetArrayDataReference(t.Use);
        for (nuint i = 0; i < CellGrid.TileCells; i += (nuint)Vector<float>.Count)
        {
            var v = Vector.LoadUnsafe(ref px, i);
            dot += v * Vector.LoadUnsafe(ref pr, i);
            energy += v * v * Vector.LoadUnsafe(ref pu, i);
        }
        float rms = MathF.Sqrt(Vector.Sum(energy) * t.Norm);
        if (rms < t.Detail * MinContrast || rms > t.Detail * MaxContrast) return false;
        return Vector.Sum(dot) * t.Norm >= MinCorrelation * rms * t.Detail;
    }

    /// <summary>
    /// Learns a menu from keyframes of one or more visits. Three keyframes (1-1.5 s) are enough; fade frames among them are ignored.
    /// </summary>
    /// <param name="negatives">
    /// Other keyframes, best spread over the whole recording. They tell what is HUD and not menu. Other visits to the same menu
    /// may be among them: only patterns that are on screen for more than 40 % of the time are treated as HUD.
    /// </param>
    /// <exception cref="InvalidOperationException">The stretch is not usable; the message is meant for the user.</exception>
    public static MenuTemplate Learn(string name, IReadOnlyList<SmallFrame> positives, IReadOnlyList<SmallFrame> negatives) =>
        Learn(name, [.. positives.Select(f => (f.TimeMs, CellGrid.Cells(f)))], [.. negatives.Select(f => (f.TimeMs, CellGrid.Cells(f)))]);

    internal static MenuTemplate Learn(string name, IReadOnlyList<(long TimeMs, byte[] Cells)> positives, IReadOnlyList<(long TimeMs, byte[] Cells)> negatives)
    {
        var pos = positives.Where(p => !CellGrid.IsFlat(p.Cells, out _)).Select(p => Patterns(p.Cells)).ToList();
        if (pos.Count < 2) throw new InvalidOperationException("Mark at least one second where the menu is fully visible.");
        pos = DropOutliers(pos);
        var tiles = StableTiles(pos);
        if (tiles.Count < DefaultMinVotes)
            throw new InvalidOperationException("There is too little fixed text or graphics in this stretch to recognise the menu again. " +
                                                "Mark a stretch where the menu is fully visible and not fading.");

        var neg = new float[negatives.Count][];
        Parallel.For(0, neg.Length, i => neg[i] = Patterns(negatives[i].Cells));
        tiles = Weigh(tiles, WithoutOwnVisit(tiles, positives, negatives, neg));
        RefuseGameplay(tiles, pos, neg);

        var fades = negatives.Concat(positives)
            .Where(n => positives.Any(p => Math.Abs(p.TimeMs - n.TimeMs) <= 1500) && CellGrid.IsFlat(n.Cells, out _))
            .Select(n => { CellGrid.IsFlat(n.Cells, out int level); return level; }).Order().ToList();
        return new MenuTemplate(name, [.. tiles], DefaultMinVotes, fades.Count > 0 ? fades[fades.Count / 2] : null, CutReason.TaughtMenu);
    }

    private static float[] Patterns(byte[] cells)
    {
        var p = new float[CellGrid.Count];
        CellGrid.Patterns(cells, p);
        return p;
    }

    /// <summary>Removes frames that do not show the same screen as the most typical one (the edge of the marked stretch, half-faded frames).</summary>
    private static List<float[]> DropOutliers(List<float[]> pos)
    {
        var sample = pos.Count <= 48 ? pos : [.. Enumerable.Range(0, 48).Select(i => pos[(int)((long)i * pos.Count / 48)])];
        int[] best = [];
        foreach (var reference in sample)
        {
            var tiles = Enumerable.Range(0, CellGrid.Tiles).Select(t => MakeTile(t, reference.AsSpan(t * CellGrid.TileCells, CellGrid.TileCells), ulong.MaxValue >> 16))
                                  .Where(t => t.Detail >= MinDetail).ToList();
            var n = pos.Select(p => tiles.Count(t => Matches(t, p.AsSpan(t.Index * CellGrid.TileCells, CellGrid.TileCells)))).ToArray();
            if (best.Length == 0 || n.Sum() > best.Sum()) best = n;
        }
        // The reference matches itself completely; judge the others by their middle value.
        double limit = 0.3 * best.Order().ElementAt(best.Length / 2);
        var kept = pos.Where((_, i) => best[i] >= limit && best[i] > 0).ToList();
        return kept.Count >= 2 ? kept : pos;
    }

    private static Tile MakeTile(int index, ReadOnlySpan<float> reference, ulong mask)
    {
        var r = reference.ToArray();
        float e = 0;
        for (int i = 0; i < r.Length; i++)
        {
            if ((mask >> i & 1) == 0) r[i] = 0;
            e += r[i] * r[i];
        }
        return new Tile(index, 1, mask, MathF.Sqrt(e / Math.Max(BitOperations.PopCount(mask), 1)), r);
    }

    private static List<Tile> StableTiles(List<float[]> pos)
    {
        var res = new List<Tile>();
        var v = new float[pos.Count];
        for (int t = 0; t < CellGrid.Tiles; t++)
        {
            // Median over the examples: whatever moves behind or next to the text averages out.
            var median = new float[CellGrid.TileCells]; var spread = new float[CellGrid.TileCells];
            for (int i = 0; i < median.Length; i++)
            {
                for (int k = 0; k < v.Length; k++) v[k] = pos[k][t * CellGrid.TileCells + i];
                Array.Sort(v); median[i] = v[v.Length / 2];
                float s = 0; foreach (float x in v) s += Math.Abs(x - median[i]);
                spread[i] = s / v.Length;
            }
            var full = MakeTile(t, median, ulong.MaxValue >> 16);
            if (full.Detail < MinDetail) continue;
            ulong mask = 0;
            for (int i = 0; i < median.Length; i++) if (spread[i] <= Math.Max(1.5f, 0.5f * full.Detail)) mask |= 1UL << i;
            if (BitOperations.PopCount(mask) < CellGrid.TileCells / 3) continue;
            var tile = MakeTile(t, median, mask);
            if (tile.Detail < MinDetail) continue;
            int same = pos.Count(p => Matches(tile, p.AsSpan(t * CellGrid.TileCells, CellGrid.TileCells)));
            if (same >= 0.7 * pos.Count) res.Add(tile);
        }
        return res;
    }

    /// <summary>
    /// The keyframes around the marked stretch that still show the menu say nothing about gameplay. In a short clip they would make
    /// the menu look like HUD, so leave them out - unless hardly anything remains, which is how real HUD looks.
    /// </summary>
    private static float[][] WithoutOwnVisit(List<Tile> tiles, IReadOnlyList<(long TimeMs, byte[])> positives, IReadOnlyList<(long TimeMs, byte[])> negatives, float[][] neg)
    {
        const int maxStepMs = 1100;                          // neighbouring keyframes; a sparse sample has none
        var own = new HashSet<int>();
        bool Shows(int f) => tiles.Count(t => Matches(t, neg[f].AsSpan(t.Index * CellGrid.TileCells, CellGrid.TileCells))) >= DefaultMinVotes;
        var order = Enumerable.Range(0, neg.Length).OrderBy(i => negatives[i].TimeMs).ToArray();
        long edge = positives.Min(p => p.TimeMs);
        foreach (int f in order.Reverse().SkipWhile(f => negatives[f].TimeMs >= edge))
        {
            if (edge - negatives[f].TimeMs > maxStepMs || !Shows(f)) break;
            own.Add(f); edge = negatives[f].TimeMs;
        }
        edge = positives.Max(p => p.TimeMs);
        foreach (int f in order.SkipWhile(f => negatives[f].TimeMs <= edge))
        {
            if (negatives[f].TimeMs - edge > maxStepMs || !Shows(f)) break;
            own.Add(f); edge = negatives[f].TimeMs;
        }
        return neg.Length - own.Count >= Math.Max(10, neg.Length / 5) ? [.. neg.Where((_, i) => !own.Contains(i))] : neg;
    }

    /// <summary>Drops tiles that are HUD, and lowers the vote of tiles gameplay matches by chance now and then.</summary>
    private static List<Tile> Weigh(List<Tile> tiles, float[][] neg)
    {
        if (neg.Length == 0) return tiles;
        const string notUnique = "What stays fixed in this stretch is also on screen during {0:0} % of the other frames, so the menu cannot be told apart from gameplay.";
        var hit = new bool[neg.Length, tiles.Count];
        Parallel.For(0, neg.Length, f =>
        {
            for (int t = 0; t < tiles.Count; t++) hit[f, t] = Matches(tiles[t], neg[f].AsSpan(tiles[t].Index * CellGrid.TileCells, CellGrid.TileCells));
        });
        double Share(int t, Func<int, bool> frame)
        {
            int n = 0, h = 0;
            for (int f = 0; f < neg.Length; f++) if (frame(f)) { n++; if (hit[f, t]) h++; }
            return n == 0 ? 0 : (double)h / n;
        }
        var share = Enumerable.Range(0, tiles.Count).Select(t => Share(t, _ => true)).ToArray();
        var keep = Enumerable.Range(0, tiles.Count).Where(t => share[t] <= MaxShareOfRecording).ToList();
        if (keep.Count < DefaultMinVotes) throw new InvalidOperationException(string.Format(notUnique, 100 * share.Max()));

        // Frames where many tiles agree are other visits to this menu, not gameplay; leave them out of the statistics.
        var visit = new bool[neg.Length];
        for (int f = 0; f < neg.Length; f++) visit[f] = keep.Count(t => hit[f, t]) >= DefaultMinVotes;
        double covered = visit.Count(x => x) / (double)neg.Length;
        if (covered > MaxShareOfRecording) throw new InvalidOperationException(string.Format(notUnique, 100 * covered));
        var res = keep.Select(t => tiles[t] with { Weight = (float)Math.Clamp(1.1 - 4 * Share(t, f => !visit[f]), 0, 1) }).Where(t => t.Weight > 0.2f).ToList();
        if (res.Sum(t => t.Weight) < DefaultMinVotes) throw new InvalidOperationException(string.Format(notUnique, 100 * share.Max()));
        return res;
    }

    /// <summary>
    /// A menu is on screen or it is not: hardly any frame shows three quarters of the needed tiles. Gameplay that was marked by
    /// mistake changes gradually, so frames just below the limit are as common as those above it.
    /// </summary>
    private static void RefuseGameplay(List<Tile> tiles, List<float[]> pos, float[][] neg)
    {
        var t = new MenuTemplate("", [.. tiles], DefaultMinVotes, null, CutReason.TaughtMenu);
        var votes = pos.Concat(neg).AsParallel().Select(p => t.Votes(p)).ToList();
        int hits = votes.Count(v => v >= DefaultMinVotes), near = votes.Count(v => v < DefaultMinVotes && v >= 0.75f * DefaultMinVotes);
        if (near >= 3 && near > 0.3 * hits)
            throw new InvalidOperationException("This looks like gameplay rather than a menu: parts of it turn up all over the recording, so the wrong scenes would be cut.");
    }

    // ---- JSON: per tile the reference as signed bytes (base64), the cell mask (hex), detail and weight ----

    private sealed record TileDto(
        [property: JsonPropertyName("i")] int Index, [property: JsonPropertyName("w")] float Weight, [property: JsonPropertyName("d")] float Detail,
        [property: JsonPropertyName("m")] string Mask, [property: JsonPropertyName("r")] byte[] Ref);
    private sealed record Dto(
        [property: JsonPropertyName("version")] int Version, [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("minVotes")] float MinVotes, [property: JsonPropertyName("fade")] int? Fade, [property: JsonPropertyName("tiles")] TileDto[] Tiles);

    public string ToJson() => JsonSerializer.Serialize(new Dto(1, Name, MinVotes, FadeLevel, [.. _tiles.Select(t =>
    {
        float peak = Math.Max(t.Ref.Max(Math.Abs), 1e-3f);
        return new TileDto(t.Index, MathF.Round(t.Weight, 2), MathF.Round(t.Detail, 2), t.Mask.ToString("x"), [.. t.Ref.Select(x => (byte)(sbyte)MathF.Round(x / peak * 127))]);
    })]));

    public static MenuTemplate FromJson(string json) => Parse(json, CutReason.TaughtMenu);

    private static MenuTemplate Parse(string json, CutReason reason)
    {
        Dto? d;
        try { d = JsonSerializer.Deserialize<Dto>(json); }
        catch (JsonException e) { throw new FormatException("This is not a menu template.", e); }
        if (d is not { Version: 1, Tiles.Length: > 0, Name: not null } || d.Tiles.Any(t => t.Index is < 0 or >= CellGrid.Tiles || t.Ref is not { Length: CellGrid.TileCells }))
            throw new FormatException("This menu template is damaged or from a newer version.");
        return new MenuTemplate(d.Name, [.. d.Tiles.Select(t =>
        {
            ulong mask = Convert.ToUInt64(t.Mask, 16);
            var tile = MakeTile(t.Index, [.. t.Ref.Select(b => (float)(sbyte)b)], mask);
            float scale = t.Detail / Math.Max(tile.Detail, 1e-3f);       // back to the original contrast
            return tile with { Weight = t.Weight, Detail = t.Detail, Ref = [.. tile.Ref.Select(x => x * scale)] };
        })], d.MinVotes, d.Fade, reason);
    }
}
