using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Ps5Edit.Core;
using Ps5Edit.Media.Native;

namespace Ps5Edit.Media;

/// <summary>
/// Plays the edited sequence. All members are cheap and may be called from the UI thread at any time; decoding, drawing and sound run on
/// their own threads. Mouse input over the picture goes to this element like for any other WPF element.
/// </summary>
public sealed unsafe class VideoView : HwndHost
{
    private const string ClassName = "Ps5EditVideo";
    private static bool _registered;
    private static readonly Dictionary<nint, VideoView> _views = [];   // UI thread only

    private readonly Player _player = new();
    private nint _hwnd;
    private bool _disposed;

    public VideoView()
    {
        _player.StateChanged += () => Dispatcher.BeginInvoke(() => { if (!_disposed) StateChanged?.Invoke(this, EventArgs.Empty); });
        _player.Start();
    }

    /// <summary>Replaces the timeline; may be called while playing. Keeps the current source position when it still exists.</summary>
    public void SetSegments(IReadOnlyList<PlaySegment> segments) => _player.SetSegments(segments);

    /// <summary>Plays from the current position; from the beginning when that is the end.</summary>
    public void Play() => _player.Play();
    public void Pause() => _player.Pause();
    public bool IsPlaying => _player.IsPlaying;

    /// <summary>
    /// Position on the all-segments timeline. After an inexact seek this is the requested time, not that of the keyframe shown,
    /// so a playhead bound to it stays under the mouse.
    /// </summary>
    public long PositionMs => _player.PositionMs;
    public long DurationMs => _player.DurationMs;

    /// <summary>
    /// exact = false shows the nearest preceding keyframe only, for scrubbing; exact = true shows the precise frame. Only the newest request counts.
    /// Playback goes on from an exact seek at once, and 250 ms after the last inexact one.
    /// </summary>
    public void Seek(long timelineMs, bool exact) => _player.Seek(timelineMs, exact);

    /// <summary>Pauses and moves by single frames; steps through cuts too.</summary>
    public void Step(int frames) => _player.Step(frames);

    public bool SkipCuts { get => _player.SkipCuts; set => _player.SkipCuts = value; }
    /// <summary>0..1</summary>
    public float Volume { get => _player.Volume; set => _player.Volume = value; }
    /// <summary>Tone-map brightness: the HDR level that is shown as SDR white. Lower is brighter.</summary>
    public float WhiteNits { get => _player.WhiteNits; set => _player.WhiteNits = value; }
    /// <summary>True while presenting real HDR10.</summary>
    public bool IsHdrOutput => _player.IsHdrOutput;
    /// <summary>Last fatal error, user-readable. Cleared by the next seek, unless there is no usable graphics card at all.</summary>
    public string? Error => _player.Error;

    /// <summary>Play, pause, end or error; raised on the UI thread.</summary>
    public event EventHandler? StateChanged;

    /// <summary>Pictures left out during playback because they came too late.</summary>
    public double DroppedFrames => _player.DroppedFrames;
    /// <summary>Speed of the decoder when it is not waiting for the screen.</summary>
    public double DecodeFps => _player.DecodeFps;

    internal Player Player => _player;

    protected override HandleRef BuildWindowCore(HandleRef parent)
    {
        nint module = Win32.GetModuleHandleW(null);
        if (!_registered)
        {
            fixed (char* name = ClassName)
            {
                var wc = new Win32.WindowClass { Size = (uint)sizeof(Win32.WindowClass), WndProc = &WindowProc, Instance = module, ClassName = name };
                Win32.RegisterClassExW(in wc);
            }
            _registered = true;
        }
        _hwnd = Win32.CreateWindowExW(0, ClassName, null, Win32.StyleChildVisible, 0, 0, 1, 1, parent.Handle, 0, module, 0);
        if (_hwnd == 0) throw new System.ComponentModel.Win32Exception();
        _views[_hwnd] = this;
        _player.AttachWindow(_hwnd);
        return new HandleRef(this, _hwnd);
    }

    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        _player.DetachWindow();
        _views.Remove(hwnd.Handle);
        Win32.DestroyWindow(hwnd.Handle);
        _hwnd = 0;
    }

    /// <summary>The child window lets the mouse through to the WPF window; this makes WPF find the element there.</summary>
    protected override HitTestResult? HitTestCore(PointHitTestParameters p) => new Rect(RenderSize).Contains(p.HitPoint) ? new PointHitTestResult(this, p.HitPoint) : null;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static nint WindowProc(nint hwnd, uint msg, nint w, nint l)
    {
        switch (msg)
        {
            case Win32.WmHitTest: return Win32.HitTransparent;
            case Win32.WmEraseBackground: return 1;   // the swap chain covers everything
            case Win32.WmSize or Win32.WmPaint:
                if (_views.TryGetValue(hwnd, out var view)) view._player.Redraw();
                break;                                // DefWindowProc validates the paint region
        }
        return Win32.DefWindowProcW(hwnd, msg, w, l);
    }

    protected override void Dispose(bool disposing)
    {
        // The window goes first (base.Dispose calls DestroyWindowCore), then the threads that drew into it.
        base.Dispose(disposing);
        if (_disposed) return;
        _disposed = true;
        if (disposing) _player.Dispose();
    }
}
