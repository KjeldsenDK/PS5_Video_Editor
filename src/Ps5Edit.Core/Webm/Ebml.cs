using System.Buffers.Binary;

namespace Ps5Edit.Core.Webm;

/// <summary>Matroska/WebM element ids used by the reader and writer.</summary>
public static class Id
{
    public const uint Ebml = 0x1A45DFA3, Segment = 0x18538067, SeekHead = 0x114D9B74, Seek = 0x4DBB, SeekId = 0x53AB, SeekPosition = 0x53AC,
        Void = 0xEC, Info = 0x1549A966, TimecodeScale = 0x2AD7B1, Duration = 0x4489, MuxingApp = 0x4D80, WritingApp = 0x5741,
        Tracks = 0x1654AE6B, TrackEntry = 0xAE, TrackNumber = 0xD7, TrackType = 0x83, CodecId = 0x86, CodecPrivate = 0x63A2, CodecDelay = 0x56AA,
        Video = 0xE0, PixelWidth = 0xB0, PixelHeight = 0xBA, Colour = 0x55B0, Matrix = 0x55B1, Range = 0x55B9, Transfer = 0x55BA, Primaries = 0x55BB,
        Audio = 0xE1, SamplingFrequency = 0xB5, Channels = 0x9F,
        Cues = 0x1C53BB6B, CuePoint = 0xBB, CueTime = 0xB3, CueTrackPositions = 0xB7, CueTrack = 0xF7, CueClusterPosition = 0xF1,
        Cluster = 0x1F43B675, Timecode = 0xE7, SimpleBlock = 0xA3, BlockGroup = 0xA0, Block = 0xA1, ReferenceBlock = 0xFB;
}

/// <summary>Forward-only EBML element cursor over a span.</summary>
public ref struct EbmlCursor(ReadOnlySpan<byte> data, int pos = 0)
{
    private readonly ReadOnlySpan<byte> _d = data;
    public int Pos = pos;
    public uint ElementId;
    /// <summary>Payload size; -1 means "unknown size" (live muxers).</summary>
    public long Size;
    public int PayloadPos;

    /// <summary>Reads the next element header. False when there are not enough bytes left for a header.</summary>
    public bool Next()
    {
        if (!TryId(_d, Pos, out ElementId, out int n)) return false;
        if (!TrySize(_d, Pos + n, out Size, out int m)) return false;
        PayloadPos = Pos + n + m;
        Pos = Size < 0 ? PayloadPos : (int)Math.Min(PayloadPos + Size, int.MaxValue);
        return true;
    }

    public readonly bool PayloadComplete => Size >= 0 && PayloadPos + Size <= _d.Length;
    public readonly ReadOnlySpan<byte> Payload => _d.Slice(PayloadPos, (int)Size);

    public static bool TryId(ReadOnlySpan<byte> d, int p, out uint id, out int len)
    {
        id = 0; len = 0;
        if (p >= d.Length || d[p] == 0) return false;
        len = System.Numerics.BitOperations.LeadingZeroCount((uint)d[p]) - 23;
        if (len > 4 || p + len > d.Length) return false;
        for (int i = 0; i < len; i++) id = (id << 8) | d[p + i];
        return true;
    }

    public static bool TrySize(ReadOnlySpan<byte> d, int p, out long size, out int len)
    {
        size = 0; len = 0;
        if (p >= d.Length || d[p] == 0) return false;
        len = System.Numerics.BitOperations.LeadingZeroCount((uint)d[p]) - 23;
        if (p + len > d.Length) return false;
        ulong v = d[p] & (0xFFu >> len);
        for (int i = 1; i < len; i++) v = (v << 8) | d[p + i];
        size = v == (1UL << (7 * len)) - 1 ? -1 : (long)v;
        return true;
    }

    public static ulong UInt(ReadOnlySpan<byte> s)
    {
        ulong v = 0;
        foreach (byte b in s) v = (v << 8) | b;
        return v;
    }

    public static double Float(ReadOnlySpan<byte> s) => s.Length switch
    {
        4 => BinaryPrimitives.ReadSingleBigEndian(s),
        8 => BinaryPrimitives.ReadDoubleBigEndian(s),
        _ => 0
    };
}
