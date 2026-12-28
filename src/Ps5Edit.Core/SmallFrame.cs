namespace Ps5Edit.Core;

/// <summary>
/// A downscaled decoded frame used for analysis and thumbnails. Samples are 10-bit code values (0..1023) in 4:2:0:
/// a full-size luma plane and a half-size interleaved U,V plane. Still PQ/BT.2020 for HDR sources.
/// </summary>
public sealed class SmallFrame(int width, int height)
{
    /// <summary>Size every analysis frame is decoded at.</summary>
    public const int AnalysisWidth = 480, AnalysisHeight = 270;

    public int Width { get; } = width;
    public int Height { get; } = height;
    public ushort[] Y { get; } = new ushort[width * height];
    /// <summary>Interleaved U,V; Width/2 pairs per row, Height/2 rows.</summary>
    public ushort[] UV { get; } = new ushort[width * height / 2];
    /// <summary>Presentation time within the source file.</summary>
    public long TimeMs { get; set; }
    /// <summary>Index of the GOP this frame belongs to.</summary>
    public int GopIndex { get; set; }
}
