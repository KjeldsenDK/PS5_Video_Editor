using System.IO;
using System.Windows;

namespace Ps5Edit.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += (_, x) =>
        {
            // Keep the edit alive: tell the user and carry on. The details go to a log for bug reports.
            try { File.AppendAllText(Path.Combine(Workspace.AppFolder, "errors.log"), $"{DateTime.Now:s} {x.Exception}\n\n"); } catch (IOException) { }
            MessageBox.Show(x.Exception.Message, "Something went wrong", MessageBoxButton.OK, MessageBoxImage.Warning);
            x.Handled = true;
        };
        var w = new MainWindow();
        MainWindow = w;
        w.Show();
        w.OpenPaths(e.Args);
    }
}
