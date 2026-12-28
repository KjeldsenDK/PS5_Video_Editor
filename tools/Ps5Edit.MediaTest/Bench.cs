using System.Diagnostics;
using Ps5Edit.Core.Webm;
using Ps5Edit.Media;
using Ps5Edit.Media.Native;

namespace Ps5Edit.MediaTest;

/// <summary>Finds out what limits the keyframe scanner: the disk, one decoder session or the hardware.</summary>
internal static class Bench
{
    public static int Run(string path)
    {
        using var file = WebmFile.Open(path);
        Gpu.MakeCurrent();
        var caps = new NvCuvid.DecodeCaps { CodecType = NvCuvid.CodecVp9, ChromaFormat = 1, BitDepthMinus8 = 2 };
        NvCuvid.cuvidGetDecoderCaps(ref caps);
        Console.WriteLine($"NVDEC engines: {caps.NumNvdecs}, output format mask {caps.OutputFormatMask:X}, max {caps.MaxWidth}x{caps.MaxHeight}");

        int n = Math.Min(400, file.Gops.Count);
        var keys = new byte[n][];
        var sw = Stopwatch.StartNew();
        Parallel.For(0, n, new ParallelOptions { MaxDegreeOfParallelism = 8 }, i =>
        {
            byte[] b = [];
            int len = file.ReadKeyframe(file.Gops.Count / 3 + i < file.Gops.Count ? file.Gops.Count / 3 + i : i, ref b);
            keys[i] = b[..len];
        });
        Console.WriteLine($"read {n} keyframes: {n / sw.Elapsed.TotalSeconds:F0}/s, average {keys.Average(k => k.Length) / 1024:F0} KB");

        for (int round = 0; round < 2; round++)
            foreach (var (name, w, h, latency, map, intra) in new[]
            {
                ("480x270, 2 in flight", 480, 270, 2, true, true), ("480x270, 4 in flight", 480, 270, 4, true, true), ("480x270, 8 in flight", 480, 270, 8, true, true),
                ("480x270, not intra-only", 480, 270, 4, true, false), ("unscaled", 0, 0, 4, true, true), ("decoded, never fetched", 480, 270, 4, false, true)
            })
            {
                using var d = new NvDecoder("V_VP9", w, h, intra, latency, (_, _, _) => { });
                if (!map) d.Wanted = _ => false;
                sw.Restart();
                for (int i = 0; i < n; i++) d.Decode(keys[i], i);
                d.Flush();
                Console.WriteLine($"{name}: {n / sw.Elapsed.TotalSeconds:F0} keyframes/s, {keys.Sum(k => k.Length) * 8e-9 / sw.Elapsed.TotalSeconds:F2} Gbit/s");
            }

        // Whole GOPs, as playback feeds them.
        var gops = Enumerable.Range(file.Gops.Count / 3, 20).Select(file.ReadGop).ToList();
        using (var d = new NvDecoder("V_VP9", 0, 0, false, 4, (_, _, _) => { }))
        {
            int frames = 0;
            sw.Restart();
            foreach (var g in gops) foreach (var p in g.Packets) if (p.IsVideo) { d.Decode(g.Payload(p), 0); frames++; }
            d.Flush();
            Console.WriteLine($"all frames, unscaled: {frames / sw.Elapsed.TotalSeconds:F0} frames/s");
        }
        gops.ForEach(g => g.Dispose());
        return 0;
    }
}
