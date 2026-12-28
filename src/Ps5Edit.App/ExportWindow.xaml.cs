using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using Ps5Edit.Core.Export;
using Ps5Edit.Encode;
using Ps5Edit.Media;

namespace Ps5Edit.App;

public partial class ExportWindow : Window
{
    private readonly IReadOnlyList<KeepRange> _ranges;
    private readonly float _whiteNits;
    private readonly string? _notLossless, _name;
    private CancellationTokenSource? _running;
    private string? _result;

    /// <param name="clip">What is exported when it is a single clip: suggested as the file name.</param>
    public ExportWindow(IReadOnlyList<KeepRange> ranges, float whiteNits, string? clip = null)
    {
        InitializeComponent();
        _ranges = ranges; _whiteNits = whiteNits; _name = clip;
        if (clip is not null) Title = $"Export clip: {clip}";
        long ms = ranges.Sum(r => r.EndMs - r.StartMs);
        double bytes = ranges.Sum(r => (double)r.File.FileLength / r.File.DurationMs * (r.EndMs - r.StartMs));

        _notLossless = Stitcher.CheckCompatible([.. ranges.Select(r => r.File).Distinct()]);
        LosslessInfo.Text = _notLossless is null
            ? $"The recorded video and sound are copied bit for bit, nothing is encoded again. {Format.Time(ms)}, about {bytes / 1e9:F1} GB, WebM."
            : $"Not possible for these recordings: {_notLossless}";
        Lossless.IsEnabled = _notLossless is null;

        Fill(Codec,
            ("H.265, 10-bit (best for dark scenes)", SdrCodec.H265_10bit, "Skies and shadows stay smooth, without visible steps. Needs a fairly recent player, TV or phone."),
            ("H.265", SdrCodec.H265, "Small files at good quality. Pick this when a device does not play the 10-bit version."),
            ("H.264 (plays everywhere)", SdrCodec.H264, "The safest choice for old devices and websites. Files are larger for the same quality."));
        Fill(Quality,
            ("Balanced", SdrQuality.Balanced, "Fastest, and very close to the original. Right for almost everything."),
            ("Best", SdrQuality.Best, "Larger files and slower. For video you want to edit or convert again later."),
            ("Small file", SdrQuality.Small, "Clearly smaller, for sending or uploading. Slower than Balanced."));
        int height = ranges[0].File.Video.Height;
        Fill(Size, [.. new[] { height, 1440, 1080 }.Distinct().Where(h => h <= height).Select(h => (h == height ? $"Original ({h}p)" : $"{h}p", h,
            h == height ? "Keeps every pixel of the recording." : $"Makes the picture {h} pixels high. Smaller files, and faster to export."))]);
        Fill(Look,
            ("Natural", SdrLook.Natural, "As bright as the HDR original."),
            ("Brighter", SdrLook.Brighter, "Lifts the dark parts. For night scenes watched on a phone or in a bright room."));
        Sdr.IsEnabled = false;
        if (_notLossless is not null) SdrInfo.Text = "Recordings in different formats cannot be joined yet.";
        else Loaded += async (_, _) =>
        {
            // The first check starts the encoder, which takes a moment.
            string text = SdrInfo.Text;
            SdrInfo.Text = "Checking the graphics card…";
            var (ok, why) = await Task.Run(() => (SdrExporter.IsAvailable(out string reason), reason));
            Sdr.IsEnabled = ok;
            SdrInfo.Text = ok ? text : why;
        };
        Start.IsEnabled = Lossless.IsEnabled;

        Start.Click += async (_, _) => await RunAsync();
        Cancel.Click += (_, _) => { if (_running is { } r) { r.Cancel(); Cancel.IsEnabled = false; } else Close(); };
        ShowFile.Click += (_, _) => Explorer.Show(_result!);
        Closing += (_, e) => { if (_running is { } r) { e.Cancel = true; r.Cancel(); } };
    }

    private static void Fill<T>(ComboBox box, params (string Text, T Value, string Help)[] items)
    {
        foreach (var (text, value, help) in items)
        {
            var item = new ComboBoxItem { Content = text, Tag = value };
            Help.Set(item, text, help);
            box.Items.Add(item);
        }
        box.SelectedIndex = 0;
    }
    private static T Chosen<T>(ComboBox box) => (T)((ComboBoxItem)box.SelectedItem).Tag;

    private async Task RunAsync()
    {
        bool sdr = Sdr.IsChecked == true;
        string first = _ranges[0].File.Path;
        var d = new SaveFileDialog
        {
            Filter = sdr ? "MP4 video|*.mp4" : "WebM video|*.webm", InitialDirectory = Path.GetDirectoryName(first),
            FileName = _name is not null ? Format.FileName(_name).TrimEnd('.') + (sdr ? " - SDR" : "") : Path.GetFileNameWithoutExtension(first) + (sdr ? " - SDR" : " - edited")
        };
        if (d.ShowDialog(this) == true) await ExportToAsync(d.FileName, sdr);
    }

    private async Task ExportToAsync(string path, bool sdr)
    {
        _running = new CancellationTokenSource();
        Choices.Visibility = Start.Visibility = Visibility.Collapsed;
        Working.Visibility = Visibility.Visible;
        WorkTitle.Text = $"Exporting {Path.GetFileName(path)}";
        try
        {
            ExportResult r;
            if (sdr)
            {
                var options = new SdrExportOptions { Codec = Chosen<SdrCodec>(Codec), Quality = Chosen<SdrQuality>(Quality), Height = Chosen<int>(Size), Look = Chosen<SdrLook>(Look), WhiteNits = _whiteNits };
                r = await SdrExporter.ExportAsync(_ranges, path, options, new Progress<SdrProgress>(p =>
                {
                    Bar.Value = p.Fraction;
                    WorkInfo.Text = $"{p.Fraction:P0}  ·  {p.Fps:F0} frames per second ({p.Speed:F1}× real time)  ·  about {Format.Time((long)p.Remaining.TotalMilliseconds)} left";
                }), _running.Token);
            }
            else
            {
                r = await Task.Run(() => Stitcher.ExportAsync(_ranges, path, new Progress<ExportProgress>(p => Dispatcher.BeginInvoke(() =>
                {
                    if (p.Fraction < Bar.Value) return;   // reports of parallel writes can arrive out of order
                    Bar.Value = p.Fraction;
                    WorkInfo.Text = p.Finishing ? "Everything is copied. Waiting for the disk to finish writing…" : $"{p.Fraction:P0}  ·  {p.MBPerSecond:F0} MB/s";
                })), _running.Token));
            }
            _result = r.Path;
            Bar.Value = 1;
            WorkTitle.Text = "Done";
            WorkInfo.Text = $"{Path.GetFileName(r.Path)}: {Format.Time(r.DurationMs)}, {r.Bytes / 1e9:F2} GB, finished in {r.Seconds:F1} s.";
            ShowFile.Visibility = Visibility.Visible;
        }
        catch (OperationCanceledException) { WorkTitle.Text = "Cancelled"; WorkInfo.Text = "No file was written."; }
        catch (Exception e) when (e is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException or NotSupportedException or MediaException)
        { WorkTitle.Text = "The export failed"; WorkInfo.Text = e.Message; }
        finally { _running = null; Cancel.Content = "Close"; Cancel.IsEnabled = true; }
    }
}
