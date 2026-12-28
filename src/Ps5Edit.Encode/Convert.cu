// Turns a decoded picture into the SDR picture that is encoded. Runs on the graphics card.
// After changing this file, run build-kernel.ps1: the editor loads the compiled Convert.ptx, so users need no CUDA toolkit.
//
//   prepare   once per export: tone curve and gamut tables
//   perceive  source -> IPT (intensity and two colour axes, perceptually even). For SDR sources: -> Y'CbCr, and "develop" is skipped
//   soften    intensity blurred sideways, for the local contrast in "develop"
//   develop   tone curve, then out-of-gamut colours -> BT.709 Y'CbCr
//   deliver   scaling, 4:2:0 and dither -> NV12 or P010
//
// Tone curve: ITU-R BT.2390 on the intensity, with one fixed source peak, so brightness never pumps from scene to scene.
// Colours that BT.709 cannot show keep their hue exactly and move towards the brightness at which that hue can be strongest.

struct Params                          // same layout as SdrConverter.Params
{
    const unsigned char* src;          // luma rows, then interleaved chroma rows
    unsigned char* dst;
    unsigned short *ipt, *soft, *ycc;  // work pictures in source size: 4, 1 and 4 values per pixel
    struct Tables* tables;
    int srcPitch, srcW, srcH, srcChromaRow, srcBytes;
    int dstPitch, dstW, dstH, dstBytes;
    int hdr, fullRange;
    float exposure, lift, peakNits;
};

#define HUES 1024
#define SOFT 6
struct Tables
{
    float lo, hi, ks, mn, mx, bp, gain;   // tone curve
    float outMin, outMax;                 // SDR black and white as PQ signal
    float soft[SOFT];
    float2 cusp[HUES + 1];                // per hue: intensity and strength of the strongest BT.709 colour
};

constexpr float White = 203, Black = 0.203f;   // nits of the SDR screen
constexpr float LocalContrast = 0.3f, SoftSigma = 2.3f;
constexpr float Pi = 3.14159265f;

__device__ float clamp01(float v) { return fminf(fmaxf(v, 0), 1); }

// ---- SMPTE ST 2084 (PQ), light: 1 = 10000 nits ----
__device__ float toLight(float e)
{
    float p = powf(fmaxf(e, 0), 1 / 78.84375f);
    return powf(fmaxf(p - 0.8359375f, 0) / (18.8515625f - 18.6875f * p), 1 / 0.1593017578125f);
}
__device__ float toPq(float l)
{
    float p = powf(fmaxf(l, 0), 0.1593017578125f);
    return powf((0.8359375f + 18.8515625f * p) / (1 + 18.6875f * p), 78.84375f);
}

__device__ float3 mul(const float m[9], float3 v)
{
    return make_float3(m[0] * v.x + m[1] * v.y + m[2] * v.z, m[3] * v.x + m[4] * v.y + m[5] * v.z, m[6] * v.x + m[7] * v.y + m[8] * v.z);
}
// Cone response (with 4 % crosstalk) from linear BT.2020, back to linear BT.709, and IPT from the PQ-coded cones.
__device__ float3 conesFrom2020(float3 v) { const float m[9] = { 0.41203639f, 0.52391191f, 0.064054982f, 0.16666022f, 0.72039521f, 0.11294612f, 0.024112359f, 0.075474963f, 0.90040794f }; return mul(m, v); }
__device__ float3 conesTo709(float3 v)    { const float m[9] = { 6.1735327f, -5.3208988f, 0.14735489f, -1.3240319f, 2.5602698f, -0.23623862f, -0.011598388f, -0.26492145f, 1.2765263f }; return mul(m, v); }
__device__ float3 conesToIpt(float3 v)    { const float m[9] = { 0.4f, 0.4f, 0.2f, 4.455f, -4.851f, 0.396f, 0.8056f, 0.3572f, -1.1628f }; return mul(m, v); }
__device__ float3 iptToCones(float3 v)    { const float m[9] = { 1.0f, 0.097568931f, 0.20522643f, 1.0f, -0.11387649f, 0.13321716f, 1.0f, 0.03261511f, -0.67688718f }; return mul(m, v); }

/// Linear BT.709, 1 = SDR white.
__device__ float3 iptTo709(float3 ipt)
{
    float3 c = iptToCones(ipt);
    float3 rgb = conesTo709(make_float3(toLight(c.x), toLight(c.y), toLight(c.z)));
    return make_float3(rgb.x * (10000 / White), rgb.y * (10000 / White), rgb.z * (10000 / White));
}
__device__ bool showable(float3 ipt, float slack)
{
    float3 c = iptTo709(ipt);
    float lo = Black / White - slack, hi = 1 + slack;
    return c.x >= lo && c.y >= lo && c.z >= lo && c.x <= hi && c.y <= hi && c.z <= hi;
}

// ---- tables ----
extern "C" __global__ void prepare(Params p)
{
    Tables& t = *p.tables;
    int i = blockIdx.x * blockDim.x + threadIdx.x;
    const float outMin = toPq(Black / 10000), outMax = toPq(White / 10000);
    if (i == 0)
    {
        t.outMin = outMin; t.outMax = outMax;
        t.lo = toPq(0.0001f / 10000); t.hi = toPq(p.peakNits / 10000);
        t.mn = (outMin - t.lo) / (t.hi - t.lo);
        t.mx = fminf((outMax - t.lo) / (t.hi - t.lo), 1);
        t.ks = 2 * t.mx - 1;
        t.bp = fminf(1 / t.mn, 4);
        t.gain = t.mx < 1 ? 1 / (1 + t.mn / t.mx * powf(1 - t.mx, t.bp)) : 1;
        float sum = 0;
        for (int k = 0; k < SOFT; k++) { t.soft[k] = expf(-0.5f * k * k / (SoftSigma * SoftSigma)); sum += k ? 2 * t.soft[k] : t.soft[k]; }
        for (int k = 0; k < SOFT; k++) t.soft[k] /= sum;
    }
    if (i > HUES) return;
    float hue = 2 * Pi * i / HUES - Pi, c = cosf(hue), s = sinf(hue);
    float2 best = make_float2(outMin, 0);
    for (int k = 1; k < 2048; k++)
    {
        float I = outMin + (outMax - outMin) * k / 2048, lo = 0, hi = 0.6f;
        for (int n = 0; n < 18; n++) { float m = (lo + hi) / 2; if (showable(make_float3(I, c * m, s * m), 0)) lo = m; else hi = m; }
        if (lo > best.y) best = make_float2(I, lo);
    }
    t.cusp[i] = best;
}

// ---- reading the source ----
__device__ float sourceValue(const Params& p, int row, int index)
{
    const unsigned char* line = p.src + (size_t)row * p.srcPitch;
    return p.srcBytes == 2 ? ((const unsigned short*)line)[index] / 64.0f : line[index] * 4.0f;   // 10-bit code values
}
__device__ float cubic(float x)   // Catmull-Rom
{
    x = fabsf(x);
    return x < 1 ? (1.5f * x - 2.5f) * x * x + 1 : x < 2 ? ((-0.5f * x + 2.5f) * x - 4) * x + 2 : 0;
}
/// Chroma at a luma position. Its samples lie on the even columns and between two rows.
__device__ float2 sourceChroma(const Params& p, int x, int y)
{
    float py = y * 0.5f - 0.25f;
    int iy = (int)floorf(py), w = p.srcW / 2, h = p.srcH / 2, cx = x / 2;
    float2 sum = make_float2(0, 0);
    for (int j = iy - 1; j <= iy + 2; j++)
    {
        int row = p.srcChromaRow + min(max(j, 0), h - 1);
        float2 v;
        if (x & 1)
        {
            v = make_float2(0, 0);
            for (int i = -1; i <= 2; i++)
            {
                int col = min(max(cx + i, 0), w - 1);
                float k = i == 0 || i == 1 ? 0.5625f : -0.0625f;
                v.x += k * sourceValue(p, row, 2 * col); v.y += k * sourceValue(p, row, 2 * col + 1);
            }
        }
        else v = make_float2(sourceValue(p, row, 2 * cx), sourceValue(p, row, 2 * cx + 1));
        float k = cubic(py - j);
        sum.x += k * v.x; sum.y += k * v.y;
    }
    return sum;
}

__device__ unsigned short pack(float v) { return (unsigned short)(clamp01(v) * 65535 + 0.5f); }

extern "C" __global__ void perceive(Params p)
{
    int x = blockIdx.x * blockDim.x + threadIdx.x, y = blockIdx.y * blockDim.y + threadIdx.y;
    if (x >= p.srcW || y >= p.srcH) return;
    float2 uv = sourceChroma(p, x, y);
    float Y = sourceValue(p, y, x), U = uv.x - 512, V = uv.y - 512;
    if (p.fullRange) { Y /= 1023; U /= 1023; V /= 1023; } else { Y = (Y - 64) / 876; U /= 896; V /= 896; }
    size_t at = (size_t)y * p.srcW + x;
    if (!p.hdr)
    {
        p.ycc[4 * at] = pack(Y); p.ycc[4 * at + 1] = pack(U + 0.5f); p.ycc[4 * at + 2] = pack(V + 0.5f);
        return;
    }
    float3 c = make_float3(toLight(clamp01(Y + 1.4746f * V)), toLight(clamp01(Y - 0.16455f * U - 0.57135f * V)), toLight(clamp01(Y + 1.8814f * U)));
    // Brightness and "Brighter" act on the light of the scene, by the same factor for all three channels, so colours stay as they are.
    float k = p.exposure, nits = 10000 * k * (0.2627f * c.x + 0.6780f * c.y + 0.0593f * c.z);
    k *= 1 + p.lift / (1 + nits / 10);
    c = conesFrom2020(make_float3(fminf(c.x * k, 1), fminf(c.y * k, 1), fminf(c.z * k, 1)));
    c = conesToIpt(make_float3(toPq(c.x), toPq(c.y), toPq(c.z)));
    p.ipt[4 * at] = pack(c.x); p.ipt[4 * at + 1] = pack(c.y + 0.5f); p.ipt[4 * at + 2] = pack(c.z + 0.5f);
}

extern "C" __global__ void soften(Params p)
{
    int x = blockIdx.x * blockDim.x + threadIdx.x, y = blockIdx.y * blockDim.y + threadIdx.y;
    if (x >= p.srcW || y >= p.srcH) return;
    const unsigned short* row = p.ipt + 4 * (size_t)y * p.srcW;
    float sum = 0;
    for (int k = 1 - SOFT; k < SOFT; k++) sum += p.tables->soft[abs(k)] * row[4 * min(max(x + k, 0), p.srcW - 1)];
    p.soft[(size_t)y * p.srcW + x] = (unsigned short)(sum + 0.5f);
}

__device__ float toneCurve(const Tables& t, float v)
{
    float x = clamp01((v - t.lo) / (t.hi - t.lo));
    if (x > t.ks)
    {
        float u = (x - t.ks) / (1 - t.ks), u2 = u * u, u3 = u2 * u;
        x = (2 * u3 - 3 * u2 + 1) * t.ks + (u3 - 2 * u2 + u) * (1 - t.ks) + (3 * u2 - 2 * u3) * t.mx;
    }
    x += t.mn * powf(fmaxf(1 - x, 0), t.bp);
    x = t.gain * (x - t.mn) + t.mn;
    return x * (t.hi - t.lo) + t.lo;
}

/// Moves a colour into BT.709 along a curve of constant hue that ends in the grey as bright as the hue's strongest colour.
__device__ float3 fitGamut(const Tables& t, float3 c)
{
    if (c.x <= t.outMin) return make_float3(t.outMin, 0, 0);
    if (showable(c, 1e-4f)) return c;
    float h = (atan2f(c.z, c.y) + Pi) / (2 * Pi) * HUES;
    int i = min(max((int)h, 0), HUES - 1);
    float f = h - i, cuspI = t.cusp[i].x + f * (t.cusp[i + 1].x - t.cusp[i].x), cuspC = t.cusp[i].y + f * (t.cusp[i + 1].y - t.cusp[i].y);
    float rel = fmaxf((c.x - t.outMin) / (cuspI - t.outMin), 0);
    float bend = 1.8f * rel * rel * rel * fminf(sqrtf(c.y * c.y + c.z * c.z) / cuspC, 1);
    float I = fminf(c.x, t.outMax), lo = 0, hi = 1;
    float3 res = make_float3(cuspI, 0, 0);
    for (int n = 0; n < 14; n++)
    {
        float m = (lo + hi) / 2;
        float3 v = make_float3(cuspI + (I - cuspI) * powf(m, bend), c.y * m, c.z * m);
        if (showable(v, 1e-4f)) { lo = m; res = v; } else hi = m;
    }
    return res;
}

/// BT.1886 for a screen whose black is 0.203 nits, so that shadows are as visible as in the original.
__device__ float toSignal(float l)
{
    const float lift = 0.0562341f;   // (Black / White) ^ (1 / 2.4)
    return clamp01((powf(clamp01(l), 1 / 2.4f) - lift) / (1 - lift));
}

extern "C" __global__ void develop(Params p)
{
    int x = blockIdx.x * blockDim.x + threadIdx.x, y = blockIdx.y * blockDim.y + threadIdx.y;
    if (x >= p.srcW || y >= p.srcH) return;
    const Tables& t = *p.tables;
    size_t at = (size_t)y * p.srcW + x;
    float3 c = make_float3(p.ipt[4 * at] / 65535.0f, p.ipt[4 * at + 1] / 65535.0f - 0.5f, p.ipt[4 * at + 2] / 65535.0f - 0.5f);

    // The curve flattens fine detail in bright areas; part of it is taken from the original instead.
    float soft = 0;
    for (int k = 1 - SOFT; k < SOFT; k++) soft += t.soft[abs(k)] * p.soft[(size_t)min(max(y + k, 0), p.srcH - 1) * p.srcW + x];
    soft /= 65535;
    float plain = toneCurve(t, c.x), detailed = toneCurve(t, soft) + c.x - soft;
    float I = fminf(fmaxf(plain + LocalContrast * (detailed - plain), t.outMin), t.outMax);

    // Eyes see darker colours as less strong: adapt the strength to the new brightness.
    float before = ((c.x - 6) * c.x + 9) * c.x, after = ((I - 6) * I + 9) * I;
    float k = fminf(c.x / I, after / fmaxf(before, 1e-6f));
    c = iptTo709(fitGamut(t, make_float3(I, c.y * k, c.z * k)));
    c = make_float3(toSignal(c.x), toSignal(c.y), toSignal(c.z));
    float Y = 0.2126f * c.x + 0.7152f * c.y + 0.0722f * c.z;
    p.ycc[4 * at] = pack(Y);
    p.ycc[4 * at + 1] = pack((c.z - Y) / 1.8556f + 0.5f);
    p.ycc[4 * at + 2] = pack((c.x - Y) / 1.5748f + 0.5f);
}

// ---- output ----
__device__ float lanczos(float x)
{
    x = fabsf(x);
    if (x < 1e-4f) return 1;
    if (x >= 3) return 0;
    x *= Pi;
    return 3 * sinf(x) * sinf(x / 3) / (x * x);
}
/// Pulls an overshoot most of the way back to the values next to it; without this, letters get a bright outline.
__device__ float calm(float v, float lo, float hi) { return v + 0.7f * (fminf(fmaxf(v, lo), hi) - v); }
/// Reads the finished picture around "pos" (in source pixels). "scale" widens the filter when the result has fewer pixels.
__device__ float3 resample(const Params& p, float2 pos, float2 scale)
{
    int x0 = (int)ceilf(pos.x - 0.5f - 3 * scale.x), x1 = (int)floorf(pos.x - 0.5f + 3 * scale.x);
    int y0 = (int)ceilf(pos.y - 0.5f - 3 * scale.y), y1 = (int)floorf(pos.y - 0.5f + 3 * scale.y);
    float3 sum = make_float3(0, 0, 0), lo = make_float3(65535, 65535, 65535), hi = make_float3(0, 0, 0);
    float total = 0;
    for (int y = y0; y <= y1; y++)
    {
        const unsigned short* row = p.ycc + 4 * (size_t)min(max(y, 0), p.srcH - 1) * p.srcW;
        float dy = (y + 0.5f - pos.y) / scale.y, wy = lanczos(dy);
        for (int x = x0; x <= x1; x++)
        {
            float dx = (x + 0.5f - pos.x) / scale.x, w = wy * lanczos(dx);
            const unsigned short* v = row + 4 * min(max(x, 0), p.srcW - 1);
            sum.x += w * v[0]; sum.y += w * v[1]; sum.z += w * v[2];
            total += w;
            if (fabsf(dx) < 1 && fabsf(dy) < 1)
            {
                lo.x = fminf(lo.x, v[0]); lo.y = fminf(lo.y, v[1]); lo.z = fminf(lo.z, v[2]);
                hi.x = fmaxf(hi.x, v[0]); hi.y = fmaxf(hi.y, v[1]); hi.z = fmaxf(hi.z, v[2]);
            }
        }
    }
    return make_float3(calm(sum.x / total, lo.x, hi.x) / 65535, calm(sum.y / total, lo.y, hi.y) / 65535, calm(sum.z / total, lo.z, hi.z) / 65535);
}

/// Stores one value with a fixed dither pattern, which hides the steps in dark skies and costs next to no bitrate.
__device__ void store(const Params& p, int row, int index, float code8, int px, int py)
{
    float a = 0.06711056f * px + 0.00583715f * py, noise = 52.9829189f * (a - floorf(a));
    noise -= floorf(noise);
    unsigned char* line = p.dst + (size_t)row * p.dstPitch;
    if (p.dstBytes == 2) ((unsigned short*)line)[index] = (unsigned short)((int)fminf(fmaxf(code8 * 4 + noise, 0), 1023) << 6);
    else line[index] = (unsigned char)fminf(fmaxf(code8 + noise, 0), 255);
}

extern "C" __global__ void deliver(Params p)   // one thread per chroma sample: four luma values and one pair of chroma
{
    int cx = blockIdx.x * blockDim.x + threadIdx.x, cy = blockIdx.y * blockDim.y + threadIdx.y;
    if (cx >= p.dstW / 2 || cy >= p.dstH / 2) return;
    bool same = p.dstW == p.srcW && p.dstH == p.srcH;
    float2 s = make_float2((float)p.srcW / p.dstW, (float)p.srcH / p.dstH);
    for (int k = 0; k < 4; k++)
    {
        int x = 2 * cx + (k & 1), y = 2 * cy + (k >> 1);
        float Y = same ? p.ycc[4 * ((size_t)y * p.srcW + x)] / 65535.0f : clamp01(resample(p, make_float2((x + 0.5f) * s.x, (y + 0.5f) * s.y), s).x);
        store(p, y, x, 16 + 219 * Y, x, y);
    }
    float U, V;
    if (same && !p.hdr && !p.fullRange)   // already in the wanted form
    {
        U = sourceValue(p, p.srcChromaRow + cy, 2 * cx) / 4; V = sourceValue(p, p.srcChromaRow + cy, 2 * cx + 1) / 4;
    }
    else
    {
        float3 c = resample(p, make_float2((2 * cx + 0.5f) * s.x, (2 * cy + 1) * s.y), make_float2(2 * s.x, 2 * s.y));
        U = 128 + 224 * (c.y - 0.5f); V = 128 + 224 * (c.z - 0.5f);
    }
    store(p, p.dstH + cy, 2 * cx, U, cx + 37, cy + 17);
    store(p, p.dstH + cy, 2 * cx + 1, V, cx + 71, cy + 53);
}
