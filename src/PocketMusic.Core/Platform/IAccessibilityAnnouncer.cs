namespace PocketMusic.Core.Platform;

/// <summary>
/// Speaks a short message through the screen reader (TalkBack), if one is running.
/// </summary>
public interface IAccessibilityAnnouncer
{
    /// <summary>
    /// Announces <paramref name="message"/> once.
    /// </summary>
    /// <param name="message">
    /// Text to speak.
    /// </param>
    void Announce(string message);
}
