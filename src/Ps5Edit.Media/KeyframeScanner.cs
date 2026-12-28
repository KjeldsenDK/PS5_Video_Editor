using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Ps5Edit.Core;
using Ps5Edit.Core.Webm;
using Ps5Edit.Media.Native;

namespace Ps5Edit.Media;

/// <summary>Decodes small (480x270, 10-bit) pictures for analysis and thumbnails, scaled by the decoder hardware.</summary>
public static class KeyframeScanner
{
    private const int ReadAhead = 24, Latency = 6;

    /// <summary>
    /// Decodes only the keyframes of GOPs [firstGop, firstGop+count) and calls <paramref name="onFrame"/> for each, in order,
    /// always from the calling thread (so call this from a worker). Decoding continues in the background while the callback runs.
    /// </summary>
    public static void Scan(WebmFile file, int firstGop, int count, Action<SmallFrame> onFrame, CancellationToken ct = default)
    {
        int end = (int)Math.Min(file.Gops.Count, (long)firstGop + count);
        firstGop = Math.Max(firstGop, 0);
        Scan(file, [.. Enumerable.Range(firstGop, Math.Max(0, end - firstGop))], onFrame, ct);
    }

    /// <summary>The same for the keyframes of any GOPs, in the order given.</summary>
    public static void Scan(WebmFile file, IReadOnlyList<int> gops, Action<SmallFrame> onFrame, CancellationToken ct = default)
    {
        if (gops.Count == 0) return;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var frames = new BlockingCollection<SmallFrame>(64);
        Exception? failure = null;
        var decode = new Thread(() =>
        {
            try { DecodeKeyframes(file, gops, f => frames.Add(f, stop.Token), stop.Token); }
            catch (Exception e) { failure = e; }
            finally { frames.CompleteAdding(); }
        }) { IsBackground = true, Name = "Keyframe decoder" };
        decode.Start();
        try { foreach (var f in frames.GetConsumingEnumerable(ct)) onFrame(f); }
        finally { stop.Cancel(); decode.Join(); }
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
    }

    /// <summary>Every frame of one GOP, small, in order.</summary>
    public static List<SmallFrame> DecodeGop(WebmFile file, int gop, CancellationToken ct = default)
    {
        var res = new List<SmallFrame>(32);
        using var data = file.ReadGop(gop);
        Gpu.MakeCurrent();
        using var download = new Downloader();
        using var decoder = new NvDecoder(file.Video.CodecId, SmallFrame.AnalysisWidth, SmallFrame.AnalysisHeight, false, Latency,
            (d, time, s) => res.Add(download.Copy(d.Stream, s, time, gop)));
        foreach (var p in data.Packets)
        {
            if (!p.IsVideo) continue;
            ct.ThrowIfCancellationRequested();
            decoder.Decode(data.Payload(p), p.TimeMs);
        }
        decoder.Flush();
        return res;
    }

    private static void DecodeKeyframes(WebmFile file, IReadOnlyList<int> gops, Action<SmallFrame> onFrame, CancellationToken ct)
    {
        Gpu.MakeCurrent();
        using var download = new Downloader();
        using var decoder = new NvDecoder(file.Video.CodecId, SmallFrame.AnalysisWidth, SmallFrame.AnalysisHeight, true, Latency,
            (d, gop, s) => onFrame(download.Copy(d.Stream, s, file.Gops[(int)gop].TimeMs, (int)gop)));

        var spare = new ConcurrentBag<byte[]>();
        var reads = new Queue<Task<(byte[] Buffer, int Length)>>();
        try
        {
            for (int i = 0, next = 0; i < gops.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                for (; next < gops.Count && reads.Count < ReadAhead; next++)
                {
                    int g = gops[next];
                    reads.Enqueue(Task.Run(() =>
                    {
                        if (!spare.TryTake(out var b)) b = new byte[512 * 1024];
                        int n = file.ReadKeyframe(g, ref b);
                        return (b, n);
                    }));
                }
                var (buffer, length) = reads.Dequeue().GetAwaiter().GetResult();
                decoder.Decode(buffer.AsSpan(0, length), gops[i]);
                spare.Add(buffer);
            }
            decoder.Flush();
        }
        finally
        {
            // The caller may close the file as soon as we return, so no read may outlive this call.
            foreach (var r in reads) ((IAsyncResult)r).AsyncWaitHandle.WaitOne();
        }
    }

    /// <summary>Copies a small surface to system memory through one reusable pinned buffer.</summary>
    private sealed unsafe class Downloader : IDisposable
    {
        private const int Pitch = SmallFrame.AnalysisWidth * 2, Rows = SmallFrame.AnalysisHeight * 3 / 2;
        private readonly ushort* _host;

        public Downloader()
        {
            NvCuda.Check(NvCuda.cuMemAllocHost_v2(out void* p, Pitch * Rows), "reserve memory");
            _host = (ushort*)p;
        }

        public SmallFrame Copy(nint stream, Surface s, long timeMs, int gop)
        {
            // Luma and chroma are contiguous (the height is even), so one copy fetches both.
            var c = new NvCuda.Memcpy2D
            {
                SrcMemoryType = NvCuda.MemDevice, SrcDevice = s.Ptr, SrcPitch = (nuint)s.Pitch,
                DstMemoryType = NvCuda.MemHost, DstHost = _host, DstPitch = Pitch, WidthInBytes = (nuint)s.RowBytes, Height = Rows
            };
            NvCuda.Check(NvCuda.cuMemcpy2DAsync_v2(in c, stream), "copy a picture");
            NvCuda.Check(NvCuda.cuStreamSynchronize(stream), "copy a picture");
            var f = new SmallFrame(s.Width, s.Height) { TimeMs = timeMs, GopIndex = gop };
            if (s.BytesPerSample == 2)
            {
                Unpack(_host, f.Y);
                Unpack(_host + f.Y.Length, f.UV);
            }
            else
            {
                Unpack8((byte*)_host, s.Width, f.Y);
                Unpack8((byte*)_host + Pitch * s.Height, s.Width, f.UV);
            }
            return f;
        }

        private static void Unpack(ushort* src, ushort[] dst)
        {
            int i = 0;
            for (; i <= dst.Length - Vector<ushort>.Count; i += Vector<ushort>.Count)
                (Unsafe.ReadUnaligned<Vector<ushort>>(src + i) >>> 6).CopyTo(dst, i);
            for (; i < dst.Length; i++) dst[i] = (ushort)(src[i] >> 6);
        }

        /// <summary>8-bit surfaces (hardware without 16-bit output): scale up to 10-bit code values.</summary>
        private static void Unpack8(byte* src, int width, ushort[] dst)
        {
            for (int i = 0; i < dst.Length; i++) dst[i] = (ushort)(src[i / width * Pitch + i % width] << 2);
        }

        public void Dispose() => NvCuda.cuMemFreeHost(_host);
    }
}
