using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using Ps5Edit.Core;
using Ps5Edit.Core.Webm;
using Ps5Edit.Media;

namespace Ps5Edit.MediaTest;

/// <summary>Command line checks of the decoder and the scanner. Each returns the process exit code: 0 = passed.</summary>
internal static class Checks
{
    public static int Packets(string[] paths)
    {
        foreach (var path in paths)
        {
            using var f = WebmFile.Open(path);
            Console.WriteLine($"{Path.GetFileName(path)}: {f.Video} gops={f.Gops.Count} dur={f.DurationMs} audio={f.Audio?.CodecId} delay={f.Audio?.CodecDelayNs}");
            long minA = long.MaxValue, maxA = long.MinValue, prev = -1;
            int n = 0, odd = 0, step = Math.Max(1, f.Gops.Count / 400);
            for (int g = 0; g < f.Gops.Count; g++)
            {
                if (step > 1 && g % step > 1) { prev = -1; continue; }
                using var gop = f.ReadGop(g);
                long start = f.Gops[g].TimeMs, end = g + 1 < f.Gops.Count ? f.Gops[g + 1].TimeMs : f.DurationMs;
                foreach (var p in gop.Packets)
                {
                    if (p.IsVideo) continue;
                    minA = Math.Min(minA, p.TimeMs - start); maxA = Math.Max(maxA, p.TimeMs - end);
                    if (prev >= 0 && p.TimeMs - prev != 20) odd++;
                    prev = p.TimeMs; n++;
                }
            }
            Console.WriteLine($"  audio starts >= {minA} ms from its GOP's start and <= {maxA} ms from its end; {n} packets, {odd} not 20 ms apart");
        }
        return 0;
    }

    /// <summary>Compares unscaled 4K output with ffmpeg's software VP9 decoder, one MD5 per frame.</summary>
    public static int Md5(string path, int firstGop, int count)
    {
        using var file = WebmFile.Open(path);
        var mine = new List<string>();
        Gpu.MakeCurrent();
        using (var decoder = new NvDecoder(file.Video.CodecId, 0, 0, false, 4, (d, _, s) => mine.Add(Hash(d.Stream, s))))
        {
            for (int g = firstGop; g < firstGop + count; g++)
            {
                using var gop = file.ReadGop(g);
                foreach (var p in gop.Packets) if (p.IsVideo) decoder.Decode(gop.Payload(p), p.TimeMs);
            }
            decoder.Flush();
        }

        string ss = (file.Gops[firstGop].TimeMs / 1000.0).ToString("F3", CultureInfo.InvariantCulture);
        var psi = new ProcessStartInfo("ffmpeg", $"-v error -ss {ss} -c:v vp9 -i \"{path}\" -map 0:v:0 -frames:v {mine.Count} -fps_mode passthrough -f framemd5 -")
            { RedirectStandardOutput = true };
        using var ff = Process.Start(psi)!;
        var theirs = ff.StandardOutput.ReadToEnd().Split('\n').Where(l => l.Length > 0 && l[0] != '#').Select(l => l.Split(',')[^1].Trim()).ToList();
        ff.WaitForExit();
        int same = mine.Zip(theirs).Count(x => x.First == x.Second);
        Console.WriteLine($"GOP {firstGop}+{count} at {ss} s: {mine.Count} NVDEC frames, {theirs.Count} ffmpeg frames, {same} identical");
        return same == mine.Count && mine.Count == theirs.Count ? 0 : 1;
    }

    /// <summary>MD5 of the frame in ffmpeg's yuv420p10le layout, or yuv420p for 8-bit video.</summary>
    private static string Hash(nint stream, Surface s)
    {
        var f = RenderCheck.Download(s, stream);
        int luma = f.Y.Length, quarter = luma / 4;
        var planar = new ushort[luma * 3 / 2];
        f.Y.CopyTo(planar, 0);
        for (int i = 0; i < quarter; i++) (planar[luma + i], planar[luma + quarter + i]) = (f.UV[2 * i], f.UV[2 * i + 1]);
        return Convert.ToHexStringLower(MD5.HashData(s.BytesPerSample == 2
            ? System.Runtime.InteropServices.MemoryMarshal.AsBytes<ushort>(planar) : Array.ConvertAll(planar, v => (byte)(v >> 2))));
    }

    public static int Scan(string path, int first, int count)
    {
        using var file = WebmFile.Open(path);
        var sw = Stopwatch.StartNew();
        int n = 0, bad = 0;
        double firstFrame = 0;
        KeyframeScanner.Scan(file, first, count, f =>
        {
            if (n == 0) firstFrame = sw.Elapsed.TotalMilliseconds;
            if (f.GopIndex != first + n || f.TimeMs != file.Gops[f.GopIndex].TimeMs || f.Y.Max() == 0) bad++;
            n++;
        });
        double s = sw.Elapsed.TotalSeconds;
        int expected = Math.Min(count, file.Gops.Count - first);
        Console.WriteLine($"scan: {n} of {expected} keyframes in {s:F2} s = {n / s:F0}/s, first after {firstFrame:F0} ms, wrong index/time/empty: {bad}");

        int gop = first + expected / 2;
        sw.Restart();
        var all = KeyframeScanner.DecodeGop(file, gop);
        Console.WriteLine($"DecodeGop({gop}): {all.Count} frames in {sw.Elapsed.TotalMilliseconds:F0} ms, times {all[0].TimeMs}..{all[^1].TimeMs}");
        SmallFrame? key = null;
        KeyframeScanner.Scan(file, gop, 1, f => key = f);
        bool same = key!.Y.AsSpan().SequenceEqual(all[0].Y) && key.UV.AsSpan().SequenceEqual(all[0].UV);
        Console.WriteLine($"DecodeGop's first frame equals the scanned keyframe: {same}");
        return n == expected && bad == 0 && same ? 0 : 1;
    }
}
