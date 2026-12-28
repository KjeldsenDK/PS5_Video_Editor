using Ps5Edit.Core;

namespace Ps5Edit.Encode;

public enum SdrCodec
{
    H265,
    /// <summary>HEVC Main10, still SDR. Best choice: smooth gradients in dark scenes.</summary>
    H265_10bit,
    /// <summary>Plays everywhere, but needs clearly more bitrate and is limited to 8 bits.</summary>
    H264,
}

public enum SdrQuality { Best, Balanced, Small }

public enum SdrLook
{
    /// <summary>As bright as the HDR original, with highlights rolled off softly.</summary>
    Natural,
    /// <summary>Same highlights, but dark parts are lifted. For night scenes watched in a lit room or on a phone.</summary>
    Brighter,
}

public sealed record SdrExportOptions
{
    public SdrCodec Codec { get; init; } = SdrCodec.H265_10bit;
    public SdrQuality Quality { get; init; } = SdrQuality.Balanced;
    /// <summary>Output height; the width follows the source's aspect ratio. Never scales up.</summary>
    public int Height { get; init; } = 2160;
    public SdrLook Look { get; init; } = SdrLook.Natural;
    /// <summary>Overall brightness, same meaning as <see cref="ToneMap.WhiteNits"/> in the preview: lower is brighter. Ignored for SDR sources.</summary>
    public float WhiteNits { get; init; } = ToneMap.DefaultWhiteNits;
}

/// <param name="Speed">Relative to playback: 1 = real time.</param>
public readonly record struct SdrProgress(double Fraction, double Fps, double Speed, TimeSpan Remaining);
