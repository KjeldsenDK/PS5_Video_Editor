using System.Runtime.InteropServices;
using Ps5Edit.Media;

// nvEncodeAPI64.dll comes with the graphics driver: never load it from the application folder or PATH.
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace Ps5Edit.Encode.Native;

/// <summary>
/// NVENC (nvEncodeAPI64.dll). Only the fields in use are declared; offsets, sizes and version numbers were printed by the C compiler from
/// NVIDIA's header for API 12.0, which every driver since early 2023 accepts.
/// </summary>
internal static unsafe partial class NvEnc
{
    public const uint ApiVersion = 12;
    public const int NeedMoreInput = 17;
    public const uint FormatNv12 = 1, FormatP010 = 0x10000;
    public const uint FlagForceIdr = 2, FlagEndOfStream = 8;
    public const uint PictureIdr = 3;
    public const int CapMaxBFrames = 0, CapMaxWidth = 16, CapMaxHeight = 17, CapLookahead = 37, CapTemporalAq = 38, Cap10Bit = 39, CapBFrameRef = 43;

    public static readonly Guid
        H264 = new(0x6bc82762, 0x4e63, 0x4ca4, 0xaa, 0x85, 0x1e, 0x50, 0xf3, 0x21, 0xf6, 0xbf),
        Hevc = new(0x790cdc88, 0x4522, 0x4d7b, 0x94, 0x25, 0xbd, 0xa9, 0x97, 0x5f, 0x76, 0x03),
        ProfileH264High = new(0xe7cbc309, 0x4f7a, 0x4b89, 0xaf, 0x2a, 0xd5, 0x37, 0xc9, 0x2b, 0xe3, 0x10),
        ProfileHevcMain = new(0xb514c39a, 0xb55b, 0x40fa, 0x87, 0x8f, 0xf1, 0x25, 0x3b, 0x4d, 0xfd, 0xec),
        ProfileHevcMain10 = new(0xfa4d2b6c, 0x3a5b, 0x411a, 0x80, 0x18, 0x0a, 0x3f, 0x5e, 0x3c, 0x9b, 0xe5),
        PresetP2 = new(0xf581cfb8, 0x88d6, 0x4381, 0x93, 0xf0, 0xdf, 0x13, 0xf9, 0xc2, 0x7d, 0xab),
        PresetP3 = new(0x36850110, 0x3a07, 0x441f, 0x94, 0xd5, 0x36, 0x70, 0x63, 0x1f, 0x91, 0xf6),
        PresetP4 = new(0x90a7b826, 0xdf06, 0x4862, 0xb9, 0xd2, 0xcd, 0x6d, 0x73, 0xa0, 0x86, 0x81);

    [StructLayout(LayoutKind.Explicit, Size = 1552)]
    public struct OpenSession
    {
        [FieldOffset(0)] public uint Version; [FieldOffset(4)] public uint DeviceType; [FieldOffset(8)] public nint Device; [FieldOffset(24)] public uint ApiVersion;
        public static OpenSession New(nint cudaContext) => new() { Version = 0x7001000C, DeviceType = 1 /* CUDA */, Device = cudaContext, ApiVersion = NvEnc.ApiVersion };
    }

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    public struct CapsParam { [FieldOffset(0)] public uint Version; [FieldOffset(4)] public int Query; }

    /// <summary>Colour description written into the stream; the same for both codecs.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 112)]
    public struct Vui
    {
        [FieldOffset(8)] public uint HasSignalType; [FieldOffset(12)] public uint VideoFormat; [FieldOffset(16)] public uint FullRange;
        [FieldOffset(20)] public uint HasColour; [FieldOffset(24)] public uint Primaries; [FieldOffset(28)] public uint Transfer; [FieldOffset(32)] public uint Matrix;
    }

    /// <summary>NV_ENC_CONFIG. The codec part is a union: H264* and Hevc* share the same bytes.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 3584)]
    public struct Config
    {
        public const uint VersionValue = 0xF008000C;
        [FieldOffset(0)] public uint Version;
        [FieldOffset(4)] public Guid Profile;
        [FieldOffset(20)] public uint GopLength;
        [FieldOffset(24)] public int FrameIntervalP;
        [FieldOffset(44)] public uint RateControl;
        [FieldOffset(60)] public uint AverageBitRate;
        [FieldOffset(64)] public uint MaxBitRate;
        [FieldOffset(68)] public uint VbvBufferSize;
        /// <summary>Bit 3 spatial AQ, 5 lookahead, 8 temporal AQ, 12..15 strength of spatial AQ.</summary>
        [FieldOffset(76)] public uint RateFlags;
        [FieldOffset(128)] public byte TargetQuality;
        [FieldOffset(130)] public ushort LookaheadDepth;
        [FieldOffset(140)] public uint MultiPass;

        /// <summary>Bit 7: do not repeat SPS and PPS in the stream.</summary>
        [FieldOffset(168)] public uint H264Flags;
        [FieldOffset(172)] public uint H264Level;
        [FieldOffset(176)] public uint H264IdrPeriod;
        [FieldOffset(240)] public Vui H264Vui;
        [FieldOffset(368)] public uint H264BFrameRef;

        [FieldOffset(168)] public uint HevcLevel;
        [FieldOffset(172)] public uint HevcTier;
        /// <summary>Bit 6: do not repeat parameter sets in the stream, 9..10 chroma format, 11..13 bit depth minus 8.</summary>
        [FieldOffset(184)] public uint HevcFlags;
        [FieldOffset(188)] public uint HevcIdrPeriod;
        [FieldOffset(232)] public Vui HevcVui;
        [FieldOffset(348)] public uint HevcBFrameRef;
    }

    [StructLayout(LayoutKind.Explicit, Size = 5128)]
    public struct PresetConfig { [FieldOffset(0)] public uint Version; [FieldOffset(8)] public Config Config; }

    [StructLayout(LayoutKind.Explicit, Size = 1808)]
    public struct InitParams
    {
        public const uint VersionValue = 0xF005000C;
        [FieldOffset(0)] public uint Version;
        [FieldOffset(4)] public Guid Codec;
        [FieldOffset(20)] public Guid Preset;
        [FieldOffset(36)] public uint Width; [FieldOffset(40)] public uint Height;
        [FieldOffset(44)] public uint AspectWidth; [FieldOffset(48)] public uint AspectHeight;
        [FieldOffset(52)] public uint RateNum; [FieldOffset(56)] public uint RateDen;
        /// <summary>The encoder chooses the picture types.</summary>
        [FieldOffset(64)] public uint EnablePtd;
        [FieldOffset(88)] public Config* Config;
        [FieldOffset(96)] public uint MaxWidth; [FieldOffset(100)] public uint MaxHeight;
        [FieldOffset(136)] public uint Tuning;
    }

    [StructLayout(LayoutKind.Explicit, Size = 776)]
    public struct CreateBitstream { [FieldOffset(0)] public uint Version; [FieldOffset(16)] public nint Buffer; }

    [StructLayout(LayoutKind.Explicit, Size = 1536)]
    public struct RegisterResource
    {
        [FieldOffset(0)] public uint Version; [FieldOffset(4)] public uint ResourceType;
        [FieldOffset(8)] public uint Width; [FieldOffset(12)] public uint Height; [FieldOffset(16)] public uint Pitch;
        [FieldOffset(24)] public ulong Resource; [FieldOffset(32)] public nint Registered; [FieldOffset(40)] public uint Format;
    }

    [StructLayout(LayoutKind.Explicit, Size = 1544)]
    public struct MapResource { [FieldOffset(0)] public uint Version; [FieldOffset(16)] public nint Registered; [FieldOffset(24)] public nint Mapped; }

    [StructLayout(LayoutKind.Explicit, Size = 3360)]
    public struct PicParams
    {
        public const uint VersionValue = 0xF006000C;
        [FieldOffset(0)] public uint Version;
        [FieldOffset(4)] public uint Width; [FieldOffset(8)] public uint Height; [FieldOffset(12)] public uint Pitch;
        [FieldOffset(16)] public uint Flags;
        [FieldOffset(24)] public long Timestamp;
        [FieldOffset(40)] public nint Input; [FieldOffset(48)] public nint Output;
        [FieldOffset(64)] public uint Format;
        /// <summary>1 = progressive frame.</summary>
        [FieldOffset(68)] public uint Structure;
    }

    [StructLayout(LayoutKind.Explicit, Size = 1544)]
    public struct LockBitstream
    {
        [FieldOffset(0)] public uint Version; [FieldOffset(8)] public nint Output; [FieldOffset(36)] public uint Size;
        [FieldOffset(40)] public long Timestamp; [FieldOffset(56)] public byte* Data; [FieldOffset(64)] public uint PictureType;
    }

    [StructLayout(LayoutKind.Explicit, Size = 1544)]
    public struct SequenceParams { [FieldOffset(0)] public uint Version; [FieldOffset(4)] public uint BufferSize; [FieldOffset(16)] public byte* Buffer; [FieldOffset(24)] public uint* Size; }

    /// <summary>NV_ENCODE_API_FUNCTION_LIST.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 2552)]
    public struct Functions
    {
        [FieldOffset(0)] public uint Version;
        [FieldOffset(64)] public delegate* unmanaged[Stdcall]<nint, Guid, CapsParam*, int*, int> GetCaps;
        [FieldOffset(96)] public delegate* unmanaged[Stdcall]<nint, InitParams*, int> Initialize;
        [FieldOffset(120)] public delegate* unmanaged[Stdcall]<nint, CreateBitstream*, int> CreateBitstream;
        [FieldOffset(128)] public delegate* unmanaged[Stdcall]<nint, nint, int> DestroyBitstream;
        [FieldOffset(136)] public delegate* unmanaged[Stdcall]<nint, PicParams*, int> EncodePicture;
        [FieldOffset(144)] public delegate* unmanaged[Stdcall]<nint, LockBitstream*, int> LockBitstream;
        [FieldOffset(152)] public delegate* unmanaged[Stdcall]<nint, nint, int> UnlockBitstream;
        [FieldOffset(184)] public delegate* unmanaged[Stdcall]<nint, SequenceParams*, int> GetSequenceParams;
        [FieldOffset(208)] public delegate* unmanaged[Stdcall]<nint, MapResource*, int> MapInput;
        [FieldOffset(216)] public delegate* unmanaged[Stdcall]<nint, nint, int> UnmapInput;
        [FieldOffset(224)] public delegate* unmanaged[Stdcall]<nint, int> DestroyEncoder;
        [FieldOffset(240)] public delegate* unmanaged[Stdcall]<OpenSession*, nint*, int> OpenSession;
        [FieldOffset(248)] public delegate* unmanaged[Stdcall]<nint, RegisterResource*, int> Register;
        [FieldOffset(256)] public delegate* unmanaged[Stdcall]<nint, nint, int> Unregister;
        [FieldOffset(304)] public delegate* unmanaged[Stdcall]<nint, byte*> LastError;
        [FieldOffset(320)] public delegate* unmanaged[Stdcall]<nint, Guid, Guid, uint, PresetConfig*, int> GetPresetConfig;
    }

    [LibraryImport("nvEncodeAPI64.dll")] private static partial int NvEncodeAPICreateInstance(Functions* list);

    private static readonly Lazy<Functions> _api = new(() =>
    {
        var f = new Functions { Version = 0x7002000C };
        int status;
        try { status = NvEncodeAPICreateInstance(&f); }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { status = -1; }
        return status == 0 ? f : throw new MediaException("The video encoder (NVENC) is missing or the NVIDIA driver is too old. Install a current driver from nvidia.com.");
    });
    public static Functions Api => _api.Value;

    /// <summary>Throws a readable exception when an encoder call failed.</summary>
    public static void Check(int status, string what, nint encoder = 0)
    {
        if (status == 0) return;
        string detail = encoder != 0 ? Marshal.PtrToStringAnsi((nint)Api.LastError(encoder)) ?? "" : "";
        throw new MediaException($"The video encoder could not {what} (error {status}{(detail.Length > 0 ? ": " + detail : "")}).");
    }
}
