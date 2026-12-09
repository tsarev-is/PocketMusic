namespace PocketMusic.Core.Playback;

/// <summary>
/// Reads and writes persistent playback checkpoints.
/// </summary>
public interface IPlaybackSnapshotStore
{
    /// <summary>
    /// Reads one consistent checkpoint.
    /// </summary>
    Task<PlaybackSnapshot> ReadAsync();
    /// <summary>
    /// Saves the checkpoint and replaces the queue entries when requested.
    /// </summary>
    Task SaveAsync(PlaybackSnapshot snapshot, bool writeQueue);
}
