using Ps5Edit.Core.Webm;

namespace Ps5Edit.Media;

/// <summary>A stretch of a source file. InMs is always a keyframe time for Skip == false. The player's timeline is ALL segments back to back, skipped ones included.</summary>
public sealed record PlaySegment(WebmFile File, long InMs, long OutMs, bool Skip);
