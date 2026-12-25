namespace PocketMusic.Core.Playback;

/// <summary>
/// Puts the queue of another device into the player.
/// </summary>
public interface IQueueTransfer
{
    /// <summary>
    /// Replaces the queue, paused at the second the other device was at. While music plays, or a station, an episode or a preview is open, nothing happens.
    /// </summary>
    /// <param name="queue">
    /// The queue with the numbers this library knows the tracks by.
    /// </param>
    /// <returns>
    /// Whether it is in the player, and written down.
    /// </returns>
    Task<bool> TakeOverAsync(PlaybackSnapshot queue);
}
