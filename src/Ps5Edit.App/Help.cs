using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace Ps5Edit.App;

/// <summary>
/// Hover instructions: rest the mouse on a control to read what it is, what it does and which key does the same.
/// In XAML: <c>local:Help.Title="…" local:Help.Text="…" local:Help.Keys="Ctrl+E"</c>. Also shown on disabled controls, to explain why they are.
/// </summary>
public static class Help
{
    public static readonly DependencyProperty TitleProperty = Register("Title"), TextProperty = Register("Text"), KeysProperty = Register("Keys");
    public static string? GetTitle(DependencyObject d) => (string?)d.GetValue(TitleProperty);
    public static void SetTitle(DependencyObject d, string? value) => d.SetValue(TitleProperty, value);
    public static string? GetText(DependencyObject d) => (string?)d.GetValue(TextProperty);
    public static void SetText(DependencyObject d, string? value) => d.SetValue(TextProperty, value);
    public static string? GetKeys(DependencyObject d) => (string?)d.GetValue(KeysProperty);
    public static void SetKeys(DependencyObject d, string? value) => d.SetValue(KeysProperty, value);

    private static DependencyProperty Register(string name) =>
        DependencyProperty.RegisterAttached(name, typeof(string), typeof(Help), new PropertyMetadata(null, (d, _) => { if (d is FrameworkElement e) Update(e); }));

    public static void Set(FrameworkElement e, string title, string text, string? keys = null) { SetTitle(e, title); SetText(e, text); SetKeys(e, keys); }

    private static void Update(FrameworkElement e)
    {
        string title = GetTitle(e) ?? "", text = GetText(e) ?? "";
        e.ToolTip = title.Length + text.Length > 0 ? new ToolTip { Content = Build(title, text, GetKeys(e)) } : null;
        ToolTipService.SetShowOnDisabled(e, true);
        ToolTipService.SetInitialShowDelay(e, 600);
        ToolTipService.SetShowDuration(e, 60_000);
        // The same words for screen readers; buttons with only a symbol have no other name.
        AutomationProperties.SetName(e, title);
        AutomationProperties.SetHelpText(e, text);
    }

    /// <summary>The inside of a hover instruction.</summary>
    public static FrameworkElement Build(string title, string text, string? keys)
    {
        var panel = new StackPanel { MaxWidth = 330, Margin = new Thickness(2) };
        void Line(string s, double top, Action<TextBlock> style)
        {
            if (s.Length == 0) return;
            var t = new TextBlock { Text = s, TextWrapping = TextWrapping.Wrap, FontSize = 12.5, Margin = new Thickness(0, panel.Children.Count > 0 ? top : 0, 0, 0) };
            style(t);
            panel.Children.Add(t);
        }
        Line(title, 0, t => { t.FontWeight = FontWeights.SemiBold; t.FontSize = 13; });
        Line(text, 3, _ => { });
        Line(keys ?? "", 6, t => t.Foreground = KeyBrush);
        return panel;
    }

    private static readonly Brush KeyBrush = Frozen(Color.FromRgb(0x6C, 0xB2, 0xFF));
    private static SolidColorBrush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
}
