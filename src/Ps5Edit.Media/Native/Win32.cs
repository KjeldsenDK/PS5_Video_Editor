using System.Runtime.InteropServices;

namespace Ps5Edit.Media.Native;

internal static unsafe partial class Win32
{
    public const uint WmSize = 0x05, WmPaint = 0x0F, WmEraseBackground = 0x14, WmHitTest = 0x84;
    public const nint HitTransparent = -1;
    public const uint StyleChildVisible = 0x40000000 | 0x10000000 | 0x04000000;   // WS_CHILD | WS_VISIBLE | WS_CLIPSIBLINGS

    [StructLayout(LayoutKind.Sequential)]
    public struct Rect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    public struct WindowClass // WNDCLASSEXW
    {
        public uint Size, Style;
        public delegate* unmanaged[Stdcall]<nint, uint, nint, nint, nint> WndProc;
        public int ClassExtra, WindowExtra;
        public nint Instance, Icon, Cursor, Background;
        public char* MenuName, ClassName;
        public nint IconSmall;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public uint Size; public Rect Monitor, Work; public uint Flags; public fixed char Device[32]; }

    /// <summary>DEVMODEW: only the display frequency is read, at byte 184 of 220.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 220)]
    private struct DevMode { [FieldOffset(68)] public ushort Size; [FieldOffset(184)] public uint Frequency; }

    [LibraryImport("user32.dll")] public static partial ushort RegisterClassExW(in WindowClass wc);
    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    public static partial nint CreateWindowExW(uint exStyle, string className, string? title, uint style, int x, int y, int w, int h, nint parent, nint menu, nint instance, nint param);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool DestroyWindow(nint hwnd);
    [LibraryImport("user32.dll")] public static partial nint DefWindowProcW(nint hwnd, uint msg, nint w, nint l);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool GetClientRect(nint hwnd, out Rect rect);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool IsWindowVisible(nint hwnd);
    [LibraryImport("user32.dll")] public static partial nint MonitorFromWindow(nint hwnd, uint flags);
    [LibraryImport("user32.dll")] private static partial int GetMonitorInfoW(nint monitor, MonitorInfo* info);
    [LibraryImport("user32.dll")] private static partial int EnumDisplaySettingsW(char* device, int mode, DevMode* dm);
    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)] public static partial nint GetModuleHandleW(string? name);

    [LibraryImport("kernel32.dll")] public static partial uint WaitForSingleObject(nint handle, uint ms);
    [LibraryImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool CloseHandle(nint handle);

    /// <summary>Refresh rate in Hz (59 stands for 59.94), 60 when unknown.</summary>
    public static double RefreshRate(nint monitor)
    {
        var mi = new MonitorInfo { Size = (uint)sizeof(MonitorInfo) };
        var dm = new DevMode { Size = (ushort)sizeof(DevMode) };
        if (GetMonitorInfoW(monitor, &mi) == 0 || EnumDisplaySettingsW(mi.Device, -1 /* current */, &dm) == 0 || dm.Frequency < 20) return 60;
        return dm.Frequency % 10 == 9 ? dm.Frequency + 0.94 : dm.Frequency;
    }
}
