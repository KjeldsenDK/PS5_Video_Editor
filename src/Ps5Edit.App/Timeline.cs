using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Ps5Edit.Core.Detection;
using Ps5Edit.Core.Project;

namespace Ps5Edit.App;

/// <summary>
/// The filmstrip: recordings back to back, removed parts shaded, every clip with pictures of its own. Content and playhead are separate
/// visuals, so a moving playhead never causes the thumbnails to be redrawn.
/// <para>Ruler drag: scrub. Click: go there. Drag on the strip: mark a stretch. Drag a cut's edge: adjust it. Wheel: zoom. Shift+wheel: scroll.</para>
/// </summary>
public sealed class Timeline : FrameworkElement
{
    private const double RulerHeight = 24, StripTop = RulerHeight + 4, EdgeGrip = 6;
    private static readonly Brush RulerText = Frozen(0xFF8B93A1), Empty = Frozen(0xFF1D212A), CutShade = Frozen(0xB8140A0C), CutBar = Frozen(0xFFFF4D5E),
        SuggestShade = Frozen(0x26F5B83D), SuggestBar = Frozen(0xFFF5B83D), MarkFill = Frozen(0x402F8CFF), MarkBar = Frozen(0xFF2F8CFF), KeepBar = Frozen(0xFF2FBF71), PlayheadBrush = Frozen(0xFFFFFFFF),
        NameFill = Frozen(0xE02F6FD0), NameText = Frozen(0xFFFFFFFF);
    private static readonly Pen TickPen = FrozenPen(0xFF39404C, 1), JoinPen = FrozenPen(0xFF0C0E12, 3), SelectedPen = FrozenPen(0xFFFFFFFF, 2), PlayheadPen = FrozenPen(0xFFFFFFFF, 2), HerePen = FrozenPen(0xFF2FBF71, 2);
    private static readonly Typeface Font = new("Segoe UI");

    private readonly DrawingVisual _content = new(), _playhead = new();
    private bool _contentDirty = true;

    public Timeline()
    {
        AddVisualChild(_content); AddVisualChild(_playhead);
        ClipToBounds = true; Focusable = true;
        CompositionTarget.Rendering += (_, _) => { if (_contentDirty && IsVisible) { _contentDirty = false; DrawContent(); } };
        _helpDelay = new DispatcherTimer(TimeSpan.FromMilliseconds(600), DispatcherPriority.Input, (_, _) => ShowHelp(), Dispatcher) { IsEnabled = false };
        _help = new ToolTip { PlacementTarget = this, Placement = PlacementMode.Mouse };
    }

    protected override int VisualChildrenCount => 2;
    protected override Visual GetVisualChild(int index) => index == 0 ? _content : _playhead;
    protected override void OnRender(DrawingContext dc) => dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize)); // makes the whole area clickable
    protected override void OnRenderSizeChanged(SizeChangedInfo info) { base.OnRenderSizeChanged(info); if (_fitted) Fit(); Refresh(); }

    public Workspace? Workspace { get; set; }
    /// <summary>Playhead moved by the user. The flag is false while dragging (approximate is fine) and true at the end.</summary>
    public event Action<long, bool>? SeekRequested;
    public event Action<RecordingItem, Cut?>? CutClicked;
    public event Action? MarkChanged;
    public event Action? ViewChanged;

    // ---- view ----

    private double _msPerPixel = 100, _viewStart;
    private bool _fitted = true;
    public double ViewStart { get => _viewStart; set { _viewStart = Math.Clamp(value, 0, Math.Max(0, Total - ViewLength)); _fitted = false; Refresh(); ViewChanged?.Invoke(); } }
    public double ViewLength => ActualWidth * _msPerPixel;
    public double Total => Workspace?.DurationMs ?? 0;
    private double X(double ms) => (ms - _viewStart) / _msPerPixel;
    private long Ms(double x) => (long)Math.Clamp(_viewStart + x * _msPerPixel, 0, Total);

    public void Fit()
    {
        if (ActualWidth < 1) return;
        _msPerPixel = Math.Max(1, Total / ActualWidth); _viewStart = 0; _fitted = true;
        Refresh(); ViewChanged?.Invoke();
    }

    public void Zoom(double factor, double atX)
    {
        double at = _viewStart + atX * _msPerPixel;
        _msPerPixel = Math.Clamp(_msPerPixel * factor, 2, Math.Max(2, Total / Math.Max(1, ActualWidth)));
        ViewStart = at - atX * _msPerPixel;
    }

    /// <summary>Scrolls when a stretch is not completely in view; a long one is shown from its start.</summary>
    public void Reveal(long start, long end)
    {
        if (start >= _viewStart && end <= _viewStart + ViewLength) return;
        ViewStart = end - start < ViewLength ? (start + end - ViewLength) / 2 : start - ViewLength * 0.05;
    }

    /// <summary>After recordings were added or removed.</summary>
    public void ContentChanged() { if (_fitted) Fit(); else { ViewStart = _viewStart; _fitted = false; } Refresh(); }
    public void Refresh() { _contentDirty = true; DrawPlayhead(); }

    private long _position;
    public long Position
    {
        get => _position;
        set { if (_position == value) return; _position = value; DrawPlayhead(); }
    }

    /// <summary>Turns the page when the playhead leaves the view during playback.</summary>
    public void Follow()
    {
        double x = X(_position);
        if (_drag == Drag.None && (x > ActualWidth - 8 || x < 0) && !_fitted) ViewStart = _position - ViewLength * 0.08;
    }

    // ---- selection ----

    /// <summary>The marked stretch on the timeline, or null.</summary>
    public (long Start, long End)? Mark { get; private set; }
    public void SetMark(long? start, long? end)
    {
        Mark = start is { } s && end is { } e && s != e ? (Math.Min(s, e), Math.Max(s, e)) : null;
        Refresh(); MarkChanged?.Invoke();
    }
    public Cut? SelectedCut { get; set { field = value; Refresh(); } }

    // ---- drawing ----

    private void DrawPlayhead()
    {
        using var dc = _playhead.RenderOpen();
        if (Total <= 0) return;
        if (Workspace!.ClipAt(_position) is { } here)
        {
            // The clip that the buttons above the timeline work on.
            long offset = Workspace.OffsetOf(here.Item);
            double a = Math.Max(-4, X(offset + here.Clip.StartMs)), b = Math.Min(ActualWidth + 4, X(offset + here.Clip.EndMs));
            if (b - a > 3) dc.DrawRectangle(null, HerePen, new Rect(a + 1, StripTop + 1, b - a - 2, ActualHeight - 8 - StripTop - 2));
        }
        double x = Math.Round(X(_position));
        if (x < -5 || x > ActualWidth + 5) return;
        dc.DrawLine(PlayheadPen, new Point(x, 6), new Point(x, ActualHeight));
        dc.DrawRoundedRectangle(PlayheadBrush, null, new Rect(x - 5, 2, 10, 10), 2, 2);
    }

    private void DrawContent()
    {
        using var dc = _content.RenderOpen();
        if (Workspace is not { } ws || Total <= 0 || ActualWidth < 1) return;
        double stripBottom = ActualHeight - 8, stripHeight = stripBottom - StripTop;
        double tile = Math.Max(24, stripHeight * ThumbStore.Width / ThumbStore.Height);
        long offset = 0;
        foreach (var item in ws.Items)
        {
            double x0 = X(offset), x1 = X(offset + item.File.DurationMs);
            if (x1 > 0 && x0 < ActualWidth)
            {
                dc.PushClip(new RectangleGeometry(new Rect(Math.Max(x0, -5), 0, Math.Min(x1, ActualWidth + 5) - Math.Max(x0, -5), ActualHeight)));
                dc.DrawRectangle(Empty, null, new Rect(Math.Max(0, x0), StripTop, Math.Min(x1, ActualWidth) - Math.Max(0, x0), stripHeight));
                foreach (var p in item.Rec.Pieces()) DrawPictures(dc, item, offset, p.StartMs, p.EndMs, tile, stripHeight);
                dc.DrawRectangle(KeepBar, null, new Rect(Math.Max(0, x0), stripBottom + 2, Math.Min(x1, ActualWidth) - Math.Max(0, x0), 4));
                foreach (var c in item.Rec.Cuts) DrawCut(dc, c, X(offset + c.StartMs), X(offset + c.EndMs), stripHeight, stripBottom);
                foreach (var c in item.Rec.Clips) if (c.Name is not null) DrawName(dc, c.Name, X(offset + c.StartMs), X(offset + c.EndMs));
                dc.Pop();
                dc.DrawLine(JoinPen, new Point(x1, RulerHeight), new Point(x1, ActualHeight));
            }
            offset += item.File.DurationMs;
        }
        if (Mark is { } m)
        {
            var r = new Rect(X(m.Start), StripTop, Math.Max(1, X(m.End) - X(m.Start)), stripHeight);
            dc.DrawRectangle(MarkFill, null, r);
            dc.DrawRectangle(MarkBar, null, new Rect(r.X, StripTop, 2, stripHeight));
            dc.DrawRectangle(MarkBar, null, new Rect(r.Right - 2, StripTop, 2, stripHeight));
        }
        DrawRuler(dc);
    }

    /// <summary>Pictures of one clip or removed part. The row starts at the piece itself, so each has its own picture and they stay put while scrolling.</summary>
    private void DrawPictures(DrawingContext dc, RecordingItem item, long offset, long startMs, long endMs, double tile, double height)
    {
        double a = X(offset + startMs), b = X(offset + endMs), right = Math.Min(b, ActualWidth);
        if (b <= 0 || a >= ActualWidth || b - a < 1) return;
        dc.PushClip(new RectangleGeometry(new Rect(Math.Max(a, -5), StripTop, Math.Min(b, ActualWidth + 5) - Math.Max(a, -5), height)));
        void Draw(double x, double middle) { if (item.PictureAt((long)(middle * _msPerPixel + _viewStart) - offset, startMs, endMs) is { } bmp) dc.DrawImage(bmp, new Rect(x, StripTop, tile, height)); }
        if (b - a < tile) Draw((a + b - tile) / 2, (a + b) / 2);   // narrow: the centre of the picture
        else for (double x = a + Math.Floor(Math.Max(0, -a) / tile) * tile; x < right; x += tile) Draw(x, (x + Math.Min(x + tile, b)) / 2);
        dc.Pop();
    }

    private void DrawName(DrawingContext dc, string name, double a, double b)
    {
        double left = Math.Max(a, 0) + 4, room = Math.Min(b, ActualWidth) - left - 4;
        if (room < 22) return;   // the list of named clips still shows it
        var text = new FormattedText(name, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Font, 12, NameText, VisualTreeHelper.GetDpi(this).PixelsPerDip)
            { MaxTextWidth = room - 10, MaxLineCount = 1, Trimming = TextTrimming.CharacterEllipsis };
        dc.DrawRoundedRectangle(NameFill, null, new Rect(left, StripTop + 5, text.WidthIncludingTrailingWhitespace + 10, text.Height + 4), 3, 3);
        dc.DrawText(text, new Point(left + 5, StripTop + 7));
    }

    private void DrawCut(DrawingContext dc, Cut c, double a, double b, double stripHeight, double stripBottom)
    {
        if (b < 0 || a > ActualWidth) return;
        var r = new Rect(a, StripTop, Math.Max(2, b - a), stripHeight);   // short pauses stay visible when zoomed out
        dc.DrawRectangle(c.Enabled ? CutShade : SuggestShade, null, r);
        dc.DrawRectangle(c.Enabled ? CutBar : SuggestBar, null, new Rect(r.X, stripBottom + 2, r.Width, 4));
        dc.DrawRectangle(c.Enabled ? CutBar : SuggestBar, null, new Rect(r.X, StripTop, r.Width, 2));
        if (c == SelectedCut) dc.DrawRectangle(null, SelectedPen, r);
    }

    private void DrawRuler(DrawingContext dc)
    {
        double[] steps = [100, 200, 500, 1000, 2000, 5000, 10_000, 15_000, 30_000, 60_000, 120_000, 300_000, 600_000, 1_800_000, 3_600_000];
        double step = steps.FirstOrDefault(s => s / _msPerPixel >= 80, steps[^1]);
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        for (double t = Math.Floor(_viewStart / step) * step; t <= Math.Min(Total, _viewStart + ViewLength); t += step)
        {
            double x = Math.Round(X(t)) + 0.5;
            dc.DrawLine(TickPen, new Point(x, 14), new Point(x, RulerHeight));
            dc.DrawText(new FormattedText(Format.Time((long)t, step < 1000), CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Font, 11, RulerText, dpi), new Point(x + 4, 6));
        }
    }

    // ---- mouse ----

    private enum Drag { None, Scrub, Mark, CutStart, CutEnd }
    private Drag _drag;
    private double _downX;
    private (RecordingItem Item, Cut Cut, long Offset) _grab;
    private Cut? _live;

    private bool _marking;

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        HideHelp();
        if (Workspace is null || Total <= 0) return;
        Focus();
        Down(e.GetPosition(this));
        CaptureMouse();
    }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        var p = e.GetPosition(this);
        Move(p);
        if (_drag == Drag.None) Hover(p); else HideHelp();
    }
    protected override void OnMouseLeave(MouseEventArgs e) => HideHelp();
    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        Up(e.GetPosition(this));
        ReleaseMouseCapture();
    }

    private void Down(Point p)
    {
        _downX = p.X;
        if (p.Y < RulerHeight) { _drag = Drag.Scrub; SeekRequested?.Invoke(Ms(p.X), false); }
        else if (Edge(p.X) is { } g) { _grab = (g.Item, g.Cut, g.Offset); _live = g.Cut; _drag = g.IsStart ? Drag.CutStart : Drag.CutEnd; }
        else _drag = Drag.Mark;
    }

    private void Move(Point p)
    {
        switch (_drag)
        {
            case Drag.None: Cursor = p.Y >= RulerHeight && Edge(p.X) is not null ? Cursors.SizeWE : p.Y < RulerHeight ? Cursors.Hand : Cursors.Arrow; break;
            case Drag.Scrub: SeekRequested?.Invoke(Ms(p.X), false); break;
            case Drag.Mark when _marking || Math.Abs(p.X - _downX) > 4:
                _marking = true;
                SetMark(Ms(_downX), Ms(p.X));
                break;
            case Drag.CutStart or Drag.CutEnd:
                long ms = Math.Clamp(Ms(p.X) - _grab.Offset, 0, _grab.Item.File.DurationMs);
                // Ends jump between keyframes, because only there can the video start again.
                var c = _grab.Cut;
                _live = _drag == Drag.CutStart ? c with { StartMs = Math.Min(ms, c.EndMs - 1) } : c with { EndMs = Math.Max(_grab.Item.Rec.NearestStart(ms), c.StartMs + 1) };
                SetMark(_grab.Offset + _live.StartMs, _grab.Offset + _live.EndMs);
                SeekRequested?.Invoke(_grab.Offset + (_drag == Drag.CutStart ? _live.StartMs : _live.EndMs), false);
                break;
        }
    }

    private void Up(Point p)
    {
        var drag = _drag;
        _drag = Drag.None;
        switch (drag)
        {
            case Drag.Scrub: SeekRequested?.Invoke(Ms(p.X), true); break;
            case Drag.Mark when !_marking:
                SetMark(null, null);
                SeekRequested?.Invoke(Ms(p.X), true);
                if (HitCut(p.X) is { } hit) CutClicked?.Invoke(hit.Item, hit.Cut);
                else if (Workspace?.At(Ms(p.X)) is { } at) CutClicked?.Invoke(at.Item, null);
                break;
            case Drag.CutStart or Drag.CutEnd:
                SetMark(null, null);
                var (item, old, now) = (_grab.Item, _grab.Cut, _live!);
                if (now != old && item.Rec.Cuts.Contains(old)) { Workspace!.Edit(() => item.Rec.Update(old, now)); CutClicked?.Invoke(item, item.Rec.Cuts.FirstOrDefault(c => c.StartMs == now.StartMs)); }
                break;
        }
        _marking = false;
    }

    /// <summary>Where the right mouse button was pressed: what a menu is about.</summary>
    public long MenuMs { get; private set; }

    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e) { HideHelp(); RightDown(e.GetPosition(this)); }

    private void RightDown(Point p)
    {
        MenuMs = Ms(p.X);
        if (HitCut(p.X) is { } hit) CutClicked?.Invoke(hit.Item, hit.Cut);
        else if (Workspace?.At(MenuMs) is { } at) CutClicked?.Invoke(at.Item, null);
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        HideHelp();
        if (Total <= 0) return;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) ViewStart = _viewStart - e.Delta / 120.0 * ViewLength * 0.15;
        else Zoom(Math.Pow(0.8, e.Delta / 120.0), e.GetPosition(this).X);
        e.Handled = true;
    }

    private (RecordingItem Item, Cut Cut)? HitCut(double x)
    {
        if (Workspace?.At(Ms(x)) is not { } at) return null;
        double slack = 2 * _msPerPixel;  // the drawn minimum width
        return at.Item.Rec.Cuts.FirstOrDefault(c => at.SourceMs >= c.StartMs && at.SourceMs < Math.Max(c.EndMs, c.StartMs + slack)) is { } c ? (at.Item, c) : null;
    }

    private (RecordingItem Item, Cut Cut, long Offset, bool IsStart)? Edge(double x)
    {
        if (Workspace is null) return null;
        long offset = 0;
        foreach (var i in Workspace.Items)
        {
            foreach (var c in i.Rec.Cuts)
            {
                double a = X(offset + c.StartMs), b = X(offset + c.EndMs);
                if (b - a < 3 * EdgeGrip) continue;  // too small to aim at: zoom in first
                if (Math.Abs(x - a) <= EdgeGrip) return (i, c, offset, true);
                if (Math.Abs(x - b) <= EdgeGrip) return (i, c, offset, false);
            }
            offset += i.File.DurationMs;
        }
        return null;
    }

    // ---- hover help: one element, but each part of it has its own explanation ----

    private readonly ToolTip _help;
    private readonly DispatcherTimer _helpDelay;
    private Point _hover;
    private object? _helpAbout;

    private void Hover(Point p)
    {
        if (_help.IsOpen && (_hover - p).Length < 40 && Equals(Explain(p).About, _helpAbout)) return;
        HideHelp();
        _hover = p;
        _helpDelay.Start();
    }

    private void HideHelp() { _helpDelay.Stop(); _help.IsOpen = false; }

    private void ShowHelp()
    {
        _helpDelay.Stop();
        if (_drag != Drag.None || ContextMenu?.IsOpen == true) return;
        var (about, title, text, keys) = Explain(_hover);
        _helpAbout = about;
        _help.Content = Help.Build(title, text, keys);
        _help.IsOpen = true;
    }

    private (object About, string Title, string Text, string? Keys) Explain(Point p)
    {
        const string wheel = "Wheel: zoom   Shift+wheel: scroll";
        if (Workspace is not { } ws || Total <= 0) return ("empty", "Timeline", "Your recordings appear here, one after the other. Add some with the button at the top left, or drop them on this window.", null);
        if (p.Y < RulerHeight) return ("ruler", "Time ruler", "Click or drag here to move the playhead and look through the video quickly.", wheel);
        if (Edge(p.X) is not null) return ("edge", "Edge of a removed part", "Drag it to remove more or less. The end moves in steps of about half a second, because the video can only start again at certain pictures.", null);
        long ms = Ms(p.X);
        if (Mark is { } m && ms >= m.Start && ms <= m.End)
            return ("mark", $"Marked part, {Format.Time(m.End - m.Start, true)}", "Remove it from the video, or teach it as a menu so the same menu is found everywhere.", "X: remove   T: teach as menu   Esc: forget the mark");
        if (HitCut(p.X) is { } hit)
        {
            var c = hit.Cut;
            string what = CutRow.Describe(c), length = Format.Time(c.LengthMs, true);
            return c.Enabled ? (c, $"Removed: {what}, {length}", "Not in the exported video. Click to select it, drag its edges to change it, right-click to keep it.", "X: keep the selected part")
                : (c, $"Kept: {what}, {length}", "This was found but stays in the video. Click to select it, right-click to remove it.", "X: remove the selected part");
        }
        if (ws.ClipAt(ms) is not { } clip) return ("gap", "Removed", "This short stretch is not in the exported video.", null);
        return (clip, $"Clip {clip.Number} of {ws.Clips.Count}{(clip.Clip.Name is { } n ? $": {n}" : "")}, {Format.Time(clip.Clip.LengthMs, true)}",
            $"From {clip.Item.Title}, {clip.Item.Recorded}.\nClick to put the playhead here. Drag to mark a part. Right-click to name or export this clip, or to find its file.", wheel);
    }

    private static SolidColorBrush Frozen(uint argb)
    {
        var b = new SolidColorBrush(Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb));
        b.Freeze();
        return b;
    }
    private static Pen FrozenPen(uint argb, double w) { var p = new Pen(Frozen(argb), w); p.Freeze(); return p; }
}
