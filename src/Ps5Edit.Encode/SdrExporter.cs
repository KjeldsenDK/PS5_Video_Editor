using System.Diagnostics;
using Ps5Edit.Core.Export;
using Ps5Edit.Core.Webm;
using Ps5Edit.Media;

namespace Ps5Edit.Encode;

/// <summary>
/// Exports the edit as an ordinary SDR video (MP4, BT.709) for players, phones and sites that cannot handle HDR. Decoding, conversion and
/// encoding all happen on the graphics card.
/// </summary>
public static class SdrExporter
{
    private static readonly Lazy<string?> Problem = new(FindProblem);

    /// <summary>
    /// Whether SDR export works on this computer; if not, <paramref name="reason"/> can be shown to the user.
    /// The first call starts the encoder for a moment, so make it off the UI thread. The answer is remembered.
    /// </summary>
    public static bool IsAvailable(out string reason)
    {
        reason = Problem.Value ?? "";
        return Problem.Value is null;
    }

    private static string? FindProblem()
    {
        if (!Gpu.IsAvailable(out string reason)) return reason;
        try
        {
            Gpu.MakeCurrent();
            using var encoder = new NvEncoder(new EncoderSettings(SdrCodec.H264, 640, 360, 60, 1, 30, 10));
            using var converter = new SdrConverter(new VideoTrack(1, "V_VP9", 640, 360, 9, 1, 16, 9), new SdrExportOptions(), 640, 360);
            return null;
        }
        catch (MediaException e) { return $"SDR export is not available. {e.Message} A current driver from nvidia.com may help."; }
    }

    public static async Task<ExportResult> ExportAsync(IReadOnlyList<KeepRange> ranges, string outputPath, SdrExportOptions options,
        IProgress<SdrProgress>? progress, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        outputPath = Path.GetFullPath(outputPath);
        if (ranges.Any(r => string.Equals(Path.GetFullPath(r.File.Path), outputPath, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("The output file is one of the source recordings. Choose another name.");
        var plan = await Task.Run(() => new SdrPlan(ranges), ct);
        string part = outputPath + ".part";
        var file = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 20);
        try
        {
            using (file)
            {
                var job = new SdrJob(plan, options, ct);
                var work = Task.Factory.StartNew(() => job.Run(file), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                await ReportAsync(job, plan, work, progress);
                await work;
            }
            ct.ThrowIfCancellationRequested();
            File.Move(part, outputPath, overwrite: true);
            return new ExportResult(outputPath, new FileInfo(outputPath).Length, (long)Math.Round(plan.Ms(plan.Frames)), plan.Ranges.Count - 1, clock.Elapsed.TotalSeconds);
        }
        catch
        {
            // The .part file is ours and incomplete.
            try { File.Delete(part); } catch (IOException) { }
            throw;
        }
    }

    private static async Task ReportAsync(SdrJob job, SdrPlan plan, Task work, IProgress<SdrProgress>? progress)
    {
        double fps = (double)plan.RateNum / plan.RateDen;
        Stopwatch? sinceFirst = null;
        long startFrames = 0;
        while (await Task.WhenAny(work, Task.Delay(250)) != work)
        {
            long frames = job.Encoded;
            if (frames == 0) continue;
            // Measured from the first report, so that starting up does not distort the estimate.
            if (sinceFirst is null) { sinceFirst = Stopwatch.StartNew(); startFrames = frames; continue; }
            double rate = (frames - startFrames) / sinceFirst.Elapsed.TotalSeconds;
            progress?.Report(new SdrProgress((double)frames / plan.Frames, rate, rate / fps, rate > 0 ? TimeSpan.FromSeconds((plan.Frames - frames) / rate) : TimeSpan.MaxValue));
        }
    }
}
