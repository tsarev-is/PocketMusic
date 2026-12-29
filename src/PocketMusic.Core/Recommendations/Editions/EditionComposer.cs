using PocketMusic.Core.Analysis.Sound;
using PocketMusic.Core.Recommendations.Ranking;

namespace PocketMusic.Core.Recommendations.Editions;

/// <summary>
/// A candidate for a row of an edition, best first.
/// </summary>
/// <param name="Row">
/// What the row will hold.
/// </param>
/// <param name="Artists">
/// Its main artists; a name outside the library stands as a negative number.
/// </param>
/// <param name="Album">
/// Its album.
/// </param>
/// <param name="Repeated">
/// The previous edition had it.
/// </param>
/// <param name="LessPlayed">
/// It belongs to the smaller share of a mix: what the owner plays less.
/// </param>
internal sealed record EditionPick(DraftRow Row, IReadOnlyList<long> Artists, long? Album, bool Repeated, bool LessPlayed = false)
{
    /// <summary>
    /// It is outside the collection: at least half of the smaller share of a mix, while there are such candidates.
    /// </summary>
    internal bool Network => NetworkTracks.NetworkTrackIds.IsNetwork(Row.RecordingId);

    internal bool Opener { get; init; }
}

/// <summary>
/// What an edition has to hold to.
/// </summary>
/// <param name="Count">
/// How many rows it wants.
/// </param>
internal sealed record EditionRules(int Count)
{
    /// <summary>
    /// The quota of an artist.
    /// </summary>
    internal int PerArtist { get; init; } = int.MaxValue;

    /// <summary>
    /// The quota of an album.
    /// </summary>
    internal int PerAlbum { get; init; } = int.MaxValue;

    /// <summary>
    /// <see langword="false"/> only for «На повторе».
    /// </summary>
    internal bool LimitRepeats { get; init; } = true;

    /// <summary>
    /// How many rows of the edition before may return, when whoever asks has planned it; <see langword="null"/> plans it here by the pool.
    /// </summary>
    internal int? Repeats { get; init; }

    /// <summary>
    /// Whether a small pool gives only a part of itself, so that the next edition can differ. News do not wait.
    /// </summary>
    internal bool KeepForNext { get; init; } = true;

    /// <summary>
    /// What an edition holds whenever there is enough, also when nothing is left for the next one.
    /// </summary>
    internal int Minimum { get; init; }

    /// <summary>
    /// The share of <see cref="EditionPick.LessPlayed"/>, or <see langword="null"/> when nobody counts it.
    /// </summary>
    internal double? LessPlayedShare { get; init; }
}

/// <summary>
/// The rules of every edition: how much of the previous one may return, how a small pool makes the edition shorter, the quotas, the
/// shares of a mix, and no two tracks of one artist in a row while the pool has tracks of others; when it has not, they stand as far apart as they can.
/// </summary>
internal static class EditionComposer
{
    internal const double RepeatShare = 0.3;
    internal const double SmallPoolRepeatShare = 0.5;

    private static readonly Dictionary<long, SoundTraits> NoSound = [];

    // So many times the size of an edition are needed to change 70 % of it every time.
    private const double EnoughPool = 2 - RepeatShare;

    /// <summary>
    /// Chooses the rows of an edition.
    /// </summary>
    /// <param name="ranked">
    /// The candidates, best first.
    /// </param>
    /// <param name="rules">
    /// What it has to hold to.
    /// </param>
    /// <param name="order">
    /// Puts the chosen ones in the order they should play, or <see langword="null"/> to keep the order of the candidates.
    /// </param>
    /// <param name="sound">
    /// How the recordings sound: with a description of any of them the energy and the tempo change smoothly, and that costs the edition no track.
    /// </param>
    /// <returns>
    /// The rows in the order they play; none when the previous edition had everything there is.
    /// </returns>
    internal static List<DraftRow> Compose(IReadOnlyList<EditionPick> ranked, EditionRules rules, Func<List<EditionPick>, IEnumerable<EditionPick>>? order = null,
        IReadOnlyDictionary<long, SoundTraits>? sound = null)
    {
        var (size, repeats) = (rules.Count, rules.Count);
        if (rules.Repeats is { } planned)
        {
            repeats = planned;
        }
        else if (rules.LimitRepeats)
        {
            // What is new counts by itself: a repeat that ranks first must not use up the quota of an artist that new tracks can fill.
            var plain = rules with { LessPlayedShare = null };
            var all = Fill(ranked, plain, int.MaxValue, int.MaxValue, false).Rows.Count;
            var fresh = Fill([.. ranked.Where(p => !p.Repeated)], plain, int.MaxValue, int.MaxValue, false).Rows.Count;
            (size, repeats) = Plan(fresh, Math.Max(0, all - fresh), rules);
        }

        var chosen = Choose(ranked, rules, size, repeats);
        if (rules.Repeats is not null)
        {
            // A planned edition is rather shorter than one with two tracks of an artist in a row.
            while (chosen.Count > rules.Minimum && chosen.SelectMany(p => p.Artists.Distinct()).CountBy(id => id).Where(c => c.Value > (chosen.Count + 1) / 2)
                .Select(c => (long?)c.Key).FirstOrDefault() is { } most)
            {
                chosen.RemoveAt(chosen.FindLastIndex(p => p.Artists.Contains(most)));
            }
        }

        var rows = Order(order is null ? chosen : [.. order(chosen)]);

        // An order may still have changed the rows; the share of repeats holds for what came out.
        while (rules.LimitRepeats && rows.Count(r => r.Repeated) is > 0 and var repeated && repeated > (rules.Repeats ?? Math.Floor((rows.Count >= rules.Count ? RepeatShare : SmallPoolRepeatShare) * rows.Count)))
        {
            rows.RemoveAt(LastRepeated(rows, rules));
            rows = Order(rows);
        }

        return rows.Select(r => r.Row).ToList();

        List<EditionPick> Order(List<EditionPick> picks)
        {
            if (sound is not { Count: > 0 })
            {
                // The order of the candidates may leave no place for a collaboration where another order has one.
                var spread = Spread(picks);
                return spread.Apart ? spread.Rows : EditionFlow.ArrangeAll(picks, NoSound) ?? spread.Rows;
            }

            var smooth = Spread([.. EditionFlow.Arrange(picks, sound)]);
            if (smooth.Apart)
            {
                return smooth.Rows;
            }

            if (EditionFlow.ArrangeAll(picks, sound) is { } all)
            {
                return all;
            }

            var plain = Spread(picks);
            return plain.Apart ? plain.Rows : smooth.Rows;
        }
    }

    /// <summary>
    /// The size of an edition and how many rows of the previous one it may have. A pool that cannot change the edition enough makes it
    /// shorter and lets half of it return; a third of such a pool is kept for the next time. Without anything new there is no edition.
    /// </summary>
    internal static (int Size, int Repeats) Plan(int fresh, int repeated, EditionRules rules)
    {
        var (pool, count) = (fresh + repeated, rules.Count);
        var most = !rules.KeepForNext ? Math.Min(count, pool) : pool >= EnoughPool * count ? count : Math.Min(count, Math.Max((2 * pool + 2) / 3, pool >= rules.Minimum ? rules.Minimum : 0));
        for (var size = most; size > 0 && fresh > 0; size--)
        {
            var limit = (int)Math.Floor((size == count ? RepeatShare : SmallPoolRepeatShare) * size);
            if (fresh + Math.Min(repeated, limit) >= size)
            {
                return (size, limit);
            }
        }

        return (0, 0);
    }

    // Two ways to fill the places: in the order of the candidates, and with everything new before the repeats, so that a repeat that ranks
    // first does not take the place of an artist or the last allowed repeat that new tracks need. The one that fills more places wins, then
    // the one that kept every artist within half of them, then the order of the candidates.
    private static List<EditionPick> Choose(IReadOnlyList<EditionPick> ranked, EditionRules rules, int count, int repeats)
    {
        var inOrder = Fill(ranked, rules, count, repeats, false);
        if (inOrder.Rows.Count >= count && inOrder.Apart || !ranked.Any(p => p.Repeated))
        {
            return inOrder.Rows;
        }

        var freshFirst = Fill(ranked, rules, count, repeats, true);
        return (freshFirst.Rows.Count, freshFirst.Apart).CompareTo((inOrder.Rows.Count, inOrder.Apart)) > 0 ? freshFirst.Rows : inOrder.Rows;
    }

    // Takes the best that the quotas let in. An artist takes at most half of the places while the tracks of others can have the rest, so that its
    // tracks can stand apart; the ones it had to leave come back when the others run out, and Apart tells that none had to. With shares the rows
    // come from two lines, the familiar and the less played, by the pattern of the shares; each line has its part of the repeats, and one that has
    // run out gives its place to the other.
    private static (List<EditionPick> Rows, bool Apart) Fill(IReadOnlyList<EditionPick> ranked, EditionRules rules, int count, int repeats, bool freshFirst)
    {
        var artists = new Dictionary<long, int>();
        var albums = new Dictionary<long, int>();
        var result = new List<EditionPick>();
        var half = Math.Min(rules.PerArtist, count / 2 + count % 2);
        // The fixed quota assumes a full edition. Start at a fifth of the planned length, then use
        // tracks left over from the best represented artists only if the others cannot fill the list.
        var firstLimit = rules.PerArtist == int.MaxValue ? half : Math.Min(half, Diversifier.ArtistLimit(count));
        var limits = Enumerable.Range(firstLimit, half - firstLimit + 1).Append(rules.PerArtist).Distinct();
        var limit = firstLimit;
        var kept = 0;
        var order = Enumerable.Range(0, ranked.Count).OrderBy(i => freshFirst && ranked[i].Repeated).ToArray();
        if (rules.LessPlayedShare is not { } share)
        {
            var left = repeats;
            var taken = new bool[ranked.Count];
            foreach (var pass in limits)
            {
                if (result.Count == count) break;
                limit = pass;
                for (var n = 0; n < order.Length && result.Count < count; n++)
                {
                    var (i, pick) = (order[n], ranked[order[n]]);
                    if ((!pick.Repeated || left > 0) && !taken[i] && Fits(pick))
                    {
                        Take(pick);
                        taken[i] = true;
                        left -= pick.Repeated ? 1 : 0;
                    }
                }

                if (limit <= half) kept = result.Count;
            }

            // In the order of the candidates, also the ones that came back.
            return (ranked.Where((_, i) => taken[i]).ToList(), kept == result.Count);
        }

        // The familiar, the less played of the collection, and what is outside of it: the last two share the smaller part and its repeats.
        var lines = new[]
        {
            order.Select(i => ranked[i]).Where(p => !p.LessPlayed).ToList(), order.Select(i => ranked[i]).Where(p => p is { LessPlayed: true, Network: false }).ToList(),
            order.Select(i => ranked[i]).Where(p => p is { LessPlayed: true, Network: true }).ToList(),
        };
        var own = new[] { repeats - (int)(repeats * share), (int)(repeats * share) };
        foreach (var pass in limits)
        {
            if (result.Count == count) break;
            limit = pass;
            while (result.Count < count)
            {
                // The place belongs to the less played when their share of the rows so far is behind.
                var fresh = result.Count(p => p.LessPlayed);
                var target = Math.Round((result.Count + 1) * share);
                var wanted = target > fresh ? 1 : 0;

                // What is outside the collection has its half of the share, also when the collection has more of the less played than that.
                var due = NoveltyShare.IsNetworkDue(target, result.Count(p => p.Network));
                if (due && wanted == 0 && TakeFrom(2, own[1]))
                {
                    continue;
                }

                int[] less = due ? [2, 1] : [1, 2];
                int[] first = wanted == 1 ? less : [0], rest = wanted == 1 ? [0] : less;
                if (!first.Any(line => TakeFrom(line, own[wanted])) && !first.Any(line => TakeFrom(line, own[0] + own[1])) && !rest.Any(line => TakeFrom(line, own[0] + own[1])))
                {
                    break;
                }
            }

            if (limit <= half) kept = result.Count;
        }

        return (result, kept == result.Count);

        bool TakeFrom(int line, int allowed)
        {
            lines[line].RemoveAll(p => !Fits(p, rules.PerArtist));
            var index = lines[line].FindIndex(p => (!p.Repeated || allowed > 0) && Fits(p));
            if (index < 0)
            {
                return false;
            }

            var pick = lines[line][index];
            lines[line].RemoveAt(index);
            if (pick.Repeated)
            {
                var part = Math.Min(line, 1);
                own[own[part] > 0 ? part : 1 - part]--;
            }

            Take(pick);
            return true;
        }

        bool Fits(EditionPick pick, int? perArtist = null) => !pick.Artists.Any(id => artists.GetValueOrDefault(id) >= (perArtist ?? limit)) &&
            !(pick.Album is { } album && albums.GetValueOrDefault(album) >= rules.PerAlbum);

        void Take(EditionPick pick)
        {
            foreach (var artist in pick.Artists)
            {
                artists[artist] = artists.GetValueOrDefault(artist) + 1;
            }

            if (pick.Album is { } release)
            {
                albums[release] = albums.GetValueOrDefault(release) + 1;
            }

            result.Add(pick);
        }
    }

    // The last repeated row, of the side that has more than its share when there are shares.
    private static int LastRepeated(List<EditionPick> rows, EditionRules rules)
    {
        if (rules.LessPlayedShare is { } share)
        {
            var tooMany = rows.Count(r => r.LessPlayed) > Math.Round(rows.Count * share);
            if (rows.FindLastIndex(r => r.Repeated && r.LessPlayed == tooMany) is >= 0 and var index)
            {
                return index;
            }
        }

        return rows.FindLastIndex(r => r.Repeated);
    }

    // Keeps the order as far as it can, but takes the artist that has most of what is left in time, so that its tracks do not pile up at
    // the end. Apart is false when no such order keeps every two tracks of one artist apart; then no track is left out either.
    private static (List<EditionPick> Rows, bool Apart) Spread(List<EditionPick> picks)
    {
        var left = new List<EditionPick>(picks);
        var result = new List<EditionPick>(picks.Count);
        var recent = new List<IReadOnlyList<long>>();
        while (left.Count > 0)
        {
            var counts = left.SelectMany(p => p.Artists).CountBy(id => id).ToDictionary();
            // Artists tied for the most remaining tracks each need their own last place.
            var most = counts.Values.DefaultIfEmpty().Max();
            var tight = (most - 1) * (Diversifier.ArtistGap + 1) + counts.Values.Count(n => n == most) >= left.Count;
            var next = -1;
            var best = (Gap: 0, Urgency: 0);
            for (var i = 0; i < left.Count; i++)
            {
                if (result.Count == 0 && left[i].Opener)
                {
                    next = i;
                    break;
                }

                var artists = left[i].Artists;
                var gap = Math.Min(Diversifier.ArtistGap, Diversifier.Gap(recent, artists));
                if (gap == 0) continue;

                // Use the last safe place for an artist before its remaining tracks would bunch up at the end.
                var urgency = tight ? artists.Select(id => counts[id]).DefaultIfEmpty().Max() : 0;
                if ((gap, urgency).CompareTo(best) > 0)
                {
                    next = i;
                    best = (gap, urgency);
                }
            }

            if (next < 0)
            {
                return (Even(picks), false);
            }

            recent.Add(left[next].Artists);
            result.Add(left[next]);
            left.RemoveAt(next);
        }

        return (result, true);
    }

    // The artist with most of the rows stands in runs as short and as even as they can be; the rows of the others, spread in their turn, stand
    // between the runs.
    private static List<EditionPick> Even(List<EditionPick> picks)
    {
        var most = picks.SelectMany(p => p.Artists.Distinct()).CountBy(id => id).MaxBy(c => c.Value).Key;
        var own = picks.Where(p => p.Artists.Contains(most)).ToList();
        var others = Spread(picks.Where(p => !p.Artists.Contains(most)).ToList()).Rows;
        var runs = others.Count + 1;
        var result = new List<EditionPick>(picks.Count);
        for (var i = 0; i < runs; i++)
        {
            var (from, to) = (i * own.Count / runs, (i + 1) * own.Count / runs);
            result.AddRange(own.GetRange(from, to - from));
            if (i < others.Count)
            {
                result.Add(others[i]);
            }
        }

        return result;
    }
}
