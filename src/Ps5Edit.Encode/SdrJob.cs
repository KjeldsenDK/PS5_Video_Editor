using Ps5Edit.Core.Export;
using Ps5Edit.Media;
using Ps5Edit.Media.Native;

namespace Ps5Edit.Encode;

/// <summary>
/// One running export. The edit is cut into independent pieces; a few workers each decode, convert and encode one piece at a time without the
/// pictures ever leaving the graphics card, while the calling thread writes the finished pieces in order and converts the sound.
/// </summary>
internal sealed class SdrJob
{
    /// <summary>For speed tests; otherwise <see cref="WorkerCount"/> decides.</summary>
    internal static int? MaxWorkers { get; set; }

    private readonly SdrPlan _plan;
    private readonly SdrExportOptions _options;
    private readonly EncoderSettings _settings;
    private readonly TaskCompletionSource<EncodedVideo>[] _results;
    private readonly TaskCompletionSource<byte[]> _parameterSets = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _stop;
    private readonly CancellationToken _cancelled;
    private SemaphoreSlim _ahead = null!;   // keeps the workers from filling the memory when the disk is slow
    private int _workers, _failedStarts, _next = -1;
    private long _encoded;

    /// <summary>Frames encoded so far; for progress reports from another thread.</summary>
    public long Encoded => Interlocked.Read(ref _encoded);

    public SdrJob(SdrPlan plan, SdrExportOptions options, CancellationToken ct)
    {
        (_plan, _options, _cancelled) = (plan, options, ct);
        _stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var video = plan.Ranges[0].File.Video;
        var (width, height) = OutputSize(video.Width, video.Height, options.Height);
        // Compared with lossless references. Quality steps: Best, Balanced, Small.
        int step = (int)options.Quality;
        bool h264 = options.Codec == SdrCodec.H264;
        int quality = (h264 ? new[] { 22, 26, 31 } : [22, 25, 30])[step];
        int maxMbit = (int)((h264 ? new[] { 160, 100, 60 } : [120, 70, 40])[step] * Math.Max(0.35, height / 2160.0));
        _settings = new EncoderSettings(options.Codec, width, height, plan.RateNum, plan.RateDen, quality, maxMbit, Thorough: options.Quality != SdrQuality.Balanced);
        _results = [.. plan.Pieces.Select(_ => new TaskCompletionSource<EncodedVideo>(TaskCreationOptions.RunContinuationsAsynchronously))];
    }

    private static (int Width, int Height) OutputSize(int width, int height, int wanted)
    {
        if (wanted <= 0 || wanted >= height) return (width & ~1, height & ~1);
        return ((int)Math.Round(width * (double)wanted / height / 2) * 2, wanted & ~1);
    }

    /// <summary>Writes the whole video into <paramref name="file"/>. Nothing of the job is running any more when this returns or throws.</summary>
    public void Run(FileStream file)
    {
        Gpu.MakeCurrent();
        _workers = WorkerCount();
        _ahead = new SemaphoreSlim(_workers + 2);
        var threads = Enumerable.Range(0, _workers).Select(i => new Thread(Work) { IsBackground = true, Name = $"SDR export {i + 1}", Priority = ThreadPriority.BelowNormal }).ToList();
        threads.ForEach(t => t.Start());
        try { Write(file); }
        finally
        {
            _stop.Cancel();
            threads.ForEach(t => t.Join());
            foreach (var r in _results) if (r.Task.IsCompletedSuccessfully) r.Task.Result.Dispose(); else _ = r.Task.Exception;
            _ = _parameterSets.Task.Exception;
            _ahead.Dispose();
            _stop.Dispose();
        }
    }

    /// <summary>As many workers as fit into the free video memory: running out of it would slow everything on the computer to a crawl.</summary>
    private int WorkerCount()
    {
        var v = _plan.Ranges[0].File.Video;
        long source = (long)v.Width * v.Height, output = (long)_settings.Width * _settings.Height;
        long each = output * 3 / 2 * NvEncoder.BytesPerSample(_settings.Codec) * NvEncoder.MaxInputs   // waiting for the encoder
            + source * (SdrConverter.WorkBytesPerPixel + 3 * 20)                                       // conversion, and about 20 decoded pictures
            + (400L << 20);                                                                            // what the driver takes for itself
        NvCuda.Check(NvCuda.cuMemGetInfo_v2(out nuint free, out _), "query its memory");
        // Measured with two encoder engines: two workers keep them busy, a third only helps with the thorough settings.
        int useful = MaxWorkers ?? (_settings.Thorough ? 3 : 2);
        return (int)Math.Clamp(((long)free - (800L << 20)) / each, 1, Math.Min(useful, _plan.Pieces.Count));
    }

    // ---- writing ----

    private void Write(FileStream file)
    {
        var audio = _plan.Ranges[0].File.Audio;
        byte[] sets = _parameterSets.Task.WaitAsync(_cancelled).GetAwaiter().GetResult();
        var mp4 = new Mp4Writer(file, new Mp4Writer.Video(_settings.Codec, _settings.Width, _settings.Height, _settings.RateNum, _settings.RateDen, sets), _plan.Frames, audio is not null);
        using var sound = audio is null ? null : new SoundEncoder(audio);
        using var packets = Stitcher.Sound(_plan.Ranges).GetEnumerator();
        bool more = sound is not null && packets.MoveNext();
        for (int i = 0; i < _results.Length; i++)
        {
            var piece = _plan.Pieces[i];
            using (var video = _results[i].Task.WaitAsync(_cancelled).GetAwaiter().GetResult()) mp4.Add(video, piece.FirstFrame);
            _ahead.Release();
            // Sound next to the picture it belongs to, so that players need not jump around in the file.
            for (double end = _plan.Ms(piece.EndFrame); more && packets.Current.TimeMs < end; more = packets.MoveNext())
            {
                _cancelled.ThrowIfCancellationRequested();
                sound!.Add(packets.Current.Data.Span, packets.Current.TimeMs);
            }
            if (i == _results.Length - 1) sound?.Finish();
            if (sound is not null) mp4.AddSound(sound.Take());
        }
        if (mp4.Frames != _plan.Frames) throw new InvalidDataException($"The export is incomplete: {mp4.Frames} of {_plan.Frames} frames were encoded.");
        long length = (long)(_plan.Ms(_plan.Frames) * SoundEncoder.Rate / 1000);
        mp4.Finish(Math.Min(sound?.Samples ?? 0, length), SoundEncoder.BitRate);
    }

    // ---- encoding ----

    private void Work()
    {
        bool started = false;
        try
        {
            Gpu.MakeCurrent();
            using var worker = new Worker(this);
            started = true;
            // Taking a turn first and the piece second keeps the piece that the writer waits for among those being worked on.
            while (true)
            {
                _ahead.Wait(_stop.Token);
                int i = Interlocked.Increment(ref _next);
                if (i >= _results.Length) return;
                _results[i].SetResult(worker.Encode(_plan.Pieces[i]));
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            // Drivers limit the number of sessions, and other programs may use some: go on as long as one worker runs.
            if (!started && Interlocked.Increment(ref _failedStarts) < _workers) return;
            foreach (var r in _results) r.TrySetException(e);
            _parameterSets.TrySetException(e);
        }
    }

    private sealed class Worker : IDisposable
    {
        private const int GopsAhead = 3, DecoderLatency = 4;
        private readonly SdrJob _job;
        private readonly SdrConverter? _converter;
        private readonly NvEncoder? _encoder;
        private readonly NvDecoder? _decoder;
        private readonly GopReader _reader = new();
        private Piece _piece = null!;
        private EncodedVideo _result = null!;
        private long _nextFrame;
        private (ulong Ptr, int Pitch) _last;   // the previous picture; the encoder only reads it, so it can still be copied

        public Worker(SdrJob job)
        {
            _job = job;
            var video = job._plan.Ranges[0].File.Video;
            try
            {
                _converter = new SdrConverter(video, job._options, job._settings.Width, job._settings.Height);
                _encoder = new NvEncoder(job._settings);
                _decoder = new NvDecoder(video.CodecId, 0, 0, false, DecoderLatency, OnPicture);
            }
            catch { Dispose(); throw; }
            // The header is stored once for the whole file, so all sessions have to agree on it.
            if (!job._parameterSets.TrySetResult(_encoder.ParameterSets) && !job._parameterSets.Task.Result.AsSpan().SequenceEqual(_encoder.ParameterSets))
                throw new MediaException("The video encoder does not work consistently.");
        }

        public EncodedVideo Encode(Piece piece)
        {
            (_piece, _nextFrame, _last, _result) = (piece, piece.FirstFrame, default, new EncodedVideo());
            try
            {
                _decoder!.Reset();
                for (int g = piece.FirstGop; g < piece.EndGop; g++)
                {
                    _reader.Want([.. Enumerable.Range(g, Math.Min(GopsAhead, piece.EndGop - g)).Select(n => (piece.File, n))]);
                    var gop = _reader.Get(piece.File, g);
                    foreach (var p in gop.Packets)
                    {
                        // Without B-frames, everything from the first dropped picture on can be left out.
                        if (!p.IsVideo || p.TimeMs >= piece.EndMs) continue;
                        _job._stop.Token.ThrowIfCancellationRequested();
                        _decoder.Decode(gop.Payload(p), p.TimeMs);
                    }
                }
                _decoder.Flush();
                if (_last.Ptr == 0)
                    throw new InvalidDataException($"{Path.GetFileName(piece.File.Path)} is damaged around {TimeSpan.FromMilliseconds(piece.File.Gops[piece.FirstGop].TimeMs):h\\:mm\\:ss}. Remove that part and export again.");
                Repeat(piece.EndFrame);
                _encoder!.Finish(_result);
                return _result;
            }
            catch { _result.Dispose(); throw; }
        }

        private void OnPicture(NvDecoder decoder, long sourceMs, Surface s)
        {
            long frame = _piece.FrameAt(sourceMs);
            if (frame < _nextFrame || frame >= _piece.EndFrame) return;
            if (_last.Ptr != 0) Repeat(frame);   // a hole in the recording: the picture before it stays on
            Add((ptr, pitch) => _converter!.Convert(decoder.Stream, s, ptr, pitch));
        }

        private void Repeat(long untilFrame)
        {
            while (_nextFrame < untilFrame)
            {
                var last = _last;
                Add((ptr, pitch) => _converter!.Repeat(last.Ptr, last.Pitch, ptr, pitch));
            }
        }

        private void Add(Action<ulong, int> draw)
        {
            _encoder!.Encode(_nextFrame, (ptr, pitch) => { draw(ptr, pitch); _last = (ptr, pitch); }, _result);
            _nextFrame++;
            Interlocked.Increment(ref _job._encoded);
        }

        public void Dispose()
        {
            _reader.Dispose();
            _decoder?.Dispose();
            _encoder?.Dispose();
            _converter?.Dispose();
        }
    }
}
