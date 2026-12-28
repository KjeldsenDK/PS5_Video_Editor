using System.Buffers;
using Ps5Edit.Encode.Native;
using Ps5Edit.Media;
using Ps5Edit.Media.Native;

namespace Ps5Edit.Encode;

/// <param name="MaxMbit">Ceiling for busy scenes; the quality setting decides the rest.</param>
/// <param name="Thorough">Smaller files at the same quality (11 % for H.265), but clearly slower.</param>
internal sealed record EncoderSettings(SdrCodec Codec, int Width, int Height, int RateNum, int RateDen, int Quality, int MaxMbit, bool Thorough = false);

/// <param name="Frame">Position in display order.</param>
internal readonly record struct EncodedPicture(long Frame, bool IsKey, int Size);

/// <summary>Encoded pictures in decoding order; the data has a 4-byte length in front of every unit, as MP4 wants it.</summary>
internal sealed class EncodedVideo : IDisposable
{
    private byte[] _data = ArrayPool<byte>.Shared.Rent(1 << 20);
    public List<EncodedPicture> Pictures { get; } = [];
    public int Length { get; private set; }
    public ReadOnlyMemory<byte> Data => _data.AsMemory(0, Length);

    public void Add(long frame, bool key, ReadOnlySpan<byte> annexB)
    {
        int before = Length;
        foreach (var unit in Units(annexB))
        {
            Reserve(unit.Length + 4);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(_data.AsSpan(Length), unit.Length);
            unit.CopyTo(_data.AsSpan(Length + 4));
            Length += unit.Length + 4;
        }
        Pictures.Add(new EncodedPicture(frame, key, Length - before));
    }

    private void Reserve(int more)
    {
        if (Length + more <= _data.Length) return;
        byte[] bigger = ArrayPool<byte>.Shared.Rent(Math.Max(_data.Length * 2, Length + more));
        _data.AsSpan(0, Length).CopyTo(bigger);
        ArrayPool<byte>.Shared.Return(_data);
        _data = bigger;
    }

    public void Dispose()
    {
        if (_data.Length > 0) ArrayPool<byte>.Shared.Return(_data);
        _data = [];
        Length = 0;
    }

    /// <summary>Splits a stream at its start codes (00 00 01, usually with another 00 in front).</summary>
    public static UnitEnumerator Units(ReadOnlySpan<byte> annexB) => new(annexB);

    public ref struct UnitEnumerator(ReadOnlySpan<byte> rest)
    {
        private static ReadOnlySpan<byte> StartCode => [0, 0, 1];
        private ReadOnlySpan<byte> _rest = rest;
        public ReadOnlySpan<byte> Current { get; private set; }
        public readonly UnitEnumerator GetEnumerator() => this;
        public bool MoveNext()
        {
            int start = _rest.IndexOf(StartCode);
            if (start < 0) return false;
            _rest = _rest[(start + 3)..];
            int end = _rest.IndexOf(StartCode);
            // A unit never ends in a zero byte, so zeros before the next start code belong to that.
            Current = (end < 0 ? _rest : _rest[..end]).TrimEnd((byte)0);
            if (end < 0) _rest = [];
            return true;
        }
    }
}

/// <summary>
/// One NVENC session with its input pictures in video memory. Used by one thread, with the CUDA context current.
/// It is used for many independent pieces of the video, one after the other: each ends with <see cref="Finish"/>.
/// </summary>
internal sealed unsafe class NvEncoder : IDisposable
{
    /// <summary>Pictures in the encoder beyond those it holds back to look ahead, so that it never runs dry. NVIDIA's own samples use 3.</summary>
    private const int InWork = 4;

    private sealed class Input { public ulong Ptr; public int Pitch; public nint Registered, Mapped; }

    private readonly EncoderSettings _s;
    private readonly bool _tenBit;
    private readonly NvEnc.Functions _api = NvEnc.Api;
    private readonly List<Input> _inputs = [];
    private readonly Queue<Input> _free = new();
    private readonly Dictionary<long, Input> _inUse = [];        // by frame number
    private readonly List<nint> _outputs = [];
    private readonly Queue<nint> _freeOutputs = new(), _pending = new();   // _pending: in the order the encoder fills them
    private int _delay;                                          // pictures that must follow before the oldest pending one may be asked for
    private bool _first = true;
    private nint _encoder;

    /// <summary>VPS (H.265 only), SPS and PPS with start codes. Equal for all sessions with the same settings.</summary>
    public byte[] ParameterSets { get; private set; } = [];

    public static int BytesPerSample(SdrCodec codec) => codec == SdrCodec.H265_10bit ? 2 : 1;
    private static int MaxBFrames(SdrCodec codec) => codec == SdrCodec.H264 ? 3 : 4;
    /// <summary>Pictures kept in video memory: the encoder looks at most 31 ahead.</summary>
    public const int MaxInputs = 31 + 1 + InWork + 1;

    public NvEncoder(EncoderSettings s)
    {
        _s = s;
        _tenBit = s.Codec == SdrCodec.H265_10bit;
        try { Open(); }
        catch { Dispose(); throw; }
    }

    private void Open()
    {
        const string start = "be started";
        var open = NvEnc.OpenSession.New(Gpu.Context);
        nint encoder;
        int status = _api.OpenSession(&open, &encoder);
        _encoder = encoder;   // has to be closed even after a failure
        NvEnc.Check(status, start);

        Guid codec = _s.Codec == SdrCodec.H264 ? NvEnc.H264 : NvEnc.Hevc;
        // Measured on GTA VI footage with the same quality value: P2 is 0.15 dB below the slower presets and 1.6 times as fast. P1 is no faster,
        // and P5 (P4 for H.264) no better than the thorough choice here.
        Guid preset = !_s.Thorough ? NvEnc.PresetP2 : _s.Codec == SdrCodec.H264 ? NvEnc.PresetP3 : NvEnc.PresetP4;
        if (_s.Width > Cap(codec, NvEnc.CapMaxWidth) || _s.Height > Cap(codec, NvEnc.CapMaxHeight))
            throw new MediaException($"The graphics card cannot encode {_s.Width}x{_s.Height} in this format. Choose another format or a smaller size.");
        if (_tenBit && Cap(codec, NvEnc.Cap10Bit) == 0) throw new MediaException("The graphics card cannot encode 10-bit H.265. Choose another format.");

        const uint highQuality = 1;
        var p = new NvEnc.PresetConfig { Version = 0xF004000C };
        p.Config.Version = NvEnc.Config.VersionValue;
        NvEnc.Check(_api.GetPresetConfig(_encoder, codec, preset, highQuality, &p), start, _encoder);
        ref var c = ref p.Config;
        int bFrames = Math.Min(MaxBFrames(_s.Codec), Cap(codec, NvEnc.CapMaxBFrames)), lookahead = Cap(codec, NvEnc.CapLookahead) != 0 ? 31 - bFrames : 0;
        c.GopLength = (uint)Math.Round(2.0 * _s.RateNum / _s.RateDen);
        c.FrameIntervalP = bFrames + 1;
        // Constant quality with a ceiling. Adaptive quantisation gives the dark, flat areas of night scenes their share of the bits.
        (c.RateControl, c.AverageBitRate, c.VbvBufferSize, c.TargetQuality) = (1 /* VBR */, 0, 0, (byte)_s.Quality);
        c.MaxBitRate = (uint)_s.MaxMbit * 1_000_000;
        c.MultiPass = 1;     // first pass at quarter size
        c.LookaheadDepth = (ushort)lookahead;
        c.RateFlags = 1u << 3 | (lookahead > 0 ? 1u << 5 : 0) | (Cap(codec, NvEnc.CapTemporalAq) != 0 ? 1u << 8 : 0) | 8u << 12;
        var bt709 = new NvEnc.Vui { HasSignalType = 1, VideoFormat = 5 /* unspecified */, HasColour = 1, Primaries = 1, Transfer = 1, Matrix = 1 };
        uint middleBFrame = bFrames > 1 && (Cap(codec, NvEnc.CapBFrameRef) & 2) != 0 ? 2u : 0;
        if (_s.Codec == SdrCodec.H264)
        {
            c.Profile = NvEnc.ProfileH264High;
            (c.H264Level, c.H264IdrPeriod, c.H264Vui, c.H264BFrameRef) = (0 /* automatic */, c.GopLength, bt709, middleBFrame);
            c.H264Flags |= 1u << 7;
        }
        else
        {
            c.Profile = _tenBit ? NvEnc.ProfileHevcMain10 : NvEnc.ProfileHevcMain;
            (c.HevcLevel, c.HevcTier, c.HevcIdrPeriod, c.HevcVui, c.HevcBFrameRef) = (0, 1 /* high */, c.GopLength, bt709, middleBFrame);
            c.HevcFlags = c.HevcFlags & ~(3u << 9 | 7u << 11) | 1u << 6 | 1u << 9 | (_tenBit ? 2u : 0) << 11;
        }
        var init = new NvEnc.InitParams
        {
            Version = NvEnc.InitParams.VersionValue, Codec = codec, Preset = preset, Tuning = highQuality, EnablePtd = 1, Config = &p.Config,
            Width = (uint)_s.Width, Height = (uint)_s.Height, MaxWidth = (uint)_s.Width, MaxHeight = (uint)_s.Height,
            AspectWidth = (uint)_s.Width, AspectHeight = (uint)_s.Height, RateNum = (uint)_s.RateNum, RateDen = (uint)_s.RateDen
        };
        NvEnc.Check(_api.Initialize(_encoder, &init), start, _encoder);

        _delay = lookahead + bFrames + 1 + InWork;
        for (int i = 0; i <= _delay; i++) AddBuffers();

        byte* buffer = stackalloc byte[1024];
        uint size;
        var seq = new NvEnc.SequenceParams { Version = 0x7001000C, BufferSize = 1024, Buffer = buffer, Size = &size };
        NvEnc.Check(_api.GetSequenceParams(_encoder, &seq), start, _encoder);
        ParameterSets = new ReadOnlySpan<byte>(buffer, (int)size).ToArray();
    }

    private int Cap(Guid codec, int query)
    {
        var p = new NvEnc.CapsParam { Version = 0x7001000C, Query = query };
        int value;
        return _api.GetCaps(_encoder, codec, &p, &value) == 0 ? value : 0;
    }

    private void AddBuffers()
    {
        const string what = "reserve memory for pictures";
        var input = new Input();
        _inputs.Add(input);
        NvCuda.Check(NvCuda.cuMemAllocPitch_v2(out input.Ptr, out nuint pitch, (nuint)(_s.Width * BytesPerSample(_s.Codec)), (nuint)(_s.Height * 3 / 2), 4), "reserve video memory");
        input.Pitch = (int)pitch;
        var reg = new NvEnc.RegisterResource
        {
            Version = 0x7004000C, ResourceType = 1 /* CUDA pointer */, Width = (uint)_s.Width, Height = (uint)_s.Height, Pitch = (uint)pitch,
            Resource = input.Ptr, Format = _tenBit ? NvEnc.FormatP010 : NvEnc.FormatNv12
        };
        NvEnc.Check(_api.Register(_encoder, &reg), what, _encoder);
        input.Registered = reg.Registered;
        var output = new NvEnc.CreateBitstream { Version = 0x7001000C };
        NvEnc.Check(_api.CreateBitstream(_encoder, &output), what, _encoder);
        _outputs.Add(output.Buffer);
        _freeOutputs.Enqueue(output.Buffer);
        _free.Enqueue(input);
    }

    /// <summary>Encodes one picture. Pictures that are finished meanwhile are added to <paramref name="result"/>.</summary>
    /// <param name="draw">Fills the picture at (pointer, pitch); the work has to be complete when it returns.</param>
    public void Encode(long frame, Action<ulong, int> draw, EncodedVideo result)
    {
        var input = _free.Dequeue();
        _inUse.Add(frame, input);
        draw(input.Ptr, input.Pitch);

        var map = new NvEnc.MapResource { Version = 0x7004000C, Registered = input.Registered };
        NvEnc.Check(_api.MapInput(_encoder, &map), "read a picture", _encoder);
        input.Mapped = map.Mapped;
        var pic = new NvEnc.PicParams
        {
            Version = NvEnc.PicParams.VersionValue, Width = (uint)_s.Width, Height = (uint)_s.Height, Pitch = (uint)input.Pitch, Flags = _first ? NvEnc.FlagForceIdr : 0,
            Timestamp = frame, Input = input.Mapped, Output = _freeOutputs.Peek(), Format = _tenBit ? NvEnc.FormatP010 : NvEnc.FormatNv12, Structure = 1
        };
        int status = _api.EncodePicture(_encoder, &pic);
        if (status != NvEnc.NeedMoreInput) NvEnc.Check(status, "encode a picture", _encoder);   // needing more only means: kept for later
        _first = false;
        _pending.Enqueue(_freeOutputs.Dequeue());
        if (_pending.Count > _delay) Collect(result);
    }

    /// <summary>Ends the current piece: everything still inside is encoded and delivered. The next picture starts a new, independent piece.</summary>
    public void Finish(EncodedVideo result)
    {
        var end = new NvEnc.PicParams { Version = NvEnc.PicParams.VersionValue, Flags = NvEnc.FlagEndOfStream };
        NvEnc.Check(_api.EncodePicture(_encoder, &end), "finish", _encoder);
        while (_pending.Count > 0) Collect(result);
        _first = true;
    }

    /// <summary>Waits for the oldest picture in the encoder and takes it out.</summary>
    private void Collect(EncodedVideo result)
    {
        nint output = _pending.Dequeue();
        var l = new NvEnc.LockBitstream { Version = 0x7002000C, Output = output };
        NvEnc.Check(_api.LockBitstream(_encoder, &l), "deliver a picture", _encoder);
        long frame = l.Timestamp;
        result.Add(frame, l.PictureType == NvEnc.PictureIdr, new ReadOnlySpan<byte>(l.Data, (int)l.Size));
        NvEnc.Check(_api.UnlockBitstream(_encoder, output), "deliver a picture", _encoder);
        _freeOutputs.Enqueue(output);
        // Pictures leave in a different order than they came in, so the input is found by its number.
        if (!_inUse.Remove(frame, out var input)) throw new MediaException("The video encoder delivered an unknown picture.");
        Unmap(input);
        _free.Enqueue(input);
    }

    private void Unmap(Input input)
    {
        if (input.Mapped != 0) _api.UnmapInput(_encoder, input.Mapped);
        input.Mapped = 0;
    }

    public void Dispose()
    {
        if (_encoder != 0)
        {
            // After a failure pictures may still be inside; the encoder has to let go of them before their memory is freed.
            if (_pending.Count > 0)
            {
                var end = new NvEnc.PicParams { Version = NvEnc.PicParams.VersionValue, Flags = NvEnc.FlagEndOfStream };
                _api.EncodePicture(_encoder, &end);
            }
            foreach (var i in _inputs) { Unmap(i); if (i.Registered != 0) _api.Unregister(_encoder, i.Registered); }
            foreach (nint o in _outputs) _api.DestroyBitstream(_encoder, o);
            _api.DestroyEncoder(_encoder);
            _encoder = 0;
        }
        foreach (var i in _inputs) if (i.Ptr != 0) NvCuda.cuMemFree_v2(i.Ptr);
        _inputs.Clear();
        _outputs.Clear();
    }
}
