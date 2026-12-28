using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Ps5Edit.Core;
using Ps5Edit.Core.Webm;
using Ps5Edit.Media;
using Ps5Edit.Media.Native;

namespace Ps5Edit.MediaTest;

/// <summary>Renders frames off screen and compares the shader with the CPU tone mapper the thumbnails use.</summary>
internal static class RenderCheck
{
    public static int Run(string path, long ms, string outDir)
    {
        using var file = WebmFile.Open(path);
        Gpu.MakeCurrent();
        using var renderer = new Renderer();
        using var frame = new GpuFrame { Info = new PictureInfo(file, ms, 0, 0, 0, 0) };
        SmallFrame? cpu = null;
        long time = -1;
        int g = file.GopAt(ms);
        using (var gop = file.ReadGop(g))
        using (var decoder = new NvDecoder(file.Video.CodecId, 0, 0, false, 0, (d, t, s) => { frame.CopyFrom(s, d.Stream); cpu = Download(s, d.Stream); time = t; }))
        {
            var target = gop.Packets.Last(p => p.IsVideo && p.TimeMs <= ms);
            decoder.Wanted = t => t == target.TimeMs;
            foreach (var p in gop.Packets) if (p.IsVideo && p.TimeMs <= ms) decoder.Decode(gop.Payload(p), p.TimeMs);
            decoder.Flush();
        }
        renderer.Upload(frame);
        Directory.CreateDirectory(outDir);
        string name = Path.Combine(outDir, $"render_{time}");
        var map = new ToneMap(file.Video);

        // Drawn 1:1 it differs from the CPU version only in chroma interpolation and rounding.
        int w = cpu!.Width, h = cpu.Height;
        bool ok = Compare("1:1", renderer.RenderToMemory(w, h, false, false), Cpu(map, cpu, 1), 1.0);
        ok &= Compare("1:1 with dither", renderer.RenderToMemory(w, h, false, true), Cpu(map, cpu, 1), 1.0);
        // Reduced 2:1: bicubic against a box filter.
        var gpuHalf = renderer.RenderToMemory(w / 2, h / 2, false, true);
        var cpuHalf = Cpu(map, cpu, 2);
        ok &= Compare("half size", gpuHalf, cpuHalf, 2.0);
        Save(name + "_gpu.png", gpuHalf, w / 2, h / 2);
        Save(name + "_cpu.png", cpuHalf, w / 2, h / 2);
        Save(name + "_window.png", renderer.RenderToMemory(1200, 800, false, true), 1200, 800);
        ok &= CheckHdr(renderer.RenderToMemory(w, h, true, false), cpu, file.Video);
        Console.WriteLine($"frame at {time} ms -> {name}_*.png");
        return ok ? 0 : 1;
    }

    /// <summary>HDR10 output must be the untouched PQ values: compares grey level (Y') of the 10-bit result with the source luma.</summary>
    private static bool CheckHdr(byte[] rgb10, SmallFrame f, VideoTrack track)
    {
        if (!track.IsHdr) return true;
        double sum = 0, max = 0;
        int n = 0;
        for (int i = 0; i < f.Y.Length; i += 7)
        {
            uint p = BitConverter.ToUInt32(rgb10, i * 4);
            double r = p & 1023, g = (p >> 10) & 1023, b = (p >> 20) & 1023;
            if (Math.Max(r, Math.Max(g, b)) >= 1023 || Math.Min(r, Math.Min(g, b)) <= 0) continue;   // out of gamut values are clipped
            double y = 0.2627 * r + 0.6780 * g + 0.0593 * b, want = (f.Y[i] - 64) / 876.0 * 1023;
            sum += Math.Abs(y - want); max = Math.Max(max, Math.Abs(y - want)); n++;
        }
        Console.WriteLine($"HDR10 output against source luma: mean difference {sum / n:F2}, max {max:F2} of 1023 ({n} samples)");
        return sum / n < 0.6 && max < 3;
    }

    private static byte[] Cpu(ToneMap map, SmallFrame f, int shrink)
    {
        var b = new byte[f.Width / shrink * (f.Height / shrink) * 4];
        map.ToBgra(f, b, shrink);
        return b;
    }

    private static bool Compare(string what, byte[] a, byte[] b, double limit)
    {
        double sum = 0, sq = 0, signed = 0;
        var hist = new int[256];
        for (int i = 0; i < a.Length; i++)
        {
            if (i % 4 == 3) continue;
            int d = a[i] - b[i];
            sum += Math.Abs(d); sq += d * d; signed += d; hist[Math.Abs(d)]++;
        }
        int n = a.Length / 4 * 3, over = hist[5..].Sum();
        double mean = sum / n;
        Console.WriteLine($"{what}: mean |difference| {mean:F3}, bias {signed / n:+0.000;-0.000}, PSNR {10 * Math.Log10(255 * 255 / Math.Max(sq / n, 1e-9)):F1} dB, {100.0 * over / n:F3} % of values differ by more than 4 (of 255)");
        return mean <= limit;
    }

    /// <summary>Copies a full-size surface to memory as 10-bit code values, like the scanner does for small ones.</summary>
    public static unsafe SmallFrame Download(Surface s, nint stream)
    {
        var raw = new byte[s.RowBytes * (s.ChromaRow + s.ChromaRows)];
        fixed (byte* p = raw)
        {
            var c = new NvCuda.Memcpy2D
            {
                SrcMemoryType = NvCuda.MemDevice, SrcDevice = s.Ptr, SrcPitch = (nuint)s.Pitch, DstMemoryType = NvCuda.MemHost, DstHost = p,
                DstPitch = (nuint)s.RowBytes, WidthInBytes = (nuint)s.RowBytes, Height = (nuint)(s.ChromaRow + s.ChromaRows)
            };
            NvCuda.Check(NvCuda.cuMemcpy2DAsync_v2(in c, stream), "copy a picture");
            NvCuda.Check(NvCuda.cuStreamSynchronize(stream), "copy a picture");
        }
        var f = new SmallFrame(s.Width, s.Height);
        ushort Code(int i) => (ushort)(s.BytesPerSample == 2 ? BitConverter.ToUInt16(raw, i * 2) >> 6 : raw[i] << 2);
        for (int i = 0; i < f.Y.Length; i++) f.Y[i] = Code(i);
        for (int i = 0; i < f.UV.Length; i++) f.UV[i] = Code(s.Width * s.ChromaRow + i);
        return f;
    }

    private static void Save(string path, byte[] bgra, int w, int h)
    {
        for (int i = 3; i < bgra.Length; i += 4) bgra[i] = 255;
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgr32, null, bgra, w * 4)));
        using var s = File.Create(path);
        png.Save(s);
    }
}
