using System.Runtime.InteropServices;
using System.Text;
using Ps5Edit.Core;
using Ps5Edit.Core.Webm;
using Ps5Edit.Media;
using Ps5Edit.Media.Native;

namespace Ps5Edit.Encode;

/// <summary>
/// Converts decoded pictures to SDR on the graphics card; the maths is in Convert.cu. Used by one thread, with the CUDA context current.
/// </summary>
internal sealed unsafe class SdrConverter : IDisposable
{
    /// <summary>How much the look "Brighter" lifts the darkest parts: 1 + this. Fades out with rising brightness.</summary>
    private const float ShadowLift = 2.5f;
    private const int TableBytes = 16 * 1024, Hues = 1024;
    /// <summary>Bytes of work memory per source pixel.</summary>
    public const int WorkBytesPerPixel = 18;

    /// <summary>Same layout as in Convert.cu.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct Params
    {
        public ulong Src, Dst, Ipt, Soft, Ycc, Tables;
        public int SrcPitch, SrcW, SrcH, SrcChromaRow, SrcBytes, DstPitch, DstW, DstH, DstBytes, Hdr, FullRange;
        public float Exposure, Lift, PeakNits;
    }

    private static readonly Lazy<byte[]> Program = new(() =>
    {
        using var s = typeof(SdrConverter).Assembly.GetManifestResourceStream("Convert.ptx") ?? throw new MediaException("Convert.ptx is missing from the program.");
        using var r = new StreamReader(s);
        return Encoding.ASCII.GetBytes(r.ReadToEnd() + "\0");
    });

    private readonly nint _module, _perceive, _soften, _develop, _deliver, _stream;
    private readonly ulong _work;
    private Params _p;

    public SdrConverter(VideoTrack video, SdrExportOptions o, int width, int height)
    {
        if (video.IsHlg) throw new MediaException("Recordings in the HLG format cannot be converted to SDR.");
        // Brightness follows the preview's slider: it scales the light of the scene, and with it the brightest light the curve has to make room for.
        double exposure = ToneMap.DefaultWhiteNits / Math.Clamp(o.WhiteNits, 20, 2000);
        _p = new Params
        {
            SrcW = video.Width, SrcH = video.Height, DstW = width, DstH = height, DstBytes = NvEncoder.BytesPerSample(o.Codec),
            Hdr = video.IsHdr ? 1 : 0, FullRange = video.IsFullRange ? 1 : 0,
            Exposure = (float)exposure, Lift = o.Look == SdrLook.Brighter ? ShadowLift : 0, PeakNits = (float)Math.Clamp(ToneMap.PeakNits * exposure, 100, 10000)
        };
        try
        {
            fixed (byte* program = Program.Value) NvCuda.Check(NvCuda.cuModuleLoadData(out _module, program), "load the colour conversion");
            NvCuda.Check(NvCuda.cuStreamCreate(out _stream, 0), "reserve memory");
            long pixels = (long)video.Width * video.Height;
            NvCuda.Check(NvCuda.cuMemAlloc_v2(out _work, (nuint)(TableBytes + pixels * WorkBytesPerPixel)), "reserve video memory");
            _p.Tables = _work;
            _p.Ipt = _work + TableBytes;
            _p.Ycc = _p.Ipt + (ulong)pixels * 8;
            _p.Soft = _p.Ycc + (ulong)pixels * 8;
            (_perceive, _soften, _develop, _deliver) = (Function("perceive"), Function("soften"), Function("develop"), Function("deliver"));
            if (video.IsHdr)
            {
                Launch(_stream, Function("prepare"), Hues + 1, 1, 64, 1);
                Wait(_stream);
            }
        }
        catch { Dispose(); throw; }
    }

    private nint Function(string name)
    {
        NvCuda.Check(NvCuda.cuModuleGetFunction(out nint f, _module, name), "load the colour conversion");
        return f;
    }

    /// <summary>Draws the picture into encoder memory. Everything is finished when this returns.</summary>
    /// <param name="stream">The decoder's own queue. In any other, the work could start before the decoder has delivered the picture.</param>
    public void Convert(nint stream, Surface s, ulong dst, int dstPitch)
    {
        if (s.Width != _p.SrcW || s.Height != _p.SrcH) throw new MediaException("The picture size changes within the recording.");
        (_p.Src, _p.SrcPitch, _p.SrcChromaRow, _p.SrcBytes, _p.Dst, _p.DstPitch) = (s.Ptr, s.Pitch, s.ChromaRow, s.BytesPerSample, dst, dstPitch);
        Launch(stream, _perceive, _p.SrcW, _p.SrcH, 32, 8);
        if (_p.Hdr != 0)
        {
            Launch(stream, _soften, _p.SrcW, _p.SrcH, 32, 8);
            Launch(stream, _develop, _p.SrcW, _p.SrcH, 32, 8);
        }
        Launch(stream, _deliver, _p.DstW / 2, _p.DstH / 2, 32, 8);
        Wait(stream);
    }

    /// <summary>Copies a finished picture, for the rare frame that has to be shown twice.</summary>
    public void Repeat(ulong src, int srcPitch, ulong dst, int dstPitch)
    {
        var c = new NvCuda.Memcpy2D
        {
            SrcMemoryType = NvCuda.MemDevice, SrcDevice = src, SrcPitch = (nuint)srcPitch, DstMemoryType = NvCuda.MemDevice, DstDevice = dst, DstPitch = (nuint)dstPitch,
            WidthInBytes = (nuint)(_p.DstW * _p.DstBytes), Height = (nuint)(_p.DstH * 3 / 2)
        };
        NvCuda.Check(NvCuda.cuMemcpy2DAsync_v2(in c, _stream), "copy a picture");
        Wait(_stream);
    }

    private void Launch(nint stream, nint function, int width, int height, int blockW, int blockH)
    {
        fixed (Params* p = &_p)
        {
            void* args = p;
            NvCuda.Check(NvCuda.cuLaunchKernel(function, (uint)((width + blockW - 1) / blockW), (uint)((height + blockH - 1) / blockH), 1, (uint)blockW, (uint)blockH, 1, 0, stream, &args, null), "convert a picture");
        }
    }

    private static void Wait(nint stream) => NvCuda.Check(NvCuda.cuStreamSynchronize(stream), "convert a picture");

    public void Dispose()
    {
        if (_stream != 0) { NvCuda.cuStreamSynchronize(_stream); NvCuda.cuStreamDestroy_v2(_stream); }
        if (_work != 0) NvCuda.cuMemFree_v2(_work);
        if (_module != 0) NvCuda.cuModuleUnload(_module);
    }
}
