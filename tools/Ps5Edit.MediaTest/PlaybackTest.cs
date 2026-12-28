using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using Ps5Edit.Core.Webm;
using Ps5Edit.Media;

namespace Ps5Edit.MediaTest;

/// <summary>Drives a real <see cref="VideoView"/> in a window, unattended, and measures it. Exit code 0 = everything within its target.</summary>
internal sealed class PlaybackTest
{
    private readonly WebmFile _long, _short;
    private readonly VideoView _view = new() { Volume = 0.15f };
    private readonly Window _window;
    private readonly List<Presentation> _shown = [];
    private readonly AutoResetEvent _newPicture = new(false);
    private readonly List<(int Generation, float[] Samples)> _sound = [];
    private double _worstUiStall;
    private int _failures;

    private PlaybackTest(string longPath, string shortPath)
    {
        (_long, _short) = (WebmFile.Open(longPath), WebmFile.Open(shortPath));
        _window = new Window { Title = "MediaTest", Width = 1200, Height = 715, Content = _view, ShowActivated = false, WindowStartupLocation = WindowStartupLocation.CenterScreen };
        _view.Player.Presented += p => { lock (_shown) _shown.Add(p); _newPicture.Set(); };
        _view.Player.SoundQueued += (g, s) => { lock (_sound) _sound.Add((g, s)); };
    }

    /// <param name="other">Files of other formats to play in between, for "mixed".</param>
    public static int Run(string longPath, string shortPath, string what, string[] other)
    {
        int code = 1;
        AudioOutput.NoDevice = what == "silent";
        var ui = new Thread(() =>
        {
            var test = new PlaybackTest(longPath, shortPath);
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            app.Startup += (_, _) =>
            {
                test._window.Show();
                test.WatchUiThread();
                Task.Run(() =>
                {
                    try { test.Script(what, other); code = test._failures; }
                    catch (Exception e) { Console.WriteLine(e); code = 99; }
                    app.Dispatcher.Invoke(() => { test._window.Close(); test._view.Dispose(); app.Shutdown(); });
                });
            };
            app.Run();
            test._long.Dispose();
            test._short.Dispose();
        });
        ui.SetApartmentState(ApartmentState.STA);
        ui.Start();
        ui.Join();
        Console.WriteLine(code == 0 ? "PASSED" : $"FAILED ({code})");
        return code;
    }

    private void WatchUiThread()
    {
        long last = Stopwatch.GetTimestamp();
        var timer = new DispatcherTimer(DispatcherPriority.Send) { Interval = TimeSpan.FromMilliseconds(5) };
        timer.Tick += (_, _) => { _worstUiStall = Math.Max(_worstUiStall, Stopwatch.GetElapsedTime(last).TotalMilliseconds); last = Stopwatch.GetTimestamp(); };
        timer.Start();
    }

    private void Script(string what, string[] other)
    {
        var segments = EditedList();
        long t0 = Stopwatch.GetTimestamp();
        Ui(() => _view.SetSegments(segments));
        WaitPicture(5000);
        double first = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        Ui(() => _window.Topmost = true);
        Thread.Sleep(400);
        Screenshot($"mediatest_{what}.png");
        MouseInput();
        Ui(() => _window.Topmost = false);
        Report("first picture", first, "ms after SetSegments (includes starting CUDA, NVDEC and DirectX)", 1500);
        Console.WriteLine($"error: {_view.Error ?? "none"}, HDR output: {_view.IsHdrOutput}, duration {_view.DurationMs} ms");
        Thread.Sleep(500);
        _worstUiStall = 0;
        if (what is "all" or "seek") { Seeks(); Scrubbing(); Steps(segments); }
        if (what is "all" or "play" or "silent") PlayThrough(segments);
        if (what == "mixed") Mixed(other);
        if (what == "busy") WhileScanning(segments);
        if (what is "all" or "edit") { Editing(segments); Review(segments); Resize(); Brightness(); DeviceLoss(); }
        Report("longest UI thread stall", _worstUiStall, "ms", 100);
        Console.WriteLine($"decoder speed when unthrottled: {_view.DecodeFps:F0} fps; dropped in total: {_view.DroppedFrames}; error: {_view.Error ?? "none"}");
    }

    /// <summary>Kept stretches of about 3 s, most ending in the middle of a GOP, joined over cuts and over a change of file.</summary>
    private List<PlaySegment> EditedList()
    {
        var res = new List<PlaySegment>();
        void Add(WebmFile f, params (long From, long To)[] keep)
        {
            long at = 0;
            foreach (var (from, to) in keep)
            {
                long key = f.Gops[f.GopAt(from)].TimeMs;
                if (key > at) res.Add(new PlaySegment(f, at, key, true));
                long end = Frames(f, to, to + 100)[0];   // cuts start on a frame
                res.Add(new PlaySegment(f, key, end, false));
                at = end;
            }
            res.Add(new PlaySegment(f, at, f.DurationMs, true));
        }
        Add(_long, (0, 3000), (60_000, 63_250), (199_000, 202_333), (784_000, 787_100), (1_560_000, 1_562_900));
        Add(_short, (0, 3010), (100_000, 103_377));
        return res;
    }

    // ---- Tests ----

    /// <summary>The usual situation right after opening a file: the user plays while the detector scans it at full speed.</summary>
    private void WhileScanning(List<PlaySegment> segments)
    {
        using var stop = new CancellationTokenSource();
        int scanned = 0;
        long t0 = Stopwatch.GetTimestamp();
        var scan = Task.Run(() =>
        {
            try { while (true) KeyframeScanner.Scan(_long, 0, int.MaxValue, _ => scanned++, stop.Token); }
            catch (OperationCanceledException) { }
        });
        Thread.Sleep(500);
        PlayThrough(segments);
        Console.WriteLine($"  meanwhile {scanned / Stopwatch.GetElapsedTime(t0).TotalSeconds:F0} keyframes/s were scanned");
        Seeks(200);
        stop.Cancel();
        long t1 = Stopwatch.GetTimestamp();
        scan.Wait();
        Report("scan cancelled after", Stopwatch.GetElapsedTime(t1).TotalMilliseconds, "ms", 200);
    }

    /// <summary>HDR 4K, other resolutions, SDR and undecodable sound in one sequence.</summary>
    private void Mixed(string[] paths)
    {
        var files = paths.Select(WebmFile.Open).ToList();
        var list = new List<PlaySegment> { new(_long, 0, _long.Gops[4].TimeMs, false) };
        foreach (var f in files) { list.Add(new PlaySegment(f, f.Gops[0].TimeMs, f.Gops[5].TimeMs, false)); list.Add(new PlaySegment(_short, _short.Gops[8].TimeMs, _short.Gops[12].TimeMs, false)); }
        Ui(() => _view.SetSegments(list));
        PlayThrough(list);
        // The files go away right after they left the timeline, while the player may still be reading them.
        Jump(0, true);
        Ui(_view.Play);
        Thread.Sleep(300);
        Ui(() => _view.SetSegments([list[0]]));
        foreach (var f in files) f.Dispose();
        Thread.Sleep(500);
        Check("no error after closing removed files", _view.Error is null && _view.PositionMs > 0);
        Ui(() => _view.SetSegments([]));
        Thread.Sleep(200);
        Check("empty timeline", _view is { DurationMs: 0, PositionMs: 0, IsPlaying: false, Error: null });
    }

    private void PlayThrough(List<PlaySegment> segments)
    {
        Console.WriteLine("-- playback of the edited list");
        double dropped = _view.DroppedFrames;
        Jump(0, true);
        lock (_shown) _shown.Clear();
        var cpu = Process.GetCurrentProcess().TotalProcessorTime;
        Ui(_view.Play);
        long t0 = Stopwatch.GetTimestamp();
        Thread.Sleep(1000);
        while (_view.IsPlaying && Stopwatch.GetElapsedTime(t0).TotalSeconds < 40) Thread.Sleep(50);
        double seconds = Stopwatch.GetElapsedTime(t0).TotalSeconds;
        Console.WriteLine($"  CPU cores used: {(Process.GetCurrentProcess().TotalProcessorTime - cpu).TotalSeconds / seconds:F2}");
        List<Presentation> p;
        lock (_shown) p = [.. _shown.Where(x => !double.IsNaN(x.ClockMs))];

        // Every frame of the kept segments, in order.
        var expected = segments.Where(s => !s.Skip).SelectMany(s => Frames(s.File, s.InMs, s.OutMs).Select(t => (s.File.Path, t))).ToList();
        int missing = expected.Count - 1 - p.Count;   // the first frame was already on screen
        var gaps = p.Zip(p.Skip(1), (a, b) => (Ms: (b.Timestamp - a.Timestamp) * 1000.0 / Stopwatch.Frequency, Join: b.File != a.File || Math.Abs(b.SourceMs - a.SourceMs) > 100, B: b)).ToList();
        var steady = gaps.Skip(20).ToList();   // the first pictures catch up with the sound latency
        var joins = gaps.Where(g => g.Join).ToList();
        Console.WriteLine($"{p.Count} pictures shown of {expected.Count}, played {(p[^1].Timestamp - p[0].Timestamp) / (double)Stopwatch.Frequency:F2} s; expected {segments.Where(s => !s.Skip).Sum(s => s.OutMs - s.InMs) / 1000.0:F2} s");
        Report("dropped pictures", _view.DroppedFrames - dropped, "", 0);
        Report("not shown (including catch-up right after the start)", missing, "", 5);
        Report("joins found", joins.Count, "", segments.Count(s => !s.Skip) - 1, exact: true);
        Console.WriteLine($"  gap between pictures: median {Median(steady.Select(g => g.Ms)):F1}, 99% {Percentile(steady.Select(g => g.Ms), .99):F1}, max {steady.Max(g => g.Ms):F1} ms");
        Report("largest gap at a join", joins.Max(g => g.Ms), "ms", 40);
        foreach (var g in joins) Console.WriteLine($"  join into {Path.GetFileNameWithoutExtension(g.B.File)[^8..]} at {g.B.SourceMs} ms: gap {g.Ms:F1} ms, picture minus sound {g.B.PlayMs - g.B.ClockMs:+0.0;-0.0} ms");
        Report("largest A/V offset at a join", joins.Max(g => Math.Abs(g.B.PlayMs - g.B.ClockMs)), "ms", 25);
        Report("largest A/V offset anywhere", p.Skip(20).Max(x => Math.Abs(x.PlayMs - x.ClockMs)), "ms", 30);
        var seen = p.Select(x => (x.File, x.SourceMs)).ToHashSet();
        foreach (var (file, t) in expected.Skip(12).Where(e => !seen.Contains(e))) Console.WriteLine($"  never shown: {Path.GetFileNameWithoutExtension(file)[^8..]} at {t} ms");
        var order = p.Select(x => (x.File, x.SourceMs)).ToList();
        int at = -1; bool ordered = order.All(x => { int i = expected.IndexOf((x.File, x.SourceMs), at + 1); if (i < 0) return false; at = i; return true; });
        Check("only kept pictures, in order", ordered);
        Check("stopped by itself at the end", !_view.IsPlaying);
        SoundContent(segments, p[0].Generation);
        Ui(_view.Play);
        Thread.Sleep(600);
        Check("play at the end starts over", _view.IsPlaying && _view.PositionMs < 2000);
        Ui(_view.Pause);
    }

    /// <summary>
    /// Compares the sound sent to the speakers with an uninterrupted decode of the source, run by run: the offset is the true
    /// A/V error of the content, independent of any clock.
    /// </summary>
    private void SoundContent(List<PlaySegment> segments, int generation)
    {
        float[] all;
        lock (_sound) all = [.. _sound.Where(s => s.Generation == generation).SelectMany(s => s.Samples)];
        long total = segments.Where(s => !s.Skip).Sum(s => s.OutMs - s.InMs) * 48;
        Check($"sound is exactly as long as the picture ({all.Length / 2} of {total} samples)", all.Length / 2 == total);
        long at = 0;
        foreach (var s in segments.Where(s => !s.Skip))
        {
            int length = (int)(s.OutMs - s.InMs) * 48;
            var mine = all.AsSpan((int)at * 2, length * 2).ToArray();
            at += length;
            if (s.File.Audio is not { CodecId: "A_OPUS" }) { Check($"silence for {s.File.Audio?.CodecId ?? "no sound"}", mine.All(x => x == 0)); continue; }
            var reference = Reference(s.File, s.InMs, length);
            double power = 0;
            for (int i = 0; i < reference.Length; i++) power += reference[i] * reference[i];
            double best = double.MaxValue; int offset = 0;
            for (int o = -480; o <= 480; o++)
            {
                double e = 0;
                for (int i = 5000; i < length - 1000; i += 7) { double d = mine[i * 2] - reference[(i + o) * 2]; e += d * d; }
                if (e < best) (best, offset) = (e, o);
            }
            double level = Math.Sqrt(power / reference.Length), residual = 10 * Math.Log10(best * 7 / Math.Max(power / 2, 1e-12) + 1e-12);
            int edge = 0; while (edge < length && mine[edge * 2] == 0 && mine[edge * 2 + 1] == 0) edge++;
            int tail = 0; while (tail < length && mine[(length - 1 - tail) * 2] == 0 && mine[(length - 1 - tail) * 2 + 1] == 0) tail++;
            bool ok = Math.Abs(offset) <= 48 /* timestamps are whole ms */ && residual < -30 && edge < 100 && tail < 100;
            Check($"sound of {Path.GetFileNameWithoutExtension(s.File.Path)[^8..]} {s.InMs}-{s.OutMs}: {offset} samples off, difference {residual:F0} dB, level {level:F4}, silent {edge} samples at the start and {tail} at the end", ok);
        }
    }

    /// <summary>The source's sound from a moment on, decoded without a jump from a second earlier.</summary>
    private static float[] Reference(WebmFile f, long fromMs, int length)
    {
        var res = new float[length * 2];
        var pcm = new float[OpusDecoder.MaxFrames * 2];
        using var opus = new OpusDecoder(f.Audio!);
        bool first = true;
        for (int g = Math.Max(0, f.GopAt(fromMs) - 2); g < f.Gops.Count && f.Gops[g].TimeMs < fromMs + length / 48 + 100; g++)
        {
            using var gop = f.ReadGop(g);
            foreach (var p in gop.Packets)
            {
                if (p.IsVideo) continue;
                int n = opus.Decode(gop.Payload(p), p.TimeMs, pcm);
                long start = (long)Math.Round((p.TimeMs - fromMs) * 48 - (first ? 0 : f.Audio!.CodecDelayNs * 48e-6));
                first = false;
                for (int i = 0; i < n * 2; i++) if (start * 2 + i >= 0 && start * 2 + i < res.Length) res[start * 2 + i] = pcm[i];
            }
        }
        return res;
    }

    private void Seeks(double exactLimit = 120)
    {
        Console.WriteLine("-- random seeks while paused");
        var random = new Random(7);
        foreach (bool exact in (bool[])[false, true])
        {
            var ms = new List<double>();
            int wrong = 0;
            for (int i = 0; i < 50; i++)
            {
                long at = random.NextInt64(_view.DurationMs - 100);
                long t0 = Stopwatch.GetTimestamp();
                var p = Jump(at, exact);
                ms.Add((p.Timestamp - t0) * 1000.0 / Stopwatch.Frequency);
                var (file, source) = at < _long.DurationMs ? (_long, at) : (_short, at - _long.DurationMs);
                long want = exact ? Frames(file, 0, source + 1)[^1] : file.Gops[file.GopAt(source)].TimeMs;
                if (p.File != file.Path || p.SourceMs != want) wrong++;
                Thread.Sleep(40);   // let the read-ahead of this seek get going, as in real use
            }
            string name = exact ? "exact seek" : "keyframe seek";
            Console.WriteLine($"{name}: median {Median(ms):F1}, 90% {Percentile(ms, .9):F1}, max {ms.Max():F1} ms");
            Report(name + " median", Median(ms), "ms", exact ? exactLimit : 30);
            Report(name + " max", ms.Max(), "ms", exact ? exactLimit : 30);
            Report(name + " wrong frames", wrong, "", 0);
        }
    }

    private void Scrubbing()
    {
        Console.WriteLine("-- scrubbing: 400 requests, one every 2 ms");
        lock (_shown) _shown.Clear();
        long target = 0;
        var call = new Stopwatch();
        double worstCall = 0;
        for (int i = 0; i < 400; i++)
        {
            target = 100_000 + i * 4000;
            call.Restart();
            _view.Seek(target, false);
            worstCall = Math.Max(worstCall, call.Elapsed.TotalMilliseconds);
            long until = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 500;
            while (Stopwatch.GetTimestamp() < until) Thread.SpinWait(50);
        }
        long last = Stopwatch.GetTimestamp();
        long want = _long.Gops[_long.GopAt(target)].TimeMs;
        while (Stopwatch.GetElapsedTime(last).TotalMilliseconds < 500) { lock (_shown) if (_shown.Count > 0 && _shown[^1].SourceMs == want) break; Thread.Sleep(1); }
        double after = Stopwatch.GetElapsedTime(last).TotalMilliseconds;
        lock (_shown)
        {
            double perSecond = _shown.Count / 0.8;
            Console.WriteLine($"  {_shown.Count} pictures shown meanwhile");
            Report("pictures per second while scrubbing (at least 30), missing", Math.Max(0, 30 - perSecond), "", 0);
            Check("last request shown", _shown[^1].SourceMs == want);
        }
        Report("last request on screen after", after, "ms", 60);
        Report("slowest Seek call", worstCall, "ms", 5);
        Check("position is the requested time", _view.PositionMs == target);
    }

    private void Steps(List<PlaySegment> segments)
    {
        Console.WriteLine("-- frame steps");
        var frames = Frames(_long, 2800, 3300);
        int i = frames.FindIndex(t => t >= 2900);
        var p = Jump(frames[i], true);
        Check("on the frame", p.SourceMs == frames[i]);
        bool ok = true;
        // Crosses the edge of the first cut at 3000 ms: stepping shows every frame, cut or not.
        for (int k = 1; k <= 12; k++) { p = Do(() => _view.Step(1)); ok &= p.SourceMs == frames[i + k]; }
        Check("12 steps forward over the edge of a cut", ok);
        var ms = new List<double>();
        for (int k = 11; k >= 0; k--) { long t0 = Stopwatch.GetTimestamp(); p = Do(() => _view.Step(-1)); ms.Add((p.Timestamp - t0) * 1000.0 / Stopwatch.Frequency); ok &= p.SourceMs == frames[i + k]; }
        Check("12 steps back", ok);
        Console.WriteLine($"  step back: median {Median(ms):F0}, max {ms.Max():F0} ms");
        Ui(() => { for (int k = 0; k < 5; k++) _view.Step(1); });
        Thread.Sleep(400);
        lock (_shown) Check("5 quick steps", _shown[^1].SourceMs == frames[i + 5]);
        Ui(() => { for (int k = 0; k < 5; k++) _view.Step(-1); });
        Thread.Sleep(400);
        lock (_shown) Check("5 quick steps back", _shown[^1].SourceMs == frames[i]);
        Check("position follows", _view.PositionMs == frames[i]);
    }

    private void Editing(List<PlaySegment> segments)
    {
        Console.WriteLine("-- editing while playing");
        Jump(500, true);
        Ui(_view.Play);
        Thread.Sleep(700);
        lock (_shown) _shown.Clear();
        // A far-away cut goes away, the timeline before the playhead stays: must not be noticeable.
        var far = segments.ToList();
        int cut = far.FindLastIndex(s => s.Skip);
        far[cut] = far[cut] with { Skip = false };
        Ui(() => _view.SetSegments(far));
        Thread.Sleep(700);
        Report("largest gap around a far-away edit", Gaps().Max(), "ms", 40);
        Check("still playing", _view.IsPlaying);
        // The cut starting at 3000 ms is moved to 2500 ms while 2000 ms plays: the new plan must be followed.
        Jump(1200, true);
        Thread.Sleep(300);
        var near = segments.ToList();
        near[0] = near[0] with { OutMs = 2500 };
        near[1] = near[1] with { InMs = 2500 };
        lock (_shown) _shown.Clear();
        Ui(() => _view.SetSegments(near));
        Thread.Sleep(2500);
        lock (_shown)
        {
            Check("moved cut is skipped", !_shown.Any(x => x.SourceMs is >= 2500 and < 59_000) && _shown.Any(x => x.SourceMs > 59_000));
        }
        Console.WriteLine($"  largest gap around the nearby edit: {Gaps().Max():F1} ms");
        Ui(_view.Pause);
        // Paused on a frame whose clip moves on the timeline: the position follows the source.
        Jump(Timeline(segments, _long, 61_000), true);
        var shorter = segments.ToList();
        shorter.RemoveAt(1);
        Ui(() => _view.SetSegments(shorter));
        Thread.Sleep(300);
        Report("position after removing a clip before it", _view.PositionMs - Timeline(shorter, _long, 61_000), "ms off", 17);

        // Cutting the part the paused playhead is in: the picture stays, playing goes on behind the cut.
        var p = Jump(Timeline(shorter, _long, 61_500), true);
        var cutHere = shorter.ToList();
        int k = cutHere.FindIndex(s => s.File == _long && s.InMs <= 61_500 && s.OutMs > 61_500);
        cutHere[k] = cutHere[k] with { Skip = true };
        long before = _view.PositionMs;
        Ui(() => _view.SetSegments(cutHere));
        Thread.Sleep(300);
        lock (_shown) Check("paused picture stays when its clip is cut", _view.PositionMs == before && _shown[^1].SourceMs == p.SourceMs);
        Ui(_view.Play);
        Thread.Sleep(500);
        lock (_shown) Check("play continues behind that cut", _shown[^1].SourceMs is > 198_000 and < 200_000);
        Ui(_view.Pause);
        Ui(() => _view.SetSegments(segments));
        Thread.Sleep(200);
    }

    private void Review(List<PlaySegment> segments)
    {
        Console.WriteLine("-- scrubbing while playing");
        Jump(500, true);
        Ui(_view.Play);
        Thread.Sleep(300);
        for (int i = 0; i < 20; i++) { long to = 60_000 + i * 50; Ui(() => _view.Seek(to, false)); Thread.Sleep(15); }
        Check("holds while the mouse moves", _view.IsPlaying && _view.PositionMs == 60_950);
        Thread.Sleep(900);
        Check("goes on by itself afterwards", _view.IsPlaying && _view.PositionMs is > 61_200 and < 61_900);
        Ui(_view.Pause);

        Console.WriteLine("-- playing into and out of a cut");
        // 1.5 s before the end of the first cut (3000 .. 59960): plays to its end, on through the kept part, then skips the next cut.
        long end = segments[1].OutMs;
        Jump(Timeline(segments, _long, end - 1500), true);
        lock (_shown) _shown.Clear();
        Ui(_view.Play);
        Thread.Sleep(6500);
        Ui(_view.Pause);
        lock (_shown)
        {
            Check("the cut is played", _shown.Count(x => x.SourceMs >= end - 1500 && x.SourceMs < end) > 80);
            Check("the next cut is skipped", _shown.Any(x => x.SourceMs > 198_000) && !_shown.Any(x => x.SourceMs is > 63_300 and < 198_000));
        }
        Report("largest gap", Gaps().Max(), "ms", 40);

        Ui(() => _view.SkipCuts = false);
        Jump(2500, true);
        lock (_shown) _shown.Clear();
        Ui(_view.Play);
        Thread.Sleep(1500);
        lock (_shown) Check("SkipCuts off plays through", _shown[^1].SourceMs is > 3300 and < 4500);
        Ui(() => _view.SkipCuts = true);
        Thread.Sleep(500);
        Check("and on again jumps out of the cut", _view.PositionMs >= segments[1].OutMs - 100);
        Ui(_view.Pause);
    }

    private void Resize()
    {
        Console.WriteLine("-- resizing and minimising while playing");
        Jump(Timeline(segments: EditedList(), _long, 1_000), true);
        Ui(() => _view.SkipCuts = false);
        Ui(_view.Play);
        Thread.Sleep(300);
        double dropped = _view.DroppedFrames;
        lock (_shown) _shown.Clear();
        for (int i = 0; i < 40; i++) { Ui(() => { _window.Width = 700 + i * 20; _window.Height = 500 + i * 8; }); Thread.Sleep(20); }
        Console.WriteLine($"  40 size changes: largest gap {Gaps().Max():F1} ms, dropped {_view.DroppedFrames - dropped}");
        long before = _view.PositionMs;
        var cpu = Process.GetCurrentProcess().TotalProcessorTime;
        Ui(() => _window.WindowState = WindowState.Minimized);
        Thread.Sleep(1500);
        double load = (Process.GetCurrentProcess().TotalProcessorTime - cpu).TotalMilliseconds / 1500;
        Report("position moves on while minimised, error", Math.Abs(_view.PositionMs - before - 1500), "ms", 200);
        Report("CPU cores used while minimised", load, "", 1);
        Ui(() => { _window.WindowState = WindowState.Normal; _window.Width = 1200; _window.Height = 715; });
        Thread.Sleep(300);
        var (left, top) = (0.0, 0.0);
        Ui(() => (left, top) = (_window.Left, _window.Top));
        // Corners of the desktop: on other monitors, if there are any.
        foreach (var (x, y) in new[] { (SystemParameters.VirtualScreenLeft + 100, -500.0), (300.0, SystemParameters.VirtualScreenTop + 200), (left, top) })
        {
            var last = _view.PositionMs;
            Ui(() => (_window.Left, _window.Top) = (x, y));
            Thread.Sleep(600);
            Check($"plays on after moving to {x:F0},{y:F0} (DPI scale {Ui(() => System.Windows.Media.VisualTreeHelper.GetDpi(_view).DpiScaleX):F2})", _view.PositionMs > last + 400 && _view.Error is null);
        }
        Check("still playing", _view.IsPlaying && _view.Error is null);
        Ui(_view.Pause);
        Ui(() => _view.SkipCuts = true);
    }

    private void Brightness()
    {
        Console.WriteLine("-- live brightness");
        Jump(Timeline(EditedList(), _long, 784_500), true);
        double Shot(float nits)
        {
            Ui(() => { _window.Topmost = true; _view.WhiteNits = nits; });
            Thread.Sleep(200);
            double mean = Screenshot($"mediatest_{nits}nits.png");
            return mean;
        }
        double bright = Shot(100), normal = Shot(203), dark = Shot(400);
        Ui(() => { _view.WhiteNits = 203; _window.Topmost = false; });
        Check($"mean screen value {bright:F1} at 100 nits, {normal:F1} at 203, {dark:F1} at 400", bright > normal * 1.15 && normal > dark * 1.15);
    }

    private void DeviceLoss()
    {
        Console.WriteLine("-- simulated graphics device loss");
        var p = Jump(10_000, true);
        lock (_shown) _shown.Clear();
        _view.Player.SimulateDeviceLoss();
        Thread.Sleep(1200);
        lock (_shown) Check("same frame drawn again on a new device", _shown.Count > 0 && _shown[^1].SourceMs == p.SourceMs && _view.Error is null);
        Ui(_view.Play);
        Thread.Sleep(500);
        _view.Player.SimulateDeviceLoss();
        Thread.Sleep(1500);
        Check("playback goes on", _view.IsPlaying && _view.PositionMs > 10_500 && _view.Error is null);
        Ui(_view.Pause);
    }

    // ---- Helpers ----

    /// <summary>What Windows really shows at the place of the window (it may be covered by others). Returns the mean value, 0..255.</summary>
    private double Screenshot(string name) => Ui(() =>
    {
        var p = _view.PointToScreen(new Point(0, 0));
        var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(_view);
        return ScreenShot.Save(Path.Combine(Path.GetTempPath(), name), (int)p.X, (int)p.Y, (int)(_view.ActualWidth * dpi.DpiScaleX), (int)(_view.ActualHeight * dpi.DpiScaleY));
    });

    /// <summary>The child window must not swallow the mouse.</summary>
    private void MouseInput() => Ui(() =>
    {
        var p = _view.PointToScreen(new Point(50, 50));
        Check("mouse input over the picture reaches WPF, and the element", ScreenShot.WindowAt((int)p.X, (int)p.Y) == new System.Windows.Interop.WindowInteropHelper(_window).Handle
            && _window.InputHitTest(_view.TranslatePoint(new Point(50, 50), _window)) == _view);
    });

    private void Ui(Action a) => _window.Dispatcher.Invoke(a);
    private T Ui<T>(Func<T> f) => _window.Dispatcher.Invoke(f);

    private Presentation Jump(long ms, bool exact) => Do(() => _view.Seek(ms, exact));

    /// <summary>Runs an action on this thread and waits for the next picture it brings.</summary>
    private Presentation Do(Action a)
    {
        int count;
        lock (_shown) { count = _shown.Count; _newPicture.Reset(); }
        a();
        WaitPicture(3000, count);
        lock (_shown) return _shown[^1];
    }

    private void WaitPicture(int ms, int count = 0)
    {
        long t0 = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(t0).TotalMilliseconds < ms)
        {
            lock (_shown) if (_shown.Count > count) return;
            _newPicture.WaitOne(20);
        }
        throw new TimeoutException($"No picture within {ms} ms. Error: {_view.Error ?? "none"}");
    }

    private List<double> Gaps()
    {
        lock (_shown) return [.. _shown.Zip(_shown.Skip(1), (a, b) => (b.Timestamp - a.Timestamp) * 1000.0 / Stopwatch.Frequency).DefaultIfEmpty(9999)];
    }

    private static long Timeline(List<PlaySegment> segments, WebmFile file, long source)
    {
        long at = 0;
        foreach (var s in segments)
        {
            if (s.File == file && source >= s.InMs && source < s.OutMs) return at + source - s.InMs;
            at += s.OutMs - s.InMs;
        }
        throw new ArgumentException("not on the timeline");
    }

    /// <summary>Times of all video frames in [from, to); looks only at the GOPs that matter.</summary>
    private static List<long> Frames(WebmFile f, long from, long to)
    {
        var res = new List<long>();
        int last = f.GopAt(to - 1);
        for (int g = from == 0 && last > 20 ? last : f.GopAt(from); g <= last; g++)
        {
            using var gop = f.ReadGop(g);
            res.AddRange(gop.Packets.Where(p => p.IsVideo && p.TimeMs >= from && p.TimeMs < to).Select(p => p.TimeMs));
        }
        return res;
    }

    private static double Median(IEnumerable<double> v) => Percentile(v, .5);
    private static double Percentile(IEnumerable<double> v, double q) { var a = v.Order().ToArray(); return a[(int)(q * (a.Length - 1))]; }

    private void Report(string what, double value, string unit, double limit, bool exact = false)
    {
        bool ok = exact ? value == limit : value <= limit;
        if (!ok) _failures++;
        Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {what}: {value:0.#} {unit} ({(exact ? "expected" : "limit")} {limit})");
    }

    private void Check(string what, bool ok)
    {
        if (!ok) _failures++;
        Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {what}");
    }
}
