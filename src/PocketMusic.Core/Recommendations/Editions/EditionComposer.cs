using PocketMusic.Core.Analysis.Sound;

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
internal sealed record EditionPick(DraftRow Row, IReadOnlyList<long> Artists, long? Album, bool Repeated, bool LessPlayed = false);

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
/// shares of a mix, and never two tracks of one artist in a row.
/// </summary>
internal static class EditionComposer
{
    internal const double RepeatShare = 0.3;
    internal const double SmallPoolRepeatShare = 0.5;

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
        if (rules.LimitRepeats)
        {
            var allowed = Choose(ranked, rules with { LessPlayedShare = null }, int.MaxValue, int.MaxValue);
            (size, repeats) = Plan(allowed.Count(p => !p.Repeated), allowed.Count(p => p.Repeated), rules);
        }

        var chosen = Choose(ranked, rules, size, repeats);
        var rows = Order(order is null ? chosen : [.. order(chosen)]);

        // Tracks of one artist that could not be kept apart were left out: the shorter edition may repeat less.
        while (rules.LimitRepeats && rows.Count(r => r.Repeated) is > 0 and var repeated && repeated > Math.Floor((rows.Count >= rules.Count ? RepeatShare : SmallPoolRepeatShare) * rows.Count))
        {
            rows.RemoveAt(LastRepeated(rows, rules));
            rows = Order(rows);
        }

        return rows.Select(r => r.Row).ToList();

        List<EditionPick> Order(List<EditionPick> picks)
        {
            if (sound is not { Count: > 0 })
            {
                return Spread(picks);
            }

            var smooth = Spread([.. EditionFlow.Arrange(picks, sound)]);
            if (smooth.Count == picks.Count)
            {
                return smooth;
            }

            if (EditionFlow.ArrangeAll(picks, sound) is { } all)
            {
                return all;
            }

            var plain = Spread(picks);
            return plain.Count > smooth.Count ? plain : smooth;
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

    // Takes the best that the quotas let in. With shares the rows come from two lines, the familiar and the less played, by the pattern of
    // the shares; each line has its part of the repeats, and one that has run out gives its place to the other.
    private static List<EditionPick> Choose(IReadOnlyList<EditionPick> ranked, EditionRules rules, int count, int repeats)
    {
        var artists = new Dictionary<long, int>();
        var albums = new Dictionary<long, int>();
        var result = new List<EditionPick>();
        if (rules.LessPlayedShare is not { } share)
        {
            var left = repeats;
            foreach (var pick in ranked.Where(p => result.Count < count && (!p.Repeated || left > 0) && Fits(p)))
            {
                Take(pick);
                left -= pick.Repeated ? 1 : 0;
            }

            return result;
        }

        var lines = new[] { ranked.Where(p => !p.LessPlayed).ToList(), ranked.Where(p => p.LessPlayed).ToList() };
        var own = new[] { repeats - (int)(repeats * share), (int)(repeats * share) };
        while (result.Count < count)
        {
            // The place belongs to the less played when their share of the rows so far is behind.
            var wanted = Math.Round((result.Count + 1) * share) > result.Count(p => p.LessPlayed) ? 1 : 0;
            if (!TakeFrom(wanted, own[wanted]) && !TakeFrom(wanted, own[0] + own[1]) && !TakeFrom(1 - wanted, own[0] + own[1]))
            {
                break;
            }
        }

        return result;

        bool TakeFrom(int line, int allowed)
        {
            lines[line].RemoveAll(p => !Fits(p));
            var index = lines[line].FindIndex(p => !p.Repeated || allowed > 0);
            if (index < 0)
            {
                return false;
            }

            var pick = lines[line][index];
            lines[line].RemoveAt(index);
            if (pick.Repeated)
            {
                own[own[line] > 0 ? line : 1 - line]--;
            }

            Take(pick);
            return true;
        }

        bool Fits(EditionPick pick) => !pick.Artists.Any(id => artists.GetValueOrDefault(id) >= rules.PerArtist) &&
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
    // the end.
    private static List<EditionPick> Spread(List<EditionPick> picks)
    {
        var left = new List<EditionPick>(picks);
        var result = new List<EditionPick>(picks.Count);
        IReadOnlyList<long> previous = [];
        while (left.Count > 0)
        {
            var heavy = left.SelectMany(p => p.Artists.Distinct()).GroupBy(id => id).Where(g => g.Count() * 2 > left.Count).Select(g => (long?)g.Key)
                .FirstOrDefault(id => !previous.Contains(id!.Value));
            var next = left.FindIndex(p => !p.Artists.Any(previous.Contains) && (heavy is null || p.Artists.Contains(heavy.Value)));
            if (next < 0)
            {
                next = left.FindIndex(p => !p.Artists.Any(previous.Contains));
            }

            if (next < 0)
            {
                break;
            }

            previous = left[next].Artists;
            result.Add(left[next]);
            left.RemoveAt(next);
        }

        return result;
    }
}
