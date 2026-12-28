using System.Runtime.InteropServices;

namespace Ps5Edit.Media.Native;

/// <summary>The few Direct3D 11 and DXGI calls the renderer needs. Slot numbers are vtable positions from the Windows SDK headers.</summary>
internal static unsafe partial class D3D
{
    public const uint FormatR10G10B10A2 = 24, FormatR16G16 = 35, FormatR8G8 = 49, FormatR16 = 56, FormatR8 = 61, FormatB8G8R8A8 = 87;
    public const uint ColorSpaceSrgb = 0, ColorSpaceHdr10 = 12;
    public const uint BindConstantBuffer = 4, BindShaderResource = 8, BindRenderTarget = 32;
    public const uint UsageDefault = 0, UsageStaging = 3, CpuRead = 0x20000;
    public const uint SwapChainWaitable = 64;

    private static readonly Guid IidFactory2 = new("50c83a1c-e072-4c48-87b0-3630fa36a6d0"), IidOutput6 = new("068346e8-aaec-4b84-add7-137f513f77a1"),
        IidSwapChain3 = new("94d99bdb-f1f8-4ab0-b236-7da0170edab1"), IidTexture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");

    [StructLayout(LayoutKind.Sequential)]
    public struct TextureDesc { public uint Width, Height, MipLevels, ArraySize, Format, SampleCount, SampleQuality, Usage, BindFlags, CpuAccess, Misc; }
    [StructLayout(LayoutKind.Sequential)]
    private struct BufferDesc { public uint ByteWidth, Usage, BindFlags, CpuAccess, Misc, StructureStride; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Viewport { public float X, Y, Width, Height, MinDepth, MaxDepth; }
    [StructLayout(LayoutKind.Sequential)]
    public struct Mapped { public byte* Data; public uint RowPitch, DepthPitch; }
    [StructLayout(LayoutKind.Sequential)]
    private struct SwapChainDesc { public uint Width, Height, Format, Stereo, SampleCount, SampleQuality, Usage, BufferCount, Scaling, SwapEffect, AlphaMode, Flags; }
    [StructLayout(LayoutKind.Sequential)]
    private struct OutputDesc1
    {
        public fixed char DeviceName[32];
        public Win32.Rect Desktop;
        public int Attached, Rotation;
        public nint Monitor;
        public uint BitsPerColor, ColorSpace;
        public fixed float Primaries[8];
        public float MinLuminance, MaxLuminance, MaxFullFrameLuminance;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FrameStatistics { public uint PresentCount, PresentRefreshCount, SyncRefreshCount; public long SyncQpc, SyncGpu; }

    [LibraryImport("dxgi.dll")] private static partial int CreateDXGIFactory1(in Guid iid, out nint factory);
    [LibraryImport("d3d11.dll")]
    private static partial int D3D11CreateDevice(nint adapter, int driverType, nint software, uint flags, uint* levels, uint levelCount, uint sdkVersion,
        out nint device, out uint level, out nint context);
    [LibraryImport("d3dcompiler_47.dll", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int D3DCompile(byte* source, nuint size, string? name, nint defines, nint include, string entry, string target, uint flags1, uint flags2,
        out nint code, out nint errors);

    // ---- DXGI ----

    public static nint CreateFactory()
    {
        Com.Check(CreateDXGIFactory1(in IidFactory2, out nint f), "start DirectX");
        return f;
    }

    /// <summary>False after a display was added, removed or switched between SDR and HDR.</summary>
    public static bool IsCurrent(nint factory) => ((delegate* unmanaged[Stdcall]<nint, int>)Com.Fn(factory, 13))(factory) != 0;

    /// <summary>Adapter number <paramref name="i"/>, or 0 past the end.</summary>
    public static nint EnumAdapter(nint factory, uint i)
    {
        nint a;
        int hr = ((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Com.Fn(factory, 12))(factory, i, &a);
        return hr >= 0 ? a : 0;
    }

    /// <summary>True when Windows drives this monitor in HDR10 mode.</summary>
    public static bool IsHdrMonitor(nint factory, nint monitor)
    {
        bool hdr = false, found = false;
        for (uint i = 0; !found; i++)
        {
            nint adapter = EnumAdapter(factory, i);
            if (adapter == 0) break;
            for (uint j = 0; !found; j++)
            {
                nint output;
                if (((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Com.Fn(adapter, 7))(adapter, j, &output) < 0) break;
                nint output6 = Com.TryQuery(output, IidOutput6);
                OutputDesc1 d;
                if (output6 != 0 && ((delegate* unmanaged[Stdcall]<nint, OutputDesc1*, int>)Com.Fn(output6, 27))(output6, &d) >= 0 && d.Monitor == monitor)
                    (found, hdr) = (true, d.ColorSpace == ColorSpaceHdr10);
                Com.Release(ref output6);
                Com.Release(ref output);
            }
            Com.Release(ref adapter);
        }
        return hdr;
    }

    public static nint CreateSwapChain(nint factory, nint device, nint hwnd, uint width, uint height, uint format)
    {
        var d = new SwapChainDesc
        {
            Width = width, Height = height, Format = format, SampleCount = 1, Usage = 0x20 /* render target */, BufferCount = 3,
            SwapEffect = 4 /* flip discard */, Flags = SwapChainWaitable
        };
        nint sc;
        Com.Check(((delegate* unmanaged[Stdcall]<nint, nint, nint, SwapChainDesc*, void*, nint, nint*, int>)Com.Fn(factory, 15))(factory, device, hwnd, &d, null, 0, &sc),
            "create the video window");
        // Only we decide about full screen; without this DXGI hooks Alt+Enter.
        ((delegate* unmanaged[Stdcall]<nint, nint, uint, int>)Com.Fn(factory, 8))(factory, hwnd, 3);
        nint sc3 = Com.Query(sc, IidSwapChain3, "create the video window");
        Com.Release(ref sc);
        Com.Check(((delegate* unmanaged[Stdcall]<nint, uint, int>)Com.Fn(sc3, 31))(sc3, 1), "create the video window");   // SetMaximumFrameLatency
        return sc3;
    }

    /// <summary>Signalled when the swap chain can take the next frame. The caller closes the handle.</summary>
    public static nint WaitableObject(nint swapChain) => ((delegate* unmanaged[Stdcall]<nint, nint>)Com.Fn(swapChain, 33))(swapChain);

    public static void ResizeBuffers(nint swapChain, uint width, uint height, uint format) =>
        Com.Check(((delegate* unmanaged[Stdcall]<nint, uint, uint, uint, uint, uint, int>)Com.Fn(swapChain, 13))(swapChain, 0, width, height, format, SwapChainWaitable), "resize the video window");

    /// <summary>False when the swap chain cannot be shown in this colour space.</summary>
    public static bool TrySetColorSpace(nint swapChain, uint space)
    {
        uint support;
        return ((delegate* unmanaged[Stdcall]<nint, uint, uint*, int>)Com.Fn(swapChain, 37))(swapChain, space, &support) >= 0 && (support & 1) != 0
            && ((delegate* unmanaged[Stdcall]<nint, uint, int>)Com.Fn(swapChain, 38))(swapChain, space) >= 0;
    }

    public static nint BackBuffer(nint swapChain)
    {
        nint t;
        Guid iid = IidTexture2D;
        Com.Check(((delegate* unmanaged[Stdcall]<nint, uint, Guid*, nint*, int>)Com.Fn(swapChain, 9))(swapChain, 0, &iid, &t), "draw the video");
        return t;
    }

    public static void Present(nint swapChain, uint interval) =>
        Com.Check(((delegate* unmanaged[Stdcall]<nint, uint, uint, int>)Com.Fn(swapChain, 8))(swapChain, interval, 0), "show the video");

    public static uint PresentCount(nint swapChain)
    {
        uint n = 0;
        ((delegate* unmanaged[Stdcall]<nint, uint*, int>)Com.Fn(swapChain, 17))(swapChain, &n);
        return n;
    }

    /// <summary>When the newest frame that reached the screen did so (Stopwatch ticks), and its present count.</summary>
    public static bool TryGetDisplayTime(nint swapChain, out uint count, out long time)
    {
        FrameStatistics s;
        bool ok = ((delegate* unmanaged[Stdcall]<nint, FrameStatistics*, int>)Com.Fn(swapChain, 16))(swapChain, &s) >= 0;
        (count, time) = ok ? (s.PresentCount, s.SyncQpc) : (0, 0);
        return ok && time != 0;
    }

    // ---- Device ----

    public static (nint Device, nint Context) CreateDevice(nint adapter)
    {
        uint level = 0xB000;   // feature level 11.0
        Com.Check(D3D11CreateDevice(adapter, 0, 0, 0, &level, 1, 7, out nint dev, out _, out nint ctx), "start DirectX 11");
        return (dev, ctx);
    }

    /// <summary>Compiles one entry point; returns the byte code blob.</summary>
    private static nint Compile(ReadOnlySpan<byte> source, string entry, string target)
    {
        fixed (byte* s = source)
        {
            int hr = D3DCompile(s, (nuint)source.Length, "Shaders.hlsl", 0, 0, entry, target, 1 << 15, 0, out nint code, out nint errors);
            string log = errors != 0 ? Marshal.PtrToStringAnsi((nint)BlobData(errors)) ?? "" : "";
            Com.Release(ref errors);
            if (hr < 0) throw new MediaException($"Video shader {entry} failed to compile: {log}");
            return code;
        }
    }

    private static void* BlobData(nint blob) => ((delegate* unmanaged[Stdcall]<nint, void*>)Com.Fn(blob, 3))(blob);
    private static nuint BlobSize(nint blob) => ((delegate* unmanaged[Stdcall]<nint, nuint>)Com.Fn(blob, 4))(blob);

    public static nint CreateShader(nint device, ReadOnlySpan<byte> source, string entry, bool pixel)
    {
        nint code = Compile(source, entry, pixel ? "ps_5_0" : "vs_5_0"), shader;
        int hr = ((delegate* unmanaged[Stdcall]<nint, void*, nuint, nint, nint*, int>)Com.Fn(device, pixel ? 15 : 12))(device, BlobData(code), BlobSize(code), 0, &shader);
        Com.Release(ref code);
        Com.Check(hr, "load the video shader");
        return shader;
    }

    public static nint CreateTexture(nint device, in TextureDesc desc)
    {
        nint t;
        fixed (TextureDesc* d = &desc)
            Com.Check(((delegate* unmanaged[Stdcall]<nint, TextureDesc*, void*, nint*, int>)Com.Fn(device, 5))(device, d, null, &t), "reserve video memory");
        return t;
    }

    public static nint CreateConstantBuffer(nint device, uint bytes)
    {
        var d = new BufferDesc { ByteWidth = bytes, Usage = UsageDefault, BindFlags = BindConstantBuffer };
        nint b;
        Com.Check(((delegate* unmanaged[Stdcall]<nint, BufferDesc*, void*, nint*, int>)Com.Fn(device, 3))(device, &d, null, &b), "reserve video memory");
        return b;
    }

    public static nint CreateShaderView(nint device, nint resource) => CreateView(device, resource, 7);
    public static nint CreateTargetView(nint device, nint resource) => CreateView(device, resource, 9);
    private static nint CreateView(nint device, nint resource, int slot)
    {
        nint v;
        Com.Check(((delegate* unmanaged[Stdcall]<nint, nint, void*, nint*, int>)Com.Fn(device, slot))(device, resource, null, &v), "reserve video memory");
        return v;
    }

    // ---- Immediate context ----

    public static void Update<T>(nint ctx, nint buffer, T data) where T : unmanaged =>
        ((delegate* unmanaged[Stdcall]<nint, nint, uint, void*, void*, uint, uint, void>)Com.Fn(ctx, 48))(ctx, buffer, 0, null, &data, 0, 0);

    public static void Clear(nint ctx, nint target)
    {
        float* black = stackalloc float[4] { 0, 0, 0, 1 };
        ((delegate* unmanaged[Stdcall]<nint, nint, float*, void>)Com.Fn(ctx, 50))(ctx, target, black);
    }

    /// <summary>Draws one full-viewport triangle.</summary>
    public static void DrawPicture(nint ctx, nint target, float x, float y, float w, float h, nint vs, nint ps, nint constants, nint luma, nint chroma)
    {
        ((delegate* unmanaged[Stdcall]<nint, uint, nint*, nint, void>)Com.Fn(ctx, 33))(ctx, 1, &target, 0);
        var vp = new Viewport { X = x, Y = y, Width = w, Height = h, MaxDepth = 1 };
        ((delegate* unmanaged[Stdcall]<nint, uint, Viewport*, void>)Com.Fn(ctx, 44))(ctx, 1, &vp);
        ((delegate* unmanaged[Stdcall]<nint, uint, void>)Com.Fn(ctx, 24))(ctx, 4 /* triangle list */);
        ((delegate* unmanaged[Stdcall]<nint, nint, nint, uint, void>)Com.Fn(ctx, 11))(ctx, vs, 0, 0);
        ((delegate* unmanaged[Stdcall]<nint, nint, nint, uint, void>)Com.Fn(ctx, 9))(ctx, ps, 0, 0);
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)Com.Fn(ctx, 16))(ctx, 0, 1, &constants);
        nint* views = stackalloc nint[2] { luma, chroma };
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)Com.Fn(ctx, 8))(ctx, 0, 2, views);
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, void>)Com.Fn(ctx, 13))(ctx, 3, 0);
    }

    /// <summary>Unbinds everything and submits: required before the swap chain buffers may be resized.</summary>
    public static void ClearState(nint ctx)
    {
        ((delegate* unmanaged[Stdcall]<nint, void>)Com.Fn(ctx, 110))(ctx);
        ((delegate* unmanaged[Stdcall]<nint, void>)Com.Fn(ctx, 111))(ctx);
    }

    public static void Copy(nint ctx, nint dst, nint src) => ((delegate* unmanaged[Stdcall]<nint, nint, nint, void>)Com.Fn(ctx, 47))(ctx, dst, src);

    public static Mapped MapRead(nint ctx, nint resource)
    {
        Mapped m;
        Com.Check(((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, Mapped*, int>)Com.Fn(ctx, 14))(ctx, resource, 0, 1, 0, &m), "read back the picture");
        return m;
    }

    public static void Unmap(nint ctx, nint resource) => ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)Com.Fn(ctx, 15))(ctx, resource, 0);
}
