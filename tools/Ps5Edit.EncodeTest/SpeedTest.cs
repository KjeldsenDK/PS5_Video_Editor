using System.Diagnostics;
using Ps5Edit.Core.Webm;
using Ps5Edit.Encode;
using Ps5Edit.Media;
using Ps5Edit.Media.Native;

namespace Ps5Edit.EncodeTest;

/// <summary>Times the stages of the export on their own, with one to three threads, to show which one is the limit.</summary>
internal static class SpeedTest
{
    public static int Run(string path, SdrCodec codec, int seconds)
    {
        using var file = WebmFile.Open(path);
        var options = new SdrExportOptions { Codec = codec };
        var settings = new EncoderSettings(codec, file.Video.Width, file.Video.Height, 60000, 1001, 25, 70);
        foreach (int threads in new[] { 1, 3 })
        {
            Measure($"decode, {threads}x", threads, seconds, (n, until) => Decode(file, n, until, null));
            Measure($"decode + convert, {threads}x", threads, seconds, (n, until) =>
            {
                using var converter = new SdrConverter(file.Video, options, settings.Width, settings.Height);
                NvCuda.Check(NvCuda.cuMemAllocPitch_v2(out ulong ptr, out nuint pitch, (nuint)settings.Width * 2, (nuint)settings.Height * 3 / 2, 4), "reserve video memory");
                try { return Decode(file, n, until, (d, s) => converter.Convert(d.Stream, s, ptr, (int)pitch)); } finally { NvCuda.cuMemFree_v2(ptr); }
            });
            Measure($"encode, {threads}x", threads, seconds, (n, until) => Encode(file, settings, options, n, until));
        }
        return 0;
    }

    private static void Measure(string name, int threads, int seconds, Func<int, Func<bool>, int> work)
    {
        var frames = new int[threads];
        using var ready = new Barrier(threads);
        var clock = new Stopwatch();
        var list = Enumerable.Range(0, threads).Select(n => new Thread(() =>
        {
            Gpu.MakeCurrent();
            bool started = false;
            frames[n] = work(n, () =>
            {
                if (!started) { started = true; ready.SignalAndWait(); lock (clock) if (!clock.IsRunning) clock.Start(); }   // setting up does not count
                return clock.Elapsed.TotalSeconds < seconds;
            });
        })).ToList();
        list.ForEach(t => t.Start());
        list.ForEach(t => t.Join());
        Console.WriteLine($"{name,-22} {frames.Sum() / clock.Elapsed.TotalSeconds,6:F0} fps");
    }

    private static int Decode(WebmFile file, int n, Func<bool> goOn, Action<NvDecoder, Surface>? use)
    {
        int count = 0;
        using var reader = new GopReader();
        using var decoder = new NvDecoder(file.Video.CodecId, 0, 0, false, 4, (d, _, s) => { use?.Invoke(d, s); count++; });
        for (int g = 200 + n * 400; goOn(); g++)
        {
            reader.Want([.. Enumerable.Range(g, 3).Select(i => (file, i))]);
            var gop = reader.Get(file, g);
            foreach (var p in gop.Packets) if (p.IsVideo) decoder.Decode(gop.Payload(p), p.TimeMs);
        }
        decoder.Flush();
        return count;
    }

    /// <summary>Encodes the same converted pictures over and over.</summary>
    private static int Encode(WebmFile file, EncoderSettings settings, SdrExportOptions options, int n, Func<bool> goOn)
    {
        const int pictures = 30;
        var stored = new (ulong Ptr, int Pitch)[pictures];
        using var converter = new SdrConverter(file.Video, options, settings.Width, settings.Height);
        try
        {
            for (int i = 0; i < pictures; i++)
            {
                NvCuda.Check(NvCuda.cuMemAllocPitch_v2(out ulong ptr, out nuint pitch, (nuint)settings.Width * 2, (nuint)settings.Height * 3 / 2, 4), "reserve video memory");
                stored[i] = (ptr, (int)pitch);
            }
            int k = 0;
            using (var decoder = new NvDecoder(file.Video.CodecId, 0, 0, false, 4, (d, _, s) => { if (k < pictures) converter.Convert(d.Stream, s, stored[k].Ptr, stored[k].Pitch); k++; }))
            {
                using var gop = file.ReadGop(200 + n * 400);
                foreach (var p in gop.Packets) if (p.IsVideo) decoder.Decode(gop.Payload(p), p.TimeMs);
                decoder.Flush();
            }
            using var encoder = new NvEncoder(settings);
            using var result = new EncodedVideo();
            int frames = 0;
            for (; goOn(); frames++) { var s = stored[frames % pictures]; encoder.Encode(frames, (ptr, pitch) => converter.Repeat(s.Ptr, s.Pitch, ptr, pitch), result); }
            encoder.Finish(result);
            return frames;
        }
        finally { foreach (var (ptr, _) in stored) if (ptr != 0) NvCuda.cuMemFree_v2(ptr); }
    }
}
