using PocketMusic.Core.DataSafety.Restore;

namespace PocketMusic.Core.Playback;

/// <summary>
/// The player of this device with everything it can do.
/// </summary>
public interface ILocalPlayer : IPlaybackService, IPreviewPlayback, IRadioPlayback, IPodcastPlayback, IQueueTransfer, IPlaybackReset
{
    /// <summary>
    /// Ends whatever sounds here and leaves the queue paused at its place.
    /// </summary>
    /// <returns>
    /// A task that ends when it is silent.
    /// </returns>
    Task RestAsync();

    /// <summary>
    /// Goes on with a queue of another device, whatever is played here.
    /// </summary>
    /// <param name="queue">
    /// The queue and the place in it.
    /// </param>
    /// <param name="play">
    /// Whether it sounds at once.
    /// </param>
    /// <returns>
    /// Whether it is there now.
    /// </returns>
    Task<bool> GoOnAsync(PlaybackSnapshot queue, bool play);
}

/// <summary>
/// A player another device can control.
/// </summary>
public interface IControlledPlayer : ILocalPlayer
{
    /// <summary>
    /// Gets the volume, from 0 to 1.
    /// </summary>
    double Volume { get; }

    /// <summary>
    /// Sets the volume from any thread.
    /// </summary>
    /// <param name="volume">
    /// From 0 to 1.
    /// </param>
    /// <returns>
    /// A task that ends when it is set.
    /// </returns>
    Task SetVolumeAsync(double volume);

    /// <summary>
    /// Raised when the volume or, by a seek, the position changed.
    /// </summary>
    event Action? Moved;

    /// <summary>
    /// Reads the state together with the exact position.
    /// </summary>
    /// <returns>
    /// Both of one moment.
    /// </returns>
    Task<(PlaybackState State, long PositionMs)> ReadAsync();
}
