using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Ps5Edit.Core.Webm;
using Ps5Edit.Media;

namespace Ps5Edit.MediaTest;

/// <summary>Compares the Windows Opus decoder with ffmpeg's, including where each sample lands in time.</summary>
internal static class AudioCheck
{
    public static int Run(string path, int gops)
    {
        using var file = WebmFile.Open(path);
        using var opus = new OpusDecoder(file.Audio!);
        var mine = new List<float>();
        var pcm = new float[OpusDecoder.MaxFrames * 2];
        var sizes = new SortedDictionary<int, int>();
        int packets = 0;
        var sw = new Stopwatch();
        for (int g = 0; g < Math.Min(gops, file.Gops.Count); g++)
        {
            using var gop = file.ReadGop(g);
            sw.Start();
            foreach (var p in gop.Packets)
            {
                if (p.IsVideo) continue;
                int n = opus.Decode(gop.Payload(p), p.TimeMs, pcm);
                mine.AddRange(pcm.AsSpan(0, n * 2));
                sizes[n] = sizes.GetValueOrDefault(n) + 1;
                packets++;
            }
            sw.Stop();
        }
        Console.WriteLine($"{packets} packets in {sw.Elapsed.TotalMilliseconds:F0} ms; frames per packet: {string.Join(", ", sizes.Select(k => $"{k.Key} x{k.Value}"))}");

        // libopus, all samples (ffmpeg trims the 120 pre-skip samples itself).
        var psi = new ProcessStartInfo("ffmpeg", $"-v error -c:a libopus -i \"{path}\" -map 0:a:0 -t {gops / 2} -f f32le -ac 2 -ar 48000 -") { RedirectStandardOutput = true };
        using var ff = Process.Start(psi)!;
        var ms = new MemoryStream();
        ff.StandardOutput.BaseStream.CopyTo(ms);
        ff.WaitForExit();
        var theirs = MemoryMarshal.Cast<byte, float>(ms.ToArray()).ToArray();
        double power = theirs.Average(x => (double)x * x);
        Console.WriteLine($"ffmpeg: {theirs.Length / 2} frames, RMS {Math.Sqrt(power):F5}; ours {mine.Count / 2} frames");

        // The offset with the smallest difference tells how many samples our output runs behind the true timeline.
        int bestOffset = 0; double best = double.MaxValue;
        for (int off = -1000; off <= 1000; off++)
        {
            double e = 0; int n = 0;
            for (int i = 48000; i < Math.Min(theirs.Length, mine.Count) / 2 - 2000; i += 13)
            { double d = theirs[i * 2] - mine[(i + off) * 2]; e += d * d; n++; }
            if (e / n < best) (best, bestOffset) = (e / n, off);
        }
        Console.WriteLine($"best match when our output is read {bestOffset} frames later ({bestOffset / 48.0:F2} ms); residual {10 * Math.Log10(best / power):F1} dB");

        // After a jump: how much does the first packet yield, and how fast does the output converge to the uninterrupted decode?
        opus.Reset();
        using var again = file.ReadGop(Math.Min(20, file.Gops.Count / 2));
        var audio = again.Packets.Where(p => !p.IsVideo).ToList();
        var line = new List<string>();
        for (int k = 0; k < 8; k++)
        {
            int n = opus.Decode(again.Payload(audio[k]), audio[k].TimeMs, pcm);
            long start = (long)Math.Round((audio[k].TimeMs - file.Audio!.CodecDelayNs / 1e6) * 48) + (960 - n);
            double e = 0;
            for (int i = 0; i < n * 2; i++) { double d = pcm[i] - mine[(int)start * 2 + i]; e += d * d; }
            line.Add($"{n}: {10 * Math.Log10(Math.Max(e / (n * 2), 1e-20) / power):F0} dB");
        }
        Console.WriteLine($"packets after a reset, frames and error: {string.Join(", ", line)}");
        return best < power * 1e-3 ? 0 : 1;
    }
}
