using System.Globalization;
using Microsoft.Data.Sqlite;
using PocketMusic.Core.Background;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Recommendations.Evaluation;
using PocketMusic.Core.Recommendations.Explanations;
using PocketMusic.Core.Recommendations.Facets;
using PocketMusic.Core.Recommendations.Ranking;
using PocketMusic.Core.Recommendations.Taste;
using PocketMusic.Core.Search.Text;
using PocketMusic.Core.Resources;

namespace PocketMusic.Core.Recommendations.Editions;

/// <summary>
/// The content of every generated list. Pure functions over <see cref="EditionData"/>: the same data give the
/// same edition.
/// </summary>
internal static partial class EditionGenerators
{
    internal const int FavoritesPerArtist = 4;
    internal const int DiscoveriesPerArtist = 2;
    internal const int MixPerArtist = 10;
    internal const int FavoritesMinimum = 25;

    // A cluster makes a mix of its own with so many artists and so many tracks within the quota of an artist; a facet with as many artists
    // and enough tracks for the shortest mix.
    internal const int MinClusterArtists = 3;
    internal const int MinClusterTracks = 30;

    // A mix that would come out shorter does not come out: its number shows its last edition.
    internal const int MixMinimum = 15;

    private const double FamiliarAffinity = 0.6;
    private const double LovedAffinity = 0.7;
    private const double LovedWeight = 5;
    private const double SameCluster = 0.5;

    // A mix whose connection with a track outside the collection is weaker than this part of the strongest one is of another taste for that track.
    private const double LeastLink = 0.25;

    // What a track the last mixes held loses, as much as one that has just sounded.
    private const double ShownWeight = 0.30;
    private const int SilentDays = 60;
    private const int RestDays = 7;
    private const int AddedDays = 7;
    private const int MaxSimilarReleases = 10;

    /// <summary>
    /// Makes the editions of a list for a moment of its schedule.
    /// </summary>
    /// <param name="connection">
    /// The library, for the earlier editions.
    /// </param>
    /// <param name="data">
    /// The taste and the collection.
    /// </param>
    /// <param name="list">
    /// The list.
    /// </param>
    /// <param name="at">
    /// The local moment the edition comes out.
    /// </param>
    /// <param name="cancellationToken">
    /// Stops the work.
    /// </param>
    /// <param name="again">
    /// Whether the owner has the edition of that moment made again: a mix then differs from the one it replaces. The other lists follow their data.
    /// </param>
    /// <returns>
    /// One edition, or one for each mix; an edition without rows tells why.
    /// </returns>
    internal static IReadOnlyList<EditionDraft> Make(SqliteConnection connection, EditionData data, EditionList list, DateTime at, CancellationToken cancellationToken,
        bool again = false)
    {
        var day = DateOnly.FromDateTime(at);
        if (list == EditionCatalog.Mix)
        {
            return Mixes(connection, data, at, again, cancellationToken);
        }

        if (list == EditionCatalog.WeeklyMood)
        {
            return [Mood(connection, data, day)];
        }

        var (rows, hint) = list.Generator switch
        {
            RecommendationSurfaces.OnRepeat => OnRepeat(data),
            RecommendationSurfaces.FavoritesMix => Favorites(connection, data, at),
            RecommendationSurfaces.ForgottenFavorites => Forgotten(connection, data, at),
            RecommendationSurfaces.WeeklyDiscoveries => Discoveries(connection, data, at, cancellationToken),
            RecommendationSurfaces.RightNow => Now(connection, data, at, cancellationToken),
            _ => Radar(connection, data, at),
        };
        return [new EditionDraft(list, 0, day, rows) { Hour = at.Hour, Hint = hint, ColdStart = data.ColdStart }];
    }

    private static (List<DraftRow>, EditionHint) OnRepeat(EditionData data)
    {
        var size = EditionCatalog.OnRepeat.Size;

        // The fresh favourites win the places; among the chosen the most played stands first, the latest at a tie. This list is the history
        // itself: it is the same before and after the taste is known.
        var ranked = Counted(data, (_, listens) => listens.Month > 0 ? listens.MonthWeight : 0, (_, listens) => Reason(ExplanationKind.OnRepeat, listens.Month));
        var place = ranked.Select((r, i) => (r.Track.RecordingId, i)).ToDictionary(p => p.RecordingId, p => p.i);
        var rows = EditionComposer.Compose(Picks(ranked, []), new EditionRules(size) { PerArtist = FavoritesPerArtist, LimitRepeats = false },
            chosen => chosen.OrderByDescending(p => data.Listens[p.Row.RecordingId].Month).ThenBy(p => place[p.Row.RecordingId]));
        return (rows, EditionHint.NoListens);
    }

    private static (List<DraftRow>, EditionHint) Favorites(SqliteConnection connection, EditionData data, DateTime at)
    {
        var ranked = ColdWhenNew(data, Counted(data, (track, _) =>
        {
            var affinity = data.Profile.Track(track.RecordingId, track.ArtistIds);
            return data.Liked.Contains(track.RecordingId) || affinity.Value >= LovedAffinity && affinity.Weight > 0 ? affinity.Value : 0;
        }, (_, _) => new Explanation(ExplanationKind.FavoriteTrack)));

        // Among full tracks, start with what has rested for a week.
        ranked = ranked.OrderBy(r => r.Track.Filler)
            .ThenByDescending(r => data.NowUtc - data.Listens[r.Track.RecordingId].LastUtc >= RestDays * EditionData.DayMs).ToList();
        var rules = new EditionRules(EditionCatalog.FavoritesMix.Size) { PerArtist = FavoritesPerArtist, Minimum = FavoritesMinimum };
        return Compose(connection, data, EditionCatalog.FavoritesMix, 0, at, ranked, rules, EditionHint.NoListens);
    }

    private static (List<DraftRow>, EditionHint) Forgotten(SqliteConnection connection, EditionData data, DateTime at)
    {
        if (data.FirstListenUtc is not { } first || data.NowUtc - first < 90 * EditionData.DayMs)
        {
            return ([], EditionHint.ShortHistory);
        }

        var ranked = ColdWhenNew(data, Counted(data, (track, listens) =>
        {
            var silent = (data.NowUtc - listens.LastUtc) / EditionData.DayMs;
            return silent < SilentDays || listens.Old < 3 ? 0
                : data.Profile.Track(track.RecordingId, track.ArtistIds).Value * Math.Min(1, listens.Count / 5.0) * (1 - Math.Pow(2, -silent / SilentDays));
        }, (_, listens) => Reason(ExplanationKind.LongSilent, listens.Count)));
        return Compose(connection, data, EditionCatalog.ForgottenFavorites, 0, at, ranked, new EditionRules(EditionCatalog.ForgottenFavorites.Size) { PerArtist = FavoritesPerArtist },
            EditionHint.NothingForgotten);
    }

    private static (List<DraftRow>, EditionHint) Discoveries(SqliteConnection connection, EditionData data, DateTime at, CancellationToken cancellationToken)
    {
        var unheard = data.Pool(data.Heard.Concat(data.Liked).ToHashSet());
        var offered = EditionData.OfferedLately(connection, DateOnly.FromDateTime(at));
        var pool = data.Pool(data.Heard.Concat(data.Liked).Concat(offered).ToHashSet());
        var ranked = data.ColdStart && data.SoundTaste is null ? Cold(data, pool)
            : Ranker.Rank(pool, data.Ranking.Context(data.Lately, data.Graph, data.Preferences.Novelty, 0, sound: false), cancellationToken);
        if (data.SoundTaste is { } taste)
        {
            // In the first weeks, too: a few listens tell how the taste sounds before they tell which artists it has.
            ranked = BySound(connection, data, taste, ranked, data.ColdStart ? Cold(data, pool) : ranked, cancellationToken);
        }

        // A track that got an answer without being heard may return, but not as the same edition. What is new does not wait for the next week:
        // the rest of four weeks already keeps the editions apart.
        Ranker.ChooseOpener(ranked, data.Profile, data.ColdStart && data.SoundTaste is null);
        var rules = new EditionRules(EditionCatalog.Discoveries.Size) { PerArtist = DiscoveriesPerArtist, PerAlbum = 1, KeepForNext = false };
        var rows = EditionComposer.Compose(Picks(ranked, EditionData.PreviousRows(connection, EditionCatalog.Discoveries, 0, at), open: true), rules, sound: data.Sound);
        return (rows, unheard.Count > 0 ? EditionHint.OfferedRecently : EditionHint.EverythingHeard);
    }

    // A mix to make: of a facet of the taste within a family, by the sound, or of a cluster of artists within a family, by the rules of v1.
    private sealed record MixPlan(GenreFamily Family, TrackCandidate[] Tracks, int? Facet, IReadOnlyList<ClusterArtist>? Members);

    private static IReadOnlyList<EditionDraft> Mixes(SqliteConnection connection, EditionData data, DateTime at, bool again, CancellationToken cancellationToken)
    {
        var day = DateOnly.FromDateTime(at);
        var pool = data.Pool();
        var facets = data.Ranking.Facets;
        var centers = facets.Select(f => f.Center).ToArray();

        // By the sound when there are facets of the taste. A family that makes no mix by the sound, as one whose tracks were not analysed, makes its mixes
        // by the rules of v1, as every family does without facets.
        var bySound = facets.Count == 0 ? [] : SoundGroups(data, pool, centers, [.. facets.Select(f => f.Weight)]);
        var covered = bySound.Select(g => g.Family).ToHashSet();
        var rest = facets.Count == 0 ? pool : [.. pool.Where(t => data.FamilyOf(t) is var family && family != GenreFamily.Unknown && !covered.Contains(family))];
        var plans = FirstOfEveryFamily([.. bySound.Select(g => new MixPlan(g.Family, g.Tracks, g.Facet, null))
            .Concat(FamilyClusters(data, rest, cancellationToken).Select(c => new MixPlan(c.Family, c.Tracks, null, c.Artists)))], p => p.Family);
        if (plans.Length == 0)
        {
            return [new EditionDraft(EditionCatalog.Mix, 0, day, []) { Hint = EditionHint.SmallCollection, ColdStart = data.ColdStart }];
        }

        var first = facets.Count > 0 && !EditionStore.HadFacetMixes(connection);
        var lastFacets = EditionData.LastFacets(connection, day, data.Ranking.Sounds, again);
        var lastMixes = EditionData.LastMixes(connection, day, again);
        // A mix by the sound also takes the number of the mix of its family by the rules of v1 that had most of its artists, on the first day by the
        // sound too. The numbers of the other mixes of a family stay theirs while there are free ones; a mix by the rules of v1 of the tracks nobody knows
        // the kind of gives its number away once the mixes follow the sound, which makes none of those.
        var byRules = lastMixes.Where(l => !lastFacets.ContainsKey(l.Key)).ToDictionary();
        var standing = lastMixes.Where(l => l.Value.Family is { } family && (facets.Count == 0 || family != GenreFamily.Unknown || lastFacets.ContainsKey(l.Key)))
            .Select(l => l.Key).ToArray();
        var slots = Slots(plans.Length, plans.SelectMany((plan, i) => plan.Facet is { } facet
            ? FacetPairs(i, (centers[facet], plan.Family), lastFacets).Concat(ClusterPairs(i, (ArtistsOf(plan.Tracks), plan.Family), byRules))
            : ClusterPairs(i, (plan.Members!.Select(a => a.Id).ToHashSet(), plan.Family), lastMixes)), standing);
        var outside = Outside(data, [.. plans.Select(p => ((IReadOnlyList<TrackCandidate>)p.Tracks, p.Family, p.Facet is { } f ? centers[f] : null))]);
        var drafts = new List<EditionDraft>();
        var empty = EditionHint.SmallCollection;

        // The history is one for all mixes of the day.
        var morning = new Lazy<(IReadOnlyDictionary<long, double>, IReadOnlySet<long>)>(() => EditionData.ShownInMixes(connection, day));
        var other = again ? new Lazy<(IReadOnlyDictionary<long, double>, IReadOnlySet<long>)>(() => EditionData.ShownInMixes(connection, day, again: true)) : morning;
        for (var i = 0; i < plans.Length; i++)
        {
            ScheduledRun.Check(cancellationToken);
            var plan = plans[i];
            var remade = again;
            var (rows, hint) = MixRows(connection, data, plan.Tracks, [.. outside[i]], slots[i], at, plan.Facet, plan.Family, remade, other.Value, cancellationToken);
            if (remade && rows.Count < MixMinimum)
            {
                // Too few tracks for another mix today: it is made as in the morning.
                remade = false;
                (rows, hint) = MixRows(connection, data, plan.Tracks, [.. outside[i]], slots[i], at, plan.Facet, plan.Family, remade, morning.Value, cancellationToken);
            }

            if (rows.Count < MixMinimum)
            {
                empty = hint;
                continue;
            }

            // The main artists of the whole taste; the card names the ones of the edition.
            var artists = plan.Members?.Select(a => a.Id).ToArray() ?? [.. plan.Tracks.Where(t => t.ArtistIds.Count > 0).GroupBy(t => t.ArtistIds[0])
                .OrderByDescending(g => data.ColdStart ? 0 : Loved(data, g.Key)).ThenByDescending(g => g.Count()).ThenBy(g => g.Key).Select(g => g.Key)];
            var named = NamedArtists(data, plan.Tracks, rows, artists, EditionData.PreviousNames(connection, slots[i], at, plan.Facet is not null, plan.Family, remade));
            if (plan.Facet is { } facet)
            {
                drafts.Add(new EditionDraft(EditionCatalog.Mix, slots[i], day, rows)
                {
                    Hint = hint,
                    Subtitle = FacetSubtitle(data, plan.Family, plan.Tracks, facets[facet].Label, named),
                    Artists = artists,
                    ColdStart = data.ColdStart,
                    Facet = (data.Ranking.Sounds.Model!, centers[facet]),
                    FirstBySound = first,
                    Family = plan.Family,
                });
            }
            else
            {
                drafts.Add(new EditionDraft(EditionCatalog.Mix, slots[i], day, rows)
                {
                    Hint = hint,
                    Subtitle = Subtitle(data, named, plan.Tracks, plan.Family),
                    Artists = artists,
                    ColdStart = data.ColdStart,
                    FirstBySound = first,
                    Family = plan.Family,
                });
            }
        }

        return drafts.Count == 0 ? [new EditionDraft(EditionCatalog.Mix, 0, day, []) { Hint = empty, ColdStart = data.ColdStart }] : drafts.OrderBy(d => d.Slot).ToArray();
    }

    /// <summary>
    /// The six mixes of the day: the first one of every family before the second one of any, so that a small kind of music keeps its mix beside the many
    /// of a large one. Their order stays.
    /// </summary>
    /// <typeparam name="T">
    /// A mix.
    /// </typeparam>
    /// <param name="mixes">
    /// The mixes that can be made, the best first.
    /// </param>
    /// <param name="family">
    /// The family of a mix.
    /// </param>
    /// <returns>
    /// At most <see cref="EditionCatalog.MaxMixes"/> of them.
    /// </returns>
    private static T[] FirstOfEveryFamily<T>(IReadOnlyList<T> mixes, Func<T, GenreFamily> family) =>
        [.. Enumerable.Range(0, mixes.Count).GroupBy(i => family(mixes[i])).Select(g => g.First()).Concat(Enumerable.Range(0, mixes.Count)).Distinct()
            .Take(EditionCatalog.MaxMixes).Order().Select(i => mixes[i])];

    // The clusters of the taste within every family, the one with most of the taste first: an artist of two kinds of music is in each by its tracks of
    // that kind, and what is too little of its kind for a mix stays out.
    private static List<(GenreFamily Family, IReadOnlyList<ClusterArtist> Artists, TrackCandidate[] Tracks)> FamilyClusters(EditionData data, IReadOnlyList<TrackCandidate> pool,
        CancellationToken cancellationToken)
    {
        var clusters = new List<(GenreFamily Family, IReadOnlyList<ClusterArtist> Artists, TrackCandidate[] Tracks)>();
        foreach (var family in pool.Where(t => t.ArtistIds.Count > 0).GroupBy(data.FamilyOf).OrderBy(g => g.Key))
        {
            var tracks = family.GroupBy(t => t.ArtistIds[0]).ToDictionary(g => g.Key, g => g.ToArray());
            var artists = tracks.Select(p => new ClusterArtist(p.Key, data.Ranking.Nodes[p.Key], data.ColdStart ? p.Value.Length : Loved(data, p.Key),
                p.Value.SelectMany(t => t.Styles).GroupBy(s => s, StringComparer.Ordinal).ToDictionary(g => g.Key, g => (double)g.Count() / p.Value.Length, StringComparer.Ordinal))).ToList();
            bool Suitable(IReadOnlyList<ClusterArtist> c) => FillsMix(c.SelectMany(a => tracks[a.Id]), MinClusterTracks) && c.Sum(a => a.Weight) > 0;
            var gathered = TasteClusters.Gather(TasteClusters.Find(artists, data.Graph, cancellationToken), Suitable, data.Graph);

            // A few artists of one kind have little to tell apart: the groups they fall into may each be too small, while all of them together make a mix.
            // The kind connects them; artists whose kind nobody knows are connected by nothing of the sort.
            IReadOnlyList<ClusterArtist> whole = [.. artists.OrderByDescending(a => a.Weight).ThenBy(a => a.Id)];
            clusters.AddRange((gathered.Count == 0 && family.Key != GenreFamily.Unknown && Suitable(whole) ? [whole] : gathered)
                .Select(c => (family.Key, c, c.SelectMany(a => tracks[a.Id]).ToArray())));
        }

        return [.. clusters.OrderByDescending(c => c.Artists.Sum(a => a.Weight)).ThenBy(c => c.Artists[0].Id).ThenBy(c => c.Family)];
    }

    /// <summary>
    /// Whether tracks can make a mix of their own: at least so many of them are left within the quota of an artist, counted as the mix counts it,
    /// for every main artist of a track, and they are of at least <see cref="MinClusterArtists"/> artists.
    /// </summary>
    /// <param name="tracks">
    /// The tracks.
    /// </param>
    /// <param name="least">
    /// How many tracks the quota has to leave.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when they can.
    /// </returns>
    internal static bool FillsMix(IEnumerable<TrackCandidate> tracks, int least)
    {
        var artists = new Dictionary<long, int>();
        var left = 0;
        foreach (var track in tracks.OrderBy(t => t.ArtistIds.Count).ThenBy(t => t.TrackId))
        {
            if (track.ArtistIds.Any(id => artists.GetValueOrDefault(id) >= MixPerArtist))
            {
                continue;
            }

            foreach (var id in track.ArtistIds)
            {
                artists[id] = artists.GetValueOrDefault(id) + 1;
            }

            left++;
        }

        return artists.Count >= MinClusterArtists && left >= least;
    }

    /// <summary>
    /// Chooses the groups that make the mixes, a group being the tracks of one family in one facet: the heaviest six of the ones that can make a mix of
    /// their own (<see cref="FillsMix"/> with <see cref="MixMinimum"/>), the ones that fill a whole mix first, but the first one of every family before
    /// the second one of any (<see cref="FirstOfEveryFamily"/>). Every other group gives its tracks to the chosen one of its family whose middle is nearest
    /// to its own, when it is at least <see cref="FacetTuning.SameKind"/>; otherwise they stay out.
    /// </summary>
    /// <param name="groups">
    /// The tracks of each group.
    /// </param>
    /// <param name="centers">
    /// The middles of the facets.
    /// </param>
    /// <param name="weights">
    /// The weights of the facets; a group weighs the share of its facet its tracks are.
    /// </param>
    /// <returns>
    /// The chosen groups in their order, with their tracks and the ones they took in; none when no group can make a mix.
    /// </returns>
    internal static List<(int Facet, GenreFamily Family, TrackCandidate[] Tracks)> GatherFacets(IReadOnlyList<(int Facet, GenreFamily Family, TrackCandidate[] Tracks)> groups,
        IReadOnlyList<float[]> centers, IReadOnlyList<double> weights)
    {
        var sizes = groups.GroupBy(g => g.Facet).ToDictionary(g => g.Key, g => g.Sum(f => f.Tracks.Length));
        var kept = FirstOfEveryFamily([.. groups.Where(g => FillsMix(g.Tracks, MixMinimum)).OrderByDescending(g => FillsMix(g.Tracks, MinClusterTracks))
            .ThenByDescending(g => weights[g.Facet] * g.Tracks.Length / sizes[g.Facet]).ThenBy(g => g.Facet).ThenBy(g => g.Family)], g => g.Family)
            .Select(g => (g.Facet, g.Family, Tracks: g.Tracks.ToList())).ToList();
        if (kept.Count == 0)
        {
            return [];
        }

        foreach (var (facet, family, tracks) in groups.Where(g => !kept.Any(k => k.Facet == g.Facet && k.Family == g.Family)))
        {
            var nearest = kept.Where(k => k.Family == family).Select(k => (Group: k, Same: Analysis.Sound.SoundMath.Dot(centers[facet], centers[k.Facet])))
                .Where(k => k.Same >= FacetTuning.SameKind).OrderByDescending(k => k.Same).Select(k => k.Group.Tracks).FirstOrDefault();
            nearest?.AddRange(tracks);
        }

        return kept.Select(k => (k.Facet, k.Family, k.Tracks.ToArray())).ToList();
    }

    /// <summary>
    /// Gives every group the number of the mix of its family whose facet had nearly the same middle, while that mix is shown; a new one takes the first
    /// free number. A mix made before the families gives its number to none.
    /// </summary>
    /// <param name="groups">
    /// The middles of the facets and the families of the groups that make the mixes, in their order.
    /// </param>
    /// <param name="last">
    /// The middle and the family of the last mix of each number (<see cref="EditionData.LastFacets"/>).
    /// </param>
    /// <returns>
    /// The numbers, in the order of the groups.
    /// </returns>
    internal static int[] FacetSlots(IReadOnlyList<(float[] Center, GenreFamily Family)> groups, IReadOnlyDictionary<int, (float[] Center, GenreFamily? Family)> last) =>
        Slots(groups.Count, groups.SelectMany((group, i) => FacetPairs(i, group, last)), Standing(last));

    private static IEnumerable<(int Cluster, int Slot, double Same)> FacetPairs(int index, (float[] Center, GenreFamily Family) group,
        IReadOnlyDictionary<int, (float[] Center, GenreFamily? Family)> last) => last.Where(l => l.Value.Family == group.Family)
        .Select(l => (Cluster: index, Slot: l.Key, Same: Analysis.Sound.SoundMath.Dot(group.Center, l.Value.Center))).Where(p => p.Same >= FacetTuning.SameFacet);

    private static double Loved(EditionData data, long artist)
    {
        var affinity = data.Profile.Artist(artist);
        return Math.Max(affinity.Value - 0.5, 0) * Math.Min(affinity.Weight, 10);
    }

    private static (List<DraftRow> Rows, EditionHint Hint) MixRows(SqliteConnection connection, EditionData data, IReadOnlyList<TrackCandidate> own,
        IReadOnlyList<TrackCandidate> outside, int slot, DateTime at, int? facet, GenreFamily family, bool again,
        (IReadOnlyDictionary<long, double> Shown, IReadOnlySet<long> Openers) history, CancellationToken cancellationToken)
    {
        // In the first weeks what sounded at all is the familiar, and the rest of the collection the less played.
        var context = data.ColdStart && outside.Count == 0 ? null : data.Ranking.Context(data.Profile, data.Graph, data.Preferences.Novelty, 0.1, facet);
        var ranked = data.ColdStart ? [.. Cold(data, own), .. context is null ? [] : Ranker.Rank(outside, context, cancellationToken)]
            : Ranker.Rank([.. own, .. outside], context!, cancellationToken);

        // A track that was in the mixes of the last days steps back, also when nobody played it, and gives its place to others of the same taste.
        ranked = [.. ranked.Select(r => history.Shown.TryGetValue(r.Track.RecordingId, out var part)
                ? r with { Score = r.Score - ShownWeight * part * Unevenness(r.Track.RecordingId, data.NowUtc), Parts = r.Parts with { Shown = part } } : r)
            .OrderByDescending(r => r.Score).ThenBy(r => r.Track.TrackId)];
        Ranker.ChooseOpener(ranked, data.Profile, data.ColdStart, history.Openers);
        var rules = new EditionRules(EditionCatalog.Mix.Size)
        {
            PerArtist = MixPerArtist, Minimum = MixMinimum, LessPlayedShare = data.Preferences.Novelty,
        };
        return Compose(connection, data, EditionCatalog.Mix, slot, at, ranked, rules, EditionHint.SmallCollection, r => r.Track.Network || !IsFamiliar(r), facet is not null, family, again);

        // Between 0.5 and 1.5, another one for every track and every edition: where the taste has hardly more tracks than two mixes hold, the tracks of one
        // edition must not all return together, or two editions would take turns.
        static double Unevenness(long recording, long now)
        {
            var hash = unchecked((ulong)recording * 0x9E3779B97F4A7C15 ^ (ulong)now * 0xBF58476D1CE4E5B9);
            hash = unchecked((hash ^ hash >> 30) * 0x94D049BB133111EB);
            return 0.5 + (hash >> 32) / (double)uint.MaxValue;
        }

        bool IsFamiliar(RankedTrack r) => (data.ColdStart || r.Parts.Affinity >= FamiliarAffinity) && data.Listens.GetValueOrDefault(r.Track.RecordingId).Count > 0;
    }

    /// <summary>
    /// The mixes a track outside the collection may come into by the connections of its artist with the artists of each mix: the ones whose connection is
    /// at least <see cref="LeastLink"/> of the strongest. A weak connection across tastes admits nothing.
    /// </summary>
    /// <param name="links">
    /// The connection with each mix.
    /// </param>
    /// <returns>
    /// The numbers of the mixes, in their order; none without any connection.
    /// </returns>
    internal static IReadOnlyList<int> Destinations(IReadOnlyList<double> links)
    {
        var most = links.Count == 0 ? 0 : links.Max();
        return most <= 0 ? [] : Enumerable.Range(0, links.Count).Where(i => links[i] > 0 && links[i] >= LeastLink * most).ToArray();
    }

    /// <summary>
    /// Gives every track outside the collection to a mix it is close to: by its own sound when it was heard, then by the connections of its artist
    /// in the graph (<see cref="Destinations"/>), then by the styles. A connection with an artist of several mixes counts for each of them by the share of
    /// the artist's tracks it holds, so that an artist with a few tracks in another mix does not take the candidates of its neighbours there. The tracks
    /// that may come into several mixes are shared between them by the strength of the connections: mixes of one taste that differ by the sound all get
    /// some, as their own tracks do. What is connected with none of them comes into none. Every track goes only to the mixes of its own family
    /// (<see cref="EditionData.FamilyOf"/>), which for a track whose fragment was analysed is the one heard in it.
    /// </summary>
    /// <param name="data">
    /// The taste and the candidates.
    /// </param>
    /// <param name="groups">
    /// The tracks of each mix from the collection, its family and its middle by the sound, <see langword="null"/> for a mix by the rules of v1: a track outside
    /// the collection comes only into a mix of its own family, whatever its sound, connections or styles say of the others.
    /// </param>
    /// <returns>
    /// The candidates of each mix, in the order of the mixes.
    /// </returns>
    private static List<TrackCandidate>[] Outside(EditionData data, IReadOnlyList<(IReadOnlyList<TrackCandidate> Tracks, GenreFamily Family, float[]? Center)> groups)
    {
        var mixes = groups.Select(g => g.Tracks).ToArray();
        var result = mixes.Select(_ => new List<TrackCandidate>()).ToArray();
        var network = data.NetworkPool();
        if (network.Count == 0)
        {
            return result;
        }

        var counts = mixes.Select(m => m.Where(t => t.ArtistIds.Count > 0).CountBy(t => data.Ranking.Nodes[t.ArtistIds[0]]).ToDictionary(StringComparer.Ordinal)).ToArray();
        var totals = counts.SelectMany(c => c).GroupBy(c => c.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => (double)g.Sum(c => c.Value), StringComparer.Ordinal);
        var styles = mixes.Select(m => m.SelectMany(t => t.Styles).GroupBy(s => s, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => (double)g.Count() / m.Count, StringComparer.Ordinal)).ToArray();

        // How many connected tracks each mix should have had so far by the strength of the connections, and how many it got.
        var (due, got) = (new double[mixes.Length], new double[mixes.Length]);
        foreach (var artist in network.GroupBy(t => t.ArtistIds[0]))
        {
            var node = data.Ranking.NetworkNodes.GetValueOrDefault(artist.Key) ?? data.Ranking.Nodes.GetValueOrDefault(artist.Key);
            var connections = new double[mixes.Length];
            foreach (var neighbour in node is null ? [] : data.Graph.Neighbours(node))
            {
                for (var i = 0; i < mixes.Length; i++)
                {
                    connections[i] += counts[i].TryGetValue(neighbour.Node, out var held) ? neighbour.Strength * held / totals[neighbour.Node] : 0;
                }
            }

            // The family is the track's own: an analysed track by the styles heard in it, the others by the neighbours of their artist.
            foreach (var track in artist)
            {
                var family = data.FamilyOf(track);
                var allowed = Enumerable.Range(0, mixes.Length).Where(i => groups[i].Family == family).ToArray();
                if (allowed.Length == 0)
                {
                    continue;
                }

                var links = Enumerable.Range(0, mixes.Length).Select(i => allowed.Contains(i) ? connections[i] : 0).ToArray();
                var destinations = Destinations(links);
                var heard = allowed.Where(i => groups[i].Center is not null).ToArray();
                var home = track.Sound is { } sound && heard.Length > 0 ? heard[FacetClusters.Nearest(sound.Vector, [.. heard.Select(i => groups[i].Center!)]).Group]
                    : destinations.Count > 0 ? Connected(links, destinations)
                    : Best([.. Enumerable.Range(0, mixes.Length).Select(i => allowed.Contains(i) ? track.Styles.Sum(s => styles[i].GetValueOrDefault(s)) : 0)]);
                if (home is { } mix)
                {
                    result[mix].Add(track);
                }
            }
        }

        return result;

        // The mix it may come into that is furthest behind its part of the connected tracks; at a tie the first.
        int Connected(double[] links, IReadOnlyList<int> destinations)
        {
            var strength = destinations.Sum(i => links[i]);
            foreach (var i in destinations)
            {
                due[i] += links[i] / strength;
            }

            var mix = destinations.MaxBy(i => due[i] - got[i]);
            got[mix]++;
            return mix;
        }

        static int? Best(double[] links) => links.Max() is > 0 and var most ? Array.IndexOf(links, most) : null;
    }

    /// <summary>
    /// The groups of the mixes by the facets of the taste within the families of music (<see cref="GenreFamilies"/>), the heaviest six: first the ones that fill a
    /// mix, then the smaller ones. A track goes to the facet it sounds most like, among the tracks of its family; one that was not analysed goes where most tracks
    /// of its artist and its family are. A group that makes no mix gives its tracks to the nearest one of its family that does, when it sounds near enough
    /// (<see cref="GatherFacets"/>).
    /// </summary>
    /// <returns>
    /// The groups that may make the mixes; none when no group can.
    /// </returns>
    private static List<(int Facet, GenreFamily Family, TrackCandidate[] Tracks)> SoundGroups(EditionData data, IReadOnlyList<TrackCandidate> pool, float[][] centers,
        IReadOnlyList<double> weights)
    {
        var families = pool.ToDictionary(t => t.TrackId, data.FamilyOf);
        var known = pool.Where(t => t.Sound is not null).ToDictionary(t => t.TrackId, t => FacetClusters.Nearest(t.Sound!.Vector, centers).Group);

        // A track that was not analysed goes where most analysed tracks of its artist and its family went.
        var homes = pool.Where(t => t.ArtistIds.Count > 0 && known.ContainsKey(t.TrackId)).GroupBy(t => (t.ArtistIds[0], families[t.TrackId]))
            .ToDictionary(g => g.Key, g => g.GroupBy(t => known[t.TrackId]).OrderByDescending(f => f.Count()).ThenBy(f => f.Key).First().Key);
        var all = pool.Select(t => (Track: t, Family: families[t.TrackId],
                Facet: known.TryGetValue(t.TrackId, out var own) ? own : t.ArtistIds.Count > 0 && homes.TryGetValue((t.ArtistIds[0], families[t.TrackId]), out var home) ? home : -1))
            .Where(t => t.Facet >= 0).GroupBy(t => (t.Facet, t.Family), t => t.Track).OrderBy(g => g.Key.Facet).ThenBy(g => g.Key.Family)
            .Select(g => (g.Key.Facet, g.Key.Family, Tracks: g.ToArray())).ToArray();
        return GatherFacets(all, centers, weights);
    }

    // The styles of the family the model heard in the tracks of the mix, then the genre tags of the family, then the name of the family. A mix of the
    // tracks whose family nobody knows keeps the name of its facet.
    private static string FacetSubtitle(EditionData data, GenreFamily family, IReadOnlyList<TrackCandidate> tracks, string facet, IReadOnlyList<long> artists)
    {
        var label = family == GenreFamily.Unknown ? facet : FacetStore.Label(tracks.DistinctBy(t => t.RecordingId).Select(t => data.HeardStyles.GetValueOrDefault(t.RecordingId))
            .OfType<IReadOnlyList<Analysis.Sound.SoundStyle>>().Select(styles => (IReadOnlyList<Analysis.Sound.SoundStyle>)styles.Where(s => GenreFamilies.OfLabel(s.Name) == family).ToArray())
            .Where(styles => styles.Count > 0));
        if (string.IsNullOrEmpty(label))
        {
            var tag = tracks.SelectMany(t => t.Styles).Where(s => GenreFamilies.OfTag(s)?.Family == family).GroupBy(s => s, StringComparer.Ordinal)
                .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).Select(g => data.Ranking.StyleNames.GetValueOrDefault(g.Key, g.Key)).FirstOrDefault();
            label = string.IsNullOrEmpty(tag) ? null : char.ToUpper(tag[0], CultureInfo.InvariantCulture) + tag[1..];
        }

        return new MixSubtitle(label, Names(data, artists)) { Family = label is null ? GenreFamilies.Code(family) : null }.Save();
    }

    /// <summary>
    /// Gives a cluster the number of the mix of its family it was, when at least half of the artists are the same; a new one takes the first free number.
    /// A mix made before the families gives its number to none.
    /// </summary>
    internal static int[] Slots(IReadOnlyList<(HashSet<long> Artists, GenreFamily Family)> clusters, IReadOnlyDictionary<int, (HashSet<long> Artists, GenreFamily? Family)> last) =>
        Slots(clusters.Count, clusters.SelectMany((cluster, i) => ClusterPairs(i, cluster, last)), Standing(last));

    private static HashSet<long> ArtistsOf(IEnumerable<TrackCandidate> tracks) => [.. tracks.Where(t => t.ArtistIds.Count > 0).Select(t => t.ArtistIds[0])];

    // The numbers whose last mix stands in for a day without an edition: a mix made before the families gives way to the first ones with a family.
    private static int[] Standing<T>(IReadOnlyDictionary<int, (T, GenreFamily? Family)> last) => [.. last.Where(l => l.Value.Family is not null).Select(l => l.Key)];

    private static IEnumerable<(int Cluster, int Slot, double Same)> ClusterPairs(int index, (HashSet<long> Artists, GenreFamily Family) cluster,
        IReadOnlyDictionary<int, (HashSet<long> Artists, GenreFamily? Family)> last) => last.Where(l => l.Value.Family == cluster.Family).Select(l => (Cluster: index, Slot: l.Key,
            Same: (double)cluster.Artists.Intersect(l.Value.Artists).Count() / Math.Max(1, cluster.Artists.Union(l.Value.Artists).Count()))).Where(p => p.Same >= SameCluster);

    // The most alike pairs keep their number first; what is left takes a free number, the first one no mix stands in for when there is one.
    private static int[] Slots(int count, IEnumerable<(int Cluster, int Slot, double Same)> alike, IReadOnlyCollection<int> kept)
    {
        var result = new int[count];
        foreach (var (cluster, slot, _) in alike.OrderByDescending(p => p.Same).ThenBy(p => p.Slot))
        {
            if (result[cluster] == 0 && !result.Contains(slot))
            {
                result[cluster] = slot;
            }
        }

        for (var i = 0; i < result.Length; i++)
        {
            if (result[i] == 0)
            {
                // A number no shown mix holds first: a mix that was short today keeps showing its last edition under its own.
                var free = Enumerable.Range(1, EditionCatalog.MaxMixes).Where(slot => !result.Contains(slot)).ToArray();
                result[i] = free.Where(slot => !kept.Contains(slot)).DefaultIfEmpty(free[0]).First();
            }
        }

        return result;
    }

    // The style most tracks of the family have, or the name of the family when none of their styles is of it.
    private static string Subtitle(EditionData data, IReadOnlyList<long> artists, IReadOnlyList<TrackCandidate> tracks, GenreFamily family)
    {
        var style = tracks.SelectMany(t => t.Styles).Where(s => family == GenreFamily.Unknown || GenreFamilies.OfTag(s)?.Family == family)
            .GroupBy(s => s, StringComparer.Ordinal).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => data.Ranking.StyleNames.GetValueOrDefault(g.Key, g.Key)).FirstOrDefault();
        var label = string.IsNullOrEmpty(style) ? null : char.ToUpper(style[0], CultureInfo.InvariantCulture) + style[1..];
        return new MixSubtitle(label, Names(data, artists)) { Family = label is null ? GenreFamilies.Code(family) : null }.Save();
    }

    // The card names the artists the edition itself has most of. One the card before it named counts for half: another artist with nearly as many tracks
    // goes first, and the card tells that the mix is a new one. With as many tracks they stand in the order of the taste.
    private static long[] NamedArtists(EditionData data, IReadOnlyList<TrackCandidate> own, IReadOnlyList<DraftRow> rows, long[] taste, HashSet<string> before)
    {
        var main = own.Where(t => t.ArtistIds.Count > 0).DistinctBy(t => t.RecordingId).ToDictionary(t => t.RecordingId, t => t.ArtistIds[0]);
        return [.. rows.Where(r => main.ContainsKey(r.RecordingId)).CountBy(r => main[r.RecordingId])
            .OrderByDescending(c => before.Contains(data.Ranking.Names[data.Ranking.Nodes[c.Key]]) ? c.Value / 2.0 : c.Value)
            .ThenBy(c => Array.IndexOf(taste, c.Key)).Select(c => c.Key)];
    }

    private static string[] Names(EditionData data, IEnumerable<long> artists) =>
        artists.Take(3).Select(id => data.Ranking.Names[data.Ranking.Nodes[id]]).ToArray();

    // «Радар релизов»: what the subscriptions and the common feed found, and what came into the collection this week.
    private static (List<DraftRow>, EditionHint) Radar(SqliteConnection connection, EditionData data, DateTime at)
    {
        var pool = data.Pool();
        var loved = data.Profile.Artists.Where(id => data.Profile.Artist(id) is { Value: > LovedAffinity, Weight: >= LovedWeight }).ToHashSet();
        var lovedNodes = loved.Where(data.Ranking.Nodes.ContainsKey).ToDictionary(id => data.Ranking.Nodes[id], id => id, StringComparer.Ordinal);
        var neverNames = data.Ranking.Never.Artists.Where(data.Ranking.Nodes.ContainsKey).Select(id => TextNormalizer.Normalize(data.Ranking.Names[data.Ranking.Nodes[id]]))
            .ToHashSet(StringComparer.Ordinal);
        var refused = RefusedArtists.Read(connection);

        // A joint release has a row for each artist of it that is known: one excluded artist is enough to leave it out, whoever stands for it in the list.
        var never = data.Ranking.Never.Artists.Where(data.Ranking.Nodes.ContainsKey).Select(id => data.Ranking.Nodes[id]).ToHashSet(StringComparer.Ordinal);
        var credits = connection.Query(
            """
            SELECT release_group, artist, title, artist_mbid, NULL FROM fresh_release
            UNION ALL SELECT f.release_key, a.name, f.title, a.mbid, a.id FROM follow_release f JOIN artist a ON a.id = f.artist_id
            """, r => new ReleaseOffer(0, ReleaseOffer.ReleaseGroupPrefix + r.GetString(0), r.GetString(1), r.GetString(2)) { ArtistMbid = r.GetStringOrNull(3), ArtistId = r.GetInt64OrNull(4) })
            .ToLookup(c => c.ReleaseGroup!, StringComparer.Ordinal);
        var refusedGroups = credits.Where(group => group.Any(c => c.ArtistMbid is { } mbid && Graph.ArtistGraph.Node(mbid) is var node && (refused.Has(node) || never.Contains(node)) ||
            c.ArtistId is { } id && data.Ranking.Never.Artists.Contains(id))).Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
        var groups = new List<(double Rank, List<EditionPick> Picks)>();
        var shownAlbums = new HashSet<long>();
        var similar = 0;

        // Such a release does not come back as an album that was added lately either. Files that do not know the group are found by the title of a new one.
        if (refusedGroups.Count > 0)
        {
            shownAlbums.UnionWith(connection.Query("SELECT r.id, g.mbid FROM release r JOIN release_group g ON g.id = r.release_group_id WHERE g.mbid IS NOT NULL",
                r => (Id: r.GetInt64(0), Group: r.GetString(1))).Where(r => refusedGroups.Contains(r.Group)).Select(r => r.Id));
            shownAlbums.UnionWith(data.NewReleases.Where(r => refusedGroups.Contains(r.Group)).SelectMany(r => credits[r.Group]).Select(Owned).OfType<long>());
        }

        foreach (var release in data.NewReleases)
        {
            if (release.ArtistId is { } id && data.Ranking.Never.Artists.Contains(id) || neverNames.Contains(TextNormalizer.Normalize(release.Artist)) || OutOfYears(release.Date) ||
                refusedGroups.Contains(release.Group) ||
                release is { ArtistId: null, ArtistMbid: { } outside } && refused.Has(Graph.ArtistGraph.Node(outside), release.Artist))
            {
                continue;
            }

            var (rank, reason) = Why(release);
            if (reason is null)
            {
                continue;
            }

            var offer = new ReleaseOffer(0, ReleaseOffer.ReleaseGroupPrefix + release.Group, release.Artist, release.Title)
            {
                ArtistMbid = release.ArtistMbid, ArtistId = release.ArtistId, Date = release.Date, Reason = reason, Score = rank,
            };
            if (data.RefusedOffers.Contains(offer.Key))
            {
                continue;
            }

            if (Owned(offer) is { } album)
            {
                if (shownAlbums.Add(album))
                {
                    groups.Add((rank, Tracks(pool.Where(t => t.ReleaseId == album).ToArray(), reason, rank)));
                }

                continue;
            }

            if (reason.Kind == ExplanationKind.NewBySimilar && ++similar > MaxSimilarReleases)
            {
                continue;
            }

            var artist = release.ArtistId ?? -1 - (long)(uint)string.GetHashCode(TextNormalizer.Normalize(release.Artist), StringComparison.Ordinal);
            var row = new DraftRow(new ExposureEntry(release.Followed ? "follow" : "listenbrainz", rank, null, reason), 0, offer);
            groups.Add((rank, [new EditionPick(row, [artist], null, false)]));
        }

        foreach (var album in pool.Where(t => data.NowUtc - data.AddedAt.GetValueOrDefault(t.TrackId) < AddedDays * EditionData.DayMs).GroupBy(t => t.ReleaseId ?? -t.TrackId))
        {
            if (shownAlbums.Add(album.Key))
            {
                var tracks = album.ToArray();
                var rank = 1.5 + Affinity(tracks[0]);
                groups.Add((rank, Tracks(tracks, new Explanation(ExplanationKind.AddedLately, data.ReleaseTitles.GetValueOrDefault(album.Key)), rank)));
            }
        }

        var previous = EditionData.PreviousRows(connection, EditionCatalog.ReleaseRadar, 0, at);
        var picks = groups.OrderByDescending(g => g.Rank).SelectMany(g => g.Picks)
            .Select(p => p with { Repeated = previous.Contains(p.Row.Offer?.Key ?? EditionData.TrackKey(p.Row.RecordingId)) }).ToList();

        // Every new release is shown; a week that brought nothing has no edition, the last one stays behind «Прошлый выпуск».
        return (EditionComposer.Compose(picks, new EditionRules(EditionCatalog.ReleaseRadar.Size) { KeepForNext = false }), EditionHint.NoReleases);

        double Affinity(TrackCandidate track) => data.Profile.Track(track.RecordingId, track.ArtistIds).Value;

        long? Owned(ReleaseOffer offer) => EditionStore.OwnedTrack(connection, offer) is { } track ? pool.FirstOrDefault(t => t.TrackId == track)?.ReleaseId : null;

        bool OutOfYears(string? date) => int.TryParse(date.AsSpan(0, Math.Min(4, date?.Length ?? 0)), NumberStyles.None, CultureInfo.InvariantCulture, out var year) &&
            (year < data.Preferences.YearFrom || year > data.Preferences.YearTo);

        (double Rank, Explanation? Reason) Why(NewRelease release)
        {
            if (release.Followed)
            {
                return (3 + data.Profile.Artist(release.ArtistId!.Value).Value, new Explanation(ExplanationKind.NewRelease, release.Artist, release.Artist));
            }

            if (release.ArtistId is { } own && loved.Contains(own))
            {
                return (2 + data.Profile.Artist(own).Value, new Explanation(ExplanationKind.NewByFavorite, release.Artist, release.Artist));
            }

            var node = release.ArtistMbid is { } mbid ? Recommendations.Graph.ArtistGraph.Node(mbid) : null;
            var neighbour = node is null ? null : data.Graph.Neighbours(node).FirstOrDefault(n => lovedNodes.ContainsKey(n.Node));
            return neighbour is null ? (0, null)
                : (1 + Math.Min(1, neighbour.Strength), new Explanation(ExplanationKind.NewBySimilar, data.Ranking.Names[neighbour.Node], release.Artist));
        }

        // One track of a single, two of anything longer, the closest to the taste.
        List<EditionPick> Tracks(IReadOnlyList<TrackCandidate> tracks, Explanation reason, double rank) =>
            Picks(tracks.OrderByDescending(Affinity).ThenBy(t => t.TrackId).Take(tracks.Count <= 2 ? 1 : 2)
                .Select(t => new RankedTrack(t, rank, new ScoreParts(0, 0, Affinity(t), 0, Math.Min(1, t.Fatigue), 1), reason)).ToList(), []);
    }

    // The tracks the owner has heard, with a score above zero, best first.
    private static List<RankedTrack> Counted(EditionData data, Func<TrackCandidate, ListenCount, double> score, Func<TrackCandidate, ListenCount, Explanation> reason) =>
        data.Pool().Where(t => data.Listens.GetValueOrDefault(t.RecordingId).Count > 0).Select(t =>
        {
            var listens = data.Listens[t.RecordingId];
            var parts = new ScoreParts(0, 0, data.Profile.Track(t.RecordingId, t.ArtistIds).Value, 0, Math.Min(1, t.Fatigue), 1);
            return new RankedTrack(t, score(t, listens), parts, reason(t, listens));
        }).Where(r => r.Score > 0).OrderByDescending(r => r.Score).ThenBy(r => r.Track.TrackId).ToList();

    // The first weeks: the artists the collection has most of, and what was added lately.
    private static List<RankedTrack> Cold(EditionData data, IReadOnlyList<TrackCandidate> pool)
    {
        var counts = data.Ranking.Pool.Where(t => t.ArtistIds.Count > 0).GroupBy(t => t.ArtistIds[0]).ToDictionary(g => g.Key, g => g.Count());
        var frequency = Ranker.Percentiles(pool.Select(t => t.ArtistIds.Count == 0 ? 0.0 : counts.GetValueOrDefault(t.ArtistIds[0])).ToArray());
        var recency = Ranker.Percentiles(pool.Select(t => (double)data.AddedAt.GetValueOrDefault(t.TrackId)).ToArray());
        return pool.Select((t, i) => new RankedTrack(t, 0.6 * frequency[i] + 0.4 * recency[i], new ScoreParts(0, 0, 0.5, t.IsNew ? 1 : 0, 0, 1),
            new Explanation(ExplanationKind.InCollection, t.ArtistIds.Count == 0 ? null : data.Ranking.Names[data.Ranking.Nodes[t.ArtistIds[0]]])))
            .OrderByDescending(r => r.Score).ThenBy(r => r.Track.TrackId).ToList();
    }

    // The first weeks: what a list may hold is the same, but the order is by the artists and the additions, because the taste of a few listens
    // is an accident.
    private static List<RankedTrack> ColdWhenNew(EditionData data, List<RankedTrack> ranked)
    {
        if (!data.ColdStart)
        {
            return ranked;
        }

        var reasons = ranked.ToDictionary(r => r.Track.TrackId, r => r.Reason);
        return Cold(data, ranked.Select(r => r.Track).ToArray()).Select(r => r with { Reason = reasons[r.Track.TrackId] }).ToList();
    }

    private static (List<DraftRow>, EditionHint) Compose(SqliteConnection connection, EditionData data, EditionList list, int slot, DateTime at, List<RankedTrack> ranked, EditionRules rules, EditionHint empty,
        Func<RankedTrack, bool>? lessPlayed = null, bool bySound = false, GenreFamily? family = null, bool again = false) =>
        (EditionComposer.Compose(Picks(ranked, EditionData.PreviousRows(connection, list, slot, at, bySound, family, again), lessPlayed,
            open: list == EditionCatalog.Mix || list == EditionCatalog.FavoritesMix), rules, sound: data.Sound), ranked.Count > 0 ? EditionHint.NothingNew : empty);

    private static List<EditionPick> Picks(IEnumerable<RankedTrack> ranked, HashSet<string> previous, Func<RankedTrack, bool>? lessPlayed = null, bool open = false) => ranked.Select((r, i) =>
        new EditionPick(new DraftRow(ExposureEntry.Of(r), r.Track.RecordingId), r.Track.ArtistIds, r.Track.ReleaseId, previous.Contains(EditionData.TrackKey(r.Track.RecordingId)),
            lessPlayed?.Invoke(r) == true) { Opener = open && i == 0 }).ToList();

    private static Explanation Reason(ExplanationKind kind, int count) => new(kind, Detail: count.ToString(CultureInfo.InvariantCulture));
}
