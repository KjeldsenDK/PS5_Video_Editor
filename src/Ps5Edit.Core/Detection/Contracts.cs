namespace Ps5Edit.Core.Detection;

public enum CutReason
{
    /// <summary>Added by hand.</summary>
    Manual,
    /// <summary>Game pause menu / map / options, including the blank fades right before and after it.</summary>
    PauseMenu,
    /// <summary>PS5 system screen or a menu taught by the user.</summary>
    TaughtMenu,
    /// <summary>The picture does not change.</summary>
    Still
}

/// <param name="StartMs">First frame to remove.</param>
/// <param name="EndMs">Exclusive end: the first frame to keep again. Always a keyframe time (or the end of the file).</param>
/// <param name="Confidence">0..1. Ranges below the auto-cut threshold are shown as suggestions only.</param>
public sealed record DetectedRange(long StartMs, long EndMs, CutReason Reason, double Confidence, string Label);
