using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using Ps5Edit.Media.Native;
using static Ps5Edit.Media.Native.NvCuvid;

namespace Ps5Edit.Media;

/// <summary>
/// A decoded picture in GPU memory, valid only during the callback: luma rows followed by interleaved chroma rows, same pitch.
/// Two-byte samples hold the value in their upper bits (P016), so 10-bit code values are shifted left by 6.
/// </summary>
internal readonly record struct Surface(ulong Ptr, int Pitch, int Width, int Height, int BytesPerSample)
{
    /// <summary>Row of the first chroma line.</summary>
    public int ChromaRow => (Height + 1) & ~1;
    public int ChromaRows => (Height + 1) / 2;
    public int RowBytes => Width * BytesPerSample;
}

/// <summary>
/// One NVDEC session driven by the driver's own bitstream parser. Single threaded: create, use and dispose on one thread
/// with the CUDA context current. Recreates the hardware decoder itself when the resolution or bit depth changes.
/// </summary>
internal sealed unsafe class NvDecoder : IDisposable
{
    private readonly Action<NvDecoder, long, Surface> _onFrame;
    private readonly int _codec, _targetW, _targetH, _latency;
    private readonly bool _keyframesOnly;
    private readonly Queue<(int Picture, long Tag)> _pending = new();   // submitted to the hardware, not yet collected
    private GCHandle _self;
    private nint _parser, _decoder, _stream;
    private DecodeCreateInfo _info;
    private bool _discontinuity;
    private long _tag;   // of the packet being parsed
    private ExceptionDispatchInfo? _error;

    /// <summary>CUDA stream the surfaces are produced on; copies queued on it need no further synchronisation.</summary>
    public nint Stream => _stream;

    /// <summary>Return false to skip a picture (it is decoded as a reference but never copied out). Called in display order.</summary>
    public Func<long, bool>? Wanted { get; set; }

    /// <param name="targetW">Output size, scaled by the decoder hardware; 0 = original size.</param>
    /// <param name="keyframesOnly">Only independent pictures will be fed; saves video memory.</param>
    /// <param name="latency">Pictures to keep in flight, so the hardware always has the next one queued.</param>
    /// <param name="onFrame">Called from <see cref="Decode"/> and <see cref="Flush"/> with the tag given to Decode.</param>
    public NvDecoder(string codecId, int targetW, int targetH, bool keyframesOnly, int latency, Action<NvDecoder, long, Surface> onFrame)
    {
        _codec = codecId switch
        {
            "V_VP9" => CodecVp9, "V_VP8" => CodecVp8, "V_AV1" => CodecAv1,
            _ => throw new MediaException($"Video format {codecId} is not supported.")
        };
        (_targetW, _targetH, _keyframesOnly, _latency, _onFrame) = (targetW, targetH, keyframesOnly, latency, onFrame);
        NvCuda.Check(NvCuda.cuStreamCreate(out _stream, 0), "reserve memory");
        _self = GCHandle.Alloc(this);
        var p = new ParserParams
        {
            CodecType = _codec, MaxNumDecodeSurfaces = 1 /* set by the sequence callback */, ErrorThreshold = 100, MaxDisplayDelay = 0,
            UserData = (void*)GCHandle.ToIntPtr(_self), SequenceCallback = &OnSequence, DecodeCallback = &OnDecode, DisplayCallback = &OnDisplay
        };
        int r = cuvidCreateVideoParser(out _parser, ref p);
        if (r != 0) Dispose();
        NvCuda.Check(r, "start the video parser");
    }

    /// <summary>Submits one packet (one shown picture). Pictures further back than the latency are delivered before this returns.</summary>
    public void Decode(ReadOnlySpan<byte> packet, long tag)
    {
        fixed (byte* data = packet)
        {
            var pkt = new SourceDataPacket
            {
                Flags = PacketTimestamp | PacketEndOfPicture | (_discontinuity ? PacketDiscontinuity : 0),
                Payload = data, PayloadSize = (uint)packet.Length, Timestamp = tag
            };
            _discontinuity = false;
            _tag = tag;
            int r = cuvidParseVideoData(_parser, ref pkt);
            Rethrow();
            NvCuda.Check(r, "decode the video");
        }
        while (_pending.Count > _latency) Collect();
    }

    /// <summary>Delivers everything still in flight.</summary>
    public void Flush() { while (_pending.Count > 0) Collect(); }

    /// <summary>Forgets everything in flight; the next packet must be a keyframe.</summary>
    public void Reset() { _pending.Clear(); _discontinuity = true; }

    private void Collect()
    {
        var (picture, tag) = _pending.Dequeue();
        if (Wanted is not null && !Wanted(tag)) return;
        var proc = new ProcParams { ProgressiveFrame = 1, OutputStream = _stream };
        // Blocks until the hardware has finished this picture.
        NvCuda.Check(cuvidMapVideoFrame64(_decoder, picture, out ulong ptr, out uint pitch, ref proc), "fetch a decoded picture");
        try { _onFrame(this, tag, new Surface(ptr, (int)pitch, (int)_info.TargetWidth, (int)_info.TargetHeight, _info.OutputFormat == SurfaceP016 ? 2 : 1)); }
        finally { cuvidUnmapVideoFrame64(_decoder, ptr); }
    }

    private int CreateDecoder(in VideoFormat f)
    {
        var caps = new DecodeCaps { CodecType = f.Codec, ChromaFormat = f.ChromaFormat, BitDepthMinus8 = f.BitDepthLumaMinus8 };
        NvCuda.Check(cuvidGetDecoderCaps(ref caps), "query the video decoder");
        if (caps.IsSupported == 0 || f.CodedWidth > caps.MaxWidth || f.CodedHeight > caps.MaxHeight || f.ChromaFormat != Chroma420)
            throw new MediaException($"The graphics card cannot decode this video ({f.CodedWidth}x{f.CodedHeight}, {f.BitDepthLumaMinus8 + 8} bit).");
        int w = f.DisplayRight - f.DisplayLeft, h = f.DisplayBottom - f.DisplayTop;
        var info = new DecodeCreateInfo
        {
            Width = f.CodedWidth, Height = f.CodedHeight, MaxWidth = f.CodedWidth, MaxHeight = f.CodedHeight,
            // The parser needs its reference pictures plus those waiting in _pending.
            NumDecodeSurfaces = (uint)(f.MinNumDecodeSurfaces + _latency + 1),
            CodecType = f.Codec, ChromaFormat = f.ChromaFormat, BitDepthMinus8 = f.BitDepthLumaMinus8,
            CreationFlags = CreatePreferCuvid, IntraDecodeOnly = _keyframesOnly ? 1u : 0,
            DisplayArea = { Left = (short)f.DisplayLeft, Top = (short)f.DisplayTop, Right = (short)f.DisplayRight, Bottom = (short)f.DisplayBottom },
            // Always ask for 16-bit samples when the hardware offers it for this format, so there is one path for 8 and 10 bit.
            OutputFormat = (caps.OutputFormatMask & (1 << SurfaceP016)) != 0 ? SurfaceP016 : SurfaceNv12,
            TargetWidth = (uint)(_targetW > 0 ? _targetW : (w + 1) & ~1), TargetHeight = (uint)(_targetH > 0 ? _targetH : (h + 1) & ~1),
            NumOutputSurfaces = 2
        };
        DestroyDecoder();
        NvCuda.Check(cuvidCreateDecoder(out _decoder, ref info), "start the video decoder");
        _info = info;
        return (int)info.NumDecodeSurfaces;
    }

    private void DestroyDecoder()
    {
        if (_decoder != 0) cuvidDestroyDecoder(_decoder);
        _decoder = 0;
    }

    public void Dispose()
    {
        if (_parser != 0) cuvidDestroyVideoParser(_parser);
        _parser = 0;
        DestroyDecoder();
        if (_stream != 0) NvCuda.cuStreamDestroy_v2(_stream);
        _stream = 0;
        if (_self.IsAllocated) _self.Free();
    }

    // ---- Parser callbacks: run inside cuvidParseVideoData on the calling thread. No exception may cross into the driver. ----

    private void Rethrow()
    {
        var e = _error;
        _error = null;
        e?.Throw();
    }

    private static int Guard(void* user, Func<NvDecoder, nint, int> body, void* arg)
    {
        var self = (NvDecoder)GCHandle.FromIntPtr((nint)user).Target!;
        if (self._error is not null) return 0;
        try { return body(self, (nint)arg); }
        catch (Exception e) { self._error = ExceptionDispatchInfo.Capture(e); return 0; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int OnSequence(void* user, VideoFormat* format) => Guard(user, static (self, f) =>
    {
        self.Flush();   // pictures of the previous format live in the decoder that is about to go
        return self.CreateDecoder(*(VideoFormat*)f);
    }, format);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int OnDecode(void* user, PicParamsHeader* pic) => Guard(user, static (self, p) =>
    {
        // The parser may hand out a picture slot again while its previous content still waits to be collected.
        int slot = ((PicParamsHeader*)p)->CurrPicIdx;
        while (self._pending.Any(x => x.Picture == slot)) self.Collect();
        NvCuda.Check(cuvidDecodePicture(self._decoder, (PicParamsHeader*)p), "decode a picture");
        return 1;
    }, pic);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int OnDisplay(void* user, ParserDispInfo* info) => Guard(user, static (self, i) =>
    {
        // Every packet shows one picture, and the parser reports it before it returns. Its own time stamps are not used: they fall one picture
        // behind after a packet that also holds a hidden reference picture (never in PS5 recordings, but usual in VP9 from other programs).
        if (i != 0) self._pending.Enqueue((((ParserDispInfo*)i)->PictureIndex, self._tag));
        return 1;
    }, info);
}
