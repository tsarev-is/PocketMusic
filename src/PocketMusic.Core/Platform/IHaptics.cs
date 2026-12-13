namespace PocketMusic.Core.Platform;

/// <summary>
/// Plays tactile feedback in response to a UI gesture.
/// </summary>
public interface IHaptics
{
    /// <summary>
    /// Requests the platform effect for the given interaction.
    /// </summary>
    void Perform(Haptic feedback);
}
