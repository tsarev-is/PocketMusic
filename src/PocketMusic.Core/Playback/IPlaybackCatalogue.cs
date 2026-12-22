namespace PocketMusic.Core.Playback;

/// <summary>
/// Provides playback metadata, track visibility and access to local media.
/// </summary>
public interface IPlaybackCatalogue
{
    bool CanReadFiles { get; }
    IReadOnlySet<long> ExcludedTracks();

    /// <summary>
    /// The tracks the owner answered with «Меньше такого»: what the app has chosen passes over them.
    /// </summary>
    /// <returns>
    /// The tracks, those outside the collection by their negative numbers.
    /// </returns>
    IReadOnlySet<long> DislikedTracks();
    IReadOnlyDictionary<long, PlaybackTrack> GetTracks(IReadOnlyList<long> trackIds);
    bool FileExists(string path);
    Task RescanAsync();
}
