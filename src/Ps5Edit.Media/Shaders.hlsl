// Draws one decoded 4:2:0 picture into the viewport. The tone curve must stay identical to Ps5Edit.Core/ToneMap.cs,
// so that thumbnails (CPU) and preview (this shader) look the same.

Texture2D<float>  Luma   : register(t0);
Texture2D<float2> Chroma : register(t1);

cbuffer Params : register(b0)
{
    float2 LumaSize;     // picture size in luma texels
    float2 Step;         // luma texels per output pixel
    float3 Range;        // luma offset, luma span, chroma span in 10-bit code values (limited or full range)
    float  CodeScale;    // texture value -> 10-bit code value
    float  WhiteNits;    // brightness shown as SDR white
    float  Knee;         // tone curve: identity below this, in units of white
    float  Peak;         // tone curve: reaches 1.0 here, in units of white
    uint   Mode;         // see the constants below
    float  Dither;       // one step of the output format, 0 = off
    float  Phase;        // moves the dither pattern from frame to frame
    float2 Unused;
};

static const uint PqToSdr = 0, SdrToSdr = 1, PqToHdr = 2, SdrToHdr = 3;

struct VsOut { float4 Pos : SV_Position; float2 Uv : TEXCOORD; };

VsOut VS(uint id : SV_VertexID)
{
    VsOut o;
    o.Uv = float2((id << 1) & 2, id & 2);
    o.Pos = float4(o.Uv * float2(2, -2) + float2(-1, 1), 0, 1);
    return o;
}

float CatmullRom(float x)
{
    x = abs(x);
    return x < 1 ? (1.5 * x - 2.5) * x * x + 1 : x < 2 ? ((-0.5 * x + 2.5) * x - 4) * x + 2 : 0;
}

// Bicubic resampling around "pos" (in texels). When the picture is reduced the kernel is widened by the reduction factor,
// so every source texel contributes: no shimmering on fine detail.
#define RESAMPLE(NAME, TYPE, TEX)                                                         \
TYPE NAME(float2 pos, float2 scale, int2 last)                                            \
{                                                                                         \
    int2 lo = (int2)ceil(pos - 0.5 - 2 * scale), hi = (int2)floor(pos - 0.5 + 2 * scale); \
    TYPE sum = 0;                                                                         \
    float total = 0;                                                                      \
    [loop] for (int y = lo.y; y <= hi.y; y++)                                             \
    {                                                                                     \
        float wy = CatmullRom((y + 0.5 - pos.y) / scale.y);                               \
        [loop] for (int x = lo.x; x <= hi.x; x++)                                         \
        {                                                                                 \
            float w = wy * CatmullRom((x + 0.5 - pos.x) / scale.x);                       \
            sum += w * TEX.Load(int3(clamp(int2(x, y), 0, last), 0));                     \
            total += w;                                                                   \
        }                                                                                 \
    }                                                                                     \
    return sum / total;                                                                   \
}
RESAMPLE(SampleLuma, float, Luma)
RESAMPLE(SampleChroma, float2, Chroma)

// SMPTE ST 2084, 1.0 = 10000 nits.
static const float M1 = 0.1593017578125, M2 = 78.84375, C1 = 0.8359375, C2 = 18.8515625, C3 = 18.6875;
float3 PqToLinear(float3 e)
{
    float3 p = pow(saturate(e), 1 / M2);
    return pow(max(p - C1, 0) / (C2 - C3 * p), 1 / M1);
}
float3 LinearToPq(float3 l)
{
    float3 p = pow(saturate(l), M1);
    return pow((C1 + C2 * p) / (1 + C3 * p), M2);
}

float Curve(float m)
{
    if (m <= Knee) return m;
    if (Peak <= 1) return min(m, 1);
    float x = min((m - Knee) / (Peak - Knee), 1);
    return Knee + (1 - Knee) * (1 - pow(1 - x, (Peak - Knee) / (1 - Knee)));
}

float3 ToSrgb(float3 l)
{
    l = saturate(l);
    return l <= 0.0031308 ? 12.92 * l : 1.055 * pow(l, 1 / 2.4) - 0.055;
}

float4 PS(VsOut i) : SV_Target
{
    float2 pos = i.Uv * LumaSize;
    float y = SampleLuma(pos, max(Step, 1), (int2)LumaSize - 1);
    // Chroma samples sit on the even luma columns (MPEG-2 siting) and between two luma rows.
    float2 uv = SampleChroma(float2(pos.x * 0.5 + 0.25, pos.y * 0.5), max(Step * 0.5, 1), (int2)LumaSize / 2 - 1);
    y = (y * CodeScale - Range.x) / Range.y;
    uv = (uv * CodeScale - 512) / Range.z;

    float3 rgb;
    if (Mode == PqToSdr || Mode == PqToHdr)
    {
        rgb = float3(y + 1.4746 * uv.y, y - 0.16455 * uv.x - 0.57135 * uv.y, y + 1.8814 * uv.x);   // BT.2020, still PQ
        if (Mode == PqToSdr)
        {
            rgb = PqToLinear(rgb) * (10000 / WhiteNits);
            float m = max(rgb.r, max(rgb.g, rgb.b));
            rgb *= m > 1e-6 ? Curve(m) / m : 1;
            rgb = ToSrgb(mul(float3x3(1.6605, -0.5876, -0.0728, -0.1246, 1.1329, -0.0083, -0.0182, -0.1006, 1.1187), rgb));
        }
    }
    else
    {
        rgb = saturate(float3(y + 1.5748 * uv.y, y - 0.18732 * uv.x - 0.46812 * uv.y, y + 1.8556 * uv.x));   // BT.709
        if (Mode == SdrToHdr)
        {
            float3 l = mul(float3x3(0.6274, 0.3293, 0.0433, 0.0691, 0.9195, 0.0114, 0.0164, 0.0880, 0.8956), pow(rgb, 2.2));
            rgb = LinearToPq(l * (WhiteNits / 10000));
        }
    }

    // Interleaved gradient noise, plus or minus half an output step: hides banding in dark skies without visible grain.
    float2 p = i.Pos.xy + 5.588238 * Phase;
    rgb += (frac(52.9829189 * frac(dot(p, float2(0.06711056, 0.00583715)))) - 0.5) * Dither;
    return float4(rgb, 1);
}
