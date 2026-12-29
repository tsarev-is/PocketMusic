using PocketMusic.Core.Recommendations.Ranking;

namespace PocketMusic.Core.Recommendations.Editions;

/// <summary>
/// What a mix can be made of: a facet of the taste within a family of music, by the sound, or a cluster of artists within a family. Every track of the
/// collection is in one theme at most.
/// </summary>
/// <param name="Family">
/// The family of music.
/// </param>
/// <param name="Tracks">
/// Its tracks of the collection.
/// </param>
/// <param name="Facet">
/// The number of the facet, or <see langword="null"/> for a cluster of artists.
/// </param>
/// <param name="Members">
/// The artists of the cluster, or <see langword="null"/> for a facet.
/// </param>
internal sealed record MixTheme(GenreFamily Family, TrackCandidate[] Tracks, int? Facet, IReadOnlyList<ClusterArtist>? Members)
{
    /// <summary>
    /// Whether the owner likes any of its artists more than a stranger. The others take the places the loved ones leave: music that is played much is skipped
    /// much too, and the owner's own collection does not go from the mixes for that.
    /// </summary>
    internal bool IsLoved { get; init; } = true;
}

/// <summary>
/// A mix that came out before.
/// </summary>
/// <param name="Day">
/// The day of its run.
/// </param>
/// <param name="Slot">
/// Its place in the run, from 1.
/// </param>
/// <param name="Family">
/// Its family of music.
/// </param>
/// <param name="Recordings">
/// What it held.
/// </param>
internal sealed record ShownMix(DateOnly Day, int Slot, GenreFamily? Family, IReadOnlySet<long> Recordings);

/// <summary>
/// A theme that makes a mix today.
/// </summary>
/// <param name="Theme">
/// The theme.
/// </param>
/// <param name="Size">
/// How many tracks the mix wants.
/// </param>
/// <param name="Repeats">
/// How many of them the run before may have had.
/// </param>
internal sealed record MixPlace(MixTheme Theme, int Size, int Repeats);

/// <summary>
/// Chooses the mixes of a day and their places. Every run is chosen anew: a theme whose tracks have just been shown waits, among many themes the ones that
/// rested go first, and a theme does not stand where it stood the day before.
/// </summary>
internal static class MixLineup
{
    /// <summary>
    /// A mix takes a third of its theme, so that the theme goes round in three days and not in two halves that take turns.
    /// </summary>
    internal const int Rounds = 3;

    // What a theme loses for each of the last runs it was in, the latest first: with more themes than places others get their turn.
    private static readonly double[] s_shown = [0.30, 0.15, 0.08];

    // What standing where the same theme, or another one of its family, stood in the last run costs, half as much for the run before it, and what a place
    // further down does.
    private const double SameTheme = 1;
    private const double SameFamily = 0.4;
    private const double Lower = 0.02;

    /// <summary>
    /// Chooses the mixes.
    /// </summary>
    /// <param name="themes">
    /// Everything a mix can be made of, the most loved first.
    /// </param>
    /// <param name="score">
    /// How much a track is wanted today, after its rest.
    /// </param>
    /// <param name="before">
    /// The mixes of the last days, the latest run first.
    /// </param>
    /// <param name="shares">
    /// How much of a mix the run before may have had: a theme that fails one is asked with the next, while places are free.
    /// </param>
    /// <returns>
    /// The mixes in the order they are shown; none when no theme has enough tracks that are not in the run before.
    /// </returns>
    internal static IReadOnlyList<MixPlace> Choose(IReadOnlyList<MixTheme> themes, Func<TrackCandidate, double> score, IReadOnlyList<ShownMix> before, IReadOnlyList<double> shares)
    {
        var last = before.Count == 0 ? [] : before.Where(m => m.Day == before[0].Day).ToArray();
        var held = last.SelectMany(m => m.Recordings).ToHashSet();
        var days = before.Select(m => m.Day).Distinct().Take(s_shown.Length).ToArray();
        var chosen = new List<(MixPlace Place, double Score)>();
        foreach (var (isLoved, share) in new[] { true, false }.SelectMany(_ => shares, (loved, share) => (loved, share)))
        {
            var possible = themes.Where(t => t.IsLoved == isLoved && chosen.All(c => c.Place.Theme != t)).Select(t => Plan(t, held, share)).OfType<MixPlace>()
                .Select(p => (Place: p, Score: Worth(p))).OrderByDescending(p => p.Score).ToArray();
            var taken = chosen.Select(c => c.Place.Theme.Family).ToHashSet();

            // The first theme of every family goes before the second one of any, so that a small kind of music keeps its mix beside the many of a large one.
            var first = possible.Where(p => taken.Add(p.Place.Theme.Family)).ToArray();
            chosen.AddRange(first.Concat(possible.Except(first)).Take(EditionCatalog.MaxMixes - chosen.Count));
        }

        return Arrange([.. chosen.OrderByDescending(c => c.Score)], [.. days.Take(2).Select(day => before.Where(m => m.Day == day).ToArray())]);

        double Worth(MixPlace place)
        {
            var best = place.Theme.Tracks.Where(t => !held.Contains(t.RecordingId)).Select(score).OrderDescending().Take(place.Size).DefaultIfEmpty(0).Average();
            return best - days.Select((day, i) => before.Any(m => m.Day == day && IsOf(m, place.Theme)) ? s_shown[i] : 0).Sum();
        }
    }

    /// <summary>
    /// How long a mix of a theme is and how much of it may repeat.
    /// </summary>
    /// <param name="theme">
    /// The theme.
    /// </param>
    /// <param name="held">
    /// What the run before held in any mix.
    /// </param>
    /// <param name="share">
    /// The part of the mix that may repeat when the theme has too little else.
    /// </param>
    /// <returns>
    /// The plan, or <see langword="null"/> when the theme has to wait.
    /// </returns>
    internal static MixPlace? Plan(MixTheme theme, IReadOnlySet<long> held, double share)
    {
        const int least = EditionGenerators.MixMinimum;
        var all = theme.Tracks.DistinctBy(t => t.RecordingId).ToArray();
        var size = Math.Clamp(Turn(all), least, EditionCatalog.Mix.Size);
        var fresh = EditionGenerators.WithinQuota(all.Where(t => !held.Contains(t.RecordingId)));
        if (fresh >= least)
        {
            return new MixPlace(theme, Math.Min(size, fresh), 0);
        }

        var repeats = least - fresh;
        return repeats <= (int)(share * least) && EditionGenerators.WithinQuota(all) >= least ? new MixPlace(theme, least, repeats) : null;
    }

    /// <summary>
    /// How long a mix is with the tracks from outside the collection it may take: they make the theme larger, but not more than twice as large.
    /// </summary>
    /// <param name="place">
    /// The mix as its tracks of the collection plan it.
    /// </param>
    /// <param name="outside">
    /// How many tracks from outside the collection are there for it.
    /// </param>
    /// <returns>
    /// The number of tracks.
    /// </returns>
    internal static int Size(MixPlace place, int outside)
    {
        var own = Turn(place.Theme.Tracks.DistinctBy(t => t.RecordingId));
        return Math.Max(place.Size, Math.Min(own + Math.Min(own, outside / Rounds), EditionCatalog.Mix.Size));
    }

    // The part of a theme one day takes. An artist gives its part too, within its quota: a few artists with many tracks do not fill a long mix every day.
    private static int Turn(IEnumerable<TrackCandidate> tracks) => (int)Math.Ceiling(Math.Round(tracks.GroupBy(t => t.ArtistIds.Count > 0 ? t.ArtistIds[0] : -t.TrackId)
        .Sum(g => Math.Min(EditionGenerators.MixPerArtist, (double)g.Count() / Rounds)), 6));

    // A mix is of the theme most of its tracks of the collection are in.
    private static bool IsOf(ShownMix mix, MixTheme theme)
    {
        var own = mix.Recordings.Count(id => !NetworkTracks.NetworkTrackIds.IsNetwork(id));
        return own > 0 && theme.Tracks.Select(t => t.RecordingId).Distinct().Count(mix.Recordings.Contains) * 2 > own;
    }

    // The order with the least that stands where it stood, the best mixes higher where that leaves a choice. Six mixes have 720 orders.
    private static IReadOnlyList<MixPlace> Arrange((MixPlace Place, double Score)[] chosen, IReadOnlyList<ShownMix[]> runs)
    {
        var costs = new double[chosen.Length, chosen.Length];
        for (var i = 0; i < chosen.Length; i++)
        {
            for (var place = 0; place < chosen.Length; place++)
            {
                costs[i, place] = Lower * (chosen.Length - i) * place + runs.Select((run, ago) => Same(chosen[i].Place.Theme, run.FirstOrDefault(m => m.Slot == place + 1)) / (ago + 1)).Sum();
            }
        }

        var (best, least) = (Enumerable.Range(0, chosen.Length).ToArray(), double.MaxValue);
        Try([], 0);
        return [.. best.Select(i => chosen[i].Place)];

        static double Same(MixTheme theme, ShownMix? there) => there is null ? 0 : IsOf(there, theme) ? SameTheme : there.Family == theme.Family ? SameFamily : 0;

        void Try(List<int> order, double cost)
        {
            if (cost >= least)
            {
                return;
            }

            if (order.Count == chosen.Length)
            {
                (best, least) = ([.. order], cost);
                return;
            }

            for (var i = 0; i < chosen.Length; i++)
            {
                if (!order.Contains(i))
                {
                    var place = order.Count;
                    order.Add(i);
                    Try(order, cost + costs[i, place]);
                    order.RemoveAt(place);
                }
            }
        }
    }
}
