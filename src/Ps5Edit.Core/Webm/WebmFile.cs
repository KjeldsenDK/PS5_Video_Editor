using System.Buffers;
using Microsoft.Win32.SafeHandles;

namespace Ps5Edit.Core.Webm;

public sealed record VideoTrack(int Number, string CodecId, int Width, int Height, int Matrix, int Range, int Transfer, int Primaries)
{
    /// <summary>SMPTE ST 2084 (PQ), i.e. HDR10.</summary>
    public bool IsHdr => Transfer == 16;
    public bool IsHlg => Transfer == 18;
    /// <summary>
    /// Matroska Range: 1 = limited, 2 = full. PS5 files say 1 and the pixels agree (black = 64/1023).
    /// The VP9 bitstream flag in these files claims full range and is wrong, so never use that one.
    /// </summary>
    public bool IsFullRange => Range == 2;
}

public sealed record AudioTrack(int Number, string CodecId, int SampleRate, int Channels, byte[] CodecPrivate, long CodecDelayNs);

/// <summary>A closed group of pictures: starts with a keyframe, decodable on its own.</summary>
public readonly record struct GopEntry(long TimeMs, long Offset, long Length);

/// <param name="Offset">Offset of the codec payload within <see cref="Gop.Data"/>.</param>
public readonly record struct Packet(bool IsVideo, bool IsKey, long TimeMs, int Offset, int Length);

/// <summary>All packets stored in the byte range of one GOP. Dispose returns the buffer to the pool.</summary>
public sealed class Gop : IDisposable
{
    internal Gop(int index, byte[] data, int length, List<Packet> packets) { Index = index; Data = data; Length = length; Packets = packets; }
    public int Index { get; }
    public byte[] Data { get; private set; }
    public int Length { get; }
    /// <summary>In file order; video and audio interleaved. Times are absolute within the source file.</summary>
    public IReadOnlyList<Packet> Packets { get; }
    public ReadOnlySpan<byte> Payload(in Packet p) => Data.AsSpan(p.Offset, p.Length);
    public void Dispose()
    {
        if (Data.Length > 0) ArrayPool<byte>.Shared.Return(Data);
        Data = [];
    }
}

/// <summary>
/// Random access WebM reader built around the Cues index, so an 11 GB recording opens in milliseconds.
/// Every method is thread safe (positional reads, no shared file pointer).
/// </summary>
public sealed class WebmFile : IDisposable
{
    private readonly SafeFileHandle _h;
    private GopEntry[] _gops = [];

    public string Path { get; }
    public long FileLength { get; }
    /// <summary>File offset of the first byte of the Segment payload.</summary>
    public long SegmentStart { get; private set; }
    public VideoTrack Video { get; private set; } = null!;
    public AudioTrack? Audio { get; private set; }
    /// <summary>The complete Tracks element, byte for byte (codec private + HDR colour metadata). Export writes this verbatim.</summary>
    public byte[] TracksElement { get; private set; } = [];
    public IReadOnlyList<GopEntry> Gops => _gops;
    /// <summary>Exclusive end of the last video frame, in ms.</summary>
    public long DurationMs { get; private set; }

    private WebmFile(string path)
    {
        Path = path;
        _h = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.Asynchronous);
        FileLength = RandomAccess.GetLength(_h);
    }

    public static WebmFile Open(string path)
    {
        var f = new WebmFile(path);
        try { f.ReadHeaders(); return f; }
        catch { f.Dispose(); throw; }
    }

    private void ReadHeaders()
    {
        var head = ReadRange(0, (int)Math.Min(64 * 1024, FileLength));
        var c = new EbmlCursor(head);
        if (!c.Next() || c.ElementId != Id.Ebml) throw new InvalidDataException("Not a WebM/Matroska file.");
        if (!c.Next() || c.ElementId != Id.Segment) throw new InvalidDataException("WebM segment not found.");
        SegmentStart = c.PayloadPos;

        long pos = SegmentStart, firstCluster = -1, cuesPos = -1;
        double scale = 1_000_000, duration = 0;
        List<(long Time, long Pos)> cues = [];
        // Walk the level-1 elements up to the first cluster; follow the SeekHead if Cues live at the end.
        while (pos < FileLength && firstCluster < 0)
        {
            var (id, size, payload) = ReadElementHeader(pos);
            if (id == Id.Cluster) { firstCluster = pos; break; }
            if (size < 0) throw new InvalidDataException($"Unsupported unknown-size element 0x{id:X}.");
            switch (id)
            {
                case Id.SeekHead: cuesPos = ParseSeekHead(ReadRange(payload, (int)size)); break;
                case Id.Info:
                    var info = new EbmlCursor(ReadRange(payload, (int)size));
                    while (info.Next())
                    {
                        if (info.ElementId == Id.TimecodeScale) scale = EbmlCursor.UInt(info.Payload);
                        else if (info.ElementId == Id.Duration) duration = EbmlCursor.Float(info.Payload);
                    }
                    break;
                case Id.Tracks:
                    TracksElement = ReadRange(pos, (int)(payload - pos + size));
                    ParseTracks(TracksElement.AsSpan((int)(payload - pos)));
                    break;
                case Id.Cues: cues = ParseCues(ReadRange(payload, (int)size)); break;
            }
            pos = payload + size;
        }
        if (Video is null) throw new InvalidDataException("No video track found.");
        if (firstCluster < 0) throw new InvalidDataException("The file contains no media data.");
        if (Math.Abs(scale - 1_000_000) > 0.5) throw new NotSupportedException("Only 1 ms timecode scale is supported (all PS5 recordings use it).");
        if (cues.Count == 0 && cuesPos > 0 && SegmentStart + cuesPos < FileLength)
        {
            var (id, size, payload) = ReadElementHeader(SegmentStart + cuesPos);
            if (id == Id.Cues && size > 0) cues = ParseCues(ReadRange(payload, (int)size));
        }
        BuildGops(cues, firstCluster);

        // Real end = last video frame + one frame interval. The header duration also counts trailing audio.
        using var last = ReadGop(_gops.Length - 1);
        long prev = -1, end = _gops[^1].TimeMs;
        foreach (var p in last.Packets) if (p.IsVideo) { prev = end; end = p.TimeMs; }
        DurationMs = end + Math.Clamp(prev >= 0 ? end - prev : 17, 1, 100);
        if (duration > 0 && DurationMs > duration + 1000) DurationMs = (long)Math.Ceiling(duration);
    }

    private void BuildGops(List<(long Time, long Pos)> cues, long firstCluster)
    {
        // No (usable) index, e.g. an interrupted recording: hop from cluster header to cluster header instead.
        if (cues.Count == 0) cues = ScanClusters(firstCluster);
        cues.Sort((a, b) => a.Pos.CompareTo(b.Pos));
        var list = new List<GopEntry>(cues.Count);
        for (int i = 0; i < cues.Count; i++)
        {
            long start = SegmentStart + cues[i].Pos;
            if (start >= FileLength) break;
            if (list.Count > 0 && list[^1].Offset == start) continue;
            long end = FileLength;
            for (int j = i + 1; j < cues.Count; j++)
                if (cues[j].Pos != cues[i].Pos) { end = Math.Min(FileLength, SegmentStart + cues[j].Pos); break; }
            list.Add(new GopEntry(cues[i].Time, start, end - start));
        }
        if (list.Count == 0) throw new InvalidDataException("No keyframes found.");
        _gops = [.. list];
    }

    private List<(long, long)> ScanClusters(long pos)
    {
        var res = new List<(long, long)>();
        while (pos < FileLength - 12)
        {
            (uint id, long size, long payload) h;
            try { h = ReadElementHeader(pos); } catch (InvalidDataException) { break; }
            if (h.size < 0) throw new NotSupportedException("Live-style WebM (unknown cluster sizes, no index) is not supported.");
            if (h.id == Id.Cluster)
            {
                var data = ReadRange(pos, (int)Math.Min(h.payload - pos + h.size, FileLength - pos));
                foreach (var p in ParsePackets(data, data.Length))
                    if (p is { IsVideo: true, IsKey: true }) { res.Add((p.TimeMs, pos - SegmentStart)); break; }
            }
            pos = h.payload + h.size;
        }
        return res;
    }

    /// <summary>Index of the GOP containing the given time (the last keyframe at or before it).</summary>
    public int GopAt(long ms)
    {
        int lo = 0, hi = _gops.Length - 1;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) >> 1;
            if (_gops[mid].TimeMs <= ms) lo = mid; else hi = mid - 1;
        }
        return lo;
    }

    /// <summary>Index of the first GOP starting at or after the given time, or Gops.Count if there is none.</summary>
    public int GopFrom(long ms)
    {
        int i = GopAt(ms);
        return _gops[i].TimeMs >= ms ? i : i + 1;
    }

    /// <summary>Reads a whole GOP (all video and audio packets in its byte range) with a single disk read.</summary>
    public Gop ReadGop(int index)
    {
        var g = _gops[index];
        int len = checked((int)g.Length);
        var buf = ArrayPool<byte>.Shared.Rent(len);
        ReadExact(buf.AsSpan(0, len), g.Offset);
        return new Gop(index, buf, len, ParsePackets(buf, len));
    }

    /// <summary>Reads only the keyframe of a GOP into <paramref name="buffer"/> (grown when needed) and returns its length.</summary>
    public int ReadKeyframe(int index, ref byte[] buffer)
    {
        var g = _gops[index];
        int want = (int)Math.Min(g.Length, 1 << 20);
        while (true)
        {
            var tmp = ArrayPool<byte>.Shared.Rent(want);
            try
            {
                ReadExact(tmp.AsSpan(0, want), g.Offset);
                foreach (var p in ParsePackets(tmp, want))
                    if (p is { IsVideo: true, IsKey: true })
                    {
                        if (buffer.Length < p.Length) buffer = new byte[Math.Max(p.Length, buffer.Length * 2)];
                        tmp.AsSpan(p.Offset, p.Length).CopyTo(buffer);
                        return p.Length;
                    }
            }
            finally { ArrayPool<byte>.Shared.Return(tmp); }
            if (want == g.Length) throw new InvalidDataException($"GOP {index} has no keyframe.");
            want = (int)Math.Min(g.Length, want * 4L);
        }
    }

    /// <summary>Parses cluster bytes. Incomplete trailing blocks (partial reads, truncated files) are ignored.</summary>
    private List<Packet> ParsePackets(byte[] data, int length)
    {
        var res = new List<Packet>(96);
        var c = new EbmlCursor(data.AsSpan(0, length));
        long clusterTime = 0;
        while (c.Next())
        {
            switch (c.ElementId)
            {
                case Id.Cluster: c.Pos = c.PayloadPos; break;         // descend
                case Id.BlockGroup: c.Pos = c.PayloadPos; break;      // descend
                case Id.Timecode when c.PayloadComplete: clusterTime = (long)EbmlCursor.UInt(c.Payload); break;
                case Id.SimpleBlock or Id.Block:
                    if (!c.PayloadComplete || c.Size < 4) return res;
                    if (!EbmlCursor.TrySize(data, c.PayloadPos, out long track, out int n)) return res;
                    int p = c.PayloadPos + n;
                    short rel = (short)((data[p] << 8) | data[p + 1]);
                    byte flags = data[p + 2];
                    if ((flags & 0x06) != 0) throw new NotSupportedException("Laced blocks are not supported.");
                    int off = p + 3, len = (int)(c.PayloadPos + c.Size) - off;
                    if (track == Video.Number)
                        res.Add(new Packet(true, c.ElementId == Id.SimpleBlock ? (flags & 0x80) != 0 : IsVp9Key(data, off), clusterTime + rel, off, len));
                    else if (Audio is not null && track == Audio.Number)
                        res.Add(new Packet(false, true, clusterTime + rel, off, len));
                    break;
            }
        }
        return res;
    }

    private static bool IsVp9Key(byte[] d, int off)
    {
        // frame_marker(2) profile(2, +1 reserved bit for profile 3) show_existing(1) frame_type(1): 0 = key
        int b = d[off], profile = ((b >> 5) & 1) | ((b >> 3) & 2), shift = profile == 3 ? 1 : 0;
        return ((b >> (3 - shift)) & 1) == 0 && ((b >> (2 - shift)) & 1) == 0;
    }

    private void ParseTracks(ReadOnlySpan<byte> d)
    {
        var c = new EbmlCursor(d);
        while (c.Next())
        {
            if (c.ElementId != Id.TrackEntry) continue;
            int num = 0, type = 0, w = 0, h = 0, mtx = 2, rng = 0, trc = 2, pri = 2, ch = 1; double rate = 48000; long delay = 0;
            string codec = ""; byte[] priv = [];
            var t = new EbmlCursor(c.Payload);
            while (t.Next())
            {
                switch (t.ElementId)
                {
                    case Id.TrackNumber: num = (int)EbmlCursor.UInt(t.Payload); break;
                    case Id.TrackType: type = (int)EbmlCursor.UInt(t.Payload); break;
                    case Id.CodecId: codec = System.Text.Encoding.ASCII.GetString(t.Payload).TrimEnd('\0'); break;
                    case Id.CodecPrivate: priv = t.Payload.ToArray(); break;
                    case Id.CodecDelay: delay = (long)EbmlCursor.UInt(t.Payload); break;
                    case Id.Video:
                        var v = new EbmlCursor(t.Payload);
                        while (v.Next())
                        {
                            if (v.ElementId == Id.PixelWidth) w = (int)EbmlCursor.UInt(v.Payload);
                            else if (v.ElementId == Id.PixelHeight) h = (int)EbmlCursor.UInt(v.Payload);
                            else if (v.ElementId == Id.Colour)
                            {
                                var k = new EbmlCursor(v.Payload);
                                while (k.Next())
                                {
                                    int val = (int)EbmlCursor.UInt(k.Payload);
                                    if (k.ElementId == Id.Matrix) mtx = val;
                                    else if (k.ElementId == Id.Range) rng = val;
                                    else if (k.ElementId == Id.Transfer) trc = val;
                                    else if (k.ElementId == Id.Primaries) pri = val;
                                }
                            }
                        }
                        break;
                    case Id.Audio:
                        var a = new EbmlCursor(t.Payload);
                        while (a.Next())
                        {
                            if (a.ElementId == Id.SamplingFrequency) rate = EbmlCursor.Float(a.Payload);
                            else if (a.ElementId == Id.Channels) ch = (int)EbmlCursor.UInt(a.Payload);
                        }
                        break;
                }
            }
            if (type == 1 && Video is null) Video = new VideoTrack(num, codec, w, h, mtx, rng, trc, pri);
            else if (type == 2 && Audio is null) Audio = new AudioTrack(num, codec, (int)rate, ch, priv, delay);
        }
    }

    private static long ParseSeekHead(ReadOnlySpan<byte> d)
    {
        var c = new EbmlCursor(d);
        while (c.Next())
        {
            if (c.ElementId != Id.Seek) continue;
            ulong id = 0; long p = -1;
            var s = new EbmlCursor(c.Payload);
            while (s.Next())
            {
                if (s.ElementId == Id.SeekId) id = EbmlCursor.UInt(s.Payload);
                else if (s.ElementId == Id.SeekPosition) p = (long)EbmlCursor.UInt(s.Payload);
            }
            if (id == Id.Cues) return p;
        }
        return -1;
    }

    private List<(long, long)> ParseCues(ReadOnlySpan<byte> d)
    {
        var res = new List<(long, long)>();
        var c = new EbmlCursor(d);
        while (c.Next())
        {
            if (c.ElementId != Id.CuePoint) continue;
            long time = 0, pos = -1;
            var q = new EbmlCursor(c.Payload);
            while (q.Next())
            {
                if (q.ElementId == Id.CueTime) time = (long)EbmlCursor.UInt(q.Payload);
                else if (q.ElementId == Id.CueTrackPositions)
                {
                    long track = -1, cp = -1;
                    var t = new EbmlCursor(q.Payload);
                    while (t.Next())
                    {
                        if (t.ElementId == Id.CueTrack) track = (long)EbmlCursor.UInt(t.Payload);
                        else if (t.ElementId == Id.CueClusterPosition) cp = (long)EbmlCursor.UInt(t.Payload);
                    }
                    if (track == Video.Number) pos = cp;
                }
            }
            if (pos >= 0) res.Add((time, pos));
        }
        return res;
    }

    private (uint Id, long Size, long Payload) ReadElementHeader(long pos)
    {
        Span<byte> b = stackalloc byte[12];
        int n = RandomAccess.Read(_h, b, pos);
        var c = new EbmlCursor(b[..n]);
        if (!c.Next()) throw new InvalidDataException($"Damaged WebM element at byte {pos}.");
        return (c.ElementId, c.Size, pos + c.PayloadPos);
    }

    public byte[] ReadRange(long pos, int length)
    {
        var b = new byte[length];
        ReadExact(b, pos);
        return b;
    }

    public void ReadExact(Span<byte> dst, long pos)
    {
        while (dst.Length > 0)
        {
            int n = RandomAccess.Read(_h, dst, pos);
            if (n <= 0) throw new EndOfStreamException($"Unexpected end of {System.IO.Path.GetFileName(Path)}.");
            dst = dst[n..]; pos += n;
        }
    }

    public void Dispose() => _h.Dispose();
}
