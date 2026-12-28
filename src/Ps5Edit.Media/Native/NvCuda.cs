using System.Runtime.InteropServices;

namespace Ps5Edit.Media.Native;

/// <summary>CUDA driver API (nvcuda.dll ships with the NVIDIA driver).</summary>
internal static unsafe partial class NvCuda
{
    private const string Dll = "nvcuda.dll";

    public const int MemHost = 1, MemDevice = 2, MemArray = 3;
    public const uint CtxBlockingSync = 4;

    /// <summary>CUDA_MEMCPY2D_v2.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Memcpy2D
    {
        public nuint SrcXInBytes, SrcY;
        public int SrcMemoryType;
        public void* SrcHost;
        public ulong SrcDevice;
        public nint SrcArray;
        public nuint SrcPitch;
        public nuint DstXInBytes, DstY;
        public int DstMemoryType;
        public void* DstHost;
        public ulong DstDevice;
        public nint DstArray;
        public nuint DstPitch;
        public nuint WidthInBytes, Height;
    }

    [LibraryImport(Dll)] public static partial int cuInit(uint flags);
    [LibraryImport(Dll)] public static partial int cuDeviceGetCount(out int count);
    [LibraryImport(Dll)] public static partial int cuDeviceGet(out int device, int ordinal);
    [LibraryImport(Dll)] public static partial int cuDevicePrimaryCtxSetFlags_v2(int device, uint flags);
    [LibraryImport(Dll)] public static partial int cuDevicePrimaryCtxRetain(out nint context, int device);
    [LibraryImport(Dll)] public static partial int cuCtxSetCurrent(nint context);
    [LibraryImport(Dll)] public static partial int cuMemAllocPitch_v2(out ulong ptr, out nuint pitch, nuint widthInBytes, nuint height, uint elementSize);
    [LibraryImport(Dll)] public static partial int cuMemAlloc_v2(out ulong ptr, nuint bytes);
    [LibraryImport(Dll)] public static partial int cuMemFree_v2(ulong ptr);
    [LibraryImport(Dll)] public static partial int cuMemGetInfo_v2(out nuint free, out nuint total);
    [LibraryImport(Dll)] public static partial int cuMemAllocHost_v2(out void* ptr, nuint bytes);
    [LibraryImport(Dll)] public static partial int cuMemFreeHost(void* ptr);
    [LibraryImport(Dll)] public static partial int cuMemcpy2DAsync_v2(in Memcpy2D copy, nint stream);
    [LibraryImport(Dll)] public static partial int cuStreamCreate(out nint stream, uint flags);
    [LibraryImport(Dll)] public static partial int cuStreamSynchronize(nint stream);
    [LibraryImport(Dll)] public static partial int cuStreamDestroy_v2(nint stream);
    [LibraryImport(Dll)] public static partial int cuModuleLoadData(out nint module, byte* image);
    [LibraryImport(Dll)] public static partial int cuModuleUnload(nint module);
    [LibraryImport(Dll, StringMarshalling = StringMarshalling.Utf8)] public static partial int cuModuleGetFunction(out nint function, nint module, string name);
    [LibraryImport(Dll)] public static partial int cuLaunchKernel(nint function, uint gridX, uint gridY, uint gridZ, uint blockX, uint blockY, uint blockZ,
        uint sharedMemory, nint stream, void** parameters, void** extra);
    [LibraryImport(Dll)] public static partial int cuGetErrorName(int error, out byte* name);
    [LibraryImport(Dll)] public static partial int cuD3D11GetDevice(out int device, nint dxgiAdapter);
    [LibraryImport(Dll)] public static partial int cuGraphicsD3D11RegisterResource(out nint resource, nint d3dResource, uint flags);
    [LibraryImport(Dll)] public static partial int cuGraphicsUnregisterResource(nint resource);
    [LibraryImport(Dll)] public static partial int cuGraphicsMapResources(uint count, nint* resources, nint stream);
    [LibraryImport(Dll)] public static partial int cuGraphicsUnmapResources(uint count, nint* resources, nint stream);
    [LibraryImport(Dll)] public static partial int cuGraphicsSubResourceGetMappedArray(out nint array, nint resource, uint arrayIndex, uint mipLevel);

    /// <summary>Throws a readable exception when a CUDA/NVDEC call failed.</summary>
    public static void Check(int result, string what)
    {
        if (result != 0) throw new MediaException($"The NVIDIA driver could not {what} ({ErrorName(result)}).");
    }

    private static string ErrorName(int result) =>
        cuGetErrorName(result, out byte* name) == 0 && name != null ? Marshal.PtrToStringAnsi((nint)name)! : $"error {result}";
}
