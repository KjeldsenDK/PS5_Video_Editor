using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Threading.Channels;
using Microsoft.Win32.SafeHandles;
using Ps5Edit.Core.Webm;

namespace Ps5Edit.Core.Export;

/// <summary>Part of a source to keep. StartMs must be a keyframe time; EndMs is exclusive and may be any frame.</summary>
public sealed record KeepRange(WebmFile File, long StartMs, long EndMs);

/// <param name="Finishing">Everything is copied; Windows is still writing its buffers to the disk, which can take a while on a busy or slow one.</param>
public readonly record struct ExportProgress(long BytesWritten, long TotalBytes, double Seconds, bool Finishing = false)
{
    public double Fraction => TotalBytes > 0 ? Math.Min(1, (double)BytesWritten / TotalBytes) : 0;
    public double MBPerSecond => Seconds > 0 ? BytesWritten / 1e6 / Seconds : 0;
}

public sealed record ExportResult(string Path, long Bytes, long DurationMs, int Joins, double Seconds);

/// <summary>
/// Lossless stitching: the encoded VP9 and Opus packets are copied bit for bit into a new WebM, only timestamps and the index are new.
/// Works because every kept range starts on a keyframe, and VP9 without B-frames can be cut off after any frame.
/// <para>Video and audio of a range are shifted by the same amount, so sync cannot drift no matter how many cuts there are. Audio can
/// only be cut on whole 20 ms packets, so it runs on one gapless clock that is kept within half a packet (10 ms) of the picture.</para>
/// </summary>
public static class Stitcher
{
    private const int ReadAhead = 10, WritesInFlight = 6;
    private const int OpusPacketMs = 20;
    private const int CueBytes = 24; // upper bound for one CuePoint as written by BuildHeader

    /// <summary>Returns why the files cannot be joined without re-encoding, or null when they can.</summary>
    public static string? CheckCompatible(IReadOnlyList<WebmFile> files)
    {
        if (files.Count == 0) return "There is nothing to export.";
        var a = files[0];
        foreach (var b in files.Skip(1))
        {
            string names = $"\"{Path.GetFileName(b.Path)}\" and \"{Path.GetFileName(a.Path)}\"";
            if (b.Video.CodecId != a.Video.CodecId) return $"{names} use different video codecs ({b.Video.CodecId}, {a.Video.CodecId}).";
            if ((b.Video.Width, b.Video.Height) != (a.Video.Width, a.Video.Height))
                return $"{names} have different resolutions ({b.Video.Width}x{b.Video.Height}, {a.Video.Width}x{a.Video.Height}).";
            if (b.Video with { Number = a.Video.Number } != a.Video) return $"{names} differ in HDR/colour format. Joining them would show one of them with wrong colours.";
            if (b.Audio is null != a.Audio is null) return $"Only one of {names} has sound.";
            if (a.Audio is not null && (b.Audio!.CodecId != a.Audio.CodecId || !b.Audio.CodecPrivate.AsSpan().SequenceEqual(a.Audio.CodecPrivate)))
                return $"{names} have different audio formats.";
        }
        return null;
    }

    internal sealed record Job(int Range, int Gop, bool First, bool Last);

    /// <summary>One GOP plus, at the edges of a range, its neighbours: audio belonging to a GOP's time span may be stored next door.</summary>
    private sealed class Loaded(Job job, Gop main, Gop? before, Gop? after) : IDisposable
    {
        public readonly Job Job = job;
        public readonly Gop Main = main;
        public readonly Gop? Before = before, After = after;
        public void Dispose() { Main.Dispose(); Before?.Dispose(); After?.Dispose(); }
    }

    private readonly record struct OutBlock(Gop Source, Packet Packet, short RelativeMs);

    /// <summary>Writes the edit to a new, seekable file. Appears under its final name only when complete.</summary>
    public static async Task<ExportResult> ExportAsync(IReadOnlyList<KeepRange> ranges, string outputPath,
        IProgress<ExportProgress>? progress = null, CancellationToken ct = default)
    {
        var clock = Stopwatch.StartNew();
        outputPath = Path.GetFullPath(outputPath);
        if (ranges.Any(r => string.Equals(Path.GetFullPath(r.File.Path), outputPath, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("The output file is one of the source recordings. Choose another name.");
        var plan = new Plan(ranges);
        var root = new DriveInfo(Path.GetPathRoot(outputPath)!);
        if (root.AvailableFreeSpace < plan.Bytes + (64 << 20))
            throw new IOException($"Not enough space on {root.Name} The export needs {plan.Bytes / 1e9:F1} GB, {root.AvailableFreeSpace / 1e9:F1} GB is free.");

        int headerSize = BuildHeader(plan.Layout, 0, 0, [], 0).Length + plan.Jobs.Count * CueBytes + 64;
        string part = outputPath + ".part";
        try
        {
            long end;
            using (var output = File.OpenHandle(part, FileMode.Create, FileAccess.Write, FileShare.Read, FileOptions.Asynchronous, headerSize + plan.Bytes))
            {
                (end, var cues) = await CopyClustersAsync(plan, headerSize, WritesInFlight, (data, at, token) => RandomAccess.WriteAsync(output, data, at, token), progress, clock, ct);
                await RandomAccess.WriteAsync(output, BuildHeader(plan.Layout, end, plan.DurationMs, cues, headerSize), 0, ct);
                progress?.Report(new ExportProgress(end, end, clock.Elapsed.TotalSeconds, Finishing: true));
                RandomAccess.FlushToDisk(output);
            }
            File.Move(part, outputPath, overwrite: true);
            return new ExportResult(outputPath, end, plan.DurationMs, plan.Ranges.Count - 1, clock.Elapsed.TotalSeconds);
        }
        catch
        {
            // The .part file is ours and incomplete.
            try { File.Delete(part); } catch (IOException) { }
            throw;
        }
    }

    /// <summary>Checks the edit and returns it with every end moved to the exact time of the first dropped frame.</summary>
    public static IReadOnlyList<KeepRange> Prepare(IReadOnlyList<KeepRange> ranges) => new Plan(ranges).Ranges;

    /// <summary>
    /// The sound packets of the edit in order, placed exactly as in the exported file. The data is valid until the next packet is asked for.
    /// </summary>
    public static IEnumerable<(long TimeMs, ReadOnlyMemory<byte> Data)> Sound(IReadOnlyList<KeepRange> ranges)
    {
        var plan = new Plan(ranges);
        if (plan.Layout.Audio is null) yield break;
        Task<Loaded> Start(Job job) => Task.Run(() => Load(job, plan.Ranges[job.Range].File));
        long audioClock = 0, outBase = 0;
        Task<Loaded>? next = Start(plan.Jobs[0]);
        try
        {
            for (int i = 0; i < plan.Jobs.Count; i++)
            {
                var current = next!;
                next = i + 1 < plan.Jobs.Count ? Start(plan.Jobs[i + 1]) : null;
                using var loaded = current.GetAwaiter().GetResult();
                var (file, start, end) = plan.Ranges[loaded.Job.Range];
                long clusterTime = outBase + file.Gops[loaded.Job.Gop].TimeMs - start;
                foreach (var b in SelectBlocks(loaded, file, start, end, outBase, clusterTime, ref audioClock))
                    if (!b.Packet.IsVideo) yield return (clusterTime + b.RelativeMs, b.Source.Data.AsMemory(b.Packet.Offset, b.Packet.Length));
                if (loaded.Job.Last) outBase += end - start;
            }
        }
        finally
        {
            // Stopped early: the caller may close the files as soon as this returns.
            if (next is not null) try { next.GetAwaiter().GetResult().Dispose(); } catch (Exception e) when (e is IOException or InvalidDataException) { }
        }
    }

    /// <summary>The validated edit, broken down into one job per output cluster.</summary>
    internal sealed class Plan
    {
        public IReadOnlyList<KeepRange> Ranges { get; }
        public List<Job> Jobs { get; } = [];
        /// <summary>Upper bound for the media data; whole GOPs are counted.</summary>
        public long Bytes { get; }
        public long DurationMs { get; }
        /// <summary>The file whose track headers are used for the whole output.</summary>
        public WebmFile Layout => Ranges[0].File;

        public Plan(IReadOnlyList<KeepRange> ranges)
        {
            if (CheckCompatible([.. ranges.Select(r => r.File).Distinct()]) is { } problem) throw new InvalidOperationException(problem);
            Ranges = [.. ranges.Select(SnapEndToFrame)];
            for (int r = 0; r < Ranges.Count; r++)
            {
                var (file, start, end) = Ranges[r];
                int first = file.GopAt(start), last = first;
                if (file.Gops[first].TimeMs != start) throw new InvalidOperationException($"Range start {start} ms is not a keyframe.");
                if (end <= start) throw new InvalidOperationException("Empty range.");
                while (last + 1 < file.Gops.Count && file.Gops[last + 1].TimeMs < end) last++;
                for (int g = first; g <= last; g++) { Jobs.Add(new Job(r, g, g == first, g == last)); Bytes += file.Gops[g].Length; }
                DurationMs += end - start;
            }
        }
    }

    /// <summary>
    /// Reads ahead in parallel, picks packets strictly in order, then builds and writes clusters in parallel at their final position.
    /// Returns the end position and the index entries.
    /// </summary>
    internal static async Task<(long End, List<(long Time, long Offset)> Cues)> CopyClustersAsync(Plan plan, long position, int writesInFlight,
        Func<ReadOnlyMemory<byte>, long, CancellationToken, ValueTask> write, IProgress<ExportProgress>? progress, Stopwatch clock, CancellationToken ct)
    {
        var cues = new List<(long, long)>(plan.Jobs.Count);
        // Linked token: when writing fails (disk full), the reader must stop too, and vice versa.
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var loads = Channel.CreateBounded<Task<Loaded>>(ReadAhead);
        var reader = Task.Run(async () =>
        {
            try
            {
                foreach (var job in plan.Jobs) await loads.Writer.WriteAsync(Task.Run(() => Load(job, plan.Ranges[job.Range].File), stop.Token), stop.Token);
            }
            finally { loads.Writer.Complete(); }
        }, stop.Token);

        using var slots = new SemaphoreSlim(writesInFlight);
        var writes = new List<Task>(writesInFlight * 2);
        long written = 0, audioClock = 0, outBase = 0;
        try
        {
            await foreach (var pending in loads.Reader.ReadAllAsync(stop.Token))
            {
                var loaded = await pending;
                var (file, start, end) = plan.Ranges[loaded.Job.Range];
                long clusterTime = outBase + file.Gops[loaded.Job.Gop].TimeMs - start;
                var blocks = SelectBlocks(loaded, file, start, end, outBase, clusterTime, ref audioClock);
                int size = ClusterSize(blocks, out int bodySize);
                cues.Add((clusterTime, position));
                long at = position;
                position += size;
                if (loaded.Job.Last) outBase += end - start;

                await slots.WaitAsync(stop.Token);
                writes.RemoveAll(t => t.IsCompletedSuccessfully);
                writes.Add(Task.Run(async () =>
                {
                    byte[] buf = ArrayPool<byte>.Shared.Rent(size);
                    try
                    {
                        WriteCluster(buf, blocks, clusterTime, bodySize, plan.Layout);
                        await write(buf.AsMemory(0, size), at, stop.Token);
                        progress?.Report(new ExportProgress(Interlocked.Add(ref written, size), plan.Bytes, clock.Elapsed.TotalSeconds));
                    }
                    catch { stop.Cancel(); throw; }
                    finally { ArrayPool<byte>.Shared.Return(buf); loaded.Dispose(); slots.Release(); }
                }, CancellationToken.None));
            }
            await reader;
            await Task.WhenAll(writes);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            await Task.WhenAll(writes); // surfaces the write error that caused the stop
            throw;
        }
        finally
        {
            stop.Cancel(); // after a failure: ends reads and writes still under way, so nothing touches the output once we return
            await Task.WhenAll(writes).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
        return (position, cues);
    }

    /// <summary>Moves EndMs to the time of the first dropped frame, so the frame rhythm continues evenly over the join.</summary>
    private static KeepRange SnapEndToFrame(KeepRange r)
    {
        if (r.EndMs >= r.File.DurationMs) return r with { EndMs = r.File.DurationMs };
        int g = r.File.GopAt(r.EndMs);
        if (r.File.Gops[g].TimeMs == r.EndMs) return r;
        using var gop = r.File.ReadGop(g);
        foreach (var p in gop.Packets) if (p.IsVideo && p.TimeMs >= r.EndMs) return r with { EndMs = p.TimeMs };
        return r with { EndMs = g + 1 < r.File.Gops.Count ? r.File.Gops[g + 1].TimeMs : r.File.DurationMs };
    }

    private static Loaded Load(Job job, WebmFile file) => new(job, file.ReadGop(job.Gop),
        job.First && job.Gop > 0 ? file.ReadGop(job.Gop - 1) : null,
        job.Last && job.Gop + 1 < file.Gops.Count ? file.ReadGop(job.Gop + 1) : null);

    /// <summary>Picks the packets of one output cluster. Called strictly in output order: <paramref name="audioClock"/> carries over.</summary>
    /// <param name="audioClock">
    /// Where the sound written so far ends when it is played gaplessly. Packets are placed on this clock rather than on their own
    /// shifted time, which would leave a small gap or overlap at every join; those add up in players that count samples.
    /// </param>
    private static List<OutBlock> SelectBlocks(Loaded l, WebmFile file, long start, long end, long outBase, long clusterTime, ref long audioClock)
    {
        const int half = OpusPacketMs / 2;
        var res = new List<OutBlock>(l.Main.Packets.Count + 8);
        long shift = outBase - start, outEnd = end + shift, clock = audioClock;

        void Audio(Gop g, in Packet p)
        {
            long t = p.TimeMs + shift;
            if (t < clock - half) return;                    // belongs to an earlier range, or already covered
            long at = t < clock + half ? clock : t;          // otherwise the source itself has a hole in its sound: keep it
            if (at + half > outEnd) return;
            res.Add(new OutBlock(g, p, Relative(at, clusterTime)));
            clock = at + OpusPacketMs;
        }

        // A cluster must open with its keyframe; apart from that the source order is kept.
        var key = l.Main.Packets.FirstOrDefault(p => p.IsVideo);
        if (!key.IsKey) throw new InvalidDataException($"{Path.GetFileName(file.Path)} is damaged around {TimeSpan.FromMilliseconds(file.Gops[l.Job.Gop].TimeMs):h\\:mm\\:ss}. Remove that part and export again.");
        res.Add(new OutBlock(l.Main, key, Relative(key.TimeMs + shift, clusterTime)));
        if (l.Before is not null) foreach (var p in l.Before.Packets) if (!p.IsVideo) Audio(l.Before, p);
        foreach (var p in l.Main.Packets)
        {
            if (!p.IsVideo) Audio(l.Main, p);
            else if (p != key && p.TimeMs < end) res.Add(new OutBlock(l.Main, p, Relative(p.TimeMs + shift, clusterTime)));
        }
        if (l.After is not null) foreach (var p in l.After.Packets) if (!p.IsVideo) Audio(l.After, p);
        audioClock = clock;
        return res;
    }

    private static short Relative(long t, long clusterTime)
    {
        long rel = t - clusterTime;
        return rel is >= short.MinValue and <= short.MaxValue ? (short)rel
            : throw new NotSupportedException("Keyframes more than 32 s apart are not supported.");
    }

    // Cluster: id(4) size(8) | Timecode id(1) size(1) value(8) | SimpleBlock: id(1) size(n) track(1) time(2) flags(1) payload
    private static int ClusterSize(List<OutBlock> blocks, out int bodySize)
    {
        int n = 10;
        foreach (var b in blocks) { int body = 4 + b.Packet.Length; n += 1 + EbmlWriter.SizeLength(body) + body; }
        bodySize = n;
        return 12 + n;
    }

    private static void WriteCluster(Span<byte> d, List<OutBlock> blocks, long clusterTime, int bodySize, WebmFile layout)
    {
        int p = EbmlWriter.PutId(d, Id.Cluster);
        p += EbmlWriter.PutSize(d[p..], bodySize, 8);
        d[p++] = (byte)Id.Timecode;
        d[p++] = 0x88;
        BinaryPrimitives.WriteInt64BigEndian(d[p..], clusterTime);
        p += 8;
        foreach (var b in blocks)
        {
            int body = 4 + b.Packet.Length;
            d[p++] = (byte)Id.SimpleBlock;
            p += EbmlWriter.PutSize(d[p..], body, EbmlWriter.SizeLength(body));
            d[p++] = (byte)(0x80 | (b.Packet.IsVideo ? layout.Video.Number : layout.Audio!.Number));
            BinaryPrimitives.WriteInt16BigEndian(d[p..], b.RelativeMs);
            p += 2;
            d[p++] = (byte)(b.Packet.IsKey ? 0x80 : 0);
            b.Source.Payload(b.Packet).CopyTo(d[p..]);
            p += b.Packet.Length;
        }
    }

    private static EbmlWriter EbmlHeader() => new EbmlWriter().Element(Id.Ebml, new EbmlWriter().UInt(0x4286, 1).UInt(0x42F7, 1).UInt(0x42F2, 4)
        .UInt(0x42F3, 8).Text(0x4282, "webm").UInt(0x4287, 4).UInt(0x4285, 2));

    private static EbmlWriter InfoElement(long durationMs) => new EbmlWriter().Element(Id.Info, new EbmlWriter().UInt(Id.TimecodeScale, 1_000_000)
        .Double(Id.Duration, durationMs).Text(Id.MuxingApp, "PS5 Video Editor").Text(Id.WritingApp, "PS5 Video Editor"));

    /// <summary>Everything before the first cluster. The index sits at the front (like the PS5 does it), so players can seek at once.</summary>
    private static byte[] BuildHeader(WebmFile layout, long fileEnd, long durationMs, List<(long Time, long Offset)> cues, int paddedSize)
    {
        var ebml = EbmlHeader();
        int segmentStart = ebml.Length + 12;
        var info = InfoElement(durationMs);

        // Positions have a fixed width, so the SeekHead size does not depend on its contents.
        EbmlWriter SeekHead(long infoPos, long tracksPos, long cuesPos)
        {
            var s = new EbmlWriter();
            Span<byte> id = stackalloc byte[4];
            foreach (var (eid, pos) in new[] { (Id.Info, infoPos), (Id.Tracks, tracksPos), (Id.Cues, cuesPos) })
            {
                BinaryPrimitives.WriteUInt32BigEndian(id, eid);
                s.Element(Id.Seek, new EbmlWriter().Element(Id.SeekId, id).UInt(Id.SeekPosition, (ulong)pos, 8));
            }
            return new EbmlWriter().Element(Id.SeekHead, s);
        }
        long infoAt = SeekHead(0, 0, 0).Length, tracksAt = infoAt + info.Length, cuesAt = tracksAt + layout.TracksElement.Length;

        var cueList = new EbmlWriter();
        foreach (var (time, offset) in cues)
            cueList.Element(Id.CuePoint, new EbmlWriter().UInt(Id.CueTime, (ulong)time)
                .Element(Id.CueTrackPositions, new EbmlWriter().UInt(Id.CueTrack, (ulong)layout.Video.Number).UInt(Id.CueClusterPosition, (ulong)(offset - segmentStart))));

        Span<byte> seg = stackalloc byte[12];
        EbmlWriter.PutId(seg, Id.Segment);
        EbmlWriter.PutSize(seg[4..], Math.Max(0, fileEnd - segmentStart), 8);
        ebml.Raw(seg).Raw(SeekHead(infoAt, tracksAt, cuesAt).ToArray()).Raw(info.ToArray()).Raw(layout.TracksElement).Element(Id.Cues, cueList);
        if (paddedSize > 0) ebml.Void(paddedSize - ebml.Length);
        return ebml.ToArray();
    }
}
