using PocketMusic.Core.Analysis.Sound;

namespace PocketMusic.Core.Recommendations.Editions;

/// <summary>
/// Puts the tracks of an edition in an order in which the energy and the tempo change little from one to the next.
/// </summary>
internal static class EditionFlow
{
    // Arousal goes from 1 to 9.
    private const double ArousalRange = 8;

    // The search for an order with every row gives up after so many steps.
    private const int MostTries = 20_000;

    /// <summary>
    /// Orders the rows: from the opener or a track of the middle energy always to the nearest one of another artist. A track nobody has heard yet takes the place
    /// where the ones around it are closest to each other.
    /// </summary>
    /// <param name="picks">
    /// The chosen rows.
    /// </param>
    /// <param name="sound">
    /// How the recordings sound.
    /// </param>
    /// <returns>
    /// All of them; in their own order when fewer than three have a description.
    /// </returns>
    internal static IReadOnlyList<EditionPick> Arrange(IReadOnlyList<EditionPick> picks, IReadOnlyDictionary<long, SoundTraits> sound)
    {
        var left = picks.Where(p => Of(p, sound) is not null).ToList();
        if (left.Count < 3)
        {
            return picks;
        }

        var unknown = picks.Where(p => Of(p, sound) is null).ToArray();
        var ordered = new List<EditionPick>(picks.Count);
        var current = left.FirstOrDefault(p => p.Opener) ?? left.OrderBy(p => sound[p.Row.RecordingId].Arousal ?? (1 + ArousalRange / 2)).ElementAt(left.Count / 2);
        while (true)
        {
            ordered.Add(current);
            left.Remove(current);
            if (left.Count == 0)
            {
                break;
            }

            var from = current;
            current = left.OrderBy(p => SameArtist(from, p)).ThenBy(p => Step(sound[from.Row.RecordingId], sound[p.Row.RecordingId])).First();
        }

        // Every gap takes one track before any takes a second.
        var gaps = Enumerable.Range(0, ordered.Count).Select(i => (After: i, Size: i + 1 < ordered.Count
            ? Step(sound[ordered[i].Row.RecordingId], sound[ordered[i + 1].Row.RecordingId]) : double.MaxValue)).OrderBy(g => g.Size).Select(g => g.After).ToList();
        var inserted = ordered.ToDictionary(p => p, _ => new List<EditionPick>());
        var turn = 0;
        foreach (var pick in unknown)
        {
            var free = Enumerable.Range(0, gaps.Count).Select(i => gaps[(turn + i) % gaps.Count]).Cast<int?>()
                .FirstOrDefault(g => !SameArtist(Last(g!.Value), pick) && !(g + 1 < ordered.Count && SameArtist(pick, ordered[g.Value + 1]))) ?? gaps[turn % gaps.Count];
            inserted[ordered[free]].Add(pick);
            turn++;
        }

        return ordered.SelectMany(p => inserted[p].Prepend(p)).ToArray();

        EditionPick Last(int gap) => inserted[ordered[gap]] is { Count: > 0 } there ? there[^1] : ordered[gap];
    }

    /// <summary>
    /// Looks for an order that keeps every row and puts no two of one artist side by side, as smooth as it can be on the way. It is asked when the order of
    /// <see cref="Arrange"/> has no place for some of them: a track of two artists fits in fewer places than it seems from the one before.
    /// </summary>
    /// <param name="picks">
    /// The chosen rows.
    /// </param>
    /// <param name="sound">
    /// How the recordings sound.
    /// </param>
    /// <returns>
    /// All of them, or <see langword="null"/> when there is no such order, or none was found in a reasonable time.
    /// </returns>
    internal static List<EditionPick>? ArrangeAll(IReadOnlyList<EditionPick> picks, IReadOnlyDictionary<long, SoundTraits> sound)
    {
        var ordered = new List<EditionPick>(picks.Count);
        var left = new List<EditionPick>(picks);
        var tries = MostTries;
        return Next(null) ? ordered : null;

        bool Next(SoundTraits? from)
        {
            if (left.Count == 0)
            {
                return true;
            }

            var previous = ordered.Count == 0 ? [] : ordered[^1].Artists;

            // An artist needs another one between every two of its tracks.
            var counts = left.SelectMany(p => p.Artists.Distinct()).CountBy(id => id);
            if (counts.Any(c => c.Value > (left.Count + (previous.Contains(c.Key) ? 0 : 1)) / 2))
            {
                return false;
            }

            foreach (var pick in left.Where(p => !p.Artists.Any(previous.Contains)).OrderBy(p => from is null || Of(p, sound) is not { } to ? 0 : Step(from, to)).ToArray())
            {
                if (tries-- <= 0)
                {
                    return false;
                }

                var place = left.IndexOf(pick);
                left.RemoveAt(place);
                ordered.Add(pick);
                if (Next(Of(pick, sound) ?? from))
                {
                    return true;
                }

                ordered.RemoveAt(ordered.Count - 1);
                left.Insert(place, pick);
            }

            return false;
        }
    }

    /// <summary>
    /// How much changes between two tracks: the energy as a share of its range and the tempo as a share of itself. A tempo twice as fast is the same
    /// one counted differently.
    /// </summary>
    internal static double Step(SoundTraits from, SoundTraits to)
    {
        var energy = from.Arousal is { } a && to.Arousal is { } b ? Math.Abs(a - b) / ArousalRange : 0;
        var tempo = from.Bpm is { } x && to.Bpm is { } y ? new[] { y / 2, y, y * 2 }.Min(t => Math.Abs(x - t) / Math.Max(x, t)) : 0;
        return energy + tempo;
    }

    private static SoundTraits? Of(EditionPick pick, IReadOnlyDictionary<long, SoundTraits> sound) =>
        pick.Row.Offer is null && sound.GetValueOrDefault(pick.Row.RecordingId) is { } traits && (traits.Arousal ?? traits.Bpm) is not null ? traits : null;

    private static bool SameArtist(EditionPick a, EditionPick b) => a.Artists.Any(b.Artists.Contains);
}
