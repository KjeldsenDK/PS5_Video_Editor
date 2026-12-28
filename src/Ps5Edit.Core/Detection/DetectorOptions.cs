namespace Ps5Edit.Core.Detection;

public sealed record DetectorOptions
{
    /// <summary>Find stretches where the picture does not change (any game, PS5 system screens).</summary>
    public bool DetectStill { get; init; } = true;
    /// <summary>Find menus known from a <see cref="MenuTemplate"/> (built in or taught).</summary>
    public bool DetectMenus { get; init; } = true;
    public double MinStillSeconds { get; init; } = 2;
    /// <summary>Menu visits shorter than this are left in. 0 = cut every visit that is seen on at least one keyframe.</summary>
    public double MinMenuSeconds { get; init; } = 0;
    /// <summary>
    /// For the caller: ranges below this confidence are suggestions, not cuts. The detector itself returns both.
    /// </summary>
    public double AutoCutConfidence { get; init; } = 0.7;
}
