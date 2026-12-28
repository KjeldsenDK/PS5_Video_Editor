using System.Diagnostics;
using System.Globalization;
using Ps5Edit.Core.Export;
using Ps5Edit.Core.Webm;
using Ps5Edit.Encode;
using Ps5Edit.EncodeTest;

// Test harness for the SDR export.
//   encodetest check
//   encodetest speed <recording> [H265_10bit | H265 | H264] [seconds]       what each stage can do on its own
//   encodetest convert <out.raw> [codec= height= look= white= as below] <recording>:<seconds>      one picture, as it goes into the encoder
//   encodetest export <out.mp4> [codec=H265_10bit] [quality=Balanced] [height=2160] [look=Natural] [white=203] [culture=da-DK] [cancel=seconds] [workers=2]
//                     [lossless=<out.webm>] <recording>[:start-end] ...        (seconds; starts snap to the keyframe before)
// lossless= also writes the same edit through the lossless export, as the reference for sync and frame counts.
Background.FollowProcessPriority();
if (args is ["check"])
{
    var sw = Stopwatch.StartNew();
    Console.WriteLine($"available: {SdrExporter.IsAvailable(out string reason)} {reason} ({sw.ElapsedMilliseconds} ms)");
    return 0;
}
if (args is ["speed", _, ..])
    return SpeedTest.Run(args[1], args.Length > 2 ? Enum.Parse<SdrCodec>(args[2]) : SdrCodec.H265_10bit, args.Length > 3 ? int.Parse(args[3]) : 3);
if (args.Length < 3 || args[0] is not ("export" or "convert")) { Console.WriteLine("See the comment at the top of Program.cs."); return 2; }

var inv = CultureInfo.InvariantCulture;
var settings = args.Skip(2).Where(a => a.IndexOf('=') is > 0 and < 10).ToDictionary(a => a[..a.IndexOf('=')], a => a[(a.IndexOf('=') + 1)..]);
string Get(string key, string fallback) => settings.GetValueOrDefault(key, fallback);
if (settings.TryGetValue("workers", out var workers)) SdrJob.MaxWorkers = int.Parse(workers, inv);
if (settings.TryGetValue("culture", out var culture)) CultureInfo.CurrentCulture = CultureInfo.DefaultThreadCurrentCulture = new CultureInfo(culture);

var options = new SdrExportOptions
{
    Codec = Enum.Parse<SdrCodec>(Get("codec", "H265_10bit")), Quality = Enum.Parse<SdrQuality>(Get("quality", "Balanced")), Look = Enum.Parse<SdrLook>(Get("look", "Natural")),
    Height = int.Parse(Get("height", "2160"), inv), WhiteNits = float.Parse(Get("white", "203"), inv),
};
if (args[0] == "convert")
    return ConvertTest.Run(args[^1][..args[^1].LastIndexOf(':')], (long)(double.Parse(args[^1][(args[^1].LastIndexOf(':') + 1)..], inv) * 1000), args[1], options);

var files = new Dictionary<string, WebmFile>();
var ranges = new List<KeepRange>();
foreach (string spec in args.Skip(2).Where(a => a.IndexOf('=') is not (> 0 and < 10)))
{
    int colon = spec.LastIndexOf(':');
    bool whole = colon <= 1; // only the drive letter's colon
    string path = whole ? spec : spec[..colon];
    if (!files.TryGetValue(path, out var file)) files[path] = file = WebmFile.Open(path);
    double[] t = whole ? [0, file.DurationMs / 1000.0] : [.. spec[(colon + 1)..].Split('-').Select(s => double.Parse(s, inv))];
    ranges.Add(new KeepRange(file, file.Gops[file.GopAt((long)(t[0] * 1000))].TimeMs, (long)(t[1] * 1000)));
}

long at = 0;
Console.WriteLine("ranges begin at (s): " + string.Join(" ", ranges.Select(r => { long t = at; at += r.EndMs - r.StartMs; return (t / 1000.0).ToString("F3", inv); })));

using var cancel = new CancellationTokenSource();
if (settings.TryGetValue("cancel", out var after)) cancel.CancelAfter(TimeSpan.FromSeconds(double.Parse(after, inv)));
if (settings.TryGetValue("lossless", out var lossless))
    Console.WriteLine($"lossless reference: {(await Stitcher.ExportAsync(ranges, lossless)).DurationMs} ms");

var last = new SdrProgress();
var clock = Stopwatch.StartNew();
long shown = 0;
try
{
    var result = await SdrExporter.ExportAsync(ranges, args[1], options, new Immediate<SdrProgress>(p =>
    {
        if (p.Fraction < last.Fraction) Console.WriteLine("PROGRESS WENT BACKWARDS");
        last = p;
        if (clock.ElapsedMilliseconds - shown < 5000) return;
        shown = clock.ElapsedMilliseconds;
        Console.WriteLine($"  {p.Fraction:P1}  {p.Fps:F0} fps  {p.Speed:F2}x  {p.Remaining:mm\\:ss} left");
    }), cancel.Token);
    Console.WriteLine($"done: {result.DurationMs} ms, {result.Joins} joins, {result.Bytes / 1e6:F1} MB = {result.Bytes * 8.0 / result.DurationMs / 1000:F1} Mbit/s, "
                      + $"{result.Seconds:F1} s = {result.DurationMs / 1000.0 / result.Seconds:F2}x, encoder {last.Fps:F1} fps");
    return 0;
}
catch (Exception e)
{
    Console.WriteLine($"{e.GetType().Name} after {clock.Elapsed.TotalSeconds:F2} s: {e.Message}");
    Console.WriteLine($"left behind: output {File.Exists(args[1])}, part {File.Exists(args[1] + ".part")}");
    return 1;
}
finally { foreach (var f in files.Values) f.Dispose(); }

/// <summary>Reports on the calling thread; Progress&lt;T&gt; may reorder reports in a console program.</summary>
internal sealed class Immediate<T>(Action<T> action) : IProgress<T> { public void Report(T value) => action(value); }
