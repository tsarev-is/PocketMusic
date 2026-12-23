namespace PocketMusic.Core.Playback;

/// <summary>
/// Provides playback metadata, track visibility and access to local media.
/// </summary>
public interface IPlaybackCatalogue
{
    bool CanReadFiles { get; }
    IReadOnlySet<long> ExcludedTracks();

    /// <summary>
    /// The tracks the owner answered with «Меньше такого» and the ones of excluded artists: what the app has chosen passes over them.
    /// </summary>
    /// <returns>
    /// The tracks, those outside the collection by their negative numbers.
    /// </returns>
    IReadOnlySet<long> DislikedTracks();

    /// <summary>
    /// The tracks of excluded artists among <see cref="DislikedTracks"/>, which have a mark of their own.
    /// </summary>
    /// <returns>
    /// The tracks, those outside the collection by their negative numbers.
    /// </returns>
    IReadOnlySet<long> TracksOfExcludedArtists() => new HashSet<long>();
    IReadOnlyDictionary<long, PlaybackTrack> GetTracks(IReadOnlyList<long> trackIds);
    bool FileExists(string path);
    Task RescanAsync();
}
