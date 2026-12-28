using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using Ps5Edit.Core;
using Ps5Edit.Core.Detection;
using Ps5Edit.Core.Project;
using Ps5Edit.Media;

namespace Ps5Edit.App;

/// <summary>A line in a list, with a picture from the middle of a stretch of video. The picture may arrive after the line is shown.</summary>
public abstract class PictureRow(RecordingItem item, long startMs, long endMs) : INotifyPropertyChanged
{
    public RecordingItem Item { get; } = item;
    public ImageSource? Picture => Item.PictureAt((startMs + endMs) / 2, startMs, endMs);
    private ImageSource? _announced;
    public void RefreshPicture()
    {
        var now = Picture;
        if (now == _announced) return;
        _announced = now;
        PropertyChanged?.Invoke(this, new(nameof(Picture)));
    }
    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>A line in the list of named clips.</summary>
public sealed class ClipRow(ClipRef clip, long offsetMs) : PictureRow(clip.Item, clip.Clip.StartMs, clip.Clip.EndMs)
{
    public ClipRef Ref { get; } = clip;
    public long StartMs { get; } = offsetMs + clip.Clip.StartMs;
    public string Name => Ref.Clip.Name!;
    public string Times => $"{Format.Time(StartMs, true)}  ·  {Format.Time(Ref.Clip.LengthMs, true)} long";
    public string HelpText => $"Clip {Ref.Number}, from {Item.Title}, {Item.Recorded}.\nClick to go to its start, double-click to play it. Right-click to rename or export it, or to find its file.";
}

/// <summary>A line in the list of removed parts.</summary>
public sealed class CutRow(RecordingItem item, Cut cut, long offsetMs, Action<CutRow, bool> toggle) : PictureRow(item, cut.StartMs, cut.EndMs)
{
    public Cut Cut { get; } = cut;
    public string Title => Describe(Cut);
    public static string Describe(Cut c) => c.Reason switch
    {
        CutReason.Manual => "Removed by you",
        CutReason.Still => "Picture stands still",
        _ => c.Label.Length > 0 ? c.Label : "Pause menu"
    };
    public string HelpText => (Cut.Reason switch
    {
        CutReason.Manual => "You marked and removed this part.",
        CutReason.Still => "Nothing moves here, so it looks like a paused game.",
        _ => "This looks like a menu or map."
    }) + (Cut.Enabled ? "" : " It stays in the video.") + "\nClick to go there, double-click to watch the join. The box on the right decides whether it is removed.";
    public string Times => $"{Format.Time(offsetMs + Cut.StartMs, true)}  ·  {Cut.LengthMs / 1000.0:F1} s{(Cut.Enabled ? "" : Cut.Confidence < 0.7 ? "  ·  not sure" : "  ·  kept")}";
    public bool Enabled { get => Cut.Enabled; set => toggle(this, value); }
}

public partial class MainWindow : Window
{
    private readonly Workspace _ws = new();
    private bool _syncing;                 // true while code, not the user, changes a control
    private string? _playerError;
    private ClipRef? _here;                // the clip under the playhead

    public MainWindow()
    {
        InitializeComponent();
        Strip.Workspace = _ws;

        AddButton.Click += (_, _) => AddRecordings();
        WelcomeAdd.Click += (_, _) => AddRecordings();
        OpenButton.Click += (_, _) => OpenProject();
        SaveButton.Click += (_, _) => SaveProject();
        UndoButton.Click += (_, _) => _ws.Undo();
        RedoButton.Click += (_, _) => _ws.Redo();
        ExportButton.Click += (_, _) => Export();
        UpButton.Click += (_, _) => MoveSelected(-1);
        DownButton.Click += (_, _) => MoveSelected(1);
        SortButton.Click += (_, _) => StatusText.Text = _ws.SortByDate() ? "Sorted by date, oldest first." : "The recordings are already sorted by date.";
        RemoveButton.Click += (_, _) => { if (RecordingList.SelectedItem is RecordingItem i) _ws.RemoveRecording(i); };
        PlayButton.Click += (_, _) => TogglePlay();
        StepButton.Click += (_, _) => Player.Step(1);
        StepBackButton.Click += (_, _) => Player.Step(-1);
        PrevCutButton.Click += (_, _) => JumpCut(-1);
        NextCutButton.Click += (_, _) => JumpCut(1);
        CutButton.Click += (_, _) => RemoveMarked();
        TeachButton.Click += (_, _) => _ = TeachAsync();
        FitButton.Click += (_, _) => Strip.Fit();
        NameClipButton.Click += (_, _) => NameClip(_here);
        ExportClipButton.Click += (_, _) => ExportClip(_here);
        ExplorerButton.Click += (_, _) => { if (_ws.At(Player.PositionMs) is { } at) ShowInExplorer(at.Item); };

        SkipCuts.Click += (_, _) => Player.SkipCuts = SkipCuts.IsChecked == true;
        Volume.ValueChanged += (_, e) => Player.Volume = (float)e.NewValue;
        Player.Volume = (float)Volume.Value;
        Brightness.ValueChanged += (_, _) => Player.WhiteNits = WhiteNits;
        Brightness.MouseDoubleClick += (_, _) => Brightness.Value = 0;

        DetectMenus.Click += (_, _) => DetectionChanged();
        DetectStill.Click += (_, _) => DetectionChanged();
        StillSeconds.ValueChanged += (_, _) => StillText.Text = $"{StillSeconds.Value:0.0} s";
        StillSeconds.LostMouseCapture += (_, _) => DetectionChanged();
        StillText.Text = "2.0 s";

        CutList.SelectionChanged += (_, _) => { if (!_syncing && CutList.SelectedItem is CutRow r) ShowCut(r); };
        CutList.MouseDoubleClick += (_, _) => { if (CutList.SelectedItem is CutRow r) PreviewCut(r); };
        Strip.SeekRequested += (ms, exact) => Player.Seek(ms, exact);
        Strip.CutClicked += (item, cut) => SelectRow(cut);
        Strip.MarkChanged += UpdateButtons;
        Strip.ViewChanged += SyncScroll;
        // A click always goes to the clip, also when it is selected already: the selection follows the playhead.
        ClipList.PreviewMouseLeftButtonUp += (_, e) => { if (RowAt<ClipRow>(e) is { } r) { Player.Seek(r.StartMs, true); Strip.Reveal(r.StartMs, r.StartMs + r.Ref.Clip.LengthMs); } };
        ClipList.MouseDoubleClick += (_, e) => { if (RowAt<ClipRow>(e) is { } r) { Player.Seek(r.StartMs, true); Player.Play(); } };
        // The keyboard's menu key has no mouse position; then the menu is about the playhead.
        Menu(Strip, e => TimelineMenu(e.CursorLeft < 0 ? Player.PositionMs : Strip.MenuMs));
        Menu(ClipList, e => RowAt<ClipRow>(e) is { } r ? ClipMenu(new ContextMenu(), r.Ref) : null);
        Menu(RecordingList, e => RowAt<RecordingItem>(e) is { } r ? RecordingMenu(new ContextMenu(), r) : null);
        // Someone who is watching does not want instructions in front of the picture.
        Player.ToolTipOpening += (_, e) => e.Handled = Player.IsPlaying;
        ToolTipService.SetInitialShowDelay(Player, 1200);
        ToolTipService.SetShowDuration(Player, 8000);
        Scroll.Scroll += (_, e) => { if (!_syncing) Strip.ViewStart = e.NewValue; };

        _ws.Changed += OnChanged;
        _ws.Progressed += OnProgressed;
        _ws.Failed += m => MessageBox.Show(this, m, "PS5 Video Editor", MessageBoxButton.OK, MessageBoxImage.Warning);
        Player.StateChanged += (_, _) => OnPlayerState();
        CompositionTarget.Rendering += (_, _) => Tick();

        PreviewKeyDown += OnKey;
        DragOver += (_, e) => { e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None; e.Handled = true; };
        Drop += (_, e) => { if (e.Data.GetData(DataFormats.FileDrop) is string[] files) OpenPaths(files); };
        Closing += OnClosing;
        Help.Set(Shortcuts, "All shortcuts", AllShortcuts);
        Loaded += (_, _) => { if (!Gpu.IsAvailable(out string why)) StatusText.Text = why; };
        OnChanged();
    }

    /// <summary>Slider in stops: +1 shows the picture twice as bright.</summary>
    private float WhiteNits => ToneMap.DefaultWhiteNits / MathF.Pow(2, (float)Brightness.Value);

    private const string AllShortcuts =
        "Space: play or pause\n← / →: one frame, with Shift 5 seconds\n↑ / ↓: previous or next removed part\nHome / End: start or end\n" +
        "I / O: mark the start or end of a part\nX or Delete: remove the marked part, or keep the selected one\nEsc: forget the mark\nT: teach the marked part as a menu\n" +
        "N: name the clip under the playhead\nCtrl+Shift+E: export that clip\nCtrl+E: export everything\n+ / −: zoom, F: show the whole timeline\n" +
        "Ctrl+Z / Ctrl+Y: undo or redo\nCtrl+I: add recordings, Ctrl+O: open, Ctrl+S: save";

    // ---- files ----

    public void OpenPaths(IReadOnlyList<string> paths)
    {
        if (paths.FirstOrDefault(p => p.EndsWith(".ps5edit", StringComparison.OrdinalIgnoreCase)) is { } project) { LoadProject(project); return; }
        var files = paths.SelectMany(p => Directory.Exists(p) ? Directory.GetFiles(p, "*.webm") : [p]).Where(p => p.EndsWith(".webm", StringComparison.OrdinalIgnoreCase)).ToList();
        if (files.Count > 0) _ws.AddFiles(files);
        else if (paths.Count > 0) StatusText.Text = "Only .webm recordings can be added.";
    }

    private void AddRecordings()
    {
        var d = new OpenFileDialog { Filter = "PS5 recordings|*.webm", Multiselect = true, Title = "Add recordings" };
        if (d.ShowDialog(this) == true) _ws.AddFiles(d.FileNames);
    }

    private void OpenProject()
    {
        if (!ConfirmDiscard()) return;
        var d = new OpenFileDialog { Filter = "PS5 Video Editor project|*.ps5edit" };
        if (d.ShowDialog(this) == true) LoadProject(d.FileName);
    }

    private void LoadProject(string path)
    {
        try { _ws.Open(path); }
        catch (Exception e) when (e is IOException or InvalidDataException or System.Text.Json.JsonException or NotSupportedException)
        { MessageBox.Show(this, $"The project could not be opened. {e.Message}", Title, MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private bool SaveProject()
    {
        if (_ws.Items.Count == 0) return true;
        string? path = _ws.ProjectPath;
        if (path is null)
        {
            var d = new SaveFileDialog { Filter = "PS5 Video Editor project|*.ps5edit", FileName = _ws.Items[0].Name, InitialDirectory = Path.GetDirectoryName(_ws.Items[0].File.Path) };
            if (d.ShowDialog(this) != true) return false;
            path = d.FileName;
        }
        try { _ws.Save(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { MessageBox.Show(this, $"The project could not be saved. {e.Message}", Title, MessageBoxButton.OK, MessageBoxImage.Warning); return false; }
        StatusText.Text = $"Saved {Path.GetFileName(path)}";
        return true;
    }

    /// <summary>Only asks when there is manual work to lose; automatic detection can simply be run again.</summary>
    private bool ConfirmDiscard()
    {
        if (!_ws.IsDirty || (_ws.ProjectPath is null && !_ws.Items.Any(i => i.Rec.Names.Count > 0 || i.Rec.Cuts.Any(c => c.Reason == CutReason.Manual)))) return true;
        return MessageBox.Show(this, "Save the changes to this project first?", Title, MessageBoxButton.YesNoCancel, MessageBoxImage.Question) switch
        {
            MessageBoxResult.Yes => SaveProject(),
            MessageBoxResult.No => true,
            _ => false
        };
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (!ConfirmDiscard()) { e.Cancel = true; return; }
        _ws.Reset();
        Player.Dispose();
    }

    private void Export()
    {
        if (_ws.KeptMs == 0) { StatusText.Text = "There is nothing to export."; return; }
        Player.Pause();
        new ExportWindow([.. _ws.Items.SelectMany(i => i.Rec.Kept())], WhiteNits) { Owner = this }.ShowDialog();
    }

    private const string NoClip = "Move the playhead to a clip first: this part is removed.";

    private void ExportClip(ClipRef? clip)
    {
        if (clip is null) { StatusText.Text = NoClip; return; }
        Player.Pause();
        new ExportWindow([clip.Clip.Range], WhiteNits, clip.Clip.Name ?? $"{clip.Item.Title} - clip {clip.Number}") { Owner = this }.ShowDialog();
    }

    private void NameClip(ClipRef? clip)
    {
        if (clip is null) { StatusText.Text = NoClip; return; }
        Player.Pause();
        string? name = AskWindow.Ask(this, "Name clip", "What happens in this clip? The name shows on the timeline and in the list of named clips.", clip.Clip.Name ?? "",
            "Save name", "Gives the clip this name. Leave the field empty to remove the name.");
        if (name is not null) Rename(clip, name);
    }

    private void Rename(ClipRef clip, string name) { if (!_ws.Rename(clip, name)) StatusText.Text = "This clip no longer exists."; }

    private void ShowInExplorer(RecordingItem item)
    {
        if (!Explorer.Show(item.File.Path)) StatusText.Text = $"{Path.GetFileName(item.File.Path)} is no longer in its folder.";
    }

    // ---- state -> screen ----

    /// <summary>More pictures have arrived.</summary>
    private void OnProgressed()
    {
        Strip.Refresh();
        foreach (var i in _ws.Items) i.RefreshPicture();
        foreach (var r in CutList.Items.Cast<PictureRow>().Concat(ClipList.Items.Cast<PictureRow>())) r.RefreshPicture();
    }

    /// <summary>The bar above the timeline, and the selection in the list, follow the clip under the playhead.</summary>
    private void ShowClip(bool always)
    {
        var now = _ws.ClipAt(Player.PositionMs);
        if (!always && now == _here) return;
        _here = now;
        if (now is not null && StatusText.Text == NoClip) StatusText.Text = "";
        bool any = _ws.Items.Count > 0;
        ClipTitle.Text = !any ? "No clips yet" : now is null ? "This part is removed" : $"Clip {now.Number} of {_ws.Clips.Count}{(now.Clip.Name is { } n ? $":  {n}" : "")}";
        ClipInfo.Text = now is null ? "" : $"{Format.Time(now.Clip.LengthMs, true)}  ·  {now.Item.Title}, {now.Item.Recorded}";
        NameClipButton.IsEnabled = ExportClipButton.IsEnabled = now is not null;
        ExplorerButton.IsEnabled = any;
        ClipList.SelectedItem = ClipList.Items.Cast<ClipRow>().FirstOrDefault(r => r.Ref == now);
    }

    private void OnChanged()
    {
        bool any = _ws.Items.Count > 0;
        Welcome.Visibility = any ? Visibility.Collapsed : Visibility.Visible;
        Player.Visibility = any ? Visibility.Visible : Visibility.Hidden;   // the video is a native window and would cover the welcome text
        Player.SetSegments(_ws.Segments());

        _syncing = true;
        var selected = (CutList.SelectedItem as CutRow)?.Cut;
        var recording = RecordingList.SelectedItem;
        RecordingList.ItemsSource = _ws.Items;
        RecordingList.SelectedItem = recording is RecordingItem r && _ws.Items.Contains(r) ? r : _ws.Items.FirstOrDefault();
        var rows = _ws.Items.SelectMany(i => { long offset = _ws.OffsetOf(i); return i.Rec.Cuts.Select(c => new CutRow(i, c, offset, Toggle)); }).ToList();
        CutList.ItemsSource = rows;
        CutList.SelectedItem = rows.FirstOrDefault(x => x.Cut == selected);
        Strip.SelectedCut = (CutList.SelectedItem as CutRow)?.Cut;
        ClipList.ItemsSource = _ws.Clips.Where(c => c.Clip.Name is not null).Select(c => new ClipRow(c, _ws.OffsetOf(c.Item))).ToList();
        ClipsTitle.Text = ClipList.Items.Count > 0 ? $"Named clips ({ClipList.Items.Count})" : "Named clips";
        ClipsInfo.Visibility = ClipList.Items.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        foreach (var i in _ws.Items) i.RefreshPicture();
        ShowClip(true);
        _syncing = false;

        long total = _ws.DurationMs, kept = _ws.KeptMs;
        int on = rows.Count(x => x.Enabled), unsure = rows.Count - on;
        Summary.Text = any ? $"{Format.Time(kept)} of {Format.Time(total)} is kept" : "";
        CutsInfo.Text = !any ? "" : on == 0 && unsure == 0 ? "Nothing is removed yet." : $"{on} removed, {Format.Time(total - kept)} in total{(unsure > 0 ? $". {unsure} kept or not sure: tick to remove." : ".")}";
        TaughtInfo.Text = _ws.Taught.Count > 0 ? "Menus you taught:" : "Another menu to remove? Mark it on the timeline and choose Teach as menu.";
        TaughtList.ItemsSource = _ws.Taught.Select(t => new { Menu = t, Text = $"{t.Name}  ·  found {_ws.CountOf(t.Name)}×" }).ToList();
        ExportButton.IsEnabled = SaveButton.IsEnabled = any;
        SortButton.IsEnabled = _ws.Items.Count > 1;
        Strip.ContentChanged();
        UpdateButtons();
        SyncScroll();
        UpdateHdrBadge();
    }

    private void UpdateButtons() => CutButton.IsEnabled = TeachButton.IsEnabled = Strip.Mark is not null;

    private void UpdateHdrBadge()
    {
        bool hdr = _ws.At(Player.PositionMs)?.Item.File.Video.IsHdr == true;
        HdrText.Text = !hdr ? "SDR" : Player.IsHdrOutput ? "HDR" : "HDR shown as SDR";
        Help.Set(HdrBadge, HdrText.Text, !hdr ? "This recording is for normal screens." : Player.IsHdrOutput ? "Your screen is in HDR mode, so you see the original picture." : "Your screen is not in HDR mode, so the picture is converted for display. The recording itself keeps its HDR.");
        Brightness.IsEnabled = hdr && !Player.IsHdrOutput;
    }

    private void OnPlayerState()
    {
        PlayButton.Content = Player.IsPlaying ? "\uE769" : "\uE768";
        UpdateHdrBadge();
        if (Player.Error is { } e && e != _playerError) StatusText.Text = e;
        _playerError = Player.Error;
    }

    private void Tick()
    {
        if (_ws.Items.Count == 0) return;
        long pos = Player.PositionMs;
        Strip.Position = pos;
        ShowClip(false);
        if (Player.IsPlaying) Strip.Follow();
        string text = $"{Format.Time(pos, true)} / {Format.Time(_ws.DurationMs)}";
        if (TimeText.Text != text) TimeText.Text = text;
    }

    private void SyncScroll()
    {
        _syncing = true;
        double max = Math.Max(0, Strip.Total - Strip.ViewLength);
        Scroll.Maximum = max; Scroll.ViewportSize = Strip.ViewLength; Scroll.LargeChange = Strip.ViewLength * 0.9; Scroll.SmallChange = Strip.ViewLength * 0.1;
        Scroll.Value = Strip.ViewStart;
        Scroll.IsEnabled = max > 1;
        _syncing = false;
    }

    // ---- cuts ----

    private void Toggle(CutRow row, bool on) => _ws.Edit(() => row.Item.Rec.Update(row.Cut, row.Cut with { Enabled = on }));

    private void SelectRow(Cut? cut)
    {
        _syncing = true;
        CutList.SelectedItem = CutList.Items.Cast<CutRow>().FirstOrDefault(r => r.Cut == cut);
        if (CutList.SelectedItem is not null) CutList.ScrollIntoView(CutList.SelectedItem);
        _syncing = false;
        Strip.SelectedCut = cut;
    }

    private void ShowCut(CutRow r)
    {
        Strip.SelectedCut = r.Cut;
        long start = _ws.OffsetOf(r.Item) + r.Cut.StartMs, end = start + r.Cut.LengthMs;
        Strip.Reveal(start, end);
        Player.Seek(start, true);
    }

    /// <summary>Plays the two seconds before a cut and on over the join, the way the export will look.</summary>
    private void PreviewCut(CutRow r)
    {
        Player.Seek(Math.Max(0, _ws.OffsetOf(r.Item) + r.Cut.StartMs - 2000), true);
        Player.Play();
    }

    private void JumpCut(int direction)
    {
        var rows = CutList.Items.Cast<CutRow>().ToList();
        if (rows.Count == 0) return;
        int now = CutList.SelectedIndex;
        if (now >= 0) now = Math.Clamp(now + direction, 0, rows.Count - 1);
        else
        {
            long pos = Player.PositionMs;
            now = direction > 0 ? rows.FindIndex(r => _ws.OffsetOf(r.Item) + r.Cut.StartMs > pos) : rows.FindLastIndex(r => _ws.OffsetOf(r.Item) + r.Cut.StartMs < pos);
            if (now < 0) return;
        }
        CutList.SelectedIndex = now;
        CutList.ScrollIntoView(rows[now]);
    }

    private void RemoveMarked()
    {
        if (Strip.Mark is { } m)
        {
            Strip.SetMark(null, null);
            _ws.Edit(() =>
            {
                long offset = 0;
                foreach (var i in _ws.Items)
                {
                    long a = Math.Max(0, m.Start - offset), b = Math.Min(i.File.DurationMs, m.End - offset);
                    if (a < b) i.Rec.Add(new Cut(a, b, CutReason.Manual, true));
                    offset += i.File.DurationMs;
                }
            });
        }
        else if (CutList.SelectedItem is CutRow r)
        {
            // Your own cut disappears; a detected one is only switched off, so it can be switched on again.
            if (r.Cut.Reason == CutReason.Manual) _ws.Edit(() => r.Item.Rec.Remove(r.Cut)); else Toggle(r, !r.Enabled);
        }
    }

    // ---- right-click menus ----

    private static void Menu(FrameworkElement on, Func<ContextMenuEventArgs, ContextMenu?> build)
    {
        on.ContextMenu = new ContextMenu();   // needed for the opening event to fire at all
        on.ContextMenuOpening += (_, e) => { if (build(e) is { } m) on.ContextMenu = m; else e.Handled = true; };
    }

    /// <summary>The line of a list under the mouse.</summary>
    private static T? RowAt<T>(RoutedEventArgs e) where T : class => (e.OriginalSource as FrameworkElement)?.DataContext as T;

    private static void Add(ContextMenu menu, string text, string help, Action run, string keys = "")
    {
        var item = new MenuItem { Header = text, InputGestureText = keys };
        Help.Set(item, text.TrimEnd('…'), help);
        item.Click += (_, _) => run();
        menu.Items.Add(item);
    }

    private ContextMenu? TimelineMenu(long ms)
    {
        if (_ws.At(ms) is not { } at) return null;
        var menu = new ContextMenu();
        if (Strip.Mark is not null)
        {
            Add(menu, "Remove marked part", "Takes the marked part out of the video.", RemoveMarked, "X");
            Add(menu, "Teach as menu…", "Finds this menu everywhere, in this project and in later ones.", () => _ = TeachAsync(), "T");
        }
        else if (CutList.SelectedItem is CutRow r)   // a right-click on a removed part has selected it
        {
            if (r.Cut.Reason == CutReason.Manual) Add(menu, "Undo this cut", "Puts the part you removed back into the video.", RemoveMarked, "X");
            else if (r.Enabled) Add(menu, "Keep this part", "Puts this part back into the video.", RemoveMarked, "X");
            else Add(menu, "Remove this part", "Takes this part out of the video.", RemoveMarked, "X");
            Add(menu, "Preview the join", "Plays from two seconds before this part, the way the export will look.", () => PreviewCut(r));
        }
        if (menu.Items.Count > 0) menu.Items.Add(new Separator());
        return _ws.ClipAt(ms) is { } clip ? ClipMenu(menu, clip) : RecordingMenu(menu, at.Item);
    }

    private ContextMenu ClipMenu(ContextMenu menu, ClipRef clip)
    {
        if (clip.Clip.Name is null) Add(menu, "Name clip…", "Gives this clip a name. It then shows on the timeline and in the list of named clips.", () => NameClip(clip), "N");
        else
        {
            Add(menu, "Rename clip…", "Changes the name of this clip.", () => NameClip(clip), "N");
            Add(menu, "Remove the name", "Takes the name off this clip. The video itself stays as it is.", () => Rename(clip, ""));
        }
        Add(menu, "Export clip…", "Writes only this clip as a video of its own.", () => ExportClip(clip), "Ctrl+Shift+E");
        return RecordingMenu(menu, clip.Item);
    }

    private ContextMenu RecordingMenu(ContextMenu menu, RecordingItem item)
    {
        Add(menu, "Show in Explorer", $"Opens the folder with {Path.GetFileName(item.File.Path)} selected.", () => ShowInExplorer(item));
        return menu;
    }

    private async Task TeachAsync()
    {
        if (Strip.Mark is not { } m || _ws.At(m.Start) is not { } at) return;
        if (AskWindow.Ask(this, "Teach a menu", "What is this menu called? The marked part should show only the menu.", "Menu", "Find it everywhere",
            "Learns what this menu looks like and removes it from all recordings, now and in later projects.") is not { Length: > 0 } name) return;
        long offset = _ws.OffsetOf(at.Item);
        Strip.SetMark(null, null);
        StatusText.Text = $"Learning \"{name}\"…";
        try
        {
            int places = await _ws.TeachAsync(name, at.Item, m.Start - offset, Math.Min(m.End - offset, at.Item.File.DurationMs));
            StatusText.Text = $"\"{name}\" was found in {places} {(places == 1 ? "place" : "places")}. Check the list on the right; Ctrl+Z puts them back.";
        }
        catch (InvalidOperationException e)
        {
            StatusText.Text = "";
            MessageBox.Show(this, e.Message, "This menu could not be learned", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private async void ForgetMenu(object sender, RoutedEventArgs e) => await _ws.ForgetAsync((MenuTemplate)((Button)sender).Tag);

    private async void DetectionChanged()
    {
        var o = _ws.Options with { DetectMenus = DetectMenus.IsChecked == true, DetectStill = DetectStill.IsChecked == true, MinStillSeconds = StillSeconds.Value };
        if (o == _ws.Options) return;
        _ws.Options = o;
        await _ws.ReevaluateAsync();
    }

    // ---- playback and keys ----

    private void TogglePlay() { if (Player.IsPlaying) Player.Pause(); else Player.Play(); }

    private void MoveSelected(int delta) { if (RecordingList.SelectedItem is RecordingItem i) { _ws.Move(i, delta); RecordingList.SelectedItem = i; } }

    private void OnKey(object sender, KeyEventArgs e)
    {
        bool ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control), shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        Action? run = (e.Key, ctrl) switch
        {
            (Key.Space, false) => TogglePlay,
            (Key.Left, false) => () => { if (shift) Player.Seek(Math.Max(0, Player.PositionMs - 5000), true); else Player.Step(-1); },
            (Key.Right, false) => () => { if (shift) Player.Seek(Player.PositionMs + 5000, true); else Player.Step(1); },
            (Key.Up, false) => () => JumpCut(-1),
            (Key.Down, false) => () => JumpCut(1),
            (Key.Home, false) => () => Player.Seek(0, true),
            (Key.End, false) => () => Player.Seek(Math.Max(0, _ws.DurationMs - 1), true),
            (Key.I, false) => () => Strip.SetMark(Player.PositionMs, Strip.Mark is { } m && m.End > Player.PositionMs ? m.End : _ws.DurationMs),
            (Key.O, false) => () => Strip.SetMark(Strip.Mark is { } m && m.Start < Player.PositionMs ? m.Start : 0, Player.PositionMs),
            (Key.X or Key.Delete, false) => RemoveMarked,
            (Key.Escape, false) => () => Strip.SetMark(null, null),
            (Key.T, false) => () => _ = TeachAsync(),
            (Key.N, false) => () => NameClip(_here),
            (Key.F, false) => Strip.Fit,
            (Key.OemPlus or Key.Add, _) => () => Strip.Zoom(0.7, Strip.ActualWidth / 2),
            (Key.OemMinus or Key.Subtract, _) => () => Strip.Zoom(1 / 0.7, Strip.ActualWidth / 2),
            (Key.Z, true) => shift ? _ws.Redo : _ws.Undo,
            (Key.Y, true) => _ws.Redo,
            (Key.I, true) => AddRecordings,
            (Key.O, true) => OpenProject,
            (Key.S, true) => () => SaveProject(),
            (Key.E, true) => shift ? () => ExportClip(_here) : Export,
            _ => null
        };
        if (run is null) return;
        e.Handled = true;
        run();
    }
}
