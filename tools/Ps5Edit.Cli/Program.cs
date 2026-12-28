using System.Diagnostics;
using Ps5Edit.Core.Export;
using Ps5Edit.Core.Webm;
using Ps5Edit.Media;

if (args.Length < 2) { Console.WriteLine("ps5edit info <file.webm>...\nps5edit cut <out.webm> (<file.webm> <startMs-endMs,...>)...\nps5edit dump <file.webm> <out.p010>"); return 1; }

switch (args[0])
{
    case "info":
        foreach (var path in args.Skip(1))
        {
            var sw = Stopwatch.StartNew();
            using var f = WebmFile.Open(path);
            Console.WriteLine($"{Path.GetFileName(path)}: opened in {sw.Elapsed.TotalMilliseconds:F1} ms");
            Console.WriteLine($"  {f.Video}  HDR={f.Video.IsHdr}");
            Console.WriteLine($"  {f.Audio}");
            Console.WriteLine($"  {f.Gops.Count} GOPs, {f.DurationMs} ms, segment at {f.SegmentStart}");
            sw.Restart();
            long bytes = 0; int video = 0, audio = 0, badStart = 0, straddle = 0;
            var audioDur = new Dictionary<long, int>(); long prevA = -1;
            int n = Math.Min(f.Gops.Count, 400);
            for (int i = 0; i < n; i++)
            {
                using var g = f.ReadGop(i);
                bytes += g.Length;
                var firstV = g.Packets.First(p => p.IsVideo);
                if (!firstV.IsKey || firstV.TimeMs != f.Gops[i].TimeMs || g.Packets.Count(p => p.IsVideo && p.IsKey) != 1) badStart++;
                long next = i + 1 < f.Gops.Count ? f.Gops[i + 1].TimeMs : long.MaxValue;
                foreach (var p in g.Packets)
                {
                    if (p.IsVideo) { video++; continue; }
                    audio++;
                    if (p.TimeMs < f.Gops[i].TimeMs || p.TimeMs >= next) straddle++;
                    if (prevA >= 0) audioDur[p.TimeMs - prevA] = audioDur.GetValueOrDefault(p.TimeMs - prevA) + 1;
                    prevA = p.TimeMs;
                }
            }
            Console.WriteLine($"  first {n} GOPs: {video} video / {audio} audio packets, bad GOP starts {badStart}, audio outside its GOP's time span {straddle}");
            Console.WriteLine($"  audio spacing ms: {string.Join(", ", audioDur.OrderBy(k => k.Key).Select(k => $"{k.Key}x{k.Value}"))}");
            Console.WriteLine($"  read {bytes / 1e6:F0} MB in {sw.ElapsedMilliseconds} ms ({bytes / 1e6 / sw.Elapsed.TotalSeconds:F0} MB/s)");
        }
        return 0;
    case "cut": // cut <out.webm> (<file.webm> <startMs-endMs,...>)...   starts are moved to the next keyframe
    {
        var ranges = new List<KeepRange>();
        for (int i = 2; i + 1 < args.Length; i += 2)
        {
            var f = WebmFile.Open(args[i]);
            foreach (var part in args[i + 1].Split(','))
            {
                var se = part.Split('-');
                ranges.Add(new KeepRange(f, f.Gops[f.GopFrom(long.Parse(se[0]))].TimeMs, se[1] == "end" ? f.DurationMs : long.Parse(se[1])));
            }
        }
        double copied = 0;   // when the last cluster was handed to Windows; the rest is waiting for the disk
        var r = await Stitcher.ExportAsync(ranges, args[1], new DirectProgress(p => copied = Math.Max(copied, p.Seconds)));
        Console.WriteLine($"{r.Path}: {r.Bytes / 1e6:F0} MB, {r.DurationMs} ms, {r.Joins} joins, copied after {copied:F2} s, on disk after {r.Seconds:F2} s ({r.Bytes / 1e6 / r.Seconds:F0} MB/s)");
        foreach (var k in ranges) Console.WriteLine($"  {k.StartMs}-{k.EndMs}  {Path.GetFileName(k.File.Path)}");
        return 0;
    }
    case "dump": // every keyframe exactly as the detector sees it: 480x270 P010, the input format of Ps5Edit.DetectTest
    {
        using var f = WebmFile.Open(args[1]);
        using var o = File.Create(args[2]);
        KeyframeScanner.Scan(f, 0, f.Gops.Count, s =>
        {
            foreach (var plane in (ushort[][])[s.Y, s.UV])
                o.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes<ushort>(Array.ConvertAll(plane, v => (ushort)(v << 6))));
        });
        return 0;
    }
    default:
        Console.WriteLine($"Unknown command {args[0]}");
        return 1;
}

/// <summary>Calls back directly; Progress&lt;T&gt; would post to the thread pool and arrive out of order.</summary>
internal sealed class DirectProgress(Action<ExportProgress> on) : IProgress<ExportProgress>
{
    public void Report(ExportProgress value) { lock (this) on(value); }
}
