namespace PocketMusic.Core.Platform;

/// <summary>
/// Exposes the current animation preference and changes to it.
/// </summary>
public interface IMotionPreferences
{
    /// <summary>
    /// Indicates whether animated feedback can play.
    /// </summary>
    bool AnimationsEnabled { get; }

    /// <summary>
    /// Raised when controls need to reevaluate their animation state.
    /// </summary>
    event Action? Changed;
}
