using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Ps5Edit.Media.Native;

/// <summary>
/// NVDEC (nvcuvid.dll). Struct layouts follow the Video Codec SDK headers for 64-bit Windows, where <c>unsigned long</c> is 32 bits;
/// <see cref="CheckLayouts"/> verifies the sizes at start-up.
/// </summary>
internal static unsafe partial class NvCuvid
{
    private const string Dll = "nvcuvid.dll";

    public const int CodecVp8 = 9, CodecVp9 = 10, CodecAv1 = 11, Chroma420 = 1;
    public const int SurfaceNv12 = 0, SurfaceP016 = 1;
    public const uint CreatePreferCuvid = 4;
    public const uint PacketTimestamp = 2, PacketDiscontinuity = 4, PacketEndOfPicture = 8;

    [StructLayout(LayoutKind.Sequential)]
    public struct DecodeCaps // CUVIDDECODECAPS
    {
        public int CodecType, ChromaFormat;
        public uint BitDepthMinus8;
        public fixed uint Reserved1[3];
        public byte IsSupported, NumNvdecs;
        public ushort OutputFormatMask;
        public uint MaxWidth, MaxHeight, MaxMBCount;
        public ushort MinWidth, MinHeight;
        public byte IsHistogramSupported, CounterBitDepth;
        public ushort MaxHistogramBins;
        public fixed uint Reserved3[10];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ShortRect { public short Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    public struct DecodeCreateInfo // CUVIDDECODECREATEINFO
    {
        public uint Width, Height, NumDecodeSurfaces;
        public int CodecType, ChromaFormat;
        public uint CreationFlags, BitDepthMinus8, IntraDecodeOnly, MaxWidth, MaxHeight, Reserved1;
        public ShortRect DisplayArea;
        public int OutputFormat, DeinterlaceMode;
        public uint TargetWidth, TargetHeight, NumOutputSurfaces;
        public nint VidLock;
        public ShortRect TargetRect;
        public uint EnableHistogram;
        public fixed uint Reserved2[4];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct VideoFormat // CUVIDEOFORMAT
    {
        public int Codec;
        public uint FrameRateNum, FrameRateDen;
        public byte ProgressiveSequence, BitDepthLumaMinus8, BitDepthChromaMinus8, MinNumDecodeSurfaces;
        public uint CodedWidth, CodedHeight;
        public int DisplayLeft, DisplayTop, DisplayRight, DisplayBottom;
        public int ChromaFormat;
        public uint Bitrate;
        public int AspectX, AspectY;
        public byte SignalFlags, ColorPrimaries, Transfer, Matrix;
        public uint SeqHdrDataLen;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ParserParams // CUVIDPARSERPARAMS
    {
        public int CodecType;
        public uint MaxNumDecodeSurfaces, ClockRate, ErrorThreshold, MaxDisplayDelay, Flags;
        public fixed uint Reserved1[4];
        public void* UserData;
        public delegate* unmanaged[Stdcall]<void*, VideoFormat*, int> SequenceCallback;
        public delegate* unmanaged[Stdcall]<void*, PicParamsHeader*, int> DecodeCallback;
        public delegate* unmanaged[Stdcall]<void*, ParserDispInfo*, int> DisplayCallback;
        public void* GetOperatingPoint, GetSeiMsg;
        public nint Reserved2a, Reserved2b, Reserved2c, Reserved2d, Reserved2e;
        public void* ExtVideoInfo;
    }

    /// <summary>Leading fields of CUVIDPICPARAMS; the driver owns the rest, it is only passed through by pointer.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct PicParamsHeader { public int PicWidthInMbs, FrameHeightInMbs, CurrPicIdx; }

    [StructLayout(LayoutKind.Sequential)]
    public struct ParserDispInfo // CUVIDPARSERDISPINFO
    {
        public int PictureIndex, ProgressiveFrame, TopFieldFirst, RepeatFirstField;
        public long Timestamp;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SourceDataPacket // CUVIDSOURCEDATAPACKET
    {
        public uint Flags, PayloadSize;
        public byte* Payload;
        public long Timestamp;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ProcParams // CUVIDPROCPARAMS
    {
        public int ProgressiveFrame, SecondField, TopFieldFirst, UnpairedField;
        public uint ReservedFlags, ReservedZero;
        public ulong RawInputDptr;
        public uint RawInputPitch, RawInputFormat;
        public ulong RawOutputDptr;
        public uint RawOutputPitch, Reserved1;
        public nint OutputStream;
        public fixed uint Reserved[46];
        public void* HistogramDptr;
        public void* Reserved2;
    }

    [LibraryImport(Dll)] public static partial int cuvidGetDecoderCaps(ref DecodeCaps caps);
    [LibraryImport(Dll)] public static partial int cuvidCreateDecoder(out nint decoder, ref DecodeCreateInfo info);
    [LibraryImport(Dll)] public static partial int cuvidDestroyDecoder(nint decoder);
    [LibraryImport(Dll)] public static partial int cuvidDecodePicture(nint decoder, PicParamsHeader* pic);
    [LibraryImport(Dll)] public static partial int cuvidMapVideoFrame64(nint decoder, int picIdx, out ulong ptr, out uint pitch, ref ProcParams proc);
    [LibraryImport(Dll)] public static partial int cuvidUnmapVideoFrame64(nint decoder, ulong ptr);
    [LibraryImport(Dll)] public static partial int cuvidCreateVideoParser(out nint parser, ref ParserParams par);
    [LibraryImport(Dll)] public static partial int cuvidParseVideoData(nint parser, ref SourceDataPacket packet);
    [LibraryImport(Dll)] public static partial int cuvidDestroyVideoParser(nint parser);

    /// <summary>A wrong struct size would corrupt memory inside the driver, so refuse to run instead.</summary>
    public static void CheckLayouts()
    {
        Verify<DecodeCaps>(88); Verify<DecodeCreateInfo>(112); Verify<VideoFormat>(64); Verify<ParserParams>(136);
        Verify<ParserDispInfo>(24); Verify<SourceDataPacket>(24); Verify<ProcParams>(264); Verify<NvCuda.Memcpy2D>(128);

        static void Verify<T>(int size) where T : unmanaged
        {
            if (sizeof(T) != size) throw new UnreachableException($"{typeof(T).Name} is {sizeof(T)} bytes, expected {size}.");
        }
    }
}
