using System.Diagnostics;
using Ps5Edit.Media.Native;

namespace Ps5Edit.Media;

/// <summary>
/// Plays a stream of samples and is the master clock of the player: <see cref="PositionMs"/> is the sample audible right now.
/// Without a working sound device the same samples are consumed silently against the system clock. When samples run out the clock
/// stands still, so picture and sound stay together through a slow disk. Thread safe.
/// </summary>
internal sealed class AudioOutput : IDisposable
{
    private const int Rate = OpusDecoder.SampleRate, BufferMs = 80;

    private readonly Lock _sync = new();
    private readonly AutoResetEvent _event = new(false);
    private readonly Thread _thread;
    private readonly Queue<float[]> _queue = new();
    private Wasapi? _device;
    private bool _quit, _running, _complete;
    private int _generation, _head;                 // _head: samples of the first chunk already used
    private long _queued, _written, _deviceStart;   // frames; _deviceStart = position at which the current device took over
    private float _gain = 1;
    private long _silentTick;
    private double _smoothOffset = double.NaN;

    /// <summary>For the test harness: behave like a PC without a sound device.</summary>
    internal static bool NoDevice { get; set; }

    /// <summary>0..1 on a perceptual scale.</summary>
    public float Volume { get; set; } = 1;

    public AudioOutput()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "Sound output", Priority = ThreadPriority.Highest };
        _thread.Start();
    }

    /// <summary>Stops, forgets all samples and sets the clock to 0. Samples of older generations are ignored from now on.</summary>
    public void Restart(int generation) { lock (_sync) RestartLocked(generation); }

    private void RestartLocked(int generation)
    {
        if (generation <= _generation) return;
        _generation = generation;
        StopLocked();
        Device(d => d.Reset());
        _queue.Clear();
        _head = 0;
        _queued = _written = _deviceStart = 0;
        _complete = false;
    }

    /// <summary>Appends interleaved stereo samples. A newer generation implies <see cref="Restart"/>.</summary>
    public void Write(int generation, float[] samples)
    {
        lock (_sync)
        {
            RestartLocked(generation);
            if (generation != _generation || samples.Length == 0) return;
            _queue.Enqueue(samples);
            _queued += samples.Length / 2;
        }
    }

    /// <summary>No more samples will come: continue with silence, so the clock can run to the end of the picture.</summary>
    public void Complete(int generation) { lock (_sync) if (generation == _generation) _complete = true; }

    /// <summary>Sound waiting to be played.</summary>
    public double BufferedMs(int generation) { lock (_sync) return generation != _generation ? 0 : _complete ? double.MaxValue : _queued * 1000.0 / Rate; }

    public void Start()
    {
        lock (_sync)
        {
            if (_running) return;
            _silentTick = Stopwatch.GetTimestamp();
            _smoothOffset = double.NaN;
            Fill();
            Device(d => d.Start());
            _running = true;
        }
    }

    public void Stop() { lock (_sync) StopLocked(); }

    private void StopLocked()
    {
        if (!_running) return;
        AdvanceSilently();
        Device(d => d.Stop());
        _running = false;
    }

    /// <summary>
    /// The audible position in ms since Restart. Smoothed: the device clock is read in 10 ms steps with some jitter, which would
    /// make 60 fps video skip and repeat frames.
    /// </summary>
    public double PositionMs
    {
        get
        {
            lock (_sync)
            {
                AdvanceSilently();
                double limit = _written * 1000.0 / Rate, raw = limit;
                Device(d => raw = Math.Min(limit, _deviceStart * 1000.0 / Rate + d.PositionMs(_running)));
                if (!_running) return raw;
                double now = Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency, error = raw - (now + _smoothOffset);
                if (double.IsNaN(error) || Math.Abs(error) > 25) _smoothOffset = raw - now;
                else _smoothOffset += error * 0.05;
                return Math.Min(limit, now + _smoothOffset);
            }
        }
    }

    // ---- Everything below runs with the lock held ----

    private void Device(Action<Wasapi> use)
    {
        if (_device is null) return;
        try { use(_device); }
        catch (MediaException) { CloseDevice(); }   // unplugged: go on silently, the thread opens the new default device
    }

    private void CloseDevice()
    {
        _device?.Dispose();
        _device = null;
        _silentTick = Stopwatch.GetTimestamp();
    }

    private void OpenDevice()
    {
        if (NoDevice) return;
        try { _device = new Wasapi(_event, Rate, BufferMs); }
        catch (MediaException) { return; }
        _deviceStart = _written;
        _smoothOffset = double.NaN;
        Fill();
        if (_running) Device(d => d.Start());
    }

    /// <summary>Hands as many samples to the device as it takes.</summary>
    private void Fill() => Device(d =>
    {
        int n = d.FreeFrames();
        if (!_complete) n = (int)Math.Min(n, _queued);
        if (n <= 0) return;
        var dst = d.GetBuffer(n);
        Take(dst);
        float target = Volume * Volume;   // the ear judges loudness roughly like this
        for (int i = 0; i < n; i++)
        {
            _gain += Math.Clamp(target - _gain, -1 / 480f, 1 / 480f);   // at least 10 ms for a full change: no clicks
            dst[2 * i] *= _gain;
            dst[2 * i + 1] *= _gain;
        }
        d.Commit(n);
        _written += n;
    });

    /// <summary>Moves queued samples to <paramref name="dst"/>, silence when there are not enough.</summary>
    private void Take(Span<float> dst)
    {
        while (dst.Length > 0 && _queue.TryPeek(out var chunk))
        {
            int n = Math.Min(dst.Length, chunk.Length - _head);
            chunk.AsSpan(_head, n).CopyTo(dst);
            dst = dst[n..];
            _head += n;
            _queued -= n / 2;
            if (_head == chunk.Length) { _queue.Dequeue(); _head = 0; }
        }
        dst.Clear();
    }

    /// <summary>Without a device: uses up samples at the speed of the system clock.</summary>
    private void AdvanceSilently()
    {
        if (_device is not null || !_running) return;
        long now = Stopwatch.GetTimestamp();
        long frames = (now - _silentTick) * Rate / Stopwatch.Frequency;
        _silentTick += frames * Stopwatch.Frequency / Rate;
        if (!_complete) frames = Math.Min(frames, _queued);
        _written += frames;
        Span<float> trash = stackalloc float[960];
        for (long left = Math.Min(frames, _queued) * 2; left > 0; left -= trash.Length) Take(trash[..(int)Math.Min(left, trash.Length)]);
    }

    private void Run()
    {
        long nextDeviceCheck = 0;
        while (true)
        {
            bool check = Environment.TickCount64 >= nextDeviceCheck;
            if (check) nextDeviceCheck = Environment.TickCount64 + 1000;
            string current = check ? Wasapi.DefaultDeviceId() : "";
            lock (_sync)
            {
                if (_quit) break;
                if (_device is not null && current.Length > 0 && current != _device.DeviceId) CloseDevice();
                if (check && _device is null) OpenDevice();
                if (_running) Fill();
                AdvanceSilently();
            }
            _event.WaitOne(100);
        }
        CloseDevice();
    }

    public void Dispose()
    {
        lock (_sync) _quit = true;
        _event.Set();
        _thread.Join();
        _event.Dispose();
    }
}
