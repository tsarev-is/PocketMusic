using PocketMusic.Core.Recommendations.Facets;

namespace PocketMusic.Core.Recommendations.Ranking;

/// <summary>
/// The simple variety of v1: never two tracks of one artist in a row, and quotas for an artist and an album. When the pool cannot keep
/// the rule, the list gets shorter. «Моё радио» keeps the facets of the taste near their shares as well, as far as the pool allows.
/// </summary>
internal static class Diversifier
{
    // So many artists of a facet are looked at when its place is kept free: with more of them one always fits.
    private const int ComparedArtists = 8;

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
    /// <param name="balance">
    /// The shares of the facets of the taste, or <see langword="null"/> when nobody counts them.
    /// </param>
    /// <param name="share">
    /// The share of the new, or <see langword="null"/> when nobody counts it. It goes before the facets.
    /// </param>
    /// <returns>
    /// The list in the order it plays.
    /// </returns>
    internal static List<RankedTrack> Arrange(IReadOnlyList<RankedTrack> ranked, int count, int perArtist = int.MaxValue, int perAlbum = int.MaxValue,
        IReadOnlyList<long>? previousArtists = null, FacetBalance? balance = null, NoveltyShare? share = null)
    {
        var left = new LinkedList<RankedTrack>(ranked);
        var artists = new Dictionary<long, int>();
        var albums = new Dictionary<long, int>();
        var result = new List<RankedTrack>(Math.Min(count, ranked.Count));
        var previous = previousArtists ?? [];
        while (result.Count < count)
        {
            LinkedListNode<RankedTrack>? node = null;
            foreach (var kind in share?.Next() ?? [_ => true])
            {
                node = balance is null ? Find(kind) : Balanced(balance, kind) ?? Find(kind);
                if (node is not null)
                {
                    break;
                }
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
            balance?.Add(node.Value.Facet);
            share?.Add(track);
            previous = track.ArtistIds;
        }

        return result;

        LinkedListNode<RankedTrack>? Find(Func<RankedTrack, bool> wanted)
        {
            var node = left.First;
            while (node is not null && (node.Value.Track.ArtistIds.Any(previous.Contains) || !wanted(node.Value)))
            {
                node = node.Next;
            }

            return node;
        }

        LinkedListNode<RankedTrack>? Balanced(FacetBalance shares, Func<RankedTrack, bool> kind)
        {
            var choices = new Dictionary<int, List<IReadOnlyList<long>>>();
            foreach (var one in left.Where(r => r.Facet is not null && kind(r)))
            {
                if (!choices.TryGetValue(one.Facet!.Value, out var artistsOf))
                {
                    choices[one.Facet.Value] = artistsOf = [];
                }

                if (artistsOf.Count < ComparedArtists && !artistsOf.Any(ids => ids.SequenceEqual(one.Track.ArtistIds)))
                {
                    artistsOf.Add(one.Track.ArtistIds);
                }
            }

            var waiting = shares.Waiting(choices.Keys.ToHashSet());
            var due = waiting.Take(FacetBalance.Tight(waiting)).Select(w => w.Facet).ToArray();
            foreach (var facet in due)
            {
                if (Find(r => r.Facet == facet && kind(r) && Keeps(r)) is { } node)
                {
                    return node;
                }
            }

            // When the artists leave no order in which every facet has its place, the soonest goes first all the same.
            return (due.Length == 0 ? Find(r => kind(r) && shares.Allows(r.Facet) && Keeps(r)) : null)
                ?? due.Select(facet => Find(r => r.Facet == facet && kind(r))).FirstOrDefault(node => node is not null) ?? Find(r => kind(r) && shares.Allows(r.Facet));

            bool Keeps(RankedTrack track) => FacetBalance.CanFollow(waiting, track.Facet, track.Track.ArtistIds, choices);
        }
    }
}
