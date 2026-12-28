using System.Runtime.InteropServices;

// All native libraries used here are Windows or driver files: never load them from the application folder or PATH.
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace Ps5Edit.Media.Native;

/// <summary>Minimal raw COM support: interface pointers are plain <see cref="nint"/>, methods are called through their vtable slot.</summary>
internal static unsafe class Com
{
    /// <summary>Function pointer in vtable slot <paramref name="slot"/> (0..2 are IUnknown).</summary>
    public static void* Fn(nint obj, int slot) => (*(void***)obj)[slot];

    public static void Release(ref nint obj)
    {
        if (obj != 0) Marshal.Release(obj);
        obj = 0;
    }

    public static nint Query(nint obj, in Guid iid, string what)
    {
        Check(Marshal.QueryInterface(obj, in iid, out nint res), what);
        return res;
    }

    public static nint TryQuery(nint obj, in Guid iid) => Marshal.QueryInterface(obj, in iid, out nint res) >= 0 ? res : 0;

    public static void Check(int hr, string what)
    {
        if (hr < 0) throw new MediaException($"Windows could not {what} (0x{hr:X8}).");
    }
}
