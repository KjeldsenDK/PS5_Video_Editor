using System.Runtime.InteropServices;
using Ps5Edit.Media.Native;

namespace Ps5Edit.Media;

/// <summary>A sound format as Windows describes it.</summary>
/// <param name="BytesPerSecond">Encoded formats: the bit rate / 8. 0 = not stated.</param>
/// <param name="CodecData">Codec header, for decoders.</param>
internal sealed record SoundFormat(Guid Kind, int Bits = 0, int BytesPerSecond = 0, byte[]? CodecData = null)
{
    public static readonly Guid Opus = Tag(0x704F), Aac = Tag(0x1610), Pcm = Tag(1), Float = Tag(3);
    private static Guid Tag(int code) => new(code, 0, 0x10, 0x80, 0, 0, 0xAA, 0, 0x38, 0x9B, 0x71);
}

/// <summary>One of the sound decoders and encoders built into Windows, always 48 kHz stereo. One thread at a time.</summary>
internal sealed unsafe partial class AudioTransform : IDisposable
{
    public const int SampleRate = 48000, Channels = 2;

    private const int NeedMoreInput = unchecked((int)0xC00D6D72);
    private static readonly Guid IidTransform = new("bf94c121-5b05-4e6f-8000-ba598961414d"),
        MajorType = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f"), SubType = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5"),
        NumChannels = new("37e48bf5-645e-4c5b-89de-ada9e29b696a"), SamplesPerSecond = new("5faeeae7-0290-4c31-9e8a-c534f68d9dba"),
        BitsPerSample = new("f2deb57f-40fa-4764-aa33-ed4f2d1ff669"), AverageBytes = new("1aab75c8-cfef-451c-ab95-ac034b8e1731"),
        UserData = new("b6bc765f-4c3b-40a4-bd51-2535b66fe09d"), Audio = new("73647561-0000-0010-8000-00aa00389b71");

    [StructLayout(LayoutKind.Sequential)]
    private struct OutputInfo { public uint Flags, Size, Alignment; }
    [StructLayout(LayoutKind.Sequential)]
    private struct OutputBuffer { public uint StreamId; public nint Sample; public uint Status; public nint Events; }

    [LibraryImport("ole32.dll")] private static partial int CoCreateInstance(in Guid clsid, nint outer, uint context, in Guid iid, out nint obj);
    [LibraryImport("mfplat.dll")] private static partial int MFStartup(uint version, uint flags);
    [LibraryImport("mfplat.dll")] private static partial int MFShutdown();
    [LibraryImport("mfplat.dll")] private static partial int MFCreateMediaType(out nint type);
    [LibraryImport("mfplat.dll")] private static partial int MFCreateSample(out nint sample);
    [LibraryImport("mfplat.dll")] private static partial int MFCreateMemoryBuffer(uint bytes, out nint buffer);

    private readonly string _start, _run;
    private readonly bool _started;
    private nint _transform, _outSample, _outBuffer;
    private bool _outLocked;

    /// <param name="name">For error messages, such as "Opus sound decoder".</param>
    /// <param name="minOutput">Bytes the caller wants to be able to receive in one piece.</param>
    public AudioTransform(string name, Guid clsid, SoundFormat input, SoundFormat output, int minOutput)
    {
        (_start, _run) = ($"start the {name}", $"use the {name}");
        try
        {
            Com.Check(MFStartup(0x20070, 1 /* no sockets */), _start);
            _started = true;
            Com.Check(CoCreateInstance(in clsid, 0, 1 /* in process */, in IidTransform, out _transform), _start);
            SetInput(input);
            SelectOutput(output);
            Com.Check(MFCreateSample(out _outSample), _start);
            OutputInfo info;
            Com.Check(((delegate* unmanaged[Stdcall]<nint, uint, OutputInfo*, int>)Com.Fn(_transform, 7))(_transform, 0, &info), _start);
            Com.Check(MFCreateMemoryBuffer(Math.Max(info.Size, (uint)minOutput), out _outBuffer), _start);
            Com.Check(((delegate* unmanaged[Stdcall]<nint, nint, int>)Com.Fn(_outSample, 42))(_outSample, _outBuffer), _start);   // AddBuffer
        }
        catch { Dispose(); throw; }
    }

    private void SetInput(SoundFormat f)
    {
        Com.Check(MFCreateMediaType(out nint type), _start);
        try
        {
            void Set(Guid key, uint value) => Com.Check(((delegate* unmanaged[Stdcall]<nint, Guid*, uint, int>)Com.Fn(type, 21))(type, &key, value), _start);
            void SetGuid(Guid key, Guid value) => Com.Check(((delegate* unmanaged[Stdcall]<nint, Guid*, Guid*, int>)Com.Fn(type, 24))(type, &key, &value), _start);
            SetGuid(MajorType, Audio);
            SetGuid(SubType, f.Kind);
            Set(NumChannels, Channels);
            Set(SamplesPerSecond, SampleRate);
            if (f.Bits > 0) Set(BitsPerSample, (uint)f.Bits);
            Guid key = UserData;
            if (f.CodecData is { } data)
                fixed (byte* d = data) Com.Check(((delegate* unmanaged[Stdcall]<nint, Guid*, byte*, uint, int>)Com.Fn(type, 26))(type, &key, d, (uint)data.Length), _start);   // SetBlob
            Com.Check(((delegate* unmanaged[Stdcall]<nint, uint, nint, uint, int>)Com.Fn(_transform, 15))(_transform, 0, type, 0), _start);
        }
        finally { Com.Release(ref type); }
    }

    /// <summary>Picks the wanted format from those the transform offers.</summary>
    private void SelectOutput(SoundFormat f)
    {
        for (uint i = 0; ; i++)
        {
            nint offered;
            Com.Check(((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, int>)Com.Fn(_transform, 14))(_transform, 0, i, &offered), _start);   // fails past the last one
            nint type = offered;
            try
            {
                bool Is(Guid key, int value)
                {
                    uint v;
                    return ((delegate* unmanaged[Stdcall]<nint, Guid*, uint*, int>)Com.Fn(type, 7))(type, &key, &v) >= 0 && v == value;
                }
                Guid subKey = SubType, sub;
                if (((delegate* unmanaged[Stdcall]<nint, Guid*, Guid*, int>)Com.Fn(type, 10))(type, &subKey, &sub) < 0 || sub != f.Kind
                    || !Is(SamplesPerSecond, SampleRate) || !Is(NumChannels, Channels) || (f.BytesPerSecond > 0 && !Is(AverageBytes, f.BytesPerSecond))) continue;
                Com.Check(((delegate* unmanaged[Stdcall]<nint, uint, nint, uint, int>)Com.Fn(_transform, 16))(_transform, 0, type, 0), _start);
                return;
            }
            finally { Com.Release(ref type); }
        }
    }

    /// <summary>Puts data in. Afterwards call <see cref="Pull"/> until it returns false.</summary>
    /// <param name="timeMs">Only used to stamp the output; any increasing value will do.</param>
    public void Push(ReadOnlySpan<byte> data, long timeMs)
    {
        Com.Check(MFCreateSample(out nint sample), _run);
        nint buffer = 0;
        try
        {
            Com.Check(MFCreateMemoryBuffer((uint)data.Length, out buffer), _run);
            data.CopyTo(new Span<byte>(Lock(buffer, out _), data.Length));
            Unlock(buffer);
            SetLength(buffer, data.Length);
            Com.Check(((delegate* unmanaged[Stdcall]<nint, nint, int>)Com.Fn(sample, 42))(sample, buffer), _run);                                   // AddBuffer
            Com.Check(((delegate* unmanaged[Stdcall]<nint, long, int>)Com.Fn(sample, 36))(sample, timeMs * 10_000), _run);                           // SetSampleTime
            Com.Check(((delegate* unmanaged[Stdcall]<nint, uint, nint, uint, int>)Com.Fn(_transform, 24))(_transform, 0, sample, 0), _run);          // ProcessInput
        }
        finally { Com.Release(ref buffer); Com.Release(ref sample); }
    }

    /// <summary>Takes out the next piece of output, valid until the next call. False: more input is needed.</summary>
    public bool Pull(out ReadOnlySpan<byte> data)
    {
        data = default;
        if (_outLocked) { Unlock(_outBuffer); _outLocked = false; }
        SetLength(_outBuffer, 0);
        var o = new OutputBuffer { Sample = _outSample };
        uint status;
        int hr = ((delegate* unmanaged[Stdcall]<nint, uint, uint, OutputBuffer*, uint*, int>)Com.Fn(_transform, 25))(_transform, 0, 1, &o, &status);
        Com.Release(ref o.Events);
        if (hr == NeedMoreInput) return false;
        Com.Check(hr, _run);
        data = new ReadOnlySpan<byte>(Lock(_outBuffer, out int bytes), bytes);
        _outLocked = true;
        return true;
    }

    /// <summary>Announces the end of the input, so that <see cref="Pull"/> delivers what is still inside.</summary>
    public void Drain() => Message(1);

    /// <summary>Forgets everything inside.</summary>
    public void Reset() => Message(0);

    private void Message(int message) => ((delegate* unmanaged[Stdcall]<nint, int, nuint, int>)Com.Fn(_transform, 23))(_transform, message, 0);

    private void* Lock(nint buffer, out int length)
    {
        byte* p; uint max, len;
        Com.Check(((delegate* unmanaged[Stdcall]<nint, byte**, uint*, uint*, int>)Com.Fn(buffer, 3))(buffer, &p, &max, &len), _run);
        length = (int)len;
        return p;
    }
    private static void Unlock(nint buffer) => ((delegate* unmanaged[Stdcall]<nint, int>)Com.Fn(buffer, 4))(buffer);
    private static void SetLength(nint buffer, int bytes) => ((delegate* unmanaged[Stdcall]<nint, uint, int>)Com.Fn(buffer, 6))(buffer, (uint)bytes);

    public void Dispose()
    {
        if (_outLocked) { Unlock(_outBuffer); _outLocked = false; }
        Com.Release(ref _outBuffer);
        Com.Release(ref _outSample);
        Com.Release(ref _transform);
        if (_started) MFShutdown();
    }
}
