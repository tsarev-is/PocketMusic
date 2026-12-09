namespace PocketMusic.Core.Platform;

/// <summary>
/// Supplies the platform's recommended reading time for a transient message.
/// </summary>
public interface IAccessibilityTimeouts
{
    /// <summary>
    /// Returns the reading time recommended for the supplied default duration.
    /// </summary>
    TimeSpan Recommended(TimeSpan normal);
}
