using System.Globalization;
using System.Runtime.InteropServices;
using Ps5Edit.Core;

namespace Ps5Edit.DetectTest;

internal enum Label { Gameplay, Menu, Fade }

/// <summary>One pause in the hand-made truth: the keyframes First..Last, fades included.</summary>
internal sealed record Visit(int Number, int First, int Last, string Screen);

/// <summary>All keyframes of a recording as raw P010 480x270 frames, with the hand-made labels.</summary>
internal sealed class Recording : IDisposable
{
    public const int FrameBytes = SmallFrame.AnalysisWidth * SmallFrame.AnalysisHeight * 3;
    private readonly FileStream _raw;

    public string Name { get; }
    public long[] Times { get; }
    public Label[] Labels { get; }
    public IReadOnlyList<Visit> Visits { get; }
    public int Count => Times.Length;
    /// <summary>The clips end one keyframe interval after the last keyframe, give or take a frame.</summary>
    public long DurationMs => Times[^1] + 500;

    public Recording(string scratch, string truthDir, string name)
    {
        Name = name;
        var rows = File.ReadLines(Path.Combine(truthDir, name + ".csv")).Skip(1).Select(l => l.Split(',')).ToList();
        Times = [.. rows.Select(r => long.Parse(r[1], CultureInfo.InvariantCulture))];
        Labels = [.. rows.Select(r => Enum.Parse<Label>(r[2], true))];
        Visits = [.. rows.Select((r, i) => (r, i)).Where(x => x.r[3] != "").GroupBy(x => x.r[3])
                         .Select(g => new Visit(int.Parse(g.Key), g.First().i, g.Last().i, g.First().r[4]))];
        _raw = File.OpenRead(Path.Combine(scratch, name + ".p010"));
        if (_raw.Length != (long)Count * FrameBytes) throw new InvalidDataException($"{name}.p010 does not have {Count} frames.");
    }

    public SmallFrame Frame(int i)
    {
        var f = ReadRaw(_raw.SafeFileHandle, i);
        f.TimeMs = Times[i]; f.GopIndex = i;
        return f;
    }

    public IEnumerable<SmallFrame> Frames() => Enumerable.Range(0, Count).Select(Frame);

    /// <summary>Reads frame i of a raw P010 file (samples in the top 10 bits).</summary>
    public static SmallFrame ReadRaw(Microsoft.Win32.SafeHandles.SafeFileHandle file, int i)
    {
        var f = new SmallFrame(SmallFrame.AnalysisWidth, SmallFrame.AnalysisHeight);
        long pos = (long)i * FrameBytes;
        foreach (var plane in (ushort[][])[f.Y, f.UV])
        {
            var bytes = MemoryMarshal.AsBytes(plane.AsSpan());
            if (RandomAccess.Read(file, bytes, pos) != bytes.Length) throw new EndOfStreamException();
            pos += bytes.Length;
            for (int k = 0; k < plane.Length; k++) plane[k] >>= 6;
        }
        return f;
    }

    public string Clock(int i) => Program.Clock(i < Count ? Times[i] : DurationMs);

    public void Dispose() => _raw.Dispose();
}
