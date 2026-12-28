using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Ps5Edit.Media.Native;

/// <summary>
/// One shared-mode WASAPI stream (48 kHz float stereo; Windows converts when the device runs at another rate) on the default device.
/// Not thread safe. Any call may throw when the device disappears; dispose and open a new one then.
/// </summary>
internal sealed unsafe partial class Wasapi : IDisposable
{
    private const string Purpose = "open the sound device", Playing = "play sound";
    private static readonly Guid ClsidEnumerator = new("bcde0395-e52f-467c-8e3d-c4579291692e"), IidEnumerator = new("a95664d2-9614-4f35-a746-de8db63617e6"),
        IidClient = new("1cb9ad4c-dbfa-4c32-b178-c2f568a703b2"), IidRender = new("f294acfc-3146-4483-a7bf-addca7c260e2"), IidClock = new("cd63314f-3fba-4a1b-812c-ef96358728e7");

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WaveFormat { public ushort Tag, Channels; public uint Rate, BytesPerSecond; public ushort BlockAlign, Bits, Extra; }

    [LibraryImport("ole32.dll")] private static partial int CoCreateInstance(in Guid clsid, nint outer, uint context, in Guid iid, out nint obj);

    private nint _client, _render, _clock;
    private readonly ulong _frequency;

    public string DeviceId { get; }
    public int BufferFrames { get; }

    public Wasapi(AutoResetEvent bufferEvent, int sampleRate, int bufferMs)
    {
        nint device = 0;
        try
        {
            device = DefaultDevice();
            DeviceId = GetId(device);
            Guid iid = IidClient;
            nint client;
            Com.Check(((delegate* unmanaged[Stdcall]<nint, Guid*, uint, void*, nint*, int>)Com.Fn(device, 3))(device, &iid, 23 /* any context */, null, &client), Purpose);
            _client = client;
            var f = new WaveFormat { Tag = 3 /* float */, Channels = 2, Rate = (uint)sampleRate, BytesPerSecond = (uint)sampleRate * 8, BlockAlign = 8, Bits = 32 };
            const uint flags = 0x00040000 /* event driven */ | 0x80000000 /* convert format */ | 0x08000000 /* good resampler */;
            Com.Check(((delegate* unmanaged[Stdcall]<nint, int, uint, long, long, WaveFormat*, void*, int>)Com.Fn(_client, 3))(_client, 0, flags, bufferMs * 10_000L, 0, &f, null), Purpose);
            Com.Check(((delegate* unmanaged[Stdcall]<nint, nint, int>)Com.Fn(_client, 13))(_client, bufferEvent.SafeWaitHandle.DangerousGetHandle()), Purpose);
            uint frames;
            Com.Check(((delegate* unmanaged[Stdcall]<nint, uint*, int>)Com.Fn(_client, 4))(_client, &frames), Purpose);
            BufferFrames = (int)frames;
            _render = Service(IidRender);
            _clock = Service(IidClock);
            ulong frequency;
            Com.Check(((delegate* unmanaged[Stdcall]<nint, ulong*, int>)Com.Fn(_clock, 3))(_clock, &frequency), Purpose);
            _frequency = frequency;
        }
        catch { Dispose(); throw; }
        finally { Com.Release(ref device); }
    }

    private nint Service(Guid iid)
    {
        nint s;
        Com.Check(((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Com.Fn(_client, 14))(_client, &iid, &s), Purpose);
        return s;
    }

    private static nint DefaultDevice()
    {
        Com.Check(CoCreateInstance(in ClsidEnumerator, 0, 23, in IidEnumerator, out nint enumerator), Purpose);
        nint device;
        int hr = ((delegate* unmanaged[Stdcall]<nint, int, int, nint*, int>)Com.Fn(enumerator, 4))(enumerator, 0 /* output */, 1 /* multimedia */, &device);
        Com.Release(ref enumerator);
        Com.Check(hr, Purpose);
        return device;
    }

    private static string GetId(nint device)
    {
        char* id;
        Com.Check(((delegate* unmanaged[Stdcall]<nint, char**, int>)Com.Fn(device, 5))(device, &id), Purpose);
        try { return new string(id); }
        finally { Marshal.FreeCoTaskMem((nint)id); }
    }

    /// <summary>Id of the device Windows would use now, "" if there is none. The user may switch to a headset at any time.</summary>
    public static string DefaultDeviceId()
    {
        nint device = 0;
        try { device = DefaultDevice(); return GetId(device); }
        catch (MediaException) { return ""; }
        finally { Com.Release(ref device); }
    }

    public int FreeFrames()
    {
        uint padding;
        Com.Check(((delegate* unmanaged[Stdcall]<nint, uint*, int>)Com.Fn(_client, 6))(_client, &padding), Playing);
        return BufferFrames - (int)padding;
    }

    /// <summary>Room for <paramref name="frames"/> interleaved stereo frames; must be followed by <see cref="Commit"/>.</summary>
    public Span<float> GetBuffer(int frames)
    {
        float* p;
        Com.Check(((delegate* unmanaged[Stdcall]<nint, uint, float**, int>)Com.Fn(_render, 3))(_render, (uint)frames, &p), Playing);
        return new Span<float>(p, frames * 2);
    }

    public void Commit(int frames) => Com.Check(((delegate* unmanaged[Stdcall]<nint, uint, uint, int>)Com.Fn(_render, 4))(_render, (uint)frames, 0), Playing);

    public void Start() => Com.Check(((delegate* unmanaged[Stdcall]<nint, int>)Com.Fn(_client, 10))(_client), Playing);
    public void Stop() => Com.Check(((delegate* unmanaged[Stdcall]<nint, int>)Com.Fn(_client, 11))(_client), Playing);
    /// <summary>Drops buffered sound and sets the clock back to 0. Only while stopped.</summary>
    public void Reset() => Com.Check(((delegate* unmanaged[Stdcall]<nint, int>)Com.Fn(_client, 12))(_client), Playing);

    /// <summary>Milliseconds that have come out of the speakers since the last Reset, extrapolated to this instant when running.</summary>
    public double PositionMs(bool running)
    {
        ulong pos, qpc;
        Com.Check(((delegate* unmanaged[Stdcall]<nint, ulong*, ulong*, int>)Com.Fn(_clock, 4))(_clock, &pos, &qpc), Playing);
        double ms = pos * 1000.0 / _frequency;
        // qpc is in 100 ns units. The device position moves in steps of about 10 ms.
        double age = Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency - qpc / 10_000.0;
        return pos == 0 || !running ? ms : ms + Math.Clamp(age, 0, 30);
    }

    public void Dispose()
    {
        Com.Release(ref _clock);
        Com.Release(ref _render);
        Com.Release(ref _client);
    }
}
