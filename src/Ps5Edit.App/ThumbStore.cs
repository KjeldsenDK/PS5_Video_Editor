using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Ps5Edit.Core;
using Ps5Edit.Core.Webm;
using Ps5Edit.Media;

namespace Ps5Edit.App;

/// <summary>
/// One small picture per keyframe. The search for pauses fills them in as it passes; a picture that is needed on screen before that
/// (or that the search never reached) is taken straight from the video file. Bitmaps are created only for what is on screen.
/// </summary>
public sealed class ThumbStore(WebmFile file)
{
    public const int Shrink = 4, Width = SmallFrame.AnalysisWidth / Shrink, Height = SmallFrame.AnalysisHeight / Shrink;
    private readonly byte[]?[] _pixels = new byte[]?[file.Gops.Count];
    private readonly Dictionary<int, BitmapSource> _bitmaps = [];
    private readonly ToneMap _toneMap = new(file.Video);

    // UI thread only
    private readonly HashSet<int> _asked = [];
    private readonly List<int> _wanted = [];
    private bool _loading;

    /// <summary>Pictures that were missing are there now. Raised on the UI thread.</summary>
    public event Action? Arrived;

    /// <summary>Called on any thread.</summary>
    public void Add(SmallFrame f)
    {
        var px = new byte[Width * Height * 4];
        _toneMap.ToBgra(f, px, Shrink);
        Volatile.Write(ref _pixels[f.GopIndex], px);
    }

    /// <summary>The picture of a GOP, or null when it still has to be fetched; <see cref="Arrived"/> follows. UI thread.</summary>
    public BitmapSource? Get(int gop)
    {
        if (_bitmaps.TryGetValue(gop, out var b)) return b;
        if (Volatile.Read(ref _pixels[gop]) is not { } px)
        {
            if (!_asked.Add(gop)) return null;   // under way, or it cannot be read
            _wanted.Add(gop);
            if (!_loading) { _loading = true; _ = LoadAsync(); }
            return null;
        }
        if (_bitmaps.Count > 1500) _bitmaps.Clear();
        b = BitmapSource.Create(Width, Height, 96, 96, PixelFormats.Bgr32, null, px, Width * 4);
        b.Freeze();
        return _bitmaps[gop] = b;
    }

    /// <summary>The same, but until that picture is there (or when it cannot be read) the nearest one that is, from the GOPs first to last.</summary>
    public BitmapSource? Get(int gop, int first, int last)
    {
        if (Get(gop) is { } exact) return exact;
        for (int d = 1; gop - d >= first || gop + d <= last; d++)
        {
            if (gop - d >= first && Volatile.Read(ref _pixels[gop - d]) is not null) return Get(gop - d);
            if (gop + d <= last && Volatile.Read(ref _pixels[gop + d]) is not null) return Get(gop + d);
        }
        return null;
    }

    private async Task LoadAsync()
    {
        await Dispatcher.Yield(DispatcherPriority.Background);   // everything one redraw asks for is fetched together
        while (_wanted.Count > 0)
        {
            int[] batch = [.. _wanted.Where(g => _pixels[g] is null).Order()];
            _wanted.Clear();
            await Task.Run(() => Load(batch));
            Arrived?.Invoke();
        }
        _loading = false;
    }

    private void Load(int[] gops)
    {
        try { KeyframeScanner.Scan(file, gops, Add); }
        catch (Exception) when (gops.Length > 1)
        {
            // One damaged spot in the file must not cost the others their picture.
            foreach (int g in gops) if (Volatile.Read(ref _pixels[g]) is null) Load([g]);
        }
        catch (Exception) { /* this picture cannot be read: its place stays empty */ }
    }
}
