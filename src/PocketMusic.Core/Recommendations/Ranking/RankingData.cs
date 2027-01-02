using System.Globalization;
using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Recommendations.Facets;
using PocketMusic.Core.Recommendations.Graph;
using PocketMusic.Core.Recommendations.Taste;
using PocketMusic.Core.Search.Text;

namespace PocketMusic.Core.Recommendations.Ranking;

/// <summary>
/// Everything the ranking reads from the library as of one moment. Only the database of the phone is read: starting a radio or opening
/// a list never asks the network.
/// </summary>
internal sealed class RankingData
{
    private const int FitWindowDays = 180;
    private const int RefusedDays = 365;

    // So many listens at the usual rate stand beside the real ones: an artist heard twice is not yet «an artist for the morning».
    private const double FitSmoothing = 5;

    private static readonly double DayMs = TimeSpan.FromDays(1).TotalMilliseconds;

    internal required IReadOnlyList<TrackCandidate> Pool { get; init; }

    /// <summary>
    /// The candidates outside the collection, found at night. Only the radio and the mixes take them.
    /// </summary>
    internal IReadOnlyList<TrackCandidate> Network { get; init; } = [];

    /// <summary>
    /// The nodes of the artists outside the collection, by their negative numbers; <see cref="Nodes"/> holds only the artists of the library.
    /// </summary>
    internal IReadOnlyDictionary<long, string> NetworkNodes { get; init; } = new Dictionary<long, string>();

    /// <summary>
    /// What the app offers nowhere: the targets of «Никогда», the tracks with «Меньше такого» (<see cref="Control.Dislikes"/>) and the other
    /// copies of all of these (<see cref="Control.RejectedCopies"/>).
    /// </summary>
    internal required NeverList Never { get; init; }

    internal required IReadOnlySet<long> HeardArtists { get; init; }

    internal required IReadOnlyDictionary<long, double> ContextFit { get; init; }

    internal required IReadOnlyDictionary<long, string> Nodes { get; init; }

    internal required IReadOnlyDictionary<string, string> Names { get; init; }

    internal required IReadOnlyDictionary<string, string> StyleNames { get; init; }

    /// <summary>
    /// How the recordings sound; empty without an analysis.
    /// </summary>
    internal required SoundSpace Sounds { get; init; }

    /// <summary>
    /// The facets of the taste, the heaviest first; none while too little is liked and analysed.
    /// </summary>
    internal required IReadOnlyList<TasteFacet> Facets { get; init; }

    /// <summary>
    /// The shares of the facets at this time, on this kind of day and on this output.
    /// </summary>
    internal required IReadOnlyList<double> FacetShares { get; init; }

    /// <summary>
    /// The recordings with «Меньше такого» or «Никогда» (rejected), and then the ones with an early skip of a recommendation; the latest
    /// first.
    /// </summary>
    internal required IReadOnlyList<(long Recording, bool Rejected)> Refused { get; init; }

    internal static RankingData Read(SqliteConnection connection, long nowUtc, TimeSpan localOffset, string? route = null)
    {
        var reset = AffinityStore.ResetAt(connection);
        route ??= connection.Scalar<string>(
            "SELECT route FROM play_event WHERE surface_type <> 'import' AND started_at_utc <= @now ORDER BY started_at_utc DESC, id DESC LIMIT 1", ("@now", nowUtc));
        var sounds = SoundSpace.Read(connection);
        var facets = FacetStore.Load(connection, sounds);
        var listens = ReadListens(connection, nowUtc, reset);
        var links = AffinityStore.ReadLinks(connection);
        var genres = connection.Query("SELECT DISTINCT genre FROM track_genre ORDER BY genre", r => r.GetString(0));
        var styleNames = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var genre in genres)
        {
            styleNames.TryAdd(TextNormalizer.Normalize(genre), genre);
        }

        var artists = connection.Query($"SELECT a.id, a.name, {ArtistIdentities.Of("a")} FROM artist a WHERE a.kind = 'normal'",
            r => (Id: r.GetInt64(0), Name: r.GetString(1), Mbid: r.GetStringOrNull(2)));
        var nodes = artists.ToDictionary(a => a.Id, a => ArtistGraph.Node(a.Id, a.Mbid));
        var names = connection.Query("SELECT key, name FROM graph_artist", r => (r.GetString(0), r.GetString(1)))
            .ToDictionary(r => r.Item1, r => r.Item2, StringComparer.Ordinal);
        foreach (var artist in artists)
        {
            names[nodes[artist.Id]] = artist.Name;
        }

        var plays = new Dictionary<long, int>();
        foreach (var (recording, listen) in listens.Where(l => l.Value.Plays > 0))
        {
            foreach (var (artist, _) in links.GetValueOrDefault(recording, RecordingLinks.None).Artists)
            {
                plays[artist] = plays.GetValueOrDefault(artist) + listen.Plays;
            }
        }

        var pool = connection.Query(
            """
            SELECT t.id, t.recording_id, coalesce(t.title_override, c.title), t.release_id, coalesce(va.kind = 'various', 0), c.version, coalesce(c.duration_ms, f.duration_ms, 0),
                coalesce(rg.first_release_date, r.date, CAST(f.fact_year AS TEXT)), rl.language, rl.script, r.title
            FROM v_track_visible t JOIN v_track_playable_file p ON p.track_id = t.id JOIN file f ON f.id = p.file_id
            JOIN recording c ON c.id = t.recording_id
            LEFT JOIN release r ON r.id = t.release_id LEFT JOIN release_group rg ON rg.id = r.release_group_id LEFT JOIN artist va ON va.id = r.album_artist_id
            LEFT JOIN release_language rl ON rl.mbid = r.mbid
            ORDER BY t.id
            """,
            r =>
            {
                var recording = r.GetInt64(1);
                var title = r.GetString(2);
                var normalized = TextNormalizer.Normalize(title);
                var link = links.GetValueOrDefault(recording, RecordingLinks.None);
                var main = link.Artists.Where(a => a.Share >= 1).Select(a => a.Artist).ToArray();
                var listen = listens.GetValueOrDefault(recording);
                return new TrackCandidate(r.GetInt64(0), recording, main)
                {
                    Title = normalized,
                    DisplayTitle = title,
                    Sound = sounds.Tracks.GetValueOrDefault(recording),
                    GuestIds = link.Artists.Where(a => a.Share < 1).Select(a => a.Artist).ToArray(),
                    ReleaseId = r.GetInt64OrNull(3),
                    OnCompilation = r.GetBoolean(4),
                    Version = r.GetString(5),
                    InstrumentalOf = RecommendationFilter.InstrumentalOf(normalized, r.GetString(5), r.GetStringOrNull(10)),
                    DurationMs = r.GetInt64(6),
                    Year = Year(r.GetStringOrNull(7)),
                    Styles = link.Styles,
                    Language = LanguageOf.Release(r.GetStringOrNull(8), r.GetStringOrNull(9)) ?? LanguageOf.Names(main.Select(id => names[nodes[id]]).Prepend(title)),
                    Heard = listen.Heard,
                    Liked = listen.Liked,
                    Plays = listen.Plays,
                    LittleKnown = main.Length > 0 && main.All(id => plays.GetValueOrDefault(id) < TasteTuning.KnownArtistPlays),
                    LastStartedUtc = listen.Last,
                    HeldUntilUtc = listen.Held,
                    Fatigue = listen.Fatigue,
                };
            });
        var (network, outside) = ReadNetwork(connection, nowUtc, localOffset, sounds, listens, names);
        var excluded = Control.ExcludedArtists.Tracks(connection);
        network.RemoveAll(track => excluded.ContainsKey(track.TrackId));
        var never = ReadNever(connection);
        var rejected = never.Recordings.Union(Control.Dislikes.Recordings(connection)).ToHashSet();
        rejected.UnionWith(Control.RejectedCopies.Among(connection, [.. pool, .. network], rejected, id => names.GetValueOrDefault(nodes.GetValueOrDefault(id) ?? outside.GetValueOrDefault(id, string.Empty), string.Empty)));
        return new RankingData
        {
            Pool = pool,
            Network = network,
            NetworkNodes = outside,
            Never = never with { Recordings = rejected },
            HeardArtists = listens.Where(l => l.Value.Heard)
                .SelectMany(l => links.GetValueOrDefault(l.Key, RecordingLinks.None).Artists).Select(a => a.Artist).ToHashSet(),
            ContextFit = ReadFit(connection, nowUtc, localOffset, reset, route, links),
            Nodes = nodes,
            Names = names,
            StyleNames = styleNames,
            Sounds = sounds,
            Facets = facets,
            FacetShares = FacetStore.Shares(facets, MomentKey(nowUtc, (long)localOffset.TotalMinutes, route ?? string.Empty)),
            Refused = sounds.Model is null ? [] : ReadRefused(connection, nowUtc, reset),
        };
    }

    // An artist outside the collection stands in the graph by the MBID, like everybody; one the collection has got meanwhile is the artist of the
    // library. Two failures of a stream on one day leave the track for tomorrow.
    private static (List<TrackCandidate> Tracks, Dictionary<long, string> Nodes) ReadNetwork(SqliteConnection connection, long now, TimeSpan localOffset, SoundSpace sounds,
        Dictionary<long, (bool Heard, long? Last, long? Held, double Fatigue, int Plays, bool Liked)> listens, Dictionary<string, string> names)
    {
        var nodes = new Dictionary<long, string>();
        foreach (var artist in connection.Query("SELECT num, name, mbid FROM network_artist", r => (Id: -r.GetInt64(0), Name: r.GetString(1), Mbid: r.GetStringOrNull(2))))
        {
            nodes[artist.Id] = ArtistGraph.Node(artist.Id, artist.Mbid);
            names.TryAdd(nodes[artist.Id], artist.Name);
        }

        var tracks = connection.Query(
            $"""
            SELECT -n.num, {NetworkTracks.NetworkTrackTable.ArtistNumber}, n.title, n.version, n.duration_ms, n.styles_json, n.sound_model, n.sound_vec, n.artist, n.id, n.album,
                n.sound_styles
            FROM network_track n {NetworkTracks.NetworkTrackTable.ArtistJoin}
            WHERE n.pooled = 1 AND n.refused = 0 AND n.owned_track_id IS NULL AND na.never_at IS NULL AND NOT (n.failed_day IS @day AND n.failures >= {NetworkTracks.NetworkTrackStore.FailuresPerDay})
                AND max(n.found_at, coalesce(n.last_offered_at, 0)) >= @from
            ORDER BY n.num
            """,
            r =>
            {
                var (id, title) = (r.GetInt64(0), r.GetString(2));
                var normalized = TextNormalizer.Normalize(title);
                var listen = listens.GetValueOrDefault(id);
                var vector = r.IsDBNull(7) ? null : sounds.Adopt(r.GetStringOrNull(6), Analysis.Sound.SoundMath.Unpack((byte[])r[7]));
                return new TrackCandidate(id, id, [r.GetInt64(1)])
                {
                    Network = true,
                    NetworkId = r.GetString(9),
                    Source = "network",
                    Title = normalized,
                    DisplayTitle = title,
                    Version = r.GetString(3),
                    InstrumentalOf = RecommendationFilter.InstrumentalOf(normalized, r.GetString(3), r.GetStringOrNull(10)),
                    DurationMs = r.GetInt64(4),
                    Styles = NetworkTracks.NetworkTrackTable.ReadStyles(r.GetString(5)),
                    Sound = vector is null ? null : new SoundTraits(vector) { Styles = r.IsDBNull(11) ? null : Analysis.Sound.SoundStore.ReadStyles(r.GetString(11)) },
                    Language = LanguageOf.Names([title, r.GetString(8)]),
                    Heard = listen.Heard,
                    Liked = listen.Liked,
                    Plays = listen.Plays,
                    LastStartedUtc = listen.Last,
                    HeldUntilUtc = listen.Held,
                    Fatigue = listen.Fatigue,
                };
            }, ("@day", NetworkTracks.NetworkTrackStore.Day(DateTimeOffset.FromUnixTimeMilliseconds(now).ToOffset(localOffset))),
            // What is too old is no candidate, whether or not a job has taken it out of the pool yet.
            ("@from", now - (long)NetworkTracks.NetworkPoolJob.Life.TotalMilliseconds));
        return (tracks, nodes);
    }

    internal static NeverList ReadNever(SqliteConnection connection)
    {
        HashSet<long> Targets(string type) => connection.Query(
            "SELECT target_id FROM feedback WHERE kind = 'never' AND target_type = @type", r => r.GetInt64(0), ("@type", type)).ToHashSet();
        var recordings = Targets("recording");

        // «Никогда» said about a joint credit («A, B») is about the tracks of that credit, not about each of its artists.
        recordings.UnionWith(connection.Query(
            "SELECT ra.recording_id FROM feedback f JOIN recording_artist ra ON ra.credit_id = f.target_id WHERE f.kind = 'never' AND f.target_type = 'artist'", r => r.GetInt64(0)));
        return new NeverList(recordings, Targets("artist"), connection.Query(
            "SELECT s.key FROM feedback f JOIN style s ON s.id = f.target_id WHERE f.kind = 'never' AND f.target_type = 'style'", r => r.GetString(0))
            .ToHashSet(StringComparer.Ordinal));
    }

    /// <summary>
    /// The time of the day, the kind of the day and the output of a moment, as the facets count their listens.
    /// </summary>
    internal static string MomentKey(long utc, long offsetMinutes, string route)
    {
        var (slot, weekend) = Slot(utc, offsetMinutes);
        return FormattableString.Invariant($"{slot}:{(weekend ? 1 : 0)}:{route}");
    }

    /// <summary>
    /// Builds what the ranking needs from the data and the taste.
    /// </summary>
    /// <param name="profile">
    /// The taste.
    /// </param>
    /// <param name="graph">
    /// The graph of artists.
    /// </param>
    /// <param name="novelty">
    /// The share of the new.
    /// </param>
    /// <param name="recentShare">
    /// How much the last days count.
    /// </param>
    /// <param name="facet">
    /// The one facet the list is made of.
    /// </param>
    /// <param name="skipped">
    /// A recording to take as just skipped.
    /// </param>
    /// <param name="sound">
    /// Whether the sound counts; without it the ranking is the one of v1.
    /// </param>
    /// <returns>
    /// The context.
    /// </returns>
    internal RankingContext Context(TasteProfile profile, ArtistGraph graph, double novelty, double recentShare, int? facet = null, long? skipped = null, bool sound = true)
    {
        // A skip is forgotten once the track is liked more than it was skipped.
        var refused = Refused.Prepend((Recording: skipped ?? 0, Rejected: false)).Where(r => r.Rejected || profile.Evidence(r.Recording) is { Weight: > 0, Reward: < 0 })
            .Select(r => r.Recording).Distinct();
        // The loved artists of each style stand beside it in «Похоже на ...».
        var loved = profile.Artists.Select(id => (Id: id, Affinity: profile.Artist(id))).Where(a => a.Affinity.Value > 0.5)
            .ToDictionary(a => a.Id, a => (a.Affinity.Value - 0.5) * a.Affinity.Weight);
        var styleArtists = Pool.Where(t => t.ArtistIds.Count > 0 && loved.ContainsKey(t.ArtistIds[0]))
            .SelectMany(t => t.Styles.Select(style => (Style: style, Artist: t.ArtistIds[0]))).Distinct().GroupBy(p => p.Style, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<(string, string)>)g.OrderByDescending(p => loved[p.Artist]).ThenBy(p => p.Artist)
                .Take(2).Select(p => (Nodes[p.Artist], Names[Nodes[p.Artist]])).ToArray(), StringComparer.Ordinal);
        return new RankingContext
        {
            Profile = profile,
            Graph = graph,
            Nodes = NetworkNodes.Count == 0 ? Nodes : Nodes.Concat(NetworkNodes).ToDictionary(),
            Names = Names,
            StyleNames = StyleNames,
            StyleArtists = styleArtists,
            HeardArtists = HeardArtists,
            ContextFit = ContextFit,
            Novelty = novelty,
            RecentShare = recentShare,
            Sound = !sound || Facets.Count == 0 ? null : new SoundTaste(Sounds, Facets, FacetShares, Pool, profile, refused, facet),
        };
    }

    // «Меньше такого» holds until the owner says or does the opposite afterwards: puts a ♥, adds the track to a playlist, or starts
    // it and hears it out. That the radio played it to the end once more is not that. A track that was skipped in an album or in a
    // playlist of the owner was no offer of the app.
    private static IReadOnlyList<(long Recording, bool Rejected)> ReadRefused(SqliteConnection connection, long now, long reset) => connection.Query(
        $"""
        WITH refusal (recording, at, rejected) AS (
            SELECT s.target_id, s.created_at_utc, 1 FROM taste_signal s
            WHERE s.target_type IN ('recording', 'network_track') AND s.kind = 'less_like' AND s.created_at_utc BETWEEN @reset AND @now
                AND NOT EXISTS (SELECT 1 FROM feedback f WHERE f.target_type = 'recording' AND f.kind = 'like' AND f.target_id = s.target_id AND f.created_at_utc > s.created_at_utc)
                AND NOT EXISTS (SELECT 1 FROM playlist_item i JOIN playlist p ON p.id = i.playlist_id JOIN track t ON t.id = i.track_id
                    WHERE t.recording_id = s.target_id AND p.kind IN ('manual', 'imported') AND p.exclude_from_recs = 0 AND i.added_at > s.created_at_utc)
                AND NOT EXISTS (SELECT 1 FROM play_event e WHERE e.recording_id = s.target_id AND e.started_at_utc > s.created_at_utc AND e.surface_type <> 'import'
                    AND e.outcome IN ('finished', 'repeat') AND e.initiated_by = 'user' AND {TasteEvents.CountedListen})
            UNION ALL SELECT target_id, created_at_utc, 1 FROM feedback WHERE target_type = 'recording' AND kind = 'never'
            UNION ALL SELECT e.recording_id, e.started_at_utc, 0 FROM play_event e WHERE e.outcome = 'early_skip' AND e.initiated_by = 'auto' AND e.loved_skip = 0 AND e.reaction_skip = 0
                AND coalesce(e.rec_surface, e.surface_type) IN ({RecommendationSurfaces.SqlList}) AND {TasteEvents.CountedListen} AND e.started_at_utc BETWEEN @from AND @now)
        SELECT recording, max(rejected) FROM refusal GROUP BY recording ORDER BY max(rejected) DESC, max(at) DESC, recording
        """,
        r => (r.GetInt64(0), r.GetBoolean(1)), ("@reset", reset), ("@from", Math.Max(reset, now - (long)(RefusedDays * DayMs))), ("@now", now));

    private static int? Year(string? date) =>
        date is { Length: >= 4 } && int.TryParse(date.AsSpan(0, 4), NumberStyles.None, CultureInfo.InvariantCulture, out var year) && year > 0 ? year : null;

    // The four hours of rest follow whenever the track sounded, whoever started it. Everything else is learned only from what the owner
    // lets the recommendations know: not from a session that is not counted and not from a playlist that is left out.
    private static Dictionary<long, (bool Heard, long? Last, long? Held, double Fatigue, int Plays, bool Liked)> ReadListens(SqliteConnection connection, long now, long reset)
    {
        var result = new Dictionary<long, (bool Heard, long? Last, long? Held, double Fatigue, int Plays, bool Liked)>();
        foreach (var listen in connection.Query(
            $"""
            SELECT e.recording_id, e.started_at_utc, e.tz_offset_min, {TasteEvents.HeardListen},
                e.counted = 1 OR e.played_ms >= 30000, e.loved_skip, e.surface_type = 'import', e.started_at_utc >= @reset AND {TasteEvents.EligibleListen}
            FROM play_event e WHERE e.started_at_utc <= @now
            """,
            r => (Recording: r.GetInt64(0), At: r.GetInt64(1), Offset: r.GetInt64(2), Heard: r.GetBoolean(3), Sounded: r.GetBoolean(4), Loved: r.GetBoolean(5), Import: r.GetBoolean(6),
                Counts: r.GetBoolean(7)),
            ("@now", now), ("@reset", reset)))
        {
            ref var sum = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(result, listen.Recording, out _);
            if (!listen.Import)
            {
                sum.Last = Math.Max(sum.Last ?? 0, listen.At);
            }

            if (!listen.Counts)
            {
                continue;
            }

            sum.Heard |= listen.Heard;
            sum.Plays += listen.Heard ? 1 : 0;
            if (listen.Import)
            {
                continue;
            }

            if (listen.Sounded)
            {
                sum.Fatigue += Math.Exp(-(now - listen.At) / DayMs / TasteTuning.FatigueDays);
            }

            if (listen.Loved)
            {
                // Until the end of the owner's day, by the clock of the place where the skip happened.
                var offset = listen.Offset * 60_000;
                var day = (long)DayMs;
                sum.Held = Math.Max(sum.Held ?? 0, ((listen.At + offset) / day + 1) * day - offset);
            }
        }

        foreach (var (recording, at) in connection.Query(
            "SELECT target_id, max(created_at_utc) FROM taste_signal WHERE target_type IN ('recording', 'network_track') AND kind = 'not_now' AND created_at_utc BETWEEN @reset AND @now GROUP BY target_id",
            r => (r.GetInt64(0), r.GetInt64(1)), ("@now", now), ("@reset", reset)))
        {
            ref var sum = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(result, recording, out _);
            sum.Held = Math.Max(sum.Held ?? 0, at + (long)TasteTuning.NotNow.TotalMilliseconds);
        }

        // A ♥ stays after «Сбросить профиль», and what has it is not new.
        foreach (var recording in connection.Query(
            "SELECT target_id FROM feedback WHERE target_type = 'recording' AND kind = 'like' AND created_at_utc <= @now", r => r.GetInt64(0), ("@now", now)))
        {
            // Its artist is well known too.
            ref var sum = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(result, recording, out _);
            sum.Heard = true;
            sum.Liked = true;
            sum.Plays += TasteTuning.KnownArtistPlays;
        }

        return result;
    }

    // How much of an artist's listens fall into this four hours, kind of day and output, against the share of all listens there.
    private static Dictionary<long, double> ReadFit(SqliteConnection connection, long now, TimeSpan localOffset, long reset, string? route,
        Dictionary<long, RecordingLinks> links)
    {
        var moment = Slot(now, (long)localOffset.TotalMinutes);
        var all = (Here: 0.0, Total: 0.0);
        var artists = new Dictionary<long, (double Here, double Total)>();
        foreach (var listen in connection.Query(
            $"""
            SELECT e.recording_id, e.started_at_utc, e.tz_offset_min, e.route FROM play_event e
            WHERE e.outcome IN ('finished', 'late_skip', 'repeat') AND {TasteEvents.CountedListen} AND e.started_at_utc BETWEEN @from AND @now
            """,
            r => (Recording: r.GetInt64(0), At: r.GetInt64(1), Offset: r.GetInt64(2), Route: r.GetString(3)),
            ("@from", Math.Max(reset, now - (long)(FitWindowDays * DayMs))), ("@now", now)))
        {
            var here = Slot(listen.At, listen.Offset) == moment && listen.Route == route ? 1 : 0;
            all = (all.Here + here, all.Total + 1);
            foreach (var (artist, share) in links.GetValueOrDefault(listen.Recording, RecordingLinks.None).Artists)
            {
                if (share >= 1)
                {
                    var sum = artists.GetValueOrDefault(artist);
                    artists[artist] = (sum.Here + here, sum.Total + 1);
                }
            }
        }

        // Nothing was heard at such a moment yet: every artist fits it.
        var usual = all.Total > 0 ? all.Here / all.Total : 0;
        return usual <= 0 ? [] : artists.ToDictionary(a => a.Key,
            a => Math.Min(1, (a.Value.Here + FitSmoothing * usual) / (a.Value.Total + FitSmoothing) / usual));
    }

    private static (long Slot, bool Weekend) Slot(long utc, long offsetMinutes)
    {
        var local = DateTimeOffset.FromUnixTimeMilliseconds(utc).AddMinutes(offsetMinutes);
        return (local.Hour / 4, local.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday);
    }
}
