namespace PocketMusic.Core.Recommendations.Ranking;

/// <summary>
/// The simple variety of v1: never two tracks of one artist in a row, and quotas for an artist and an album. When the pool cannot keep
/// the rule, the list gets shorter.
/// </summary>
internal static class Diversifier
{
    /// <summary>
    /// Takes the best tracks that keep the rules.
    /// </summary>
    /// <param name="ranked">
    /// The candidates, best first.
    /// </param>
    /// <param name="count">
    /// How many tracks the list wants.
    /// </param>
    /// <param name="perArtist">
    /// How many tracks one artist may have.
    /// </param>
    /// <param name="perAlbum">
    /// How many tracks one album may have.
    /// </param>
    /// <param name="previousArtists">
    /// The artists of the track that plays before the list.
    /// </param>
    /// <returns>
    /// The list in the order it plays.
    /// </returns>
    internal static List<RankedTrack> Arrange(IReadOnlyList<RankedTrack> ranked, int count, int perArtist = int.MaxValue, int perAlbum = int.MaxValue,
        IReadOnlyList<long>? previousArtists = null)
    {
        var left = new LinkedList<RankedTrack>(ranked);
        var artists = new Dictionary<long, int>();
        var albums = new Dictionary<long, int>();
        var result = new List<RankedTrack>(Math.Min(count, ranked.Count));
        var previous = previousArtists ?? [];
        while (result.Count < count)
        {
            var node = left.First;
            while (node is not null && node.Value.Track.ArtistIds.Any(previous.Contains))
            {
                node = node.Next;
            }

            if (node is null)
            {
                break;
            }

            var track = node.Value.Track;
            left.Remove(node);
            if (track.ArtistIds.Any(id => artists.GetValueOrDefault(id) >= perArtist) ||
                track.ReleaseId is { } album && albums.GetValueOrDefault(album) >= perAlbum)
            {
                continue;
            }

            foreach (var artist in track.ArtistIds)
            {
                artists[artist] = artists.GetValueOrDefault(artist) + 1;
            }

            if (track.ReleaseId is { } release)
            {
                albums[release] = albums.GetValueOrDefault(release) + 1;
            }

            result.Add(node.Value);
            previous = track.ArtistIds;
        }

        return result;
    }
}
