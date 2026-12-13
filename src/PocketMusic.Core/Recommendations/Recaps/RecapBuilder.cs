using System.Runtime.InteropServices;
using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Recommendations.Stats;
using PocketMusic.Core.Text;

namespace PocketMusic.Core.Recommendations.Recaps;

/// <summary>
/// Counts a period in one pass over the listening journal, by the rules of «Статистика»: the time of everything that sounded, also of hidden
/// tracks, skips and sessions that are not counted for the taste; no imported history and no previews. A listen belongs to the local day on
/// which it began, wherever the phone was.
/// </summary>
public static class RecapBuilder
{
    /// <summary>
    /// The places of the tops on the cards.
    /// </summary>
    public const int TopSize = 5;

    /// <summary>
    /// The tracks in the playlist of a month.
    /// </summary>
    public const int MonthTracks = 25;

    /// <summary>
    /// The tracks in the playlist of a year.
    /// </summary>
    public const int YearTracks = 100;

    private const int GenreCount = 3;

    // No time zone is further from UTC; the local day of each listen is checked after the index has narrowed the range.
    private const long ZoneMargin = 14 * TimeSpan.MillisecondsPerHour;

    // Two zones are at most this far apart: a listen that began later may belong to an earlier day on the wall.
    private const long ZoneSpan = 26 * TimeSpan.MillisecondsPerHour;

    private const string Local = "(e.started_at_utc + e.tz_offset_min * 60000)";

    /// <summary>
    /// Finds the local day of the first listen of the phone's own journal.
    /// </summary>
    /// <param name="connection">
    /// The library.
    /// </param>
    /// <returns>
    /// The day, or <see langword="null"/> when nothing has sounded yet.
    /// </returns>
    internal static DateOnly? FirstDay(SqliteConnection connection) =>
        connection.Scalar<long?>($"SELECT e.started_at_utc FROM play_event e WHERE {StatisticsReader.Audible} ORDER BY e.started_at_utc LIMIT 1") is { } first &&
        connection.Scalar<long?>($"SELECT min({Local}) FROM play_event e WHERE e.started_at_utc <= @first + {ZoneSpan} AND {StatisticsReader.Audible}", ("@first", first)) is { } local
            ? DayOf(local) : null;

    /// <summary>
    /// Counts a period.
    /// </summary>
    /// <param name="connection">
    /// The library; only read.
    /// </param>
    /// <param name="period">
    /// The days to count.
    /// </param>
    /// <param name="cancellationToken">
    /// Stops the work.
    /// </param>
    /// <returns>
    /// The numbers of the recap.
    /// </returns>
    public static RecapData Build(SqliteConnection connection, RecapPeriod period, CancellationToken cancellationToken = default)
    {
        var (start, end) = (Milliseconds(period.Start), Milliseconds(period.End.AddDays(1)));

        // Asked before the listens are summed: one that ends in between is counted again rather than missed.
        var unfinished = connection.Query(
            $"""
            SELECT e.id FROM play_event e WHERE e.ended_at_utc IS NULL AND e.started_at_utc >= @first AND e.started_at_utc < @last AND {Local} >= @start AND {Local} < @end
                AND e.history_import_id IS NULL AND e.surface_type NOT IN ('import', 'preview') ORDER BY e.id
            """,
            r => r.GetInt64(0), ("@first", start - ZoneMargin), ("@last", end + ZoneMargin), ("@start", start), ("@end", end));
        var days = new Dictionary<int, Sum>();
        var tracks = new Dictionary<(long Track, long Recording), Sum>();
        Sum total = default;
        using (var command = connection.CreateCommand())
        {
            command.CommandText =
                $"""
                SELECT coalesce(track_id, recording_id), recording_id, started_at_utc, tz_offset_min, played_ms, counted FROM play_event
                WHERE started_at_utc >= @first AND started_at_utc < @last AND {StatisticsReader.Audible}
                """;
            command.Parameters.AddWithValue("@first", start - ZoneMargin);
            command.Parameters.AddWithValue("@last", end + ZoneMargin);

            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var local = reader.GetInt64(2) + reader.GetInt64(3) * TimeSpan.MillisecondsPerMinute;
                if (local < start || local >= end)
                {
                    continue;
                }

                var (played, counted) = (reader.GetInt64(4), reader.GetInt64(5));
                total = total.Add(played, counted);
                ref var day = ref CollectionsMarshal.GetValueRefOrAddDefault(days, DayOf(local).DayNumber, out _);
                day = day.Add(played, counted);
                ref var track = ref CollectionsMarshal.GetValueRefOrAddDefault(tracks, (reader.GetInt64(0), reader.GetInt64(1)), out _);
                track = track.Add(played, counted);
            }
        }

        var year = period.Kind == RecapKind.Year;
        var counts = days.Where(d => d.Value.Plays > 0).Select(d => d.Key).Order().ToArray();
        var data = new RecapData(total.PlayedMs, total.Plays, counts.Length)
        {
            Few = total.Plays < (year ? RecapData.YearMinimum : RecapData.MonthMinimum),
            Streak = LongestStreak(counts),
            Unfinished = unfinished,
        };
        if (days.Count > 0)
        {
            var best = days.OrderByDescending(d => d.Value.PlayedMs).ThenBy(d => d.Key).First();
            data = data with { BestDay = DateOnly.FromDayNumber(best.Key), BestDayMs = best.Value.PlayedMs };
        }

        if (year)
        {
            var months = new long[12];
            foreach (var (day, sum) in days)
            {
                months[DateOnly.FromDayNumber(day).Month - 1] += sum.PlayedMs;
            }

            data = data with { Months = months };
        }

        if (data.Few)
        {
            return data;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var library = LibraryFacts.Read(connection);
        var (artists, albums, songs) = (new Dictionary<long, Sum>(), new Dictionary<long, Sum>(), new Dictionary<long, Sum>());
        foreach (var ((track, _), sum) in tracks)
        {
            // A hidden or deleted track keeps its minutes in the totals above and has no place in the tops.
            if (library.Visible.TryGetValue(track, out var facts))
            {
                Count(songs, track, sum);
                if (facts.Release is { } release)
                {
                    Count(albums, release, sum);
                }

                foreach (var artist in library.Credits(facts.Recording))
                {
                    Count(artists, artist, sum);
                }
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        var candidates = Top(artists, "artist", "sort_name", connection, int.MaxValue);
        var known = KnownBefore(connection, candidates.Select(a => a.Id).ToArray(), start);
        var fresh = candidates.Where(a => !known.Contains(a.Id)).Select(a => a.Id).ToArray();
        return data with
        {
            Artists = candidates.Take(TopSize).ToArray(),
            Albums = Top(albums, "release", "sort_key", connection, TopSize),
            Tracks = Top(songs, "track", "sort_key", connection, year ? YearTracks : MonthTracks),
            NewArtists = fresh,
            Genres = Genres(connection, library, tracks),
        };
    }

    internal static int LongestStreak(IReadOnlyList<int> days)
    {
        var (longest, current) = (0, 0);
        for (var i = 0; i < days.Count; i++)
        {
            current = i > 0 && days[i] == days[i - 1] + 1 ? current + 1 : 1;
            longest = Math.Max(longest, current);
        }

        return longest;
    }

    private static DateOnly DayOf(long localMilliseconds) => DateOnly.FromDateTime(DateTime.UnixEpoch.AddMilliseconds(localMilliseconds));

    private static long Milliseconds(DateOnly day) => new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).ToUnixTimeMilliseconds();

    private static void Count(Dictionary<long, Sum> sums, long id, Sum add)
    {
        ref var sum = ref CollectionsMarshal.GetValueRefOrAddDefault(sums, id, out _);
        sum = sum.Add(add.PlayedMs, add.Plays);
    }

    // By counted listens, then by time, then by name and ID, so that the same journal always gives the same order.
    private static RecapEntry[] Top(Dictionary<long, Sum> sums, string table, string name, SqliteConnection connection, int size)
    {
        var heard = sums.Where(s => s.Value.Plays > 0).ToArray();
        var names = heard.Length == 0 ? [] : connection.Query($"SELECT id, {name} FROM \"{table}\"", r => (Id: r.GetInt64(0), Name: r.GetStringOrNull(1) ?? string.Empty))
            .ToDictionary(r => r.Id, r => r.Name);
        return heard.OrderByDescending(s => s.Value.Plays).ThenByDescending(s => s.Value.PlayedMs)
            .ThenBy(s => names.GetValueOrDefault(s.Key, string.Empty), StringComparer.Ordinal).ThenBy(s => s.Key)
            .Take(size).Select(s => new RecapEntry(s.Key, s.Value.Plays, s.Value.PlayedMs)).ToArray();
    }

    // The artists with a counted listen before the period, also of a track that is hidden now. Imported listens do not count here either.
    private static HashSet<long> KnownBefore(SqliteConnection connection, IReadOnlyList<long> artists, long start)
    {
        var known = new HashSet<long>();
        foreach (var part in artists.Chunk(500))
        {
            var (list, parameters) = Sql.InList(part);
            known.UnionWith(connection.Query(
                $"""
                WITH credits (recording_id, artist_id) AS (SELECT recording_id, artist_id FROM recording_artist
                    UNION ALL SELECT -n.num, {NetworkTracks.NetworkTrackTable.ArtistNumber} FROM network_track n {NetworkTracks.NetworkTrackTable.ArtistJoin})
                SELECT DISTINCT ra.artist_id FROM credits ra WHERE ra.artist_id IN {list} AND EXISTS (SELECT 1 FROM play_event e
                    WHERE e.recording_id = ra.recording_id AND e.started_at_utc < @start + {ZoneMargin} AND e.counted = 1 AND {Local} < @start AND {StatisticsReader.Audible})
                """,
                r => r.GetInt64(0), [.. parameters, ("@start", start)]));
        }

        return known;
    }

    // The genres of the track, or without any the one its artists have most often. A track with two genres gives its time to both.
    private static RecapGenre[] Genres(SqliteConnection connection, LibraryFacts library, Dictionary<(long Track, long Recording), Sum> tracks)
    {
        var names = connection.Query("SELECT track_id, genre FROM track_genre ORDER BY track_id, genre", r => (Track: r.GetInt64(0), Genre: r.GetString(1)))
            .Where(g => !string.IsNullOrWhiteSpace(g.Genre)).ToLookup(g => g.Track, g => g.Genre.Trim());
        Dictionary<long, string>? ofArtists = null;
        var genres = new Dictionary<string, (string Name, long Time)>(StringComparer.Ordinal);
        foreach (var ((track, recording), sum) in tracks.OrderBy(t => t.Key.Track).ThenBy(t => t.Key.Recording))
        {
            IEnumerable<string> own = names[track];
            if (!own.Any())
            {
                ofArtists ??= GenresOfArtists(library, names);
                own = library.Credits(recording).Select(a => ofArtists.GetValueOrDefault(a)).OfType<string>().Take(1);
            }

            foreach (var genre in own.DistinctBy(NameNormalizer.Normalize))
            {
                ref var entry = ref CollectionsMarshal.GetValueRefOrAddDefault(genres, NameNormalizer.Normalize(genre), out var known);
                entry = (known ? entry.Name : genre, entry.Time + sum.PlayedMs);
            }
        }

        return genres.OrderByDescending(g => g.Value.Time).ThenBy(g => g.Key, StringComparer.Ordinal).Take(GenreCount).Select(g => new RecapGenre(g.Value.Name, g.Value.Time)).ToArray();
    }

    private static Dictionary<long, string> GenresOfArtists(LibraryFacts library, ILookup<long, string> names) => library.Visible
        .SelectMany(track => names[track.Key].SelectMany(genre => library.Credits(track.Value.Recording).Select(artist => (Artist: artist, Genre: genre))))
        .GroupBy(pair => pair.Artist)
        .ToDictionary(g => g.Key, g => g.GroupBy(pair => NameNormalizer.Normalize(pair.Genre)).OrderByDescending(same => same.Count()).ThenBy(same => same.Key, StringComparer.Ordinal).First().First().Genre);

    private readonly record struct Sum(long PlayedMs, long Plays)
    {
        internal Sum Add(long played, long plays) => new(PlayedMs + played, Plays + plays);
    }

    private sealed class LibraryFacts
    {
        private ILookup<long, long> _credits = null!;

        internal Dictionary<long, (long Recording, long? Release)> Visible { get; private init; } = [];

        // The same artist may be credited in two roles.
        internal IEnumerable<long> Credits(long recording) => _credits[recording].Distinct();

        internal static LibraryFacts Read(SqliteConnection connection) => new()
        {
            // What played outside the collection counts by its own numbers, until a download brings it into the library.
            Visible = connection.Query("SELECT id, recording_id, release_id FROM v_track_visible UNION ALL SELECT -num, -num, NULL FROM network_track WHERE owned_track_id IS NULL", r => (Id: r.GetInt64(0), Recording: r.GetInt64(1), Release: r.GetInt64OrNull(2)))
                .ToDictionary(t => t.Id, t => (t.Recording, t.Release)),
            _credits = connection.Query(
                $"""
                SELECT * FROM (SELECT ra.recording_id, ra.artist_id FROM recording_artist ra JOIN artist a ON a.id = ra.artist_id WHERE a.kind = 'normal'
                    ORDER BY ra.recording_id, ra.position, ra.artist_id)
                UNION ALL SELECT -n.num, {NetworkTracks.NetworkTrackTable.ArtistNumber} FROM network_track n {NetworkTracks.NetworkTrackTable.ArtistJoin}
                """,
                r => (Recording: r.GetInt64(0), Artist: r.GetInt64(1))).ToLookup(c => c.Recording, c => c.Artist),
        };
    }
}
