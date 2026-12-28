using Ps5Edit.Core.Webm;

namespace Ps5Edit.Core;

/// <summary>
/// HDR (PQ, BT.2020) to SDR (sRGB, BT.709) for thumbnails on the CPU. The GPU preview shader implements the same maths,
/// so thumbnails and preview match. Affects the preview only: exports copy the original HDR data untouched.
/// <para>Curve, on L = nits / WhiteNits: applied to max(R,G,B) and scaled back to all channels so hues do not shift.
/// Below Knee it is the identity; above, it rolls off smoothly (matching slope at the knee) and reaches 1.0 at PeakNits.</para>
/// </summary>
public sealed class ToneMap
{
    public const float Knee = 0.6f, DefaultWhiteNits = 203f, PeakNits = 1000f;
    private const int LutSize = 4096;
    private readonly float[] _pqToLinear = new float[LutSize];
    private readonly byte[] _toSrgb = new byte[LutSize];
    private readonly bool _pq, _full;

    public float WhiteNits { get; }

    public ToneMap(VideoTrack video, float whiteNits = DefaultWhiteNits)
    {
        WhiteNits = whiteNits; _pq = video.IsHdr; _full = video.IsFullRange;
        for (int i = 0; i < LutSize; i++)
        {
            float x = i / (LutSize - 1f);
            _pqToLinear[i] = PqToNits(x) / whiteNits;
            _toSrgb[i] = (byte)(255f * (x <= 0.0031308f ? 12.92f * x : 1.055f * MathF.Pow(x, 1 / 2.4f) - 0.055f) + 0.5f);
        }
    }

    public static float PqToNits(float e)
    {
        const float m1 = 0.1593017578125f, m2 = 78.84375f, c1 = 0.8359375f, c2 = 18.8515625f, c3 = 18.6875f;
        float p = MathF.Pow(Math.Clamp(e, 0, 1), 1 / m2);
        return 10000f * MathF.Pow(MathF.Max(p - c1, 0) / (c2 - c3 * p), 1 / m1);
    }

    /// <summary>Tone curve on the brightest channel, in units of diffuse white.</summary>
    public static float Curve(float m, float whiteNits)
    {
        if (m <= Knee) return m;
        float peak = MathF.Max(PeakNits / whiteNits, Knee + 0.01f);
        float x = MathF.Min((m - Knee) / (peak - Knee), 1);
        return peak <= 1 ? MathF.Min(m, 1) : Knee + (1 - Knee) * (1 - MathF.Pow(1 - x, (peak - Knee) / (1 - Knee)));
    }

    /// <summary>Converts to BGRA32 at 1/<paramref name="shrink"/> of the frame size (box sampled on luma).</summary>
    public void ToBgra(SmallFrame f, Span<byte> dst, int shrink = 1)
    {
        int w = f.Width / shrink, h = f.Height / shrink, n = shrink * shrink;
        for (int y = 0, o = 0; y < h; y++)
            for (int x = 0; x < w; x++, o += 4)
            {
                int sum = 0, sx = x * shrink, sy = y * shrink;
                for (int j = 0; j < shrink; j++) for (int i = 0; i < shrink; i++) sum += f.Y[(sy + j) * f.Width + sx + i];
                int c = (Math.Min(sy / 2, f.Height / 2 - 1) * (f.Width / 2) + sx / 2) * 2;
                Convert(sum / (float)n, f.UV[c], f.UV[c + 1], out dst[o + 2], out dst[o + 1], out dst[o]);
                dst[o + 3] = 255;
            }
    }

    private void Convert(float y, float u, float v, out byte r8, out byte g8, out byte b8)
    {
        if (_full) { y /= 1023f; u = (u - 512) / 1023f; v = (v - 512) / 1023f; }
        else { y = (y - 64) / 876f; u = (u - 512) / 896f; v = (v - 512) / 896f; }
        if (!_pq)
        {
            // SDR recording: BT.709, already display referred.
            r8 = Byte(y + 1.5748f * v); g8 = Byte(y - 0.18732f * u - 0.46812f * v); b8 = Byte(y + 1.8556f * u);
            return;
        }
        float r = Lin(y + 1.4746f * v), g = Lin(y - 0.16455f * u - 0.57135f * v), b = Lin(y + 1.8814f * u);
        float m = MathF.Max(r, MathF.Max(g, b)), s = m > 1e-6f ? Curve(m, WhiteNits) / m : 1;
        r *= s; g *= s; b *= s;
        r8 = Srgb(1.6605f * r - 0.5876f * g - 0.0728f * b);
        g8 = Srgb(-0.1246f * r + 1.1329f * g - 0.0083f * b);
        b8 = Srgb(-0.0182f * r - 0.1006f * g + 1.1187f * b);
    }

    private float Lin(float e) => _pqToLinear[(int)(Math.Clamp(e, 0, 1) * (LutSize - 1) + 0.5f)];
    private byte Srgb(float l) => _toSrgb[(int)(Math.Clamp(l, 0, 1) * (LutSize - 1) + 0.5f)];
    private static byte Byte(float v) => (byte)(Math.Clamp(v, 0, 1) * 255 + 0.5f);
}
