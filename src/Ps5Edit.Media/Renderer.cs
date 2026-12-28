using System.Diagnostics;
using System.Runtime.InteropServices;
using Ps5Edit.Core;
using Ps5Edit.Core.Webm;
using Ps5Edit.Media.Native;

namespace Ps5Edit.Media;

/// <summary>
/// Shows decoded pictures: copies them from CUDA into Direct3D textures and draws them letterboxed into a child window.
/// Used by one thread only, with the CUDA context current. After any exception (usually a lost device), dispose it and create a new one.
/// </summary>
internal sealed unsafe class Renderer : IDisposable
{
    /// <summary>Must match the cbuffer in Shaders.hlsl.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct Params
    {
        public float LumaW, LumaH, StepX, StepY;
        public float LumaOffset, LumaSpan, ChromaSpan, CodeScale;
        public float WhiteNits, Knee, Peak;
        public uint Mode;
        public float Dither, Phase, Unused1, Unused2;
    }

    private static readonly Lazy<byte[]> ShaderSource = new(() =>
    {
        using var s = typeof(Renderer).Assembly.GetManifestResourceStream("Shaders.hlsl")!;
        var b = new byte[s.Length];
        s.ReadExactly(b);
        return b;
    });

    private nint _factory, _outputs, _device, _context, _vs, _ps, _constants;
    private nint _stream, _luma, _chroma, _lumaView, _chromaView, _lumaCuda, _chromaCuda;
    private Surface _picture;           // geometry of the textures
    private VideoTrack? _track;         // of the picture currently in the textures
    private nint _swapChain, _target, _monitor;
    private int _width, _height;
    private uint _phase;
    private readonly long[] _presentTimes = new long[16];

    /// <summary>Signalled when the window can take another frame; 0 until the window exists.</summary>
    public nint Waitable { get; private set; }
    public bool IsHdr { get; private set; }
    public double RefreshHz { get; private set; } = 60;
    public bool HasPicture => _track is not null;
    /// <summary>Measured time from handing over a frame until the screen shows it.</summary>
    public double DisplayLatencyMs { get; private set; } = 25;
    public float WhiteNits { get; set; } = ToneMap.DefaultWhiteNits;

    public Renderer()
    {
        try
        {
            _factory = D3D.CreateFactory();
            _outputs = D3D.CreateFactory();
            nint adapter = 0;
            for (uint i = 0; adapter == 0; i++)
            {
                nint a = D3D.EnumAdapter(_factory, i);
                if (a == 0) throw new MediaException("The NVIDIA graphics card is not available to DirectX.");
                if (NvCuda.cuD3D11GetDevice(out int device, a) == 0 && device == Gpu.Device) adapter = a;
                else Com.Release(ref a);
            }
            try { (_device, _context) = D3D.CreateDevice(adapter); }
            finally { Com.Release(ref adapter); }
            _vs = D3D.CreateShader(_device, ShaderSource.Value, "VS", false);
            _ps = D3D.CreateShader(_device, ShaderSource.Value, "PS", true);
            _constants = D3D.CreateConstantBuffer(_device, (uint)sizeof(Params));
            NvCuda.Check(NvCuda.cuStreamCreate(out _stream, 0), "reserve video memory");
        }
        catch { Dispose(); throw; }
    }

    // ---- Picture ----

    /// <summary>Copies a frame into the textures; its buffer may be reused as soon as this returns.</summary>
    public void Upload(GpuFrame f)
    {
        var s = f.Surface;
        if (s.Width != _picture.Width || s.Height != _picture.Height || s.BytesPerSample != _picture.BytesPerSample) CreateTextures(s);
        nint* res = stackalloc nint[2] { _lumaCuda, _chromaCuda };
        NvCuda.Check(NvCuda.cuGraphicsMapResources(2, res, _stream), "share the picture with DirectX");
        try
        {
            CopyPlane(s, 0, s.Height, _lumaCuda);
            CopyPlane(s, s.ChromaRow, s.ChromaRows, _chromaCuda);
        }
        finally { NvCuda.cuGraphicsUnmapResources(2, res, _stream); }
        NvCuda.Check(NvCuda.cuStreamSynchronize(_stream), "copy a picture");
        _track = f.Info.File.Video;
        _phase++;
    }

    private void CopyPlane(Surface s, int firstRow, int rows, nint resource)
    {
        NvCuda.Check(NvCuda.cuGraphicsSubResourceGetMappedArray(out nint array, resource, 0, 0), "share the picture with DirectX");
        var c = new NvCuda.Memcpy2D
        {
            SrcMemoryType = NvCuda.MemDevice, SrcDevice = s.Ptr, SrcPitch = (nuint)s.Pitch, SrcY = (nuint)firstRow,
            DstMemoryType = NvCuda.MemArray, DstArray = array, WidthInBytes = (nuint)s.RowBytes, Height = (nuint)rows
        };
        NvCuda.Check(NvCuda.cuMemcpy2DAsync_v2(in c, _stream), "copy a picture");
    }

    private void CreateTextures(Surface s)
    {
        ReleaseTextures();
        bool wide = s.BytesPerSample == 2;
        var d = new D3D.TextureDesc
        {
            Width = (uint)s.Width, Height = (uint)s.Height, MipLevels = 1, ArraySize = 1, SampleCount = 1, BindFlags = D3D.BindShaderResource,
            Format = wide ? D3D.FormatR16 : D3D.FormatR8
        };
        _luma = D3D.CreateTexture(_device, d);
        _chroma = D3D.CreateTexture(_device, d with { Width = d.Width / 2, Height = (uint)s.ChromaRows, Format = wide ? D3D.FormatR16G16 : D3D.FormatR8G8 });
        _lumaView = D3D.CreateShaderView(_device, _luma);
        _chromaView = D3D.CreateShaderView(_device, _chroma);
        NvCuda.Check(NvCuda.cuGraphicsD3D11RegisterResource(out _lumaCuda, _luma, 0), "share the picture with DirectX");
        NvCuda.Check(NvCuda.cuGraphicsD3D11RegisterResource(out _chromaCuda, _chroma, 0), "share the picture with DirectX");
        _picture = s;
    }

    private void ReleaseTextures()
    {
        if (_lumaCuda != 0) NvCuda.cuGraphicsUnregisterResource(_lumaCuda);
        if (_chromaCuda != 0) NvCuda.cuGraphicsUnregisterResource(_chromaCuda);
        (_lumaCuda, _chromaCuda, _picture, _track) = (0, 0, default, null);
        Com.Release(ref _lumaView); Com.Release(ref _chromaView);
        Com.Release(ref _luma); Com.Release(ref _chroma);
    }

    private void Draw(nint target, int width, int height, bool hdr, bool dither)
    {
        D3D.Clear(_context, target);
        if (_track is not { } track) return;
        double scale = Math.Min((double)width / _picture.Width, (double)height / _picture.Height);
        int w = Math.Max(1, (int)Math.Round(_picture.Width * scale)), h = Math.Max(1, (int)Math.Round(_picture.Height * scale));
        bool pq = track.IsHdr, full = track.IsFullRange;
        D3D.Update(_context, _constants, new Params
        {
            LumaW = _picture.Width, LumaH = _picture.Height, StepX = (float)_picture.Width / w, StepY = (float)_picture.Height / h,
            // The top bits of a 16-bit sample hold the 10-bit (or 8-bit) code value.
            CodeScale = _picture.BytesPerSample == 2 ? 65535f / 64 : 255f * 4,
            LumaOffset = full ? 0 : 64, LumaSpan = full ? 1023 : 876, ChromaSpan = full ? 1023 : 896,
            WhiteNits = WhiteNits, Knee = ToneMap.Knee, Peak = MathF.Max(ToneMap.PeakNits / WhiteNits, ToneMap.Knee + 0.01f),
            Mode = (pq ? 0u : 1u) + (hdr ? 2u : 0u),
            Dither = !dither ? 0 : hdr ? 1 / 1023f : 1 / 255f, Phase = _phase % 64
        });
        D3D.DrawPicture(_context, target, (width - w) / 2, (height - h) / 2, w, h, _vs, _ps, _constants, _lumaView, _chromaView);
    }

    // ---- Window ----

    /// <summary>Follows the window's size and monitor (SDR or HDR). Returns true when the picture has to be drawn again.</summary>
    public bool UpdateWindow(nint hwnd)
    {
        if (!Win32.GetClientRect(hwnd, out var r) || r.Right <= 0 || r.Bottom <= 0) return false;
        nint monitor = Win32.MonitorFromWindow(hwnd, 2 /* nearest */);
        bool hdr = IsHdr;
        if (monitor != _monitor || !D3D.IsCurrent(_outputs))
        {
            Com.Release(ref _outputs);
            _outputs = D3D.CreateFactory();
            hdr = D3D.IsHdrMonitor(_outputs, monitor);
            RefreshHz = Win32.RefreshRate(monitor);
            _monitor = monitor;
        }
        if (_swapChain != 0 && r.Right == _width && r.Bottom == _height && hdr == IsHdr) return false;

        (_width, _height) = (r.Right, r.Bottom);
        uint Format() => hdr ? D3D.FormatR10G10B10A2 : D3D.FormatB8G8R8A8;
        Com.Release(ref _target);
        D3D.ClearState(_context);
        if (_swapChain == 0)
        {
            _swapChain = D3D.CreateSwapChain(_factory, _device, hwnd, (uint)_width, (uint)_height, Format());
            Waitable = D3D.WaitableObject(_swapChain);
        }
        else D3D.ResizeBuffers(_swapChain, (uint)_width, (uint)_height, Format());
        if (!D3D.TrySetColorSpace(_swapChain, hdr ? D3D.ColorSpaceHdr10 : D3D.ColorSpaceSrgb) && hdr)
        {
            hdr = false;   // the monitor says HDR but the swap chain refuses: tone map instead
            D3D.ResizeBuffers(_swapChain, (uint)_width, (uint)_height, Format());
        }
        IsHdr = hdr;
        nint buffer = D3D.BackBuffer(_swapChain);
        try { _target = D3D.CreateTargetView(_device, buffer); }
        finally { Com.Release(ref buffer); }
        return true;
    }

    /// <summary>Draws the current picture and hands it to Windows; it appears at the next screen refresh.</summary>
    public void Present()
    {
        if (_target == 0) return;
        Draw(_target, _width, _height, IsHdr, true);
        long now = Stopwatch.GetTimestamp();
        D3D.Present(_swapChain, 1);
        _presentTimes[D3D.PresentCount(_swapChain) % 16] = now;
        if (D3D.TryGetDisplayTime(_swapChain, out uint count, out long shown) && _presentTimes[count % 16] is var sent and > 0)
        {
            double ms = (shown - sent) * 1000.0 / Stopwatch.Frequency;
            if (ms is > 0 and < 100) DisplayLatencyMs += (ms - DisplayLatencyMs) * 0.05;
        }
    }

    /// <summary>Forgets the picture; the window turns black at the next Present.</summary>
    public void Clear() => _track = null;

    /// <summary>Lets go of the window so that it can be destroyed.</summary>
    public void ReleaseWindow()
    {
        if (_swapChain == 0) return;
        Com.Release(ref _target);
        D3D.ClearState(_context);
        Win32.CloseHandle(Waitable);
        Waitable = 0;
        Com.Release(ref _swapChain);
        D3D.ClearState(_context);   // destruction is deferred until the context is flushed
        _monitor = 0;
    }

    /// <summary>Draws the current picture into memory (BGRA32, or R10G10B10A2 for HDR10 output) instead of the window.</summary>
    public byte[] RenderToMemory(int width, int height, bool hdr, bool dither)
    {
        var d = new D3D.TextureDesc
        {
            Width = (uint)width, Height = (uint)height, MipLevels = 1, ArraySize = 1, SampleCount = 1, BindFlags = D3D.BindRenderTarget,
            Format = hdr ? D3D.FormatR10G10B10A2 : D3D.FormatB8G8R8A8
        };
        nint texture = 0, view = 0, staging = 0;
        try
        {
            texture = D3D.CreateTexture(_device, d);
            view = D3D.CreateTargetView(_device, texture);
            staging = D3D.CreateTexture(_device, d with { BindFlags = 0, Usage = D3D.UsageStaging, CpuAccess = D3D.CpuRead });
            Draw(view, width, height, hdr, dither);
            D3D.Copy(_context, staging, texture);
            var m = D3D.MapRead(_context, staging);
            var res = new byte[width * height * 4];
            for (int y = 0; y < height; y++) new ReadOnlySpan<byte>(m.Data + y * m.RowPitch, width * 4).CopyTo(res.AsSpan(y * width * 4));
            D3D.Unmap(_context, staging);
            return res;
        }
        finally { Com.Release(ref staging); Com.Release(ref view); Com.Release(ref texture); }
    }

    public void Dispose()
    {
        ReleaseTextures();
        if (_stream != 0) NvCuda.cuStreamDestroy_v2(_stream);
        _stream = 0;
        ReleaseWindow();
        Com.Release(ref _constants); Com.Release(ref _ps); Com.Release(ref _vs);
        Com.Release(ref _context); Com.Release(ref _device);
        Com.Release(ref _outputs); Com.Release(ref _factory);
    }
}
