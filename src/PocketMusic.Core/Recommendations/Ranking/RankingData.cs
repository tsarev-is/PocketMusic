using System.Globalization;
using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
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

    // So many listens at the usual rate stand beside the real ones: an artist heard twice is not yet «an artist for the morning».
    private const double FitSmoothing = 5;

    private static readonly double DayMs = TimeSpan.FromDays(1).TotalMilliseconds;

    internal required IReadOnlyList<TrackCandidate> Pool { get; init; }

    internal required NeverList Never { get; init; }

    internal required IReadOnlySet<long> HeardArtists { get; init; }

    internal required IReadOnlyDictionary<long, double> ContextFit { get; init; }

    internal required IReadOnlyDictionary<long, string> Nodes { get; init; }

    internal required IReadOnlyDictionary<string, string> Names { get; init; }

    internal required IReadOnlyDictionary<string, string> StyleNames { get; init; }

    internal static RankingData Read(SqliteConnection connection, long nowUtc, TimeSpan localOffset, string? route = null)
    {
        var reset = AffinityStore.ResetAt(connection);
        var listens = ReadListens(connection, nowUtc, reset);
        var links = AffinityStore.ReadLinks(connection);
        var genres = connection.Query("SELECT DISTINCT genre FROM track_genre ORDER BY genre", r => r.GetString(0));
        var styleNames = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var genre in genres)
        {
            styleNames.TryAdd(TextNormalizer.Normalize(genre), genre);
        }

        var artists = connection.Query("SELECT id, name, mbid FROM artist WHERE kind = 'normal'",
            r => (Id: r.GetInt64(0), Name: r.GetString(1), Mbid: r.GetStringOrNull(2)));
        var nodes = artists.ToDictionary(a => a.Id, a => ArtistGraph.Node(a.Id, a.Mbid));
        var names = connection.Query("SELECT key, name FROM graph_artist", r => (r.GetString(0), r.GetString(1)))
            .ToDictionary(r => r.Item1, r => r.Item2, StringComparer.Ordinal);
        foreach (var artist in artists)
        {
            names[nodes[artist.Id]] = artist.Name;
        }

        var pool = connection.Query(
            """
            SELECT t.id, t.recording_id, coalesce(t.title_override, c.title), t.release_id, coalesce(va.kind = 'various', 0), c.version, coalesce(c.duration_ms, f.duration_ms, 0),
                coalesce(rg.first_release_date, r.date, CAST(f.fact_year AS TEXT)), rl.language, rl.script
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
                var link = links.GetValueOrDefault(recording, RecordingLinks.None);
                var main = link.Artists.Where(a => a.Share >= 1).Select(a => a.Artist).ToArray();
                var listen = listens.GetValueOrDefault(recording);
                return new TrackCandidate(r.GetInt64(0), recording, main)
                {
                    Title = TextNormalizer.Normalize(title),
                    GuestIds = link.Artists.Where(a => a.Share < 1).Select(a => a.Artist).ToArray(),
                    ReleaseId = r.GetInt64OrNull(3),
                    OnCompilation = r.GetBoolean(4),
                    Version = r.GetString(5),
                    DurationMs = r.GetInt64(6),
                    Year = Year(r.GetStringOrNull(7)),
                    Styles = link.Styles,
                    Language = LanguageOf.Release(r.GetStringOrNull(8), r.GetStringOrNull(9)) ?? LanguageOf.Names(main.Select(id => names[nodes[id]]).Prepend(title)),
                    Heard = listen.Heard,
                    LastStartedUtc = listen.Last,
                    HeldUntilUtc = listen.Held,
                    Fatigue = listen.Fatigue,
                };
            });
        return new RankingData
        {
            Pool = pool,
            Never = ReadNever(connection),
            HeardArtists = listens.Where(l => l.Value.Heard)
                .SelectMany(l => links.GetValueOrDefault(l.Key, RecordingLinks.None).Artists).Select(a => a.Artist).ToHashSet(),
            ContextFit = ReadFit(connection, nowUtc, localOffset, reset, route, links),
            Nodes = nodes,
            Names = names,
            StyleNames = styleNames,
        };
    }

    internal static NeverList ReadNever(SqliteConnection connection)
    {
        HashSet<long> Targets(string type) => connection.Query(
            "SELECT target_id FROM feedback WHERE kind = 'never' AND target_type = @type", r => r.GetInt64(0), ("@type", type)).ToHashSet();
        return new NeverList(Targets("recording"), Targets("artist"), connection.Query(
            "SELECT s.key FROM feedback f JOIN style s ON s.id = f.target_id WHERE f.kind = 'never' AND f.target_type = 'style'", r => r.GetString(0))
            .ToHashSet(StringComparer.Ordinal));
    }

    /// <summary>
    /// Builds what the ranking needs from the data and the taste.
    /// </summary>
    internal RankingContext Context(TasteProfile profile, ArtistGraph graph, double novelty, double recentShare)
    {
        // The loved artists of each style stand beside it in «Похоже на …».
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
            Nodes = Nodes,
            Names = Names,
            StyleNames = StyleNames,
            StyleArtists = styleArtists,
            HeardArtists = HeardArtists,
            ContextFit = ContextFit,
            Novelty = novelty,
            RecentShare = recentShare,
        };
    }

    private static int? Year(string? date) =>
        date is { Length: >= 4 } && int.TryParse(date.AsSpan(0, 4), NumberStyles.None, CultureInfo.InvariantCulture, out var year) && year > 0 ? year : null;

    // The four hours of rest follow whenever the track sounded, whoever started it. Everything else is learned only from what the owner
    // lets the recommendations know: not from a session that is not counted and not from a playlist that is left out.
    private static Dictionary<long, (bool Heard, long? Last, long? Held, double Fatigue)> ReadListens(SqliteConnection connection, long now, long reset)
    {
        var result = new Dictionary<long, (bool Heard, long? Last, long? Held, double Fatigue)>();
        foreach (var listen in connection.Query(
            $"""
            SELECT e.recording_id, e.started_at_utc, e.tz_offset_min, e.counted = 1 OR e.surface_type = 'import' AND e.end_reason = 'completed',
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
            "SELECT target_id, max(created_at_utc) FROM taste_signal WHERE target_type = 'recording' AND kind = 'not_now' AND created_at_utc BETWEEN @reset AND @now GROUP BY target_id",
            r => (r.GetInt64(0), r.GetInt64(1)), ("@now", now), ("@reset", reset)))
        {
            ref var sum = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(result, recording, out _);
            sum.Held = Math.Max(sum.Held ?? 0, at + (long)TasteTuning.NotNow.TotalMilliseconds);
        }

        // A ♥ stays after «Сбросить профиль», and what has it is not new.
        foreach (var recording in connection.Query(
            "SELECT target_id FROM feedback WHERE target_type = 'recording' AND kind = 'like' AND created_at_utc <= @now", r => r.GetInt64(0), ("@now", now)))
        {
            System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(result, recording, out _).Heard = true;
        }

        return result;
    }

    // How much of an artist's listens fall into this four hours, kind of day and output, against the share of all listens there.
    private static Dictionary<long, double> ReadFit(SqliteConnection connection, long now, TimeSpan localOffset, long reset, string? route,
        Dictionary<long, RecordingLinks> links)
    {
        route ??= connection.Scalar<string>(
            "SELECT route FROM play_event WHERE surface_type <> 'import' AND started_at_utc <= @now ORDER BY started_at_utc DESC, id DESC LIMIT 1", ("@now", now));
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
