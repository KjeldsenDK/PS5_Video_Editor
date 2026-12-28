using System.Diagnostics;
using System.IO;

namespace Ps5Edit.App;

internal static class Explorer
{
    /// <summary>Opens the folder of a file with the file selected. Returns false when the file is gone.</summary>
    public static bool Show(string path)
    {
        if (!File.Exists(path)) return false;
        using var p = Process.Start("explorer.exe", $"/select,\"{path}\"");
        return true;
    }
}
