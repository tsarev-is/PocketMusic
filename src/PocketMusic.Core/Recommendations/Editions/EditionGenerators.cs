using System.Globalization;
using Microsoft.Data.Sqlite;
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
    /// <returns>
    /// One edition, or one for each mix; an edition without rows tells why.
    /// </returns>
    internal static IReadOnlyList<EditionDraft> Make(SqliteConnection connection, EditionData data, EditionList list, DateTime at, CancellationToken cancellationToken)
    {
        var day = DateOnly.FromDateTime(at);
        if (list == EditionCatalog.Mix)
        {
            return Mixes(connection, data, at, cancellationToken);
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

    private static IReadOnlyList<EditionDraft> Mixes(SqliteConnection connection, EditionData data, DateTime at, CancellationToken cancellationToken)
    {
        var day = DateOnly.FromDateTime(at);
        var pool = data.Pool();
        if (FacetMixes(connection, data, pool, at, cancellationToken) is { } bySound)
        {
            return bySound;
        }

        var tracks = pool.Where(t => t.ArtistIds.Count > 0).GroupBy(t => t.ArtistIds[0]).ToDictionary(g => g.Key, g => g.ToArray());
        var artists = tracks.Select(p => new ClusterArtist(p.Key, data.Ranking.Nodes[p.Key], Weight(p.Key, p.Value.Length),
            p.Value.SelectMany(t => t.Styles).GroupBy(s => s, StringComparer.Ordinal).ToDictionary(g => g.Key, g => (double)g.Count() / p.Value.Length, StringComparer.Ordinal))).ToList();
        var found = TasteClusters.Find(artists, data.Graph, cancellationToken);
        var clusters = TasteClusters.Gather(found, c => FillsMix(c.SelectMany(a => tracks[a.Id]), MinClusterTracks) && c.Sum(a => a.Weight) > 0, data.Graph)
            .Take(EditionCatalog.MaxMixes).Select(c => (Artists: c, Tracks: c.SelectMany(a => tracks[a.Id]).ToArray())).ToList();
        if (clusters.Count == 0)
        {
            return [new EditionDraft(EditionCatalog.Mix, 0, day, []) { Hint = EditionHint.SmallCollection, ColdStart = data.ColdStart }];
        }

        var slots = Slots(clusters.Select(c => c.Artists.Select(a => a.Id).ToHashSet()).ToList(), EditionData.LastMixes(connection, day));
        var drafts = new List<EditionDraft>();
        var empty = EditionHint.SmallCollection;
        var outside = Outside(data, clusters.Select(c => (c.Artists.Select(a => a.Node).ToHashSet(StringComparer.Ordinal),
            c.Tracks.SelectMany(t => t.Styles).GroupBy(s => s, StringComparer.Ordinal).ToDictionary(g => g.Key, g => (double)g.Count() / c.Tracks.Length, StringComparer.Ordinal))).ToArray(), null);
        for (var i = 0; i < clusters.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (members, own) = clusters[i];
            var (rows, hint) = MixRows(connection, data, own, [.. outside[i]], slots[i], at, null, cancellationToken);
            if (rows.Count < MixMinimum)
            {
                empty = hint;
                continue;
            }

            drafts.Add(new EditionDraft(EditionCatalog.Mix, slots[i], day, rows)
            {
                Hint = hint,
                Subtitle = Subtitle(data, members, own),
                Artists = members.Select(a => a.Id).ToArray(),
                ColdStart = data.ColdStart,
            });
        }

        return drafts.Count == 0 ? [new EditionDraft(EditionCatalog.Mix, 0, day, []) { Hint = empty, ColdStart = data.ColdStart }] : drafts.OrderBy(d => d.Slot).ToArray();

        double Weight(long artist, int count) => data.ColdStart ? count : Loved(data, artist);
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
    /// Chooses the facets that make the mixes, the heaviest six of the ones that can make a mix of their own (<see cref="FillsMix"/> with
    /// <see cref="MixMinimum"/>), the ones that fill a whole mix first; every other facet gives its tracks to the chosen one whose middle is
    /// nearest to its own.
    /// </summary>
    /// <param name="groups">
    /// The tracks of each facet.
    /// </param>
    /// <param name="centers">
    /// The middles of the facets.
    /// </param>
    /// <param name="weights">
    /// The weights of the facets.
    /// </param>
    /// <returns>
    /// The chosen facets in their order, with their tracks and the ones they took in; none when no facet can make a mix.
    /// </returns>
    internal static List<(int Facet, TrackCandidate[] Tracks)> GatherFacets(IReadOnlyList<(int Facet, TrackCandidate[] Tracks)> groups, IReadOnlyList<float[]> centers,
        IReadOnlyList<double> weights)
    {
        var kept = groups.Where(g => FillsMix(g.Tracks, MixMinimum)).OrderByDescending(g => FillsMix(g.Tracks, MinClusterTracks)).ThenByDescending(g => weights[g.Facet])
            .ThenBy(g => g.Facet).Take(EditionCatalog.MaxMixes).Select(g => (g.Facet, Tracks: g.Tracks.ToList())).ToList();
        if (kept.Count == 0)
        {
            return [];
        }

        foreach (var (facet, tracks) in groups.Where(g => !kept.Any(k => k.Facet == g.Facet)))
        {
            kept.MaxBy(k => Analysis.Sound.SoundMath.Dot(centers[facet], centers[k.Facet])).Tracks.AddRange(tracks);
        }

        return kept.Select(k => (k.Facet, k.Tracks.ToArray())).ToList();
    }

    /// <summary>
    /// Gives every facet the number of the mix whose facet had nearly the same middle, while that mix is shown; a new one takes the first free number.
    /// </summary>
    /// <param name="centers">
    /// The middles of the facets that make the mixes, in their order.
    /// </param>
    /// <param name="last">
    /// The middle of the last mix of each number (<see cref="EditionData.LastFacets"/>).
    /// </param>
    /// <returns>
    /// The numbers, in the order of the facets.
    /// </returns>
    internal static int[] FacetSlots(IReadOnlyList<float[]> centers, IReadOnlyDictionary<int, float[]> last) => Slots(centers.Count,
        centers.SelectMany((center, i) => last.Select(l => (Cluster: i, Slot: l.Key, Same: Analysis.Sound.SoundMath.Dot(center, l.Value)))).Where(p => p.Same >= FacetTuning.SameFacet));

    private static double Loved(EditionData data, long artist)
    {
        var affinity = data.Profile.Artist(artist);
        return Math.Max(affinity.Value - 0.5, 0) * Math.Min(affinity.Weight, 10);
    }

    private static (List<DraftRow> Rows, EditionHint Hint) MixRows(SqliteConnection connection, EditionData data, IReadOnlyList<TrackCandidate> own,
        IReadOnlyList<TrackCandidate> outside, int slot, DateTime at, int? facet, CancellationToken cancellationToken)
    {
        // In the first weeks what sounded at all is the familiar, and the rest of the collection the less played.
        var context = data.ColdStart && outside.Count == 0 ? null : data.Ranking.Context(data.Profile, data.Graph, data.Preferences.Novelty, 0.1, facet);
        var ranked = data.ColdStart ? [.. Cold(data, own), .. context is null ? [] : Ranker.Rank(outside, context, cancellationToken)]
            : Ranker.Rank([.. own, .. outside], context!, cancellationToken);
        Ranker.ChooseOpener(ranked, data.Profile, data.ColdStart);
        var rules = new EditionRules(EditionCatalog.Mix.Size)
        {
            PerArtist = MixPerArtist, Minimum = MixMinimum, LessPlayedShare = data.Preferences.Novelty,
        };
        return Compose(connection, data, EditionCatalog.Mix, slot, at, ranked, rules, EditionHint.SmallCollection, r => r.Track.Network || !IsFamiliar(r), facet is not null);

        bool IsFamiliar(RankedTrack r) => (data.ColdStart || r.Parts.Affinity >= FamiliarAffinity) && data.Listens.GetValueOrDefault(r.Track.RecordingId).Count > 0;
    }

    /// <summary>
    /// Gives every track outside the collection to the mix it is closest to: by its own sound when it was heard, then by the connections of its artist
    /// in the graph, then by the styles. What is connected with none of them comes into none.
    /// </summary>
    /// <param name="data">
    /// The taste and the candidates.
    /// </param>
    /// <param name="mixes">
    /// The artists and the shares of the styles of each mix.
    /// </param>
    /// <param name="centers">
    /// The middles of the mixes by the sound, or <see langword="null"/> for the mixes by the rules of v1.
    /// </param>
    /// <returns>
    /// The candidates of each mix, in the order of the mixes.
    /// </returns>
    private static List<TrackCandidate>[] Outside(EditionData data, IReadOnlyList<(HashSet<string> Nodes, Dictionary<string, double> Styles)> mixes, IReadOnlyList<float[]>? centers)
    {
        var result = mixes.Select(_ => new List<TrackCandidate>()).ToArray();
        foreach (var artist in data.NetworkPool().GroupBy(t => t.ArtistIds[0]))
        {
            var node = data.Ranking.NetworkNodes.GetValueOrDefault(artist.Key) ?? data.Ranking.Nodes.GetValueOrDefault(artist.Key);
            var links = new double[mixes.Count];
            foreach (var neighbour in node is null ? [] : data.Graph.Neighbours(node))
            {
                for (var i = 0; i < links.Length; i++)
                {
                    links[i] += mixes[i].Nodes.Contains(neighbour.Node) ? neighbour.Strength : 0;
                }
            }

            foreach (var track in artist)
            {
                var home = track.Sound is { } sound && centers is not null ? FacetClusters.Nearest(sound.Vector, centers).Group
                    : Best(links) ?? Best(mixes.Select(m => track.Styles.Sum(s => m.Styles.GetValueOrDefault(s))).ToArray());
                if (home is { } mix)
                {
                    result[mix].Add(track);
                }
            }
        }

        return result;

        static int? Best(double[] links) => links.Max() is > 0 and var most ? Array.IndexOf(links, most) : null;
    }

    /// <summary>
    /// The mixes by the facets of the taste, the heaviest six: first the ones that fill a mix, then the smaller ones. A track goes to the facet it sounds most like; one that was
    /// not analysed goes where most tracks of its artist are. A facet that makes no mix gives its tracks to the nearest one that does (<see cref="GatherFacets"/>).
    /// </summary>
    /// <returns>
    /// The mixes that hold at least <see cref="MixMinimum"/> tracks, one empty edition when there is none, or <see langword="null"/> when there are no facets: then
    /// they are made by the rules of v1.
    /// </returns>
    private static IReadOnlyList<EditionDraft>? FacetMixes(SqliteConnection connection, EditionData data, IReadOnlyList<TrackCandidate> pool, DateTime at, CancellationToken cancellationToken)
    {
        var day = DateOnly.FromDateTime(at);
        var facets = data.Ranking.Facets;
        if (facets.Count == 0)
        {
            return null;
        }

        var centers = facets.Select(f => f.Center).ToArray();
        var known = pool.Where(t => t.Sound is not null).ToDictionary(t => t.TrackId, t => FacetClusters.Nearest(t.Sound!.Vector, centers).Group);
        var homes = pool.Where(t => t.ArtistIds.Count > 0 && known.ContainsKey(t.TrackId)).GroupBy(t => t.ArtistIds[0])
            .ToDictionary(g => g.Key, g => g.GroupBy(t => known[t.TrackId]).OrderByDescending(f => f.Count()).ThenBy(f => f.Key).First().Key);
        var all = pool.Select(t => (Track: t, Facet: known.TryGetValue(t.TrackId, out var own) ? own : t.ArtistIds.Count > 0 && homes.TryGetValue(t.ArtistIds[0], out var home) ? home : -1))
            .Where(t => t.Facet >= 0).GroupBy(t => t.Facet, t => t.Track).OrderBy(g => g.Key).Select(g => (Facet: g.Key, Tracks: g.ToArray())).ToArray();
        var groups = GatherFacets(all, centers, facets.Select(f => f.Weight).ToArray()).ToArray();
        if (groups.Length == 0)
        {
            return [new EditionDraft(EditionCatalog.Mix, 0, day, []) { Hint = EditionHint.SmallCollection, ColdStart = data.ColdStart }];
        }

        var first = !EditionStore.HadFacetMixes(connection);
        var last = EditionData.LastFacets(connection, day, data.Ranking.Sounds);
        var slots = FacetSlots(groups.Select(g => centers[g.Facet]).ToArray(), last);
        var drafts = new List<EditionDraft>();
        var empty = EditionHint.SmallCollection;
        var outside = Outside(data, groups.Select(g => (g.Tracks.Where(t => t.ArtistIds.Count > 0).Select(t => data.Ranking.Nodes[t.ArtistIds[0]]).ToHashSet(StringComparer.Ordinal),
            g.Tracks.SelectMany(t => t.Styles).GroupBy(s => s, StringComparer.Ordinal).ToDictionary(s => s.Key, s => (double)s.Count() / g.Tracks.Length, StringComparer.Ordinal))).ToArray(),
            groups.Select(g => centers[g.Facet]).ToArray());
        for (var i = 0; i < groups.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var group = groups[i];
            var artists = group.Tracks.Where(t => t.ArtistIds.Count > 0).GroupBy(t => t.ArtistIds[0]).OrderByDescending(g => data.ColdStart ? 0 : Loved(data, g.Key))
                .ThenByDescending(g => g.Count()).ThenBy(g => g.Key).Select(g => g.Key).ToArray();
            var (rows, hint) = MixRows(connection, data, group.Tracks, outside[i], slots[i], at, group.Facet, cancellationToken);
            if (rows.Count < MixMinimum)
            {
                empty = hint;
                continue;
            }

            drafts.Add(new EditionDraft(EditionCatalog.Mix, slots[i], day, rows)
            {
                Hint = hint,
                Subtitle = new MixSubtitle(facets[group.Facet].Label, Names(data, artists)).Save(),
                Artists = artists,
                ColdStart = data.ColdStart,
                Facet = (data.Ranking.Sounds.Model!, centers[group.Facet]),
                FirstBySound = first,
            });
        }

        return drafts.Count == 0 ? [new EditionDraft(EditionCatalog.Mix, 0, day, []) { Hint = empty, ColdStart = data.ColdStart }] : drafts.OrderBy(d => d.Slot).ToArray();
    }

    /// <summary>
    /// Gives a cluster the number of the mix it was, when at least half of the artists are the same; a new one takes the first free number.
    /// </summary>
    internal static int[] Slots(IReadOnlyList<HashSet<long>> clusters, IReadOnlyDictionary<int, HashSet<long>> last) => Slots(clusters.Count,
        clusters.SelectMany((set, i) => last.Select(l => (Cluster: i, Slot: l.Key, Same: (double)set.Intersect(l.Value).Count() / Math.Max(1, set.Union(l.Value).Count()))))
            .Where(p => p.Same >= SameCluster));

    // The most alike pairs keep their number first; what is left takes the free numbers in order.
    private static int[] Slots(int count, IEnumerable<(int Cluster, int Slot, double Same)> alike)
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
                result[i] = Enumerable.Range(1, EditionCatalog.MaxMixes).First(slot => !result.Contains(slot));
            }
        }

        return result;
    }

    private static string Subtitle(EditionData data, IReadOnlyList<ClusterArtist> artists, IReadOnlyList<TrackCandidate> tracks)
    {
        var style = tracks.SelectMany(t => t.Styles).GroupBy(s => s, StringComparer.Ordinal).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => data.Ranking.StyleNames.GetValueOrDefault(g.Key, g.Key)).FirstOrDefault();
        var label = string.IsNullOrEmpty(style) ? null : char.ToUpper(style[0], CultureInfo.InvariantCulture) + style[1..];
        return new MixSubtitle(label, Names(data, artists.Select(a => a.Id))).Save();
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
        var groups = new List<(double Rank, List<EditionPick> Picks)>();
        var shownAlbums = new HashSet<long>();
        var similar = 0;
        foreach (var release in data.NewReleases)
        {
            if (release.ArtistId is { } id && data.Ranking.Never.Artists.Contains(id) || neverNames.Contains(TextNormalizer.Normalize(release.Artist)) || OutOfYears(release.Date))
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

            var owned = EditionStore.OwnedTrack(connection, offer) is { } track ? pool.FirstOrDefault(t => t.TrackId == track)?.ReleaseId : null;
            if (owned is { } album)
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
        Func<RankedTrack, bool>? lessPlayed = null, bool bySound = false) =>
        (EditionComposer.Compose(Picks(ranked, EditionData.PreviousRows(connection, list, slot, at, bySound), lessPlayed,
            open: list == EditionCatalog.Mix || list == EditionCatalog.FavoritesMix), rules, sound: data.Sound), ranked.Count > 0 ? EditionHint.NothingNew : empty);

    private static List<EditionPick> Picks(IEnumerable<RankedTrack> ranked, HashSet<string> previous, Func<RankedTrack, bool>? lessPlayed = null, bool open = false) => ranked.Select((r, i) =>
        new EditionPick(new DraftRow(ExposureEntry.Of(r), r.Track.RecordingId), r.Track.ArtistIds, r.Track.ReleaseId, previous.Contains(EditionData.TrackKey(r.Track.RecordingId)),
            lessPlayed?.Invoke(r) == true) { Opener = open && i == 0 }).ToList();

    private static Explanation Reason(ExplanationKind kind, int count) => new(kind, Detail: count.ToString(CultureInfo.InvariantCulture));
}
