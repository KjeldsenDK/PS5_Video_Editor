using System.Buffers.Binary;

namespace Ps5Edit.Tests;

/// <summary>
/// Writes tiny recordings laid out like the PS5's: keyframe every 500 ms, 20 ms audio packets, index in front.
/// Deliberately independent of the export code. Payloads carry a unique number so every packet can be traced.
/// </summary>
internal static class TestWebm
{
    public static string Create(string dir, string name, int gops, byte tag, int width = 3840, bool cues = true, int transfer = 16)
    {
        var clusters = new List<byte[]>();
        int audio = 0;
        for (int g = 0; g < gops; g++)
        {
            long t0 = g * 500L;
            var body = new List<byte>(El(0xE7, UInt((ulong)t0)));
            for (int f = 0; f < 30; f++)
            {
                body.AddRange(Block(1, (short)(f * 500 / 30.0 + 0.5), f == 0, Payload(tag, g * 30 + f, video: true, f == 0)));
                // Audio runs 40 ms ahead in the file, so some packets of the next GOP are stored in this one.
                while (audio * 20 < t0 + f * 17 + 40 && audio * 20 < gops * 500)
                {
                    body.AddRange(Block(2, (short)(audio * 20 - t0), true, Payload(tag, audio, video: false, true)));
                    audio++;
                }
            }
            clusters.Add(El(0x1F43B675, [.. body]));
        }
        byte[] colour = El(0x55B0, [.. El(0x55B1, [9]), .. El(0x55B9, [1]), .. El(0x55BA, [(byte)transfer]), .. El(0x55BB, [9])]);
        byte[] v = El(0xAE, [.. El(0xD7, [1]), .. El(0x83, [1]), .. El(0x86, "V_VP9"u8.ToArray()), .. El(0xE0, [.. El(0xB0, UInt((ulong)width)), .. El(0xBA, UInt(2160)), .. colour])]);
        byte[] a = El(0xAE, [.. El(0xD7, [2]), .. El(0x83, [2]), .. El(0x86, "A_OPUS"u8.ToArray()), .. El(0x63A2, "OpusHead-test"u8.ToArray()), .. El(0xE1, [.. El(0xB5, [0x47, 0x3B, 0x80, 0]), .. El(0x9F, [2])])]);
        byte[] front = [.. El(0x1549A966, El(0x2AD7B1, UInt(1_000_000))), .. El(0x1654AE6B, [.. v, .. a])];

        byte[] Cues(long first)
        {
            var c = new List<byte>(); long pos = first;
            for (int g = 0; g < gops; g++)
            {
                byte[] p = new byte[8]; BinaryPrimitives.WriteInt64BigEndian(p, pos);
                c.AddRange(El(0xBB, [.. El(0xB3, UInt((ulong)(g * 500))), .. El(0xB7, [.. El(0xF7, [1]), .. El(0xF1, p)])]));
                pos += clusters[g].Length;
            }
            return El(0x1C53BB6B, [.. c]);
        }
        byte[] index = cues ? Cues(front.Length + Cues(0).Length) : [];
        string path = Path.Combine(dir, name);
        File.WriteAllBytes(path, [.. El(0x1A45DFA3, El(0x4282, "webm"u8.ToArray())), .. El(0x18538067, [.. front, .. index, .. clusters.SelectMany(x => x)])]);
        return path;
    }

    private static byte[] Payload(byte tag, int n, bool video, bool key)
    {
        var p = new byte[video ? 40 + n % 7 * 60 : 24];
        // VP9 profile 2: frame marker 10, profile bits 0 and 1, show_existing 0, frame type (0 = key)
        p[0] = video ? (byte)(0b1001_0000 | (key ? 0 : 0b100)) : (byte)0xFC;
        p[1] = tag; p[2] = (byte)(video ? 'v' : 'a');
        BinaryPrimitives.WriteInt32BigEndian(p.AsSpan(4), n);
        return p;
    }

    private static byte[] Block(int track, short rel, bool key, byte[] data) =>
        El(0xA3, [(byte)(0x80 | track), (byte)(rel >> 8), (byte)rel, (byte)(key ? 0x80 : 0), .. data]);

    private static byte[] UInt(ulong v)
    {
        var b = new byte[8]; BinaryPrimitives.WriteUInt64BigEndian(b, v);
        int i = 0; while (i < 7 && b[i] == 0) i++;
        return b[i..];
    }

    private static byte[] El(uint id, byte[] payload)
    {
        var idb = new byte[4]; BinaryPrimitives.WriteUInt32BigEndian(idb, id);
        int i = 0; while (idb[i] == 0) i++;
        var size = new byte[8]; BinaryPrimitives.WriteUInt64BigEndian(size, (uint)payload.Length | (1UL << 56));
        return [.. idb[i..], .. size, .. payload];
    }
}
