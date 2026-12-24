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

    /// <summary>
    /// Another copy of a track for the time its main file cannot be reached.
    /// </summary>
    /// <param name="trackId">
    /// The track.
    /// </param>
    /// <returns>
    /// The track with the facts of the first copy that opens, or <see langword="null"/> when there is none.
    /// </returns>
    PlaybackTrack? FindOtherCopy(long trackId) => null;

    /// <summary>
    /// The files the library knows for tracks, for the ones whose main file cannot be reached. Whether they are there is not looked at.
    /// </summary>
    /// <param name="trackIds">
    /// The tracks.
    /// </param>
    /// <returns>
    /// The paths of each track, its main file too.
    /// </returns>
    ILookup<long, string> CopiesOf(IReadOnlyList<long> trackIds) => Array.Empty<(long Id, string Path)>().ToLookup(copy => copy.Id, copy => copy.Path);

    Task RescanAsync();
}
