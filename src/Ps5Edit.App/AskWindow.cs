using System.Windows;
using System.Windows.Controls;

namespace Ps5Edit.App;

/// <summary>Asks for one line of text, such as the name of a clip.</summary>
public sealed class AskWindow : Window
{
    private readonly TextBox _box;

    /// <summary>The trimmed answer, which may be empty; null when cancelled.</summary>
    public static string? Ask(Window owner, string title, string question, string text, string accept, string acceptHelp)
    {
        var w = new AskWindow(owner.Background, title, question, text, accept, acceptHelp) { Owner = owner, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        return w.ShowDialog() == true ? w.Answer : null;
    }

    public string Answer => _box.Text.Trim();

    public AskWindow(System.Windows.Media.Brush background, string title, string question, string text, string accept, string acceptHelp)
    {
        (Title, Background, SizeToContent, ResizeMode, ShowInTaskbar) = (title, background, SizeToContent.WidthAndHeight, ResizeMode.NoResize, false);
        var padding = new Thickness(18, 6, 18, 6);
        _box = new TextBox { Text = text, MinWidth = 360, MaxLength = 80, Margin = new Thickness(0, 10, 0, 16) };
        var ok = new Button { Content = accept, IsDefault = true, Padding = padding };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Margin = new Thickness(8, 0, 0, 0), Padding = padding };
        Help.Set(_box, "Name", "Type the name here, up to 80 characters.");
        Help.Set(ok, accept, acceptHelp, "Enter");
        Help.Set(cancel, "Cancel", "Closes this window without changing anything.", "Esc");
        ok.Click += (_, _) => DialogResult = true;
        Loaded += (_, _) => { _box.Focus(); _box.SelectAll(); };
        var all = new StackPanel
        {
            Margin = new Thickness(20),
            Children =
            {
                new TextBlock { Text = question, TextWrapping = TextWrapping.Wrap, MaxWidth = 380, HorizontalAlignment = HorizontalAlignment.Left },
                _box,
                new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Children = { ok, cancel } }
            }
        };
        Help.Set(all, title, "Type a name and press Enter, or press Esc to leave everything as it is.");
        Content = all;
    }
}
