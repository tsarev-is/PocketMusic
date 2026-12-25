namespace PocketMusic.Player;

/// <summary>
/// The volume of the player itself, on devices where the app keeps it instead of the system.
/// </summary>
public interface IPlayerVolume
{
    /// <summary>
    /// The volume from 0 to 1.
    /// </summary>
    double Volume { get; set; }

    /// <summary>
    /// Raised when the volume changed.
    /// </summary>
    event Action? VolumeChanged;
}
