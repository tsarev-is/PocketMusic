using PocketMusic.Core.Recommendations.Facets;

namespace PocketMusic.Core.Recommendations.Ranking;

/// <summary>
/// Spreads artists across a list and across queue refills. With fewer artists, relax the spacing one track at a time.
/// The album and artist limits of the surface still apply.
/// </summary>
internal static class Diversifier
{
    internal const int ArtistGap = 3;

    internal static int ArtistLimit(int count) => (int)Math.Ceiling(count / 5.0);

    // Return how many tracks would come between this artist and their last appearance.
    internal static int Gap(IReadOnlyList<IReadOnlyList<long>> recent, IReadOnlyList<long> artists)
    {
        for (var i = 0; i < Math.Min(recent.Count, ArtistGap + 1); i++)
        {
            var previous = recent[^(i + 1)];
            for (var j = 0; j < artists.Count; j++)
            {
                if (previous.Contains(artists[j])) return i;
            }
        }

        return ArtistGap + 1;
    }

    // Shuffle the source indices, keeping each track's identity in the playlist. The app suggestions have fixed places.
    internal static int[] Shuffle(int[] indices, Func<int, TrackCandidate> track, IReadOnlyList<RankedTrack> suggestions, int step, Random random)
    {
        random.Shuffle(indices);
        TrackCandidate At(int index) => track(indices[index]);
        var first = Enumerable.Range(0, indices.Length).MaxBy(i => (!At(i).Filler, At(i).Liked, At(i).Heard));
        (indices[first], indices[0]) = (indices[0], indices[first]);

        // Only the next track of each artist competes for a place, even in a long playlist of just one artist.
        var waiting = new SortedDictionary<int, Queue<int>>();
        foreach (var group in Enumerable.Range(0, indices.Length).GroupBy(i => At(i).ArtistIds.FirstOrDefault()))
            waiting.Add(group.First(), new Queue<int>(group));

        var order = new int[indices.Length];
        var recent = new List<IReadOnlyList<long>>();
        for (var i = 0; i < order.Length; i++)
        {
            var until = Math.Min(step - i % step, order.Length - i) - 1;
            var next = i / step;
            var upcoming = next < suggestions.Count && until < ArtistGap ? suggestions[next].Track.ArtistIds : null;
            var (best, gap) = (0, -1);
            foreach (var index in waiting.Keys)
            {
                var distance = Distance(At(index).ArtistIds);
                if (distance > gap) (best, gap) = (index, distance);
                if (gap >= ArtistGap) break;
            }

            var queue = waiting[best];
            waiting.Remove(best);
            order[i] = indices[queue.Dequeue()];
            if (queue.TryPeek(out var following)) waiting.Add(following, queue);

            // The final few tracks can be boxed in by a suggestion. Exchange with an earlier source track
            // only if both positions then have a full gap. Leave the opener and every suggestion in place.
            var chosen = At(best).ArtistIds;
            for (var j = i - ArtistGap - 1; gap < ArtistGap && j >= Math.Max(1, i - 4 * ArtistGap); j--)
            {
                var place = j + Math.Min(j / step, suggestions.Count);
                if (Distance(recent[place]) < ArtistGap) continue;
                var fits = true;
                for (var k = Math.Max(0, place - ArtistGap); k <= place + ArtistGap; k++)
                {
                    if (k != place && chosen.Any(recent[k].Contains)) fits = false;
                }
                if (!fits) continue;

                (order[i], order[j]) = (order[j], order[i]);
                (chosen, recent[place]) = (recent[place], chosen);
                break;
            }

            recent.Add(chosen);
            if (until == 0 && upcoming is not null) recent.Add(upcoming);

            int Distance(IReadOnlyList<long> artists)
            {
                var distance = Gap(recent, artists);
                return upcoming is not null && artists.Any(upcoming.Contains) ? Math.Min(distance, until) : distance;
            }
        }

        return order;
    }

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
    /// <param name="history">
    /// The last artists already in the queue, oldest first.
    /// </param>
    /// <returns>
    /// The list in the order it plays.
    /// </returns>
    internal static List<RankedTrack> Arrange(IReadOnlyList<RankedTrack> ranked, int count, int perArtist = int.MaxValue, int perAlbum = int.MaxValue,
        IReadOnlyList<long>? previousArtists = null, FacetBalance? balance = null, NoveltyShare? share = null,
        IReadOnlyList<IReadOnlyList<long>>? history = null)
    {
        var left = new LinkedList<RankedTrack>(ranked);
        var artists = new Dictionary<long, int>();
        var albums = new Dictionary<long, int>();
        var result = new List<RankedTrack>(Math.Min(count, ranked.Count));
        var recent = history?.ToList() ?? [];
        if (previousArtists is not null) recent.Add(previousArtists);
        var limit = ArtistLimit(Math.Min(count, ranked.Count));
        var gap = 0;
        while (result.Count < count && left.Count > 0)
        {
            LinkedListNode<RankedTrack>? node = null;
            var kinds = share?.Next() ?? [_ => true];
            // A fourth place between artists keeps even one-track refills close to a fifth per artist.
            for (gap = ArtistGap + 1; gap > 0 && node is null; gap--)
            {
                foreach (var kind in kinds)
                {
                    node = balance is null ? Find(kind) : Balanced(balance, kind) ?? Find(kind);
                    if (node is not null) break;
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
            recent.Add(track.ArtistIds);
        }

        return result;

        LinkedListNode<RankedTrack>? Find(Func<RankedTrack, bool> wanted, int? minimum = null)
        {
            var node = left.First;
            while (node is not null)
            {
                var ids = node.Value.Track.ArtistIds;
                if (Gap(recent, ids) >= (minimum ?? gap) && (minimum.HasValue || gap <= ArtistGap || !ids.Any(id => artists.GetValueOrDefault(id) >= limit)) && wanted(node.Value))
                    return node;
                node = node.Next;
            }

            return null;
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
            // The last place for a rare sound can have just one artist. Keep the widest gap that still lets it in.
            for (var distance = gap; distance > 0 && due.Length > 0; distance--)
            {
                foreach (var facet in due)
                {
                    if (Find(r => r.Facet == facet && kind(r) && Keeps(r), distance) is { } node)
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
