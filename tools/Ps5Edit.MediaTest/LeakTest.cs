using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using Ps5Edit.Core.Webm;
using Ps5Edit.Media;

namespace Ps5Edit.MediaTest;

/// <summary>Opens, plays and closes the player again and again; memory, handles and threads must settle.</summary>
internal static class LeakTest
{
    /// <param name="what">window: only an empty WPF window; player: no window; gop: only the scanner; anything else: everything.</param>
    public static int Run(string path, string what)
    {
        var rows = new List<(long Memory, int Handles, int Threads, int Video)>();
        var ui = new Thread(() =>
        {
            using var file = WebmFile.Open(path);
            for (int i = 0; i < 12; i++)
            {
                if (what != "gop") PlayOnce(file, i, what);
                if (what is not ("window" or "player")) KeyframeScanner.DecodeGop(file, i);
                Pump(100);
                GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                using var me = Process.GetCurrentProcess();
                rows.Add((me.PrivateMemorySize64 >> 20, me.HandleCount, me.Threads.Count, VideoMemory()));
                Console.WriteLine($"round {i}: {rows[^1].Memory} MB private, {rows[^1].Handles} handles, {rows[^1].Threads} threads, {rows[^1].Video} MB video memory used on the card");
            }
        });
        ui.SetApartmentState(ApartmentState.STA);
        ui.Start();
        ui.Join();
        // Peaks of the middle and the last four rounds. An empty WPF window alone costs about 7 handles per round.
        var (a, b) = (rows[4..8], rows[8..]);
        long memory = b.Max(r => r.Memory) - a.Max(r => r.Memory);
        int handles = b.Max(r => r.Handles) - a.Max(r => r.Handles), threads = b.Max(r => r.Threads) - a.Max(r => r.Threads);
        bool ok = memory < 30 && handles < 50 && threads < 4;
        Console.WriteLine($"{(ok ? "PASSED" : "FAILED")}: growth over the last 4 rounds: {memory} MB, {handles} handles, {threads} threads");
        return ok ? 0 : 1;
    }

    private static void PlayOnce(WebmFile file, int gop, string what)
    {
        var view = what == "window" ? null : new VideoView { Volume = 0 };
        var window = what == "player" ? null : new Window { Width = 640, Height = 400, Content = view, ShowActivated = false };
        window?.Show();
        view?.SetSegments([new PlaySegment(file, file.Gops[gop].TimeMs, file.DurationMs, false)]);
        view?.Play();
        Pump(900);
        if (view is not null && (view.Error is not null || view.PositionMs == 0)) Console.WriteLine($"position {view.PositionMs}, error {view.Error}");
        window?.Close();
        view?.Dispose();
    }

    private static void Pump(int ms)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    /// <summary>Of the whole card, so other programs move it too.</summary>
    private static int VideoMemory()
    {
        using var p = Process.Start(new ProcessStartInfo("nvidia-smi", "--query-gpu=memory.used --format=csv,noheader,nounits") { RedirectStandardOutput = true })!;
        return int.TryParse(p.StandardOutput.ReadToEnd().Trim(), out int mb) ? mb : -1;
    }
}
