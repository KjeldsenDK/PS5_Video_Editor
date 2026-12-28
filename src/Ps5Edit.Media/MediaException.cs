namespace Ps5Edit.Media;

/// <summary>An error whose message can be shown to the user.</summary>
public class MediaException(string message) : Exception(message);
