using Ps5Edit.Core.Webm;
using Ps5Edit.Media.Native;

namespace Ps5Edit.Media;

/// <summary>What a decoded picture is and where it belongs.</summary>
/// <param name="SourceMs">Time within the source file.</param>
/// <param name="FrameMs">Average distance between frames here.</param>
/// <param name="Segment">Index on the timeline; follows edits made while the picture waits.</param>
/// <param name="RunIndex">Index in the play plan.</param>
/// <param name="PlayMs">When to show it, in played time since the last jump (cuts take no time here).</param>
internal sealed record PictureInfo(WebmFile File, long SourceMs, double FrameMs, int Segment, int RunIndex, double PlayMs);

/// <summary>A decoded picture waiting to be shown, in a CUDA buffer that is reused for the next one.</summary>
internal sealed class GpuFrame : IDisposable
{
    private ulong _ptr;
    private nuint _pitch;
    private int _capacityRow, _capacityRows;

    public Surface Surface { get; private set; }
    public PictureInfo Info { get; set; } = null!;

    /// <summary>Copies a decoder surface and waits until the copy is done.</summary>
    public void CopyFrom(Surface s, nint stream)
    {
        int rows = s.ChromaRow + s.ChromaRows;
        if (s.RowBytes > _capacityRow || rows > _capacityRows)
        {
            Dispose();
            NvCuda.Check(NvCuda.cuMemAllocPitch_v2(out _ptr, out _pitch, (nuint)s.RowBytes, (nuint)rows, 4), "reserve video memory");
            (_capacityRow, _capacityRows) = (s.RowBytes, rows);
        }
        var c = new NvCuda.Memcpy2D
        {
            SrcMemoryType = NvCuda.MemDevice, SrcDevice = s.Ptr, SrcPitch = (nuint)s.Pitch,
            DstMemoryType = NvCuda.MemDevice, DstDevice = _ptr, DstPitch = _pitch, WidthInBytes = (nuint)s.RowBytes, Height = (nuint)rows
        };
        NvCuda.Check(NvCuda.cuMemcpy2DAsync_v2(in c, stream), "copy a picture");
        NvCuda.Check(NvCuda.cuStreamSynchronize(stream), "copy a picture");
        Surface = s with { Ptr = _ptr, Pitch = (int)_pitch };
    }

    public void Dispose()
    {
        if (_ptr != 0) NvCuda.cuMemFree_v2(_ptr);
        (_ptr, _capacityRow, _capacityRows) = (0, 0, 0);
    }
}
