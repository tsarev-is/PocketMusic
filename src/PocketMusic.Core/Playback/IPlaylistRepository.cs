namespace PocketMusic.Core.Playback;

/// <summary>
/// The playlist persistence port supplied by the library UI change.
/// </summary>
public interface IPlaylistRepository
{
    /// <summary>
    /// Creates a named playlist from track IDs in playback order.
    /// </summary>
    Task CreateAsync(string name, IReadOnlyList<long> trackIds);
}
