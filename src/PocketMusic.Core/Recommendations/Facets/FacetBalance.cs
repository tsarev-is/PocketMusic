namespace PocketMusic.Core.Recommendations.Facets;

/// <summary>
/// Keeps the parts of the taste in «Моё радио» near their shares: a facet that weighs something gets its place among every twenty tracks, and
/// none takes more places than its share. It counts over the tracks that already played, because the radio is made a few tracks at a time.
/// </summary>
internal sealed class FacetBalance
{
    // The facets of one moment have their places after a few tries; a tangle of artists is not worth more.
    private const int MostSteps = 200;

    private readonly IReadOnlyList<double> _shares;
    private readonly List<int?> _row;

    /// <summary>
    /// Continues a radio.
    /// </summary>
    /// <param name="shares">
    /// The shares of the facets in this moment.
    /// </param>
    /// <param name="before">
    /// The facets of the tracks of the radio so far, in their order; <see langword="null"/> for a track that was not analysed.
    /// </param>
    internal FacetBalance(IReadOnlyList<double> shares, IEnumerable<int?> before) => (_shares, _row) = (shares, before.TakeLast(FacetTuning.Window - 1).ToList());

    /// <summary>
    /// The facets that need a place, and how many places there are until the last one that still keeps its one among twenty, the next place
    /// included. The soonest stands first. Several may wait for the same last place: then each has the place it can still get.
    /// </summary>
    /// <param name="available">
    /// The facets the pool still has tracks of.
    /// </param>
    /// <returns>
    /// The facets with their places.
    /// </returns>
    internal (int Facet, int Left)[] Waiting(IReadOnlySet<int> available) => Enumerable.Range(0, _shares.Count)
        .Where(k => _shares[k] > FacetTuning.SmallestShare && available.Contains(k)).Select(k => (Facet: k, Left: FacetTuning.Window - Since(k)))
        .OrderBy(w => w.Left).ThenByDescending(w => _shares[w.Facet]).Select((w, i) => (w.Facet, Math.Max(w.Left, i + 1))).ToArray();

    /// <summary>
    /// How many of the facets that wait, from the first one on, are those of which one must have the next place: none while there is time for
    /// all of them.
    /// </summary>
    internal static int Tight(IReadOnlyList<(int Facet, int Left)> waiting)
    {
        for (var i = 0; i < waiting.Count; i++)
        {
            if (waiting[i].Left <= i + 1)
            {
                return i + 1;
            }
        }

        return 0;
    }

    /// <summary>
    /// Whether every facet that waits can still have its place after a track. An artist never plays twice in a row, so a facet with tracks of
    /// one artist only loses the place right after that artist.
    /// </summary>
    /// <param name="waiting">
    /// What <see cref="Waiting"/> said before the track.
    /// </param>
    /// <param name="facet">
    /// The facet of the track.
    /// </param>
    /// <param name="artists">
    /// The artists of the track.
    /// </param>
    /// <param name="choices">
    /// The artists of the tracks every facet still has.
    /// </param>
    internal static bool CanFollow(IReadOnlyList<(int Facet, int Left)> waiting, int? facet, IReadOnlyList<long> artists, IReadOnlyDictionary<int, List<IReadOnlyList<long>>> choices)
    {
        var steps = MostSteps;
        return Can(Without(waiting, facet, 1), artists);

        bool Can((int Facet, int Left)[] rest, IReadOnlyList<long> previous)
        {
            if (rest.Where((w, i) => w.Left <= i).Any())
            {
                return false;
            }

            if (rest.Length == 0 || --steps <= 0)
            {
                return true;
            }

            if (Tight(rest) is > 0 and var tight)
            {
                return rest.Take(tight).Any(Place);
            }

            // With places to spare something else stands first, and the artist of this track no longer matters; or it stands between the facets.
            var free = rest.Select((w, i) => w.Left - i - 1).Min();
            return Can(Without(rest, null, free), []) || rest.Any(Place) || free > 1 && Can(Without(rest, null, 1), []);

            bool Place((int Facet, int Left) next) => choices[next.Facet].Any(own => !own.Any(previous.Contains) && Can(Without(rest, next.Facet, 1), own));
        }

        static (int Facet, int Left)[] Without(IReadOnlyList<(int Facet, int Left)> all, int? placed, int places) =>
            all.Where(w => w.Facet != placed).Select(w => (w.Facet, w.Left - places)).ToArray();
    }

    /// <summary>
    /// Whether a facet may have the next place by its share.
    /// </summary>
    internal bool Allows(int? facet) => facet is not { } k ||
        _row.TakeLast(FacetTuning.Window - 1).Count(f => f == k) < Math.Max(1, (int)Math.Ceiling(_shares[k] * FacetTuning.Window - 1e-9));

    /// <summary>
    /// Counts a track that was chosen.
    /// </summary>
    internal void Add(int? facet) => _row.Add(facet);

    private int Since(int facet)
    {
        var last = _row.LastIndexOf(facet);
        return Math.Min(last < 0 ? _row.Count : _row.Count - 1 - last, FacetTuning.Window - 1);
    }
}
