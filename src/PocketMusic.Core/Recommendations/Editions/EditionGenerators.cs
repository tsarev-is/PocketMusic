using System.Globalization;
using Microsoft.Data.Sqlite;
using PocketMusic.Core.Recommendations.Evaluation;
using PocketMusic.Core.Recommendations.Explanations;
using PocketMusic.Core.Recommendations.Ranking;
using PocketMusic.Core.Recommendations.Taste;
using PocketMusic.Core.Search.Text;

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
    internal const double LessPlayedShare = 0.3;
    internal const int MinClusterTracks = 30;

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

        // What has rested for a week stands before everything that sounded since.
        ranked = ranked.OrderByDescending(r => data.NowUtc - data.Listens[r.Track.RecordingId].LastUtc >= RestDays * EditionData.DayMs).ToList();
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
            : Ranker.Rank(pool, data.Ranking.Context(data.Lately, data.Graph, data.Preferences.Novelty, 0), cancellationToken);
        if (data.SoundTaste is { } taste)
        {
            // In the first weeks, too: a few listens tell how the taste sounds before they tell which artists it has.
            ranked = BySound(connection, data, taste, ranked, data.ColdStart ? Cold(data, pool) : ranked, cancellationToken);
        }

        // A track that got an answer without being heard may return, but not as the same edition. What is new does not wait for the next week:
        // the rest of four weeks already keeps the editions apart.
        var rules = new EditionRules(EditionCatalog.Discoveries.Size) { PerArtist = DiscoveriesPerArtist, PerAlbum = 1, KeepForNext = false };
        var rows = EditionComposer.Compose(Picks(ranked, EditionData.PreviousRows(connection, EditionCatalog.Discoveries, 0, at)), rules, sound: data.Sound);
        return (rows, unheard.Count > 0 ? EditionHint.OfferedRecently : EditionHint.EverythingHeard);
    }

    private static IReadOnlyList<EditionDraft> Mixes(SqliteConnection connection, EditionData data, DateTime at, CancellationToken cancellationToken)
    {
        var day = DateOnly.FromDateTime(at);
        var pool = data.Pool();
        var tracks = pool.Where(t => t.ArtistIds.Count > 0).GroupBy(t => t.ArtistIds[0]).ToDictionary(g => g.Key, g => g.ToArray());
        var artists = tracks.Select(p => new ClusterArtist(p.Key, data.Ranking.Nodes[p.Key], Weight(p.Key, p.Value.Length),
            p.Value.SelectMany(t => t.Styles).GroupBy(s => s, StringComparer.Ordinal).ToDictionary(g => g.Key, g => (double)g.Count() / p.Value.Length, StringComparer.Ordinal))).ToList();
        var clusters = TasteClusters.Find(artists, data.Graph, cancellationToken)
            .Select(c => (Artists: c, Tracks: c.SelectMany(a => tracks[a.Id]).ToArray()))
            .Where(c => c.Tracks.Length >= MinClusterTracks && c.Artists.Sum(a => a.Weight) > 0).Take(EditionCatalog.MaxMixes).ToList();
        if (clusters.Count == 0)
        {
            return [new EditionDraft(EditionCatalog.Mix, 0, day, []) { Hint = EditionHint.SmallCollection, ColdStart = data.ColdStart }];
        }

        var slots = Slots(clusters.Select(c => c.Artists.Select(a => a.Id).ToHashSet()).ToList(), EditionData.LastMixes(connection, day));
        var drafts = new List<EditionDraft>();
        for (var i = 0; i < clusters.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (members, own) = clusters[i];
            var ranked = data.ColdStart ? Cold(data, own)
                : Ranker.Rank(own, data.Ranking.Context(data.Profile, data.Graph, data.Preferences.Novelty, 0.1), cancellationToken);
            var rules = new EditionRules(EditionCatalog.Mix.Size) { PerArtist = MixPerArtist, LessPlayedShare = data.ColdStart ? null : LessPlayedShare };
            var (rows, hint) = Compose(connection, data, EditionCatalog.Mix, slots[i], at, ranked, rules, EditionHint.SmallCollection, r => !IsFamiliar(r));
            drafts.Add(new EditionDraft(EditionCatalog.Mix, slots[i], day, rows)
            {
                Hint = hint,
                Subtitle = Subtitle(data, members, own),
                Artists = members.Select(a => a.Id).ToArray(),
                ColdStart = data.ColdStart,
            });
        }

        return drafts.OrderBy(d => d.Slot).ToArray();

        bool IsFamiliar(RankedTrack r) => r.Parts.Affinity >= FamiliarAffinity && data.Listens.GetValueOrDefault(r.Track.RecordingId).Count > 0;

        double Weight(long artist, int count)
        {
            if (data.ColdStart)
            {
                return count;
            }

            var affinity = data.Profile.Artist(artist);
            return Math.Max(affinity.Value - 0.5, 0) * Math.Min(affinity.Weight, 10);
        }
    }

    /// <summary>
    /// Gives a cluster the number of the mix it was, when at least half of the artists are the same; a new one takes the first free number.
    /// </summary>
    internal static int[] Slots(IReadOnlyList<HashSet<long>> clusters, IReadOnlyDictionary<int, HashSet<long>> last)
    {
        var result = new int[clusters.Count];
        foreach (var (cluster, slot, _) in clusters.SelectMany((set, i) => last.Select(l => (Cluster: i, Slot: l.Key, Same: (double)set.Intersect(l.Value).Count() / Math.Max(1, set.Union(l.Value).Count()))))
            .Where(p => p.Same >= SameCluster).OrderByDescending(p => p.Same).ThenBy(p => p.Slot))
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
        var names = artists.Take(3).Select(a => data.Ranking.Names[a.Node]).ToArray();
        var list = names.Length < 2 ? names[0] : string.Join(", ", names[..^1]) + " и " + names[^1];
        return string.IsNullOrEmpty(style) ? list : char.ToUpper(style[0], CultureInfo.InvariantCulture) + style[1..] + " · " + list;
    }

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
        return pool.Select((t, i) => new RankedTrack(t, 0.6 * frequency[i] + 0.4 * recency[i], new ScoreParts(0, 0, 0.5, t.Heard ? 0 : 1, 0, 1),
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
        Func<RankedTrack, bool>? lessPlayed = null) =>
        (EditionComposer.Compose(Picks(ranked, EditionData.PreviousRows(connection, list, slot, at), lessPlayed), rules, sound: data.Sound), ranked.Count > 0 ? EditionHint.NothingNew : empty);

    private static List<EditionPick> Picks(IEnumerable<RankedTrack> ranked, HashSet<string> previous, Func<RankedTrack, bool>? lessPlayed = null) => ranked.Select(r =>
        new EditionPick(new DraftRow(ExposureEntry.Of(r), r.Track.RecordingId), r.Track.ArtistIds, r.Track.ReleaseId, previous.Contains(EditionData.TrackKey(r.Track.RecordingId)),
            lessPlayed?.Invoke(r) == true)).ToList();

    private static Explanation Reason(ExplanationKind kind, int count) => new(kind, Detail: count.ToString(CultureInfo.InvariantCulture));
}
