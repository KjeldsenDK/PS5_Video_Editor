using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Ps5Edit.EncodeTest;

/// <summary>
/// The processor priority of a program says nothing to the graphics card. When this tool is started with the lowest priority, it asks for the
/// lowest priority there too, so that a game running at the same time comes first.
/// </summary>
internal static partial class Background
{
    [LibraryImport("gdi32.dll")] private static partial int D3DKMTSetProcessSchedulingPriorityClass(nint process, int priority);

    public static void FollowProcessPriority()
    {
        using var self = Process.GetCurrentProcess();
        if (self.PriorityClass != ProcessPriorityClass.Idle) return;
        int status = D3DKMTSetProcessSchedulingPriorityClass(self.Handle, 0 /* idle */);
        Console.WriteLine(status == 0 ? "(lowest priority, also on the graphics card)" : $"(the graphics card priority could not be lowered: 0x{status:X8})");
    }
}
