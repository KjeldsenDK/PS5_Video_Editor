using Ps5Edit.Core.Webm;
using Ps5Edit.Encode;
using Ps5Edit.Media;
using Ps5Edit.Media.Native;

namespace Ps5Edit.EncodeTest;

/// <summary>Writes one converted picture as it goes into the encoder (raw NV12 or P010), to compare the colours without coding losses.</summary>
internal static unsafe class ConvertTest
{
    public static int Run(string path, long ms, string output, SdrExportOptions options)
    {
        using var file = WebmFile.Open(path);
        Gpu.MakeCurrent();
        int h = Math.Min(options.Height, file.Video.Height), w = file.Video.Width * h / file.Video.Height & ~1, bytes = NvEncoder.BytesPerSample(options.Codec);
        using var converter = new SdrConverter(file.Video, options, w, h);
        NvCuda.Check(NvCuda.cuMemAllocPitch_v2(out ulong ptr, out nuint pitch, (nuint)(w * bytes), (nuint)(h * 3 / 2), 4), "reserve video memory");
        var data = new byte[w * bytes * h * 3 / 2];
        bool done = false;
        using (var gop = file.ReadGop(file.GopAt(ms)))
        using (var decoder = new NvDecoder(file.Video.CodecId, 0, 0, false, 0, (d, t, s) =>
        {
            if (done || t < ms) return;
            done = true;
            converter.Convert(d.Stream, s, ptr, (int)pitch);
            fixed (byte* bits = data)
            {
                var c = new NvCuda.Memcpy2D
                {
                    SrcMemoryType = NvCuda.MemDevice, SrcDevice = ptr, SrcPitch = pitch, DstMemoryType = NvCuda.MemHost, DstHost = bits, DstPitch = (nuint)(w * bytes),
                    WidthInBytes = (nuint)(w * bytes), Height = (nuint)(h * 3 / 2)
                };
                NvCuda.Check(NvCuda.cuMemcpy2DAsync_v2(in c, 0), "copy a picture");
                NvCuda.Check(NvCuda.cuStreamSynchronize(0), "copy a picture");
            }
        }))
        {
            foreach (var p in gop.Packets) if (p.IsVideo && !done) decoder.Decode(gop.Payload(p), p.TimeMs);
            decoder.Flush();
        }
        NvCuda.cuMemFree_v2(ptr);
        File.WriteAllBytes(output, data);
        Console.WriteLine($"{w}x{h}, {(bytes == 2 ? "P010" : "NV12")}: {output}");
        return done ? 0 : 1;
    }
}
