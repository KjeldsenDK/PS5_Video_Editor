using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace Ps5Edit.MediaTest;

/// <summary>Copies a rectangle of the desktop, to prove that the picture really reaches the screen.</summary>
internal static partial class ScreenShot
{
    [LibraryImport("user32.dll")] private static partial nint GetDC(nint hwnd);
    [LibraryImport("user32.dll")] private static partial int ReleaseDC(nint hwnd, nint dc);
    [LibraryImport("gdi32.dll")] private static partial nint CreateCompatibleDC(nint dc);
    [LibraryImport("gdi32.dll")] private static partial nint CreateCompatibleBitmap(nint dc, int w, int h);
    [LibraryImport("gdi32.dll")] private static partial nint SelectObject(nint dc, nint obj);
    [LibraryImport("gdi32.dll")] private static partial int BitBlt(nint dst, int x, int y, int w, int h, nint src, int sx, int sy, uint op);
    [LibraryImport("gdi32.dll")] private static partial int DeleteObject(nint obj);
    [LibraryImport("gdi32.dll")] private static partial int DeleteDC(nint dc);

    [StructLayout(LayoutKind.Sequential)] private struct Pixel { public int X, Y; }
    [LibraryImport("user32.dll")] private static partial nint WindowFromPoint(Pixel p);

    /// <summary>The window that gets the mouse at a screen position.</summary>
    public static nint WindowAt(int x, int y) => WindowFromPoint(new Pixel { X = x, Y = y });

    /// <summary>Writes a PNG and returns the mean colour value.</summary>
    public static double Save(string path, int x, int y, int w, int h)
    {
        nint screen = GetDC(0), dc = CreateCompatibleDC(screen), bitmap = CreateCompatibleBitmap(screen, w, h), old = SelectObject(dc, bitmap);
        BitBlt(dc, 0, 0, w, h, screen, x, y, 0x00CC0020 /* copy */);
        SelectObject(dc, old);
        var image = Imaging.CreateBitmapSourceFromHBitmap(bitmap, 0, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(image));
        var pixels = new byte[w * h * 4];
        image.CopyPixels(pixels, w * 4, 0);
        using (var s = File.Create(path)) png.Save(s);
        DeleteObject(bitmap);
        DeleteDC(dc);
        ReleaseDC(0, screen);
        Console.WriteLine($"screenshot: {path}");
        return pixels.Where((_, i) => i % 4 != 3).Average(v => (double)v);
    }
}
