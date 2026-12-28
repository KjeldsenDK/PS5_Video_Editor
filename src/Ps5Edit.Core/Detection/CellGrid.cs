using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

[assembly: InternalsVisibleTo("detecttest")]

namespace Ps5Edit.Core.Detection;

/// <summary>
/// The low-resolution view all detection works on: the 480x270 luma plane averaged over 5x5 pixels (96x54 cells),
/// grouped in 12x9 tiles of 8x6 cells. Menu text is about one cell high here, which is enough to recognise a tab bar
/// while noise, film grain and one-pixel shifts average out.
/// </summary>
internal static class CellGrid
{
    public const int Px = 5, W = SmallFrame.AnalysisWidth / Px, H = SmallFrame.AnalysisHeight / Px, Count = W * H;
    public const int TileW = 8, TileH = 6, TilesX = W / TileW, TilesY = H / TileH, Tiles = TilesX * TilesY, TileCells = TileW * TileH;

    /// <summary>Stored cells are 8 bit: 10-bit code value / 4.</summary>
    public const int Unit = 4;

    public static void Check(SmallFrame f)
    {
        if (f.Width != SmallFrame.AnalysisWidth || f.Height != SmallFrame.AnalysisHeight)
            throw new ArgumentException($"Analysis frames must be {SmallFrame.AnalysisWidth}x{SmallFrame.AnalysisHeight}, got {f.Width}x{f.Height}.");
    }

    /// <summary>Sum, minimum and maximum of the 25 pixels of every cell.</summary>
    [SkipLocalsInit]
    public static void Reduce(ReadOnlySpan<ushort> y, Span<ushort> sum, Span<ushort> min, Span<ushort> max)
    {
        const int w = SmallFrame.AnalysisWidth;
        Span<ushort> cs = stackalloc ushort[w], cl = stackalloc ushort[w], ch = stackalloc ushort[w];
        ref ushort src = ref MemoryMarshal.GetReference(y);
        for (int cy = 0; cy < H; cy++)
        {
            nuint row = (nuint)(cy * Px * w);
            for (nuint x = 0; x < w; x += (nuint)Vector<ushort>.Count)
            {
                var v = Vector.LoadUnsafe(ref src, row + x);
                Vector<ushort> s = v, lo = v, hi = v;
                for (nuint r = 1; r < Px; r++)
                {
                    v = Vector.LoadUnsafe(ref src, row + r * w + x);
                    s += v; lo = Vector.Min(lo, v); hi = Vector.Max(hi, v);
                }
                s.StoreUnsafe(ref cs[0], x); lo.StoreUnsafe(ref cl[0], x); hi.StoreUnsafe(ref ch[0], x);
            }
            for (int cx = 0, i = cy * W, x = 0; cx < W; cx++, i++, x += Px)
            {
                sum[i] = (ushort)(cs[x] + cs[x + 1] + cs[x + 2] + cs[x + 3] + cs[x + 4]);
                min[i] = Math.Min(Math.Min(Math.Min(cl[x], cl[x + 1]), Math.Min(cl[x + 2], cl[x + 3])), cl[x + 4]);
                max[i] = Math.Max(Math.Max(Math.Max(ch[x], ch[x + 1]), Math.Max(ch[x + 2], ch[x + 3])), ch[x + 4]);
            }
        }
    }

    /// <summary>Sum of the absolute pixel differences of every cell.</summary>
    [SkipLocalsInit]
    public static void Difference(ReadOnlySpan<ushort> a, ReadOnlySpan<ushort> b, Span<ushort> sum)
    {
        const int w = SmallFrame.AnalysisWidth;
        Span<ushort> cs = stackalloc ushort[w];
        ref ushort ra = ref MemoryMarshal.GetReference(a);
        ref ushort rb = ref MemoryMarshal.GetReference(b);
        for (int cy = 0; cy < H; cy++)
        {
            nuint row = (nuint)(cy * Px * w);
            for (nuint x = 0; x < w; x += (nuint)Vector<ushort>.Count)
            {
                var s = Vector<ushort>.Zero;
                for (nuint r = 0; r < Px; r++)
                {
                    var va = Vector.LoadUnsafe(ref ra, row + r * w + x);
                    var vb = Vector.LoadUnsafe(ref rb, row + r * w + x);
                    s += Vector.Max(va, vb) - Vector.Min(va, vb);
                }
                s.StoreUnsafe(ref cs[0], x);
            }
            for (int cx = 0, i = cy * W, x = 0; cx < W; cx++, i++, x += Px)
                sum[i] = (ushort)(cs[x] + cs[x + 1] + cs[x + 2] + cs[x + 3] + cs[x + 4]);
        }
    }

    /// <summary>Cell averages in 8-bit units.</summary>
    public static byte[] ToBytes(ReadOnlySpan<ushort> sum)
    {
        var c = new byte[Count];
        const int div = Px * Px * Unit;
        for (int i = 0; i < c.Length; i++) c[i] = (byte)Math.Min((sum[i] + div / 2) / div, 255);
        return c;
    }

    public static byte[] Cells(SmallFrame f)
    {
        Check(f);
        Span<ushort> sum = stackalloc ushort[Count], min = stackalloc ushort[Count], max = stackalloc ushort[Count];
        Reduce(f.Y, sum, min, max);
        return ToBytes(sum);
    }

    /// <summary>Cell averages as 10-bit code values, full precision.</summary>
    public static float[] Means(SmallFrame f)
    {
        Check(f);
        Span<ushort> sum = stackalloc ushort[Count], min = stackalloc ushort[Count], max = stackalloc ushort[Count];
        Reduce(f.Y, sum, min, max);
        var m = new float[Count];
        for (int i = 0; i < m.Length; i++) m[i] = sum[i] / (float)(Px * Px);
        return m;
    }

    /// <summary>
    /// The fine detail of every tile, <see cref="TileCells"/> values each. Subtracting the 5x3 neighbourhood removes what shines
    /// through a semi-transparent menu bar; removing row and column averages per tile removes straight edges (letterbox bars,
    /// panel borders), which gameplay has too. What remains is mostly text and icons.
    /// </summary>
    [SkipLocalsInit]
    public static void Patterns(ReadOnlySpan<byte> cells, Span<float> tiles)
    {
        Span<int> col = stackalloc int[W + 4];
        Span<float> hp = stackalloc float[Count];
        for (int y = 0; y < H; y++)
        {
            var up = cells.Slice(Math.Max(y - 1, 0) * W, W);
            var mid = cells.Slice(y * W, W);
            var dn = cells.Slice(Math.Min(y + 1, H - 1) * W, W);
            for (int x = 0; x < W; x++) col[x + 2] = up[x] + mid[x] + dn[x];
            col[0] = col[1] = col[2]; col[W + 2] = col[W + 3] = col[W + 1];
            var o = hp.Slice(y * W, W);
            int run = col[0] + col[1] + col[2] + col[3];
            for (int x = 0; x < W; x++)
            {
                run += col[x + 4];
                o[x] = mid[x] - run * (1f / 15);
                run -= col[x];
            }
        }
        Span<float> cm = stackalloc float[TileW];
        for (int t = 0; t < Tiles; t++)
        {
            int org = t / TilesX * TileH * W + t % TilesX * TileW;
            var d = tiles.Slice(t * TileCells, TileCells);
            cm.Clear();
            for (int r = 0; r < TileH; r++)
            {
                var s = hp.Slice(org + r * W, TileW);
                var q = d.Slice(r * TileW, TileW);
                float m = 0;
                for (int x = 0; x < TileW; x++) m += s[x];
                m *= 1f / TileW;
                for (int x = 0; x < TileW; x++) { q[x] = s[x] - m; cm[x] += q[x]; }
            }
            for (int r = 0; r < TileH; r++)
                for (int x = 0; x < TileW; x++) d[r * TileW + x] -= cm[x] * (1f / TileH);
        }
    }

    public static float StdDev(ReadOnlySpan<byte> cells)
    {
        long s = 0, q = 0;
        foreach (byte c in cells) { s += c; q += c * c; }
        double m = (double)s / cells.Length;
        return (float)Math.Sqrt(Math.Max((double)q / cells.Length - m * m, 0));
    }

    /// <summary>
    /// True for a picture of one flat colour (a fade between menu and game), returned in <paramref name="level"/> as 8-bit cell value.
    /// A few cells may differ: the button legend is often drawn before the rest of the menu.
    /// </summary>
    public static bool IsFlat(ReadOnlySpan<byte> cells, out int level)
    {
        Span<int> hist = stackalloc int[256];
        hist.Clear();
        foreach (byte c in cells) hist[c]++;
        int acc = 0; level = 0;
        while ((acc += hist[level]) * 2 < cells.Length) level++;
        int near = 0;
        for (int v = Math.Max(level - 1, 0); v <= Math.Min(level + 1, 255); v++) near += hist[v];
        // A very dark scene is nearly flat as well, so black has to be perfect.
        return near >= cells.Length * (level < 20 ? 0.998 : 0.96);
    }
}
