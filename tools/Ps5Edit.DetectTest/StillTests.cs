using Ps5Edit.Core;
using Ps5Edit.Core.Detection;
using Ps5Edit.Core.Webm;

namespace Ps5Edit.DetectTest;

/// <summary>
/// Still pictures do not occur in the recordings, so they are made here: a drawn settings screen or a frozen game frame with a
/// menu over it, with compression noise, put between real gameplay keyframes. The opposite case uses the real footage.
/// </summary>
internal static class StillTests
{
    private const int W = SmallFrame.AnalysisWidth, H = SmallFrame.AnalysisHeight;

    public static void Run(Recording longRec, Recording shortRec)
    {
        Console.WriteLine("\n=== still pictures (synthetic, between real gameplay; noise = standard deviation in 10-bit codes) ===");
        var gameplay = Enumerable.Range(300, 12).Select(i => shortRec.Frame(i).Y).ToArray();
        var game = shortRec.Frame(405).Y;
        (string Name, Func<int, ushort[]> Picture, int Frames, double Noise, bool Cut)[] cases =
        [
            ("settings screen, 3 s", _ => Settings(), 7, 1.5, true),
            ("settings screen, 3 times the noise of the real map", _ => Settings(), 7, 2, true),
            ("settings screen, just 2 s", _ => Settings(), 5, 1.5, true),
            ("settings screen, only 1.5 s", _ => Settings(), 4, 1.5, false),
            ("blinking cursor", k => Box(Settings(), 200, 130, 3, 14, k % 2 == 0 ? 600 : 150), 7, 1.5, true),
            ("turning spinner", k => Spinner(Settings(), 240, 200, 14, k), 7, 1.5, true),
            ("cursor and spinner and clock", k => Box(Spinner(Box(Settings(), 200, 130, 3, 14, k % 2 == 0 ? 600 : 150), 240, 200, 14, k), 440, 8, 24, 8, 300 + 40 * (k % 3)), 7, 1.5, true),
            ("frozen game under a menu", _ => Overlay(game), 7, 1.5, true),
            ("frozen game frame alone", _ => (ushort[])game.Clone(), 7, 1.5, true),
            ("black screen, 3 s", _ => Flat(64), 7, 1, false),
            ("near-black noise, 3 s", _ => Flat(66), 7, 3, false),
            ("large video inside a still page", k => Paste(Settings(), gameplay[k % 12], 120, 60, 240, 135), 7, 1.5, false),
            ("slow fade of a still page", k => Blend(Settings(), 64, k / 7.0), 7, 1.5, false)
        ];
        double auto = new DetectorOptions().AutoCutConfidence;
        int bad = 0;
        foreach (var c in cases)
        {
            var rnd = new Random(1);
            var d = new PauseDetector(new DetectorOptions(), MenuTemplate.BuiltIn);
            int n = 0;
            void Feed(ushort[] y, double noise)
            {
                var f = new SmallFrame(W, H) { TimeMs = 500L * n++ };
                for (int i = 0; i < y.Length; i++) f.Y[i] = (ushort)Math.Clamp(y[i] + Gauss(rnd) * noise, 0, 1023);
                d.Add(f);
            }
            foreach (var y in gameplay) Feed(y, 0);
            long from = 500L * n;
            for (int k = 0; k < c.Frames; k++) Feed(c.Picture(k), c.Noise);
            long to = 500L * n;
            foreach (var y in gameplay) Feed(y, 0);
            var r = d.Finish(500L * n);
            bool exact = r.Count == 1 && r[0].Reason == CutReason.Still && r[0].StartMs == from && r[0].EndMs == to && r[0].Confidence >= auto;
            bool ok = c.Cut ? exact : r.All(x => x.Confidence < auto);
            if (!ok) bad++;
            Console.WriteLine($"  {(ok ? "ok  " : "FAIL")} {c.Name}: {(c.Cut ? "must be cut" : "must stay")}, got {(r.Count == 0 ? "nothing" : string.Join("; ", r.Select(x => $"{x.StartMs - from:+0;-0;0}..{x.EndMs - to:+0;-0;0} ms from ideal, confidence {x.Confidence:0.00}")))}");
        }
        Console.WriteLine($"  {cases.Length - bad}/{cases.Length} as wanted");

        Console.WriteLine("  still detector alone on real footage (menu templates off), gameplay must not fire:");
        foreach (var rec in (Recording[])[longRec, shortRec])
            foreach (double level in (double[])[1, 0.5, 0.25])
            {
                // Darkened copies stand for games with near-black scenes: less signal, same rules.
                var d = new PauseDetector(new DetectorOptions(), []);
                foreach (var f in rec.Frames())
                {
                    if (level < 1) for (int i = 0; i < f.Y.Length; i++) f.Y[i] = (ushort)Math.Max(64 + (f.Y[i] - 64) * level, 0);
                    d.Add(f);
                }
                foreach (double seconds in (double[])[2, 1])
                {
                    var r = d.Evaluate(new DetectorOptions { MinStillSeconds = seconds }, rec.DurationMs);
                    bool Gameplay(DetectedRange x) => Enumerable.Range(0, rec.Count).Any(i => rec.Times[i] >= x.StartMs && rec.Times[i] < x.EndMs && rec.Labels[i] == Label.Gameplay);
                    Console.WriteLine($"    {rec.Name}, brightness x{level}, at least {seconds} s: {r.Count(Gameplay)} ranges in gameplay{string.Concat(r.Where(Gameplay).Select(x => $" [{Program.Clock(x.StartMs)}-{Program.Clock(x.EndMs)} {x.Confidence:0.00}]"))}, {r.Count(x => !Gameplay(x))} in the unmoved map");
                }
            }
    }

    /// <summary>Menus that open in other ways than GTA VI: made from the moving first part of a real GOP.</summary>
    public static void Openings(WebmFile file, Func<int, IReadOnlyList<SmallFrame>> gopFrames)
    {
        Console.WriteLine("  made-up openings, all beginning at frame 13 of the GOP:");
        const int at = 13, gop = 2817;                       // the car drives until frame 18, new picture on odd frames
        var real = gopFrames(gop);
        var frozen = real[at - 1].Y;
        var overlay = Overlay(frozen);
        var other = gopFrames(386)[0].Y;
        (string Name, Func<int, ushort[]> Frame, bool Still)[] cases =
        [
            ("hard cut to a settings screen", _ => Settings(), true),
            ("the same, reported as menu", _ => Settings(), false),
            ("fade to black in 10 frames, then settings", k => k < 10 ? Blend(frozen, 64, (k + 1) / 10.0) : Settings(), false),
            ("crossfade to settings in 12 frames", k => Mix(frozen, Settings(), (k + 1) / 12.0), true),
            ("crossfade to a bright picture in 12 frames", k => Mix(frozen, other, (k + 1) / 12.0), false),
            ("dimmed overlay pops up", _ => overlay, true),
            ("overlay fades in over the frozen game in 8 frames", k => Mix(frozen, overlay, (k + 1) / 8.0), false),
            ("panel slides in over the frozen game in 12 frames", k => SlideIn(frozen, Settings(), 180, (k + 1) / 12.0), false)
        ];
        foreach (var c in cases)
        {
            var rnd = new Random(2);
            SmallFrame Make(ushort[] y, long time)
            {
                var f = new SmallFrame(W, H) { TimeMs = time };
                for (int i = 0; i < y.Length; i++) f.Y[i] = (ushort)Math.Clamp(y[i] + Gauss(rnd) * 0.6, 0, 1023);
                return f;
            }
            var frames = real.Select((f, k) => k < at ? f : Make(c.Frame(k - at), f.TimeMs)).ToList();
            var key = Make(c.Frame(real.Count - at), file.Gops[gop + 1].TimeMs);
            var coarse = new DetectedRange(key.TimeMs, key.TimeMs + 5000, c.Still ? CutReason.Still : CutReason.TaughtMenu, 1, "");
            var r = new PauseDetector(new DetectorOptions(), []).Refine(coarse, file, g => g == gop ? frames : [key]);
            int got = frames.TakeWhile(f => f.TimeMs < r.StartMs).Count();
            Console.WriteLine($"    {c.Name}: frame {got} ({got - at:+0;-0;0})");
        }
    }

    /// <summary>Luma of an SDR recording of the same picture: PQ to light, reference white 203 nit, gamma 2.2, 8-bit steps.</summary>
    public static void ToSdr(ushort[] y)
    {
        for (int i = 0; i < y.Length; i++) y[i] = SdrCurve[y[i]];
    }

    private static readonly ushort[] SdrCurve = [.. Enumerable.Range(0, 1024).Select(v =>
    {
        double p = Math.Pow(Math.Clamp((v - 64) / 876.0, 0, 1), 1 / 78.84375);
        double nits = 10000 * Math.Pow(Math.Max(p - 0.8359375, 0) / (18.8515625 - 18.6875 * p), 1 / 0.1593017578125);
        return (ushort)(4 * Math.Round(16 + 219 * Math.Pow(Math.Min(nits / 203, 1), 1 / 2.2)));
    })];

    /// <summary>A game HUD in the corners: health, ammunition, a score and a row of icons.</summary>
    public static void DrawHud(ushort[] y)
    {
        Text(y, 90, 246, 110, 10, 620, 90); Text(y, 90, 258, 80, 8, 560, 91);
        Text(y, 340, 230, 120, 14, 640, 92); Text(y, 180, 250, 120, 12, 600, 93);
        Text(y, 60, 34, 120, 12, 600, 94); Text(y, 330, 90, 120, 12, 600, 95);
    }

    private static double Gauss(Random r) => Math.Sqrt(-2 * Math.Log(1 - r.NextDouble())) * Math.Cos(2 * Math.PI * r.NextDouble());

    private static ushort[] Flat(int level) { var y = new ushort[W * H]; Array.Fill(y, (ushort)level); return y; }

    private static ushort[] Box(ushort[] y, int x0, int y0, int w, int h, int level)
    {
        for (int r = y0; r < y0 + h; r++) y.AsSpan(r * W + x0, w).Fill((ushort)level);
        return y;
    }

    /// <summary>A line of "text": random strokes one or two pixels wide.</summary>
    private static void Text(ushort[] y, int x0, int y0, int length, int height, int level, int seed)
    {
        var rnd = new Random(seed);
        for (int x = x0; x < x0 + length; x += rnd.Next(2, 5))
            Box(y, x, y0 + rnd.Next(0, height / 2), rnd.Next(1, 3), rnd.Next(height / 2, height) - height / 4, level);
    }

    /// <summary>Something like a PS5 settings page: dark blue gradient, title, list with one highlighted row, button legend.</summary>
    private static ushort[] Settings()
    {
        var y = new ushort[W * H];
        for (int r = 0; r < H; r++) for (int x = 0; x < W; x++) y[r * W + x] = (ushort)(130 + r / 6 + x / 12);
        Text(y, 30, 18, 90, 12, 560, 1);
        Box(y, 28, 96, 180, 16, 330);
        for (int k = 0; k < 7; k++) Text(y, 36, 56 + 22 * k, 60 + 13 * (k * 5 % 7), 8, 500, 10 + k);
        for (int k = 0; k < 5; k++) Text(y, 250, 60 + 14 * k, 180, 6, 400, 30 + k);
        Text(y, 360, 250, 90, 7, 520, 50);
        return y;
    }

    private static ushort[] Overlay(ushort[] game)
    {
        var y = Array.ConvertAll(game, v => (ushort)(64 + (v - 64) / 2));
        Box(y, 160, 60, 160, 150, 200);
        for (int k = 0; k < 6; k++) Text(y, 180, 76 + 20 * k, 90, 9, 540, 70 + k);
        return y;
    }

    private static ushort[] Spinner(ushort[] y, int cx, int cy, int radius, int k)
    {
        for (int dot = 0; dot < 8; dot++)
        {
            double a = Math.PI / 4 * dot;
            Box(y, cx + (int)(radius * Math.Cos(a)) - 1, cy + (int)(radius * Math.Sin(a)) - 1, 4, 4, dot == k * 3 % 8 ? 650 : 250);
        }
        return y;
    }

    private static ushort[] Paste(ushort[] y, ushort[] src, int x0, int y0, int w, int h)
    {
        for (int r = 0; r < h; r++) for (int x = 0; x < w; x++) y[(y0 + r) * W + x0 + x] = src[r * H / h * W + x * W / w];
        return y;
    }

    private static ushort[] Mix(ushort[] a, ushort[] b, double t) => [.. a.Select((v, i) => (ushort)(v + (b[i] - v) * Math.Min(t, 1)))];

    private static ushort[] SlideIn(ushort[] game, ushort[] panel, int width, double t)
    {
        var y = (ushort[])game.Clone();
        int shown = (int)(width * Math.Min(t, 1));
        for (int r = 0; r < H; r++) panel.AsSpan(r * W + width - shown, shown).CopyTo(y.AsSpan(r * W, shown));
        return y;
    }

    private static ushort[] Blend(ushort[] y, int level, double a) => Array.ConvertAll(y, v => (ushort)(v + (level - v) * a));
}
