namespace PocketMusic.Core.Playback;

/// <summary>
/// Tells which tracks of a list would play now, from the main file or from another copy. The other copies are read once for the whole list, when
/// the first main file cannot be reached.
/// </summary>
/// <param name="catalogue">
/// The library and its files.
/// </param>
/// <param name="trackIds">
/// The tracks of the list.
/// </param>
internal sealed class PlayableFiles(IPlaybackCatalogue catalogue, IEnumerable<long> trackIds)
{
    private ILookup<long, string>? _copies;

    /// <summary>
    /// Whether a track of the list has a file that opens.
    /// </summary>
    /// <param name="trackId">
    /// The track.
    /// </param>
    /// <param name="path">
    /// Its main file.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when one opens.
    /// </returns>
    public bool Has(long trackId, string path) => catalogue.FileExists(path)
        || (_copies ??= catalogue.CopiesOf([.. trackIds.Distinct()]))[trackId].Any(copy => copy != path && catalogue.FileExists(copy));
}
