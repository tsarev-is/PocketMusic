namespace PocketMusic.Core.Platform;

/// <summary>
/// Identifies locations where the system takes precedence over a row gesture.
/// </summary>
public interface IGestureExclusion
{
    /// <summary>
    /// Checks whether the pointer starts inside a system gesture area.
    /// </summary>
    bool Contains(double x, double y);
}
