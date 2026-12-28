using System.Buffers.Binary;
using System.Text;

namespace Ps5Edit.Core.Export;

/// <summary>Small EBML element builder for headers and indexes (media data takes the fast path in <see cref="Stitcher"/>).</summary>
internal sealed class EbmlWriter
{
    private readonly MemoryStream _s = new();
    public int Length => (int)_s.Length;
    public byte[] ToArray() => _s.ToArray();

    public EbmlWriter Raw(ReadOnlySpan<byte> b) { _s.Write(b); return this; }

    public EbmlWriter Element(uint id, ReadOnlySpan<byte> payload)
    {
        Span<byte> h = stackalloc byte[12];
        int n = PutId(h, id);
        n += PutSize(h[n..], payload.Length, SizeLength(payload.Length));
        _s.Write(h[..n]);
        _s.Write(payload);
        return this;
    }

    public EbmlWriter Element(uint id, EbmlWriter children) => Element(id, children._s.GetBuffer().AsSpan(0, children.Length));
    public EbmlWriter Text(uint id, string v) => Element(id, Encoding.UTF8.GetBytes(v));

    /// <summary>Unsigned integer; <paramref name="width"/> 0 picks the shortest form.</summary>
    public EbmlWriter UInt(uint id, ulong v, int width = 0)
    {
        Span<byte> b = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(b, v);
        if (width == 0) for (width = 1; width < 8 && v >> (8 * width) != 0; width++) { }
        return Element(id, b[(8 - width)..]);
    }

    public EbmlWriter Double(uint id, double v)
    {
        Span<byte> b = stackalloc byte[8];
        BinaryPrimitives.WriteDoubleBigEndian(b, v);
        return Element(id, b);
    }

    /// <summary>A Void element occupying exactly <paramref name="total"/> bytes (at least 9).</summary>
    public EbmlWriter Void(int total)
    {
        Span<byte> h = stackalloc byte[9];
        h[0] = (byte)Webm.Id.Void;
        PutSize(h[1..], total - 9, 8);
        _s.Write(h);
        _s.Write(new byte[total - 9]);
        return this;
    }

    public static int PutId(Span<byte> d, uint id)
    {
        int n = id > 0xFFFFFF ? 4 : id > 0xFFFF ? 3 : id > 0xFF ? 2 : 1;
        for (int i = 0; i < n; i++) d[i] = (byte)(id >> (8 * (n - 1 - i)));
        return n;
    }

    /// <summary>Shortest length whose value is not the reserved "unknown size" pattern.</summary>
    public static int SizeLength(long size)
    {
        int n = 1;
        while (size >= (1L << (7 * n)) - 1) n++;
        return n;
    }

    public static int PutSize(Span<byte> d, long size, int n)
    {
        long v = size | (1L << (7 * n));
        for (int i = 0; i < n; i++) d[i] = (byte)(v >> (8 * (n - 1 - i)));
        return n;
    }
}
