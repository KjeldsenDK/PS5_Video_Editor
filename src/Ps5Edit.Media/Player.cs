using System.Diagnostics;
using System.IO;
using Ps5Edit.Core;
using Ps5Edit.Core.Webm;
using Ps5Edit.Media.Native;

namespace Ps5Edit.Media;

/// <summary>What was put on screen; for the test harness.</summary>
/// <param name="ClockMs">Sound position at which the picture becomes visible; compare with PlayMs. NaN when not playing.</param>
internal readonly record struct Presentation(long Timestamp, int Generation, string File, long SourceMs, double PlayMs, double ClockMs);

/// <summary>
/// The engine behind <see cref="VideoView"/>; knows nothing about WPF.
/// <para>The decode thread turns the edited sequence into a queue of pictures and a stream of sound. The render thread shows the picture that
/// belongs to the sound being heard. Public members only change state under <see cref="_lock"/> and return at once.</para>
/// <para>Every jump starts a new generation; pictures and sound of older generations are dropped wherever they turn up.</para>
/// </summary>
internal sealed class Player : IDisposable
{
    /// <summary>Decoded pictures waiting for their turn: 200 ms at 60 fps, 25 MB each in 4K.</summary>
    private const int QueueFrames = 12;
    /// <summary>GOPs (0.5 s each) read ahead from disk.</summary>
    private const int GopsAhead = 5;
    /// <summary>After scrubbing stops for this long while playing, playback goes on from there.</summary>
    private const int ResumeAfterScrubMs = 250;

    /// <param name="Review">The user moved into this skipped segment on purpose: play it.</param>
    private sealed record Request(WebmFile File, int Segment, long SourceMs, bool Exact, bool Review);

    /// <summary>One GOP of the sequence to play. PlayMs is the play time at which the run starts.</summary>
    private readonly record struct Work(Run Run, int RunIndex, int Gop, bool First, bool Last, double PlayMs);

    /// <summary>Travels with a picture through the decoder.</summary>
    private readonly record struct Tag(int Generation, Work Work, long SourceMs, double FrameMs, bool Show);

    private readonly object _lock = new();
    private readonly AutoResetEvent _wake = new(false);           // for the render thread; the decode thread waits on _lock
    private readonly ManualResetEventSlim _detached = new();
    private readonly AudioOutput _audio = new();
    private readonly Thread _decodeThread, _renderThread;

    // ---- Guarded by _lock ----
    private Timeline _timeline = Timeline.Empty;
    private bool _quit, _playing, _skipCuts = true;
    private int _generation;
    private Request? _request;                 // the newest jump, until the decode thread picks it up
    private Request? _last;                    // the jump that started the current generation
    private long _resumeAt;                    // tick count at which playback continues after scrubbing
    private readonly Queue<GpuFrame> _ready = new();
    private readonly Stack<GpuFrame> _free = new();
    private List<Run>? _runs;                  // null until the current generation has been planned
    private int _run, _gop;                    // next GOP to feed: _runs[_run], GOP _gop (-1 = the first of the run)
    private double _runPlayMs;
    private bool _allFed;
    private (PictureInfo Picture, int Generation)? _shown;
    private int _steps;                        // queued pictures still to advance by hand
    private bool _stale;                       // stepped by hand or stopped by an error: queue and sound no longer fit, Play must jump first
    private double _stepTarget;                // where the steps requested so far will end up on the timeline
    private string? _error;
    private bool _dead;                        // no usable GPU: _error stays, nothing will ever play
    private nint _hwnd;
    private bool _blank;

    // Written by one thread, read by any.
    private long _positionMs, _durationMs;
    private float _whiteNits = ToneMap.DefaultWhiteNits;
    private bool _redraw;
    private long _dropped;
    private double _decodeFps;
    private volatile bool _isHdr;

    // Decode thread only.
    private readonly GopReader _reader = new();
    private readonly SoundFeeder _sound;
    private readonly Tag[] _tags = new Tag[64];
    private long _tagCount;
    private NvDecoder? _decoder;
    private string _codec = "";
    private byte[] _keyframe = [];
    private (int Generation, WebmFile? File, int Gop) _scrubbed;   // last keyframe queued by an inexact seek
    private int _burst;                        // pictures delivered since the last time the queue was full
    private long _burstStart;

    // Render thread only.
    private bool _clockRunning;                // sound is playing and pictures follow it
    private bool _slotFree;                    // the swap chain has signalled and nothing was presented since
    private int _audioGeneration;
    private long _lastPresent;
    private bool _simulateLoss;

    /// <summary>Play, pause, end or error; raised on any thread.</summary>
    public event Action? StateChanged;
    /// <summary>For the test harness: every picture shown, and all sound of a generation in order.</summary>
    public event Action<Presentation>? Presented;
    public event Action<int, float[]>? SoundQueued;

    public Player()
    {
        _sound = new SoundFeeder((generation, samples) =>
        {
            _audio.Write(generation, samples);
            SoundQueued?.Invoke(generation, samples);
        });
        for (int i = 0; i < QueueFrames; i++) _free.Push(new GpuFrame());
        _decodeThread = new Thread(DecodeLoop) { IsBackground = true, Name = "Video decoder", Priority = ThreadPriority.AboveNormal };
        _renderThread = new Thread(RenderLoop) { IsBackground = true, Name = "Video output", Priority = ThreadPriority.Highest };
    }

    /// <summary>Call once, after subscribing to the events: the first error may come at once.</summary>
    public void Start()
    {
        _decodeThread.Start();
        _renderThread.Start();
    }

    // ======================================================================================================================
    //  Control (any thread)
    // ======================================================================================================================

    public bool IsPlaying { get { lock (_lock) return _playing; } }
    public long PositionMs => Volatile.Read(ref _positionMs);
    public long DurationMs => Volatile.Read(ref _durationMs);
    public string? Error { get { lock (_lock) return _error; } }
    public bool IsHdrOutput => _isHdr;
    public double DroppedFrames => Interlocked.Read(ref _dropped);
    public double DecodeFps => Volatile.Read(ref _decodeFps);
    public float Volume { get => _audio.Volume; set => _audio.Volume = Math.Clamp(value, 0, 1); }
    public float WhiteNits
    {
        get => Volatile.Read(ref _whiteNits);
        set { Volatile.Write(ref _whiteNits, Math.Clamp(value, 20, 2000)); Redraw(); }
    }

    public bool SkipCuts
    {
        get { lock (_lock) return _skipCuts; }
        set
        {
            lock (_lock)
            {
                if (_skipCuts == value) return;
                _skipCuts = value;
                if (CurrentSource() is { } here) Continue(here);
            }
        }
    }

    public void SetSegments(IReadOnlyList<PlaySegment> segments)
    {
        lock (_lock)
        {
            var here = CurrentSource();
            _timeline = new Timeline(segments);
            Volatile.Write(ref _durationMs, _timeline.DurationMs);
            if (_timeline.Segments.Count == 0)
            {
                NewGeneration(null);
                _shown = null;
                _blank = true;
                Volatile.Write(ref _positionMs, 0);
                SetPlaying(false);
                _wake.Set();
                return;
            }
            if (here is not { } h) { Jump(0, true, false); return; }
            int segment = _timeline.Find(h.File, h.SourceMs, h.Segment);
            if (segment < 0) { Jump(Math.Min(PositionMs, _timeline.DurationMs - 1), true, false); return; }

            foreach (var f in _ready)
                f.Info = Relocate(f.Info);
            if (_shown is { } shown) _shown = (Relocate(shown.Picture), shown.Generation);
            Volatile.Write(ref _positionMs, _timeline.ToTimeline(segment, h.SourceMs));
            // Whoever is watching a cut on purpose keeps watching it (h.Review); a cut made around the playhead just now is skipped.
            Continue(h with { Segment = segment });
        }
    }

    public void Play()
    {
        lock (_lock)
        {
            if (_playing || _dead || _timeline.Segments.Count == 0) return;
            SetPlaying(true);
            if (CurrentSource() is not { } here) return;
            long left = _timeline.Plan(here.Segment, here.SourceMs, _skipCuts, here.Review).Sum(r => r.OutMs - r.InMs);
            if (left < 35) Jump(0, true, false);   // on the last frame
            else if (!here.Exact) Jump(PositionMs, true, true);
            else if (_skipCuts && !here.Review && _timeline.Segments[here.Segment].Skip) Jump(here);   // leaves the cut made around the playhead
            else if (_stale) Jump(_steps > 0 ? (long)_stepTarget : PositionMs, true, true);
            _wake.Set();
        }
    }

    public void Pause()
    {
        lock (_lock) SetPlaying(false);
        _wake.Set();
    }

    public void Seek(long timelineMs, bool exact)
    {
        lock (_lock)
        {
            if (_timeline.Segments.Count == 0) return;
            Jump(timelineMs, exact, true);
        }
    }

    public void Step(int frames)
    {
        lock (_lock)
        {
            SetPlaying(false);
            if (_timeline.Segments.Count == 0 || frames == 0) return;
            double frameMs = _shown?.Picture.FrameMs is > 0 and double ms ? ms : 1000 / 59.94;
            bool shown = _last is { Exact: true } && _shown?.Generation == _generation;
            double from = _steps > 0 || _stepTarget >= 0 && !shown ? _stepTarget
                : shown ? _timeline.ToTimeline(_shown!.Value.Picture.Segment, _shown.Value.Picture.SourceMs) : PositionMs;
            if (frames == 1 && shown && _ready.Count > _steps)
            {
                // Usually the next picture is already decoded. Across a cut it is not the neighbour: stepping never skips.
                var next = _ready.ElementAt(_steps).Info;
                double at = _timeline.ToTimeline(next.Segment, next.SourceMs);
                if (at > from && at - from < 1.5 * frameMs)
                {
                    _steps++;
                    _stale = true;
                    _stepTarget = at;
                    _wake.Set();
                    return;
                }
            }
            double target = Math.Clamp(from + frames * frameMs, 0, _timeline.DurationMs - 1);
            // Aim at the middle of the frame: timestamps are rounded to whole ms.
            Jump((long)Math.Min(target + frameMs / 2, _timeline.DurationMs - 1), true, true);
            _stepTarget = target;
            Volatile.Write(ref _positionMs, (long)target);
        }
    }

    public void Redraw()
    {
        Volatile.Write(ref _redraw, true);
        _wake.Set();
    }

    public void AttachWindow(nint hwnd)
    {
        lock (_lock) _hwnd = hwnd;
        _wake.Set();
    }

    /// <summary>Returns when nothing draws into the window any more, so it can be destroyed.</summary>
    public void DetachWindow()
    {
        lock (_lock) { _hwnd = 0; _detached.Reset(); }
        _wake.Set();
        _detached.Wait(2000);
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_quit) return;
            _quit = true;
            _generation++;
            Monitor.PulseAll(_lock);
        }
        _wake.Set();
        _decodeThread.Join();
        _renderThread.Join();
        _audio.Dispose();
        // _wake is left to the garbage collector: a message that was still waiting when the window closed may yet set it.
        if (!Gpu.IsAvailable(out _)) return;
        Gpu.MakeCurrent();
        foreach (var f in _ready.Concat(_free)) f.Dispose();
    }

    // ---- Helpers, called with the lock held ----

    private void SetPlaying(bool playing)
    {
        if (_playing == playing) return;
        _playing = playing;
        StateChanged?.Invoke();
    }

    private void NewGeneration(Request? request)
    {
        _generation++;
        _request = _last = request;
        _runs = null;
        _allFed = _stale = false;
        _steps = 0;
        _stepTarget = -1;
        while (_ready.TryDequeue(out var f)) _free.Push(f);
        Monitor.PulseAll(_lock);
    }

    private void Jump(long timelineMs, bool exact, bool review)
    {
        timelineMs = Math.Clamp(timelineMs, 0, _timeline.DurationMs);
        var (segment, source) = _timeline.Locate(timelineMs);
        var s = _timeline.Segments[segment];
        Jump(new Request(s.File, segment, source, exact, review && s.Skip));
        Volatile.Write(ref _positionMs, timelineMs);
    }

    private void Jump(Request request)
    {
        if (!request.Exact && _last is { Exact: false })
        {
            // Scrubbing on: replace the waiting request, but let the keyframe being decoded reach the screen. Cancelling it
            // would show nothing at all while the mouse moves faster than a keyframe takes.
            _request = _last = request;
            Monitor.PulseAll(_lock);
        }
        else NewGeneration(request);
        if (!_dead) _error = null;
        _resumeAt = Environment.TickCount64 + ResumeAfterScrubMs;
        _wake.Set();
    }

    /// <summary>The moment the user is looking at, in source terms, so that it survives a change of the timeline.</summary>
    private Request? CurrentSource() =>
        _last is { Exact: true } && _shown is { } s && s.Generation == _generation
            ? new Request(s.Picture.File, s.Picture.Segment, s.Picture.SourceMs, true, _last.Review && s.Picture.Segment == _last.Segment) : _last;

    private PictureInfo Relocate(PictureInfo p) => _timeline.Find(p.File, p.SourceMs, p.Segment) is >= 0 and int s ? p with { Segment = s } : p;

    /// <summary>While paused the picture stays where it is, even if it lies in a cut now; only playing on leaves the cut.</summary>
    private List<Run> Plan(Request r, long from) => _timeline.Plan(r.Segment, from, _skipCuts, r.Review || !_playing);

    /// <summary>
    /// Goes on from <paramref name="here"/> after the timeline or SkipCuts changed. When everything already sent to the decoder is still
    /// right, only the rest of the plan is replaced and playback does not notice; otherwise it restarts at the same place.
    /// </summary>
    private void Continue(Request here)
    {
        _last = here;
        if (_request is null && here.Exact && _runs is not null && _shown is { } s && s.Generation == _generation)
        {
            var plan = Plan(here, here.SourceMs);
            int first = s.Picture.RunIndex, current = _run - first;
            bool same = plan.Count > current;
            for (int i = 0; same && i <= current; i++)
            {
                Run old = _runs[first + i], now = plan[i];
                same = ReferenceEquals(old.File, now.File) && now.InMs == (i == 0 ? here.SourceMs : old.InMs);
                bool open = i == current && _gop < old.EndGop;   // only part of it has been fed
                same &= open ? now.OutMs > old.InMs && (_gop < 0 || now.OutMs > old.File.Gops[_gop].TimeMs) : now.OutMs == old.OutMs;
            }
            if (same && _allFed && plan.Count > current + 1) same = false;
            if (same)
            {
                plan[0] = plan[0] with { InMs = _runs[first].InMs };
                _runs.RemoveRange(first, _runs.Count - first);
                _runs.AddRange(plan);
                return;
            }
        }
        Jump(here);
    }

    private IEnumerable<Work> Upcoming()
    {
        var (run, gop, play) = (_run, _gop, _runPlayMs);
        while (run < _runs!.Count)
        {
            var r = _runs[run];
            if (gop < 0) gop = r.FirstGop;
            if (gop < r.EndGop)
            {
                yield return new Work(r, run, gop, gop == r.FirstGop, gop + 1 == r.EndGop, play);
                gop++;
            }
            else
            {
                play += r.OutMs - r.InMs;
                run++;
                gop = -1;
            }
        }
    }

    private void Fail(string message, bool forGood = false)
    {
        lock (_lock)
        {
            _error = message;
            _playing = false;
            _stale = true;
            _dead |= forGood;
        }
        StateChanged?.Invoke();
    }

    // ======================================================================================================================
    //  Decode thread
    // ======================================================================================================================

    private void DecodeLoop()
    {
        try { Gpu.MakeCurrent(); }
        catch (MediaException e) { Fail(e.Message, true); return; }
        while (true)
        {
            Request request;
            int generation;
            lock (_lock)
            {
                while (!_quit && _request is null) Monitor.Wait(_lock);
                if (_quit) break;
                (request, generation, _request) = (_request!, _generation, null);
            }
            try
            {
                _decoder?.Reset();
                if (_decoder is null || _codec != request.File.Video.CodecId) StartDecoder(request.File.Video.CodecId);
                if (request.Exact) Stream(request, generation);
                else ShowKeyframe(request, generation);
            }
            catch (Exception e)
            {
                _decoder?.Dispose();   // whatever happened, the next jump starts from a clean state
                _decoder = null;
                // Replaced segments may take their files with them; only errors of the current sequence matter.
                if (IsCurrent(generation))
                    Fail(e is MediaException ? e.Message : $"{Path.GetFileName(request.File.Path)} could not be played: {e.Message}");
            }
        }
        _decoder?.Dispose();
        _reader.Dispose();
        _sound.Dispose();
    }

    private void StartDecoder(string codec)
    {
        _decoder?.Dispose();
        _decoder = null;
        _decoder = new NvDecoder(codec, 0, 0, false, 3, OnPicture) { Wanted = t => _tags[t % _tags.Length] is { Show: true } tag && IsCurrent(tag.Generation) };
        _codec = codec;
    }

    private bool IsCurrent(int generation) { lock (_lock) return generation == _generation; }

    private void Decode(ReadOnlySpan<byte> packet, in Tag tag)
    {
        _tags[_tagCount % _tags.Length] = tag;
        _decoder!.Decode(packet, _tagCount++);
    }

    private void ShowKeyframe(Request r, int generation)
    {
        int gop = r.File.GopAt(r.SourceMs);
        if (_scrubbed == (generation, r.File, gop)) return;   // still the same keyframe
        _scrubbed = default;
        int length = r.File.ReadKeyframe(gop, ref _keyframe);
        if (!IsCurrent(generation)) return;
        var run = new Run(r.File, r.SourceMs, r.SourceMs, r.Segment);
        Decode(_keyframe.AsSpan(0, length), new Tag(generation, new Work(run, 0, gop, true, true, 0), r.File.Gops[gop].TimeMs, 0, true));
        _decoder!.Flush();
        _scrubbed = (generation, r.File, gop);
    }

    /// <summary>Feeds the edited sequence from the requested frame on, until it ends or another jump arrives.</summary>
    private void Stream(Request r, int generation)
    {
        // The requested frame is the last one that starts at or before the requested time.
        var start = _reader.Get(r.File, r.File.GopAt(r.SourceMs));
        long from = start.Packets.Where(p => p.IsVideo && p.TimeMs <= r.SourceMs).Select(p => p.TimeMs).DefaultIfEmpty(r.File.Gops[start.Index].TimeMs).Last();
        lock (_lock)
        {
            if (generation != _generation) return;
            _runs = Plan(r, from);
            if (_runs.Count == 0)
            {
                // Nothing but cuts from here on: stop, but show the frame instead of a black window.
                SetPlaying(false);
                _runs = Plan(r, from);
            }
            (_run, _gop, _runPlayMs) = (0, -1, 0);
        }

        bool jumped = true;
        _burst = 0;
        while (true)
        {
            List<Work> next;
            lock (_lock)
            {
                if (generation != _generation) return;
                next = [.. Upcoming().Take(GopsAhead)];
                if (next.Count == 0) { _allFed = true; break; }
                (_run, _gop, _runPlayMs) = (next[0].RunIndex, next[0].Gop + 1, next[0].PlayMs);
            }
            _reader.Want([.. next.SelectMany(Reads).Distinct()]);
            if (!Feed(next[0], generation, ref jumped)) { _decoder!.Reset(); return; }
        }
        _decoder!.Flush();
        _audio.Complete(generation);
        _wake.Set();
    }

    /// <summary>The GOP itself, plus its neighbours at the edges of a run: sound belonging to its first and last frames may be stored there.</summary>
    private static IEnumerable<(WebmFile, int)> Reads(Work w)
    {
        yield return (w.Run.File, w.Gop);
        if (w.First && w.Gop > 0) yield return (w.Run.File, w.Gop - 1);
        if (w.Last && w.Gop + 1 < w.Run.File.Gops.Count) yield return (w.Run.File, w.Gop + 1);
    }

    /// <summary>Decodes one GOP. Returns false when a newer jump makes the rest pointless.</summary>
    private bool Feed(Work w, int generation, ref bool jumped)
    {
        var gop = _reader.Get(w.Run.File, w.Gop);
        var video = gop.Packets.Where(p => p.IsVideo && p.TimeMs < w.Run.OutMs).ToList();
        double frameMs = video.Count > 1 ? (double)(video[^1].TimeMs - video[0].TimeMs) / (video.Count - 1) : 1000 / 59.94;
        // Sound goes first, because the picture queue may block. Only after a jump the picture is more urgent.
        bool sound = !jumped;
        if (sound) FeedSound(w, gop, generation, false);
        for (int i = 0; i < video.Count; i++)
        {
            if (!IsCurrent(generation)) return false;
            bool show = video[i].TimeMs >= w.Run.InMs || i == video.Count - 1 && w.First && w.Last;
            Decode(gop.Payload(video[i]), new Tag(generation, w, video[i].TimeMs, frameMs, show));
            if (show && !sound)
            {
                _decoder!.Flush();
                FeedSound(w, gop, generation, jumped);
                sound = true;
            }
        }
        if (!sound) FeedSound(w, gop, generation, jumped);
        jumped = false;
        return true;
    }

    private void FeedSound(Work w, Gop gop, int generation, bool jumped)
    {
        if (w.First) _sound.Begin(generation, w.Run, jumped);
        else _sound.SetEnd(w.Run);
        if (w.Run.File.Audio is { } track)
        {
            // A packet is heard earlier than its timestamp says, by the codec delay.
            long from = w.Run.InMs - SoundFeeder.PrerollMs, to = w.Run.OutMs + track.CodecDelayNs / 1_000_000 + 1;
            if (w.First && w.Gop > 0) AddSound(_reader.Get(w.Run.File, w.Gop - 1));
            AddSound(gop);
            if (w.Last && w.Gop + 1 < w.Run.File.Gops.Count) AddSound(_reader.Get(w.Run.File, w.Gop + 1));

            void AddSound(Gop g)
            {
                foreach (var p in g.Packets)
                    if (!p.IsVideo && p.TimeMs >= from && p.TimeMs < to) _sound.Add(track, g.Payload(p), p.TimeMs);
            }
        }
        // Up to one packet may still come from the next GOP, hence the margin.
        _sound.FillTo(w.Last ? w.Run.OutMs : w.Run.File.Gops[w.Gop + 1].TimeMs - 100);
    }

    /// <summary>A decoded picture arrives (on the decode thread): copy it into the queue, waiting for room if necessary.</summary>
    private void OnPicture(NvDecoder decoder, long tagId, Surface surface)
    {
        var tag = _tags[tagId % _tags.Length];
        GpuFrame? f;
        lock (_lock)
        {
            // Only a stretch without waiting says something about the decoder's speed.
            if (_burst == 0) _burstStart = Stopwatch.GetTimestamp();
            else if (_burst >= 8) Volatile.Write(ref _decodeFps, _burst / Stopwatch.GetElapsedTime(_burstStart).TotalSeconds);
            _burst = _free.Count == 0 ? 0 : _burst + 1;
            while (generationIsCurrent() && _free.Count == 0) Monitor.Wait(_lock);
            if (!generationIsCurrent()) return;
            f = _free.Pop();
        }
        try
        {
            f.CopyFrom(surface, decoder.Stream);
            f.Info = new PictureInfo(tag.Work.Run.File, tag.SourceMs, tag.FrameMs, tag.Work.Run.Segment, tag.Work.RunIndex, tag.Work.PlayMs + tag.SourceMs - tag.Work.Run.InMs);
        }
        catch { lock (_lock) _free.Push(f); throw; }
        lock (_lock)
        {
            f.Info = Relocate(f.Info);   // a run may cover several segments, and the timeline may have changed since the packet was sent
            if (generationIsCurrent()) _ready.Enqueue(f);
            else _free.Push(f);
        }
        _wake.Set();

        bool generationIsCurrent() => tag.Generation == _generation && !_quit;
    }

    // ======================================================================================================================
    //  Render thread
    // ======================================================================================================================

    private void RenderLoop()
    {
        try { Gpu.MakeCurrent(); }
        catch (MediaException) { _detached.Set(); return; }   // reported by the decode thread
        Renderer? renderer = null;
        int failures = 0;
        try
        {
            while (true)
            {
                try
                {
                    renderer ??= new Renderer();
                    if (!RenderOnce(renderer)) break;
                    if (renderer.HasPicture) failures = 0;
                }
                catch (Exception e)
                {
                    // Driver update, GPU reset, laptop dock...: start over with a new device, but not for ever.
                    _audio.Stop();
                    _clockRunning = false;
                    renderer?.Dispose();
                    renderer = null;
                    if (++failures > 5) { Fail($"The video output stopped working. {e.Message}", true); break; }
                    Thread.Sleep(200 * failures);
                    lock (_lock) if (CurrentSource() is { } here) Jump(here);
                }
            }
        }
        finally
        {
            renderer?.Dispose();
            _detached.Set();
        }
    }

    /// <summary>For the test harness: behave as if the graphics device had been reset.</summary>
    public void SimulateDeviceLoss() { Volatile.Write(ref _simulateLoss, true); _wake.Set(); }

    /// <summary>One turn: wait, choose the picture, draw. Returns false when it is time to quit.</summary>
    private bool RenderOnce(Renderer renderer)
    {
        // While playing, the swap chain sets the pace: it signals once per screen refresh.
        if (_clockRunning && renderer.Waitable != 0) WaitForSlot(renderer);
        else _wake.WaitOne(_clockRunning || IsWaitingToStart() ? 5 : 500);
        if (Interlocked.Exchange(ref _simulateLoss, false)) throw new MediaException("Simulated device loss.");

        nint hwnd;
        int generation;
        bool playing, streaming;
        lock (_lock)
        {
            if (_quit) return false;
            (hwnd, generation, playing) = (_hwnd, _generation, _playing);
            streaming = _last is { Exact: true };
            if (playing && !streaming && _last is not null && Environment.TickCount64 >= _resumeAt) Jump(PositionMs, true, true);
        }

        if (_audioGeneration != generation)
        {
            _audio.Restart(generation);
            (_audioGeneration, _clockRunning) = (generation, false);
        }
        if (_clockRunning && !playing) { _audio.Stop(); _clockRunning = false; }

        double interval = 1000 / renderer.RefreshHz;
        double target = _clockRunning ? _audio.PositionMs + renderer.DisplayLatencyMs : double.NaN;
        var next = ChoosePicture(generation, target, interval, out bool ended);
        var info = next?.Info;   // the buffer is refilled as soon as it is given back
        if (ended) { _audio.Stop(); _clockRunning = false; }

        bool draw = Interlocked.Exchange(ref _redraw, false) || _clockRunning;
        if (next is not null)
        {
            try { renderer.Upload(next); }
            finally { lock (_lock) { _free.Push(next); Monitor.PulseAll(_lock); } }
            draw = true;
        }
        lock (_lock)
        {
            if (_blank && next is null && _timeline.Segments.Count == 0) { renderer.Clear(); draw = true; }
            _blank = false;
        }
        renderer.WhiteNits = WhiteNits;

        if (hwnd == 0) { renderer.ReleaseWindow(); _detached.Set(); }
        else
        {
            draw |= renderer.UpdateWindow(hwnd);
            _isHdr = renderer.IsHdr;
            if (draw && renderer.Waitable != 0 && Win32.IsWindowVisible(hwnd)) Present(renderer);
            else if (_clockRunning) Thread.Sleep(5);
        }
        if (info is not null) OnShown(info, generation, target);
        if (playing && streaming && !_clockRunning && !ended) TryStart(generation);
        return true;
    }

    private bool IsWaitingToStart() { lock (_lock) return _playing; }

    private void WaitForSlot(Renderer renderer)
    {
        if (!_slotFree) _slotFree = Win32.WaitForSingleObject(renderer.Waitable, 100) == 0;
        // A minimised window accepts frames without waiting for the screen: do not spin.
        if (Stopwatch.GetElapsedTime(_lastPresent).TotalMilliseconds < 2) Thread.Sleep(5);
    }

    private void Present(Renderer renderer)
    {
        WaitForSlot(renderer);
        renderer.Present();
        _slotFree = false;
        _lastPresent = Stopwatch.GetTimestamp();
    }

    /// <summary>Takes the picture to show now off the queue, or null to keep the current one.</summary>
    private GpuFrame? ChoosePicture(int generation, double target, double interval, out bool ended)
    {
        ended = false;
        GpuFrame? next = null;
        lock (_lock)
        {
            if (generation != _generation) return null;
            if (_clockRunning)
            {
                // The two tolerances lie more than one refresh apart. In between, a 59.94 fps video on a 60 Hz screen advances exactly one
                // picture per refresh; with a single threshold the jitter of the clock would make it stutter whenever both nearly coincide.
                // Right after the start the picture nearest to the sound is chosen instead.
                bool starting = target < 150;
                double early = target + 0.6 * interval, late = target + (starting ? 0.5 : 0.1) * interval;
                if (_ready.TryPeek(out var f) && f.Info.PlayMs <= early) next = _ready.Dequeue();
                while (next is not null && _ready.TryPeek(out f) && f.Info.PlayMs <= late)
                {
                    _free.Push(next);
                    next = _ready.Dequeue();
                    if (!starting) _dropped++;
                }
                if (_allFed && _ready.Count == 0 && next is null && target >= _runPlayMs + _runs![^1].OutMs - _runs[^1].InMs)
                {
                    ended = true;
                    Volatile.Write(ref _positionMs, _timeline.ToTimeline(LastSegment(), long.MaxValue));
                    SetPlaying(false);
                }
            }
            else if (_last is { Exact: false })
            {
                while (_ready.Count > 1) _free.Push(_ready.Dequeue());
                _ready.TryDequeue(out next);
            }
            else if (_shown?.Generation != _generation) _ready.TryDequeue(out next);
            else if (_steps > 0 && _ready.TryDequeue(out next)) _steps--;
        }
        return next;
    }

    /// <summary>The segment in which the last run ends.</summary>
    private int LastSegment() => _timeline.Find(_runs![^1].File, _runs[^1].OutMs - 1, _timeline.Segments.Count) is >= 0 and int s ? s : _timeline.Segments.Count - 1;

    private void OnShown(PictureInfo p, int generation, double target)
    {
        lock (_lock)
        {
            if (generation == _generation)
            {
                _shown = (p, generation);
                if (_last is { Exact: true } && p.Segment < _timeline.Segments.Count) Volatile.Write(ref _positionMs, _timeline.ToTimeline(p.Segment, p.SourceMs));
            }
        }
        Presented?.Invoke(new Presentation(Stopwatch.GetTimestamp(), generation, p.File.Path, p.SourceMs, p.PlayMs, target));
    }

    /// <summary>Starts the clock once enough picture and sound is waiting to run without a hitch.</summary>
    private void TryStart(int generation)
    {
        lock (_lock)
            if (generation != _generation || _shown?.Generation != generation || !_allFed && _ready.Count < 4) return;
        if (_audio.BufferedMs(generation) < 60) return;
        _audio.Start();
        _clockRunning = true;
    }
}
