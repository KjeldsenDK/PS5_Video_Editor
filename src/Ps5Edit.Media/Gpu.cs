using System.Runtime.InteropServices;
using Ps5Edit.Media.Native;
using static Ps5Edit.Media.Native.NvCuda;

namespace Ps5Edit.Media;

/// <summary>The NVIDIA GPU and its process-wide CUDA context (created once, freed by the driver at process exit).</summary>
public static class Gpu
{
    private static readonly Lazy<(nint Context, int Device, string Error)> _gpu = new(Open);

    /// <summary>False, with a reason to show the user, when this PC cannot decode 4K 10-bit VP9 on an NVIDIA GPU.</summary>
    public static bool IsAvailable(out string reason)
    {
        reason = _gpu.Value.Error;
        return reason.Length == 0;
    }

    /// <summary>CUDA device ordinal, used to find the matching DirectX adapter.</summary>
    internal static int Device => _gpu.Value.Device;

    internal static nint Context => _gpu.Value.Context;

    /// <summary>Every thread that calls CUDA or NVDEC must do this first.</summary>
    internal static void MakeCurrent()
    {
        if (!IsAvailable(out string reason)) throw new MediaException(reason);
        Check(cuCtxSetCurrent(_gpu.Value.Context), "activate the GPU");
    }

    private static unsafe (nint, int, string) Open()
    {
        try
        {
            NvCuvid.CheckLayouts();
            if (cuInit(0) != 0 || cuDeviceGetCount(out int count) != 0 || count == 0)
                return (0, 0, "No NVIDIA graphics card was found. This version needs one to decode video.");
            Check(cuDeviceGet(out int device, 0), "open the graphics card");
            // Blocking waits: a spinning thread per decoder would eat CPU cores the detector needs. Fails harmlessly if already active.
            cuDevicePrimaryCtxSetFlags_v2(device, CtxBlockingSync);
            Check(cuDevicePrimaryCtxRetain(out nint context, device), "open the graphics card");
            Check(cuCtxSetCurrent(context), "activate the GPU");
            var caps = new NvCuvid.DecodeCaps { CodecType = NvCuvid.CodecVp9, ChromaFormat = NvCuvid.Chroma420, BitDepthMinus8 = 2 };
            Check(NvCuvid.cuvidGetDecoderCaps(ref caps), "query the video decoder");
            if (caps.IsSupported == 0 || caps.MaxWidth < 3840 || caps.MaxHeight < 2160)
                return (0, 0, "This NVIDIA graphics card cannot decode 4K 10-bit VP9 video (GeForce GTX 10 series or newer is needed).");
            return (context, device, "");
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return (0, 0, "The NVIDIA graphics driver is missing or too old. Install a current driver from nvidia.com.");
        }
        catch (Exception e) { return (0, 0, e.Message); }
    }
}
