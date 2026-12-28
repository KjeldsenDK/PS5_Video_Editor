using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Ps5Edit.Core.Webm;
using Ps5Edit.Media;
using Ps5Edit.Media.Native;

namespace Ps5Edit.MediaTest;

/// <summary>
/// Things must fail politely. Run it with a damaged file, or with CUDA_VISIBLE_DEVICES=-1 to hide the graphics card:
/// it prints what the user would see and only fails on a crash or a hang.
/// </summary>
internal static class RobustTest
{
    public static int Run(string path)
    {
        Console.WriteLine($"GPU available: {Gpu.IsAvailable(out string reason)} {reason}");
        using var file = WebmFile.Open(path);
        try
        {
            int n = 0;
            KeyframeScanner.Scan(file, 0, int.MaxValue, _ => n++);
            Console.WriteLine($"scan: {n} of {file.Gops.Count} keyframes");
        }
        catch (MediaException e) { Console.WriteLine($"scan: {e.Message}"); }

        int code = 1;
        var ui = new Thread(() =>
        {
            var view = new VideoView { Volume = 0 };
            int events = 0;
            view.StateChanged += (_, _) => { events++; Console.WriteLine($"  state: playing {view.IsPlaying}, position {view.PositionMs}, error: {view.Error ?? "none"}"); };
            var window = new Window { Width = 640, Height = 400, Content = view, ShowActivated = false };
            window.Show();
            view.SetSegments([new PlaySegment(file, file.Gops[0].TimeMs, file.DurationMs, false)]);
            view.Play();
            Pump((int)Math.Min(file.DurationMs + 1500, 8000));
            Console.WriteLine($"after playing: position {view.PositionMs} of {view.DurationMs}, playing {view.IsPlaying}, error: {view.Error ?? "none"}, {events} state changes");
            // Life goes on after an error.
            view.Seek(file.DurationMs * 3 / 4, true);
            view.Play();
            Pump(700);
            Console.WriteLine($"after another seek: position {view.PositionMs}, playing {view.IsPlaying}, error: {view.Error ?? "none"}");
            if (reason.Length == 0) TryHdrSwapChain();
            window.Close();
            view.Dispose();
            code = 0;
        });
        ui.SetApartmentState(ApartmentState.STA);
        ui.Start();
        if (!ui.Join(30_000)) Console.WriteLine("HANGS");
        Console.WriteLine(code == 0 ? "PASSED" : "FAILED");
        return code;
    }

    /// <summary>Without an HDR monitor only the creation can be tried, not the look.</summary>
    private static void TryHdrSwapChain()
    {
        using var host = new HwndSource(new HwndSourceParameters("hdr") { Width = 320, Height = 180, WindowStyle = unchecked((int)0x80000000) });
        nint factory = D3D.CreateFactory(), adapter = D3D.EnumAdapter(factory, 0);
        var (device, context) = D3D.CreateDevice(adapter);
        nint chain = D3D.CreateSwapChain(factory, device, host.Handle, 320, 180, D3D.FormatR10G10B10A2);
        bool accepted = D3D.TrySetColorSpace(chain, D3D.ColorSpaceHdr10);
        D3D.Present(chain, 1);
        Console.WriteLine($"R10G10B10A2 swap chain: created and presented, HDR10 colour space accepted on this monitor: {accepted}, monitor in HDR mode: {D3D.IsHdrMonitor(factory, Win32.MonitorFromWindow(host.Handle, 2))}");
        Com.Release(ref chain);
        D3D.ClearState(context);
        Com.Release(ref context); Com.Release(ref device); Com.Release(ref adapter); Com.Release(ref factory);
    }

    private static void Pump(int ms)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }
}
