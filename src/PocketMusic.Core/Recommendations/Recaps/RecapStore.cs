using System.Text.Json;
using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.Core.Recommendations.Explanations;
using PocketMusic.Core.Text;

namespace PocketMusic.Core.Recommendations.Recaps;

/// <summary>
/// The recaps in the library database. The recap of a month is written once; the one of a year is replaced every day of December. Nothing
/// here leaves the phone.
/// </summary>
/// <param name="writer">
/// The writer of the library.
/// </param>
/// <param name="clock">
/// The clock with the time zone of the phone.
/// </param>
public sealed class RecapStore(LibraryDbWriter writer, TimeProvider clock)
{
    /// <summary>
    /// The day of the first run with a library (<c>app_state</c>): months without a single listen have their recap from here on. It belongs to
    /// this phone and its journal, so a restore starts it anew.
    /// </summary>
    internal const string SinceKey = "recaps.since";

    private const string Columns = "id, kind, period_start, period_end, generated_at, payload_json";

    private static readonly TimeSpan WatchStep = TimeSpan.FromMinutes(1);

    private readonly Lock _shelfLock = new();
    private IReadOnlyList<RecapSummary>? _shelf;
    private DateTimeOffset _shelfUntil;

    /// <summary>
    /// Raised after a recap was written, or when time alone has changed what «Главная» shows.
    /// </summary>
    public event Action? Changed;

    /// <summary>
    /// What the shelf «Итоги» of «Главная» shows now: the last month for seven days after its issue, the year from 1 December to 31 January,
    /// and in place of an issue that is late the one before it.
    /// </summary>
    /// <param name="cancellationToken">
    /// Cancels the reading.
    /// </param>
    /// <returns>
    /// The month and the year, whichever are shown.
    /// </returns>
    public async Task<IReadOnlyList<RecapSummary>> ShelfAsync(CancellationToken cancellationToken = default)
    {
        await writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        var now = clock.GetLocalNow();
        var zone = clock.LocalTimeZone;
        var (shelf, until) = await writer.Database.ReadAsync(c => Shelf(c, now, zone), cancellationToken).ConfigureAwait(false);
        lock (_shelfLock)
        {
            (_shelf, _shelfUntil) = (shelf, until);
        }

        return shelf;
    }

    /// <summary>
    /// Raises <see cref="Changed"/> when the shelf has to look different from the last time it was read, also without a new recap.
    /// </summary>
    /// <param name="cancellationToken">
    /// Cancels the reading.
    /// </param>
    /// <returns>
    /// A task that completes when the shelf was compared.
    /// </returns>
    public async Task RefreshShelfAsync(CancellationToken cancellationToken = default)
    {
        IReadOnlyList<RecapSummary>? shown;
        lock (_shelfLock)
        {
            shown = _shelf;
        }

        if (shown is not null && !shown.SequenceEqual(await ShelfAsync(cancellationToken).ConfigureAwait(false)))
        {
            Changed?.Invoke();
        }
    }

    /// <summary>
    /// Keeps the shelf of an open screen to its days: raises <see cref="Changed"/> when a recap has had its time there or the next one is late.
    /// Looks at the clock every minute, because a long wait would stand still together with the processor while the phone sleeps, and reads the
    /// library only when the moment has come.
    /// </summary>
    /// <returns>
    /// Ends the watch.
    /// </returns>
    public IDisposable WatchShelf() => clock.CreateTimer(_ =>
    {
        bool passed;
        lock (_shelfLock)
        {
            passed = _shelf is not null && clock.GetUtcNow() >= _shelfUntil;
        }

        if (passed)
        {
            _ = LookAsync();
        }
    }, null, WatchStep, WatchStep);

    private async Task LookAsync()
    {
        try
        {
            await RefreshShelfAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The moment stays in the past: the next minute looks again.
        }
    }

    /// <summary>
    /// Every recap, the newest first.
    /// </summary>
    /// <param name="cancellationToken">
    /// Cancels the reading.
    /// </param>
    /// <returns>
    /// The recaps.
    /// </returns>
    public async Task<IReadOnlyList<RecapSummary>> ArchiveAsync(CancellationToken cancellationToken = default)
    {
        await writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        return await writer.Database.ReadAsync<IReadOnlyList<RecapSummary>>(
            c => c.Query($"SELECT {Columns} FROM recap ORDER BY period_end DESC, kind DESC", Read).Select(row => row.Summary()).ToArray(), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Opens a recap with the names of today.
    /// </summary>
    /// <param name="id">
    /// The recap.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels the reading.
    /// </param>
    /// <returns>
    /// The recap, or <see langword="null"/> when there is none.
    /// </returns>
    public async Task<Recap?> OpenAsync(long id, CancellationToken cancellationToken = default)
    {
        await writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        return await writer.Database.ReadAsync(
            c => c.Query($"SELECT {Columns} FROM recap WHERE id = @id", Read, ("@id", id)).Select(row => Open(c, row)).FirstOrDefault(), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The recaps that should be out and are not, and those with a listen that has ended since, the oldest first. Months and years before both
    /// the first listen and the first run on this phone have none.
    /// </summary>
    internal async Task<IReadOnlyList<RecapPeriod>> MissingAsync(CancellationToken cancellationToken)
    {
        await writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        var local = clock.GetLocalNow().DateTime;
        const string unmarked = "SELECT NOT EXISTS (SELECT 1 FROM app_state WHERE key = @key) AND EXISTS (SELECT 1 FROM v_track_visible)";
        if (await writer.Database.ReadAsync(c => c.Scalar<long>(unmarked, ("@key", SinceKey)), cancellationToken).ConfigureAwait(false) != 0)
        {
            await writer.ExecuteAsync(c => c.Execute("INSERT OR IGNORE INTO app_state (key, value) VALUES (@key, @day)",
                ("@key", SinceKey), ("@day", EditionSchedule.Format(DateOnly.FromDateTime(local)))), cancellationToken).ConfigureAwait(false);
        }

        return await writer.Database.ReadAsync(c => Missing(c, local), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Writes a recap and its playlist in one transaction. The playlist of a year keeps its number from day to day.
    /// </summary>
    /// <param name="period">
    /// The days it counts.
    /// </param>
    /// <param name="data">
    /// The numbers.
    /// </param>
    /// <param name="generation">
    /// The database the numbers were read from (<see cref="LibraryDbWriter.Generation"/>).
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels while waiting for the writer.
    /// </param>
    /// <returns>
    /// <see langword="false"/> when a restore has put another database in place since: nothing of the old one is written into it.
    /// </returns>
    internal async Task<bool> PublishAsync(RecapPeriod period, RecapData data, long? generation = null, CancellationToken cancellationToken = default)
    {
        await writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        var written = await writer.ExecuteAsync(c =>
        {
            if (generation is { } read && read != writer.Generation)
            {
                return false;
            }

            ForgetLostPlaylists(c);
            var now = clock.GetUtcNow().ToUnixTimeMilliseconds();
            (string, object?)[] key = [("@kind", RecapNames.Code(period.Kind)), ("@start", EditionSchedule.Format(period.Start))];
            var playlist = WritePlaylist(c, period, data, c.Scalar<long?>("SELECT playlist_id FROM recap WHERE kind = @kind AND period_start = @start", key), now);
            c.Execute(
                """
                INSERT INTO recap (kind, period_start, period_end, generated_at, payload_json, playlist_id) VALUES (@kind, @start, @end, @now, @data, @playlist)
                ON CONFLICT (kind, period_start) DO UPDATE SET period_end = excluded.period_end,
                    generated_at = CASE WHEN period_end = excluded.period_end THEN generated_at ELSE excluded.generated_at END, payload_json = excluded.payload_json,
                    playlist_id = excluded.playlist_id
                """,
                [.. key, ("@end", EditionSchedule.Format(period.End)), ("@now", now), ("@data", Write(data)), ("@playlist", playlist)]);
            return true;
        }, cancellationToken).ConfigureAwait(false);
        if (written)
        {
            Changed?.Invoke();
        }

        return written;
    }

    /// <summary>
    /// Makes the playlists that are gone: a backup keeps the recaps but no generated playlists.
    /// </summary>
    internal async Task RestorePlaylistsAsync(CancellationToken cancellationToken = default)
    {
        await writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        if (await writer.Database.ReadAsync(c => Lost(c).Count, cancellationToken).ConfigureAwait(false) == 0)
        {
            return;
        }

        await writer.ExecuteAsync(c =>
        {
            ForgetLostPlaylists(c);
            var now = clock.GetUtcNow().ToUnixTimeMilliseconds();
            foreach (var row in Lost(c))
            {
                c.Execute("UPDATE recap SET playlist_id = @playlist WHERE id = @id", ("@playlist", WritePlaylist(c, row.Period, row.Data, null, now)), ("@id", row.Id));
            }
        }, cancellationToken).ConfigureAwait(false);
        Changed?.Invoke();
    }

    /// <summary>
    /// Follows the merge of two artists or albums of the library, so that a saved recap does not lose them.
    /// </summary>
    /// <param name="connection">
    /// The library, in the transaction of the merge.
    /// </param>
    /// <param name="surface">
    /// <c>artist</c> or <c>album</c>.
    /// </param>
    /// <param name="from">
    /// The row that goes.
    /// </param>
    /// <param name="to">
    /// The row that stays.
    /// </param>
    internal static void MoveReferences(SqliteConnection connection, string surface, long from, long to)
    {
        // The merge also runs in the middle of the migrations, before the table exists.
        if (connection.Scalar<long>("SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = 'recap'") == 0)
        {
            return;
        }

        foreach (var row in connection.Query($"SELECT {Columns} FROM recap", Read))
        {
            var data = surface == "artist"
                ? row.Data with
                {
                    Artists = Merge(row.Data.Artists, from, to),
                    NewArtists = row.Data.NewArtists.Select(id => id == from ? to : id).Distinct().ToArray(),
                }
                : row.Data with { Albums = Merge(row.Data.Albums, from, to) };
            var json = Write(data);
            if (json != Write(row.Data))
            {
                connection.Execute("UPDATE recap SET payload_json = @data WHERE id = @id", ("@data", json), ("@id", row.Id));
            }
        }
    }

    /// <summary>
    /// Follows a merge of duplicates: the kept copy takes the places of the others. The step stays in the recap, so a backup brings it back.
    /// </summary>
    /// <param name="connection">
    /// The library, in the transaction of the merge.
    /// </param>
    /// <param name="kept">
    /// The track that stays.
    /// </param>
    /// <param name="others">
    /// The copies that go.
    /// </param>
    /// <param name="now">
    /// The time of the merge.
    /// </param>
    internal static void MergeTracks(SqliteConnection connection, long kept, IReadOnlyCollection<long> others, long now) =>
        ChangeTracks(connection, entry => others.Contains(entry.Current) ? entry with { Moved = [.. entry.Moved ?? [], kept] } : entry, now);

    /// <summary>
    /// Follows the undo of a merge: the places the kept copy took from the others return to them.
    /// </summary>
    /// <param name="connection">
    /// The library, in the transaction of the undo.
    /// </param>
    /// <param name="kept">
    /// The track that stayed.
    /// </param>
    /// <param name="others">
    /// The copies that come back.
    /// </param>
    /// <param name="now">
    /// The time of the undo.
    /// </param>
    internal static void UndoMergeTracks(SqliteConnection connection, long kept, IReadOnlyCollection<long> others, long now) => ChangeTracks(connection, entry =>
        entry.Moved is { Count: > 0 } moved && moved[^1] == kept && others.Contains(moved.Count > 1 ? moved[^2] : entry.Id)
            ? entry with { Moved = moved.Count > 1 ? moved.Take(moved.Count - 1).ToArray() : null } : entry, now);

    // The playlist is written anew from the places: two copies of a track stand in it once.
    private static void ChangeTracks(SqliteConnection connection, Func<RecapEntry, RecapEntry> change, long now)
    {
        foreach (var row in connection.Query($"SELECT {Columns} FROM recap", Read))
        {
            var tracks = row.Data.Tracks.Select(change).ToArray();
            if (tracks.SequenceEqual(row.Data.Tracks))
            {
                continue;
            }

            var data = row.Data with { Tracks = tracks };
            connection.Execute("UPDATE recap SET payload_json = @data WHERE id = @id", ("@data", Write(data)), ("@id", row.Id));
            if (PlaylistOf(connection, row.Id) is { } playlist)
            {
                WritePlaylist(connection, row.Period, data, playlist, now);
            }
        }
    }

    private static long? PlaylistOf(SqliteConnection connection, long recap) => connection.Scalar<long?>(
        "SELECT p.id FROM recap r JOIN playlist p ON p.id = r.playlist_id AND p.kind = 'generated' AND p.source = 'recap.' || r.kind WHERE r.id = @id", ("@id", recap));

    // The places as they are now: copies that became one track share a place.
    private static RecapEntry[] Places(RecapData data) => data.Tracks.GroupBy(e => e.Current)
        .Select(g => new RecapEntry(g.Key, g.Sum(e => e.Plays), g.Sum(e => e.PlayedMs))).OrderByDescending(e => e.Plays).ThenByDescending(e => e.PlayedMs).ToArray();

    private static RecapEntry[] Merge(IReadOnlyList<RecapEntry> entries, long from, long to) => entries
        .GroupBy(e => e.Id == from ? to : e.Id).Select(g => new RecapEntry(g.Key, g.Sum(e => e.Plays), g.Sum(e => e.PlayedMs)))
        .OrderByDescending(e => e.Plays).ThenByDescending(e => e.PlayedMs).ToArray();

    // The shelf and the moment from which it may have to look different.
    private static (RecapSummary[] Shelf, DateTimeOffset Until) Shelf(SqliteConnection connection, DateTimeOffset now, TimeZoneInfo zone)
    {
        var local = now.DateTime;
        var shelf = new List<RecapSummary>();
        var until = RecapSchedule.Next(now, zone);
        if (Last(connection, RecapKind.Month) is { } month)
        {
            var late = month.Period.Start < RecapSchedule.DueMonth(local).Start;
            var end = month.GeneratedAt + RecapSchedule.MonthOnHome;
            if (late || now < end)
            {
                shelf.Add(month.Summary(late));
                until = !late && end < until ? end : until;
            }
        }

        if (RecapSchedule.IsYearOnHome(local) && Last(connection, RecapKind.Year) is { } year)
        {
            shelf.Add(year.Summary(year.Period.End < RecapSchedule.DueYear(local).End));
            if (local.Month == 1 && EditionSchedule.ToUtc(new DateTime(local.Year, 2, 1), zone) is var february && february < until)
            {
                until = february;
            }
        }

        return (shelf.ToArray(), until);
    }

    private static List<RecapPeriod> Missing(SqliteConnection connection, DateTime local)
    {
        var missing = new List<RecapPeriod>();
        var since = connection.Scalar<string>("SELECT value FROM app_state WHERE key = @key", ("@key", SinceKey)) is { } day ? EditionSchedule.ParseDay(day) : (DateOnly?)null;
        if (new[] { RecapBuilder.FirstDay(connection), since }.OfType<DateOnly>().Order().Select(d => (DateOnly?)d).FirstOrDefault() is not { } first)
        {
            return missing;
        }

        var made = connection.Query($"SELECT {Columns} FROM recap", Read).ToDictionary(r => (r.Period.Kind, r.Period.Start));
        void Need(RecapPeriod period)
        {
            var row = made.GetValueOrDefault((period.Kind, period.Start));
            if (row is null ? first <= period.End : row.Period.End < period.End)
            {
                missing.Add(period);
            }
        }

        var lastMonth = RecapSchedule.DueMonth(local).Start;
        for (var month = new DateOnly(first.Year, first.Month, 1); month <= lastMonth; month = month.AddMonths(1))
        {
            Need(RecapPeriod.Month(month));
        }

        var lastYear = RecapSchedule.DueYear(local);
        for (var year = first.Year; year <= lastYear.Start.Year; year++)
        {
            Need(year == lastYear.Start.Year ? lastYear : RecapPeriod.Year(year));
        }

        // The journal writes the minutes of a listen when it ends: one that went on over the issue changes the numbers of its period.
        foreach (var row in made.Values.Where(r => r.Data.Unfinished.Count > 0 && !missing.Any(m => (m.Kind, m.Start) == (r.Period.Kind, r.Period.Start))))
        {
            var (list, parameters) = Sql.InList(row.Data.Unfinished);
            if (connection.Scalar<long>($"SELECT count(*) FROM play_event WHERE id IN {list} AND ended_at_utc IS NULL", parameters) < row.Data.Unfinished.Count)
            {
                missing.Add(row.Period);
            }
        }

        return missing;
    }

    private static Row? Last(SqliteConnection connection, RecapKind kind) => connection.Query(
        $"SELECT {Columns} FROM recap WHERE kind = @kind ORDER BY period_start DESC LIMIT 1", Read, ("@kind", RecapNames.Code(kind))).FirstOrDefault();

    // A playlist number that a backup brought back may belong to another playlist by now.
    private static void ForgetLostPlaylists(SqliteConnection connection) => connection.Execute(
        "UPDATE recap SET playlist_id = NULL WHERE playlist_id IS NOT NULL AND NOT EXISTS (SELECT 1 FROM playlist p WHERE p.id = playlist_id AND p.kind = 'generated' AND p.source = 'recap.' || recap.kind)");

    private static List<Row> Lost(SqliteConnection connection) => connection.Query(
        $"""
        SELECT {Columns} FROM recap WHERE NOT EXISTS (SELECT 1 FROM playlist p WHERE p.id = playlist_id AND p.kind = 'generated' AND p.source = 'recap.' || recap.kind)
        ORDER BY id
        """, Read).Where(row => row.Data.Tracks.Count > 0).ToList();

    private static long? WritePlaylist(SqliteConnection connection, RecapPeriod period, RecapData data, long? existing, long now)
    {
        if (existing is { } old)
        {
            connection.Execute("DELETE FROM playlist_item WHERE playlist_id = @id", ("@id", old));
        }

        if (data.Tracks.Count == 0)
        {
            connection.Execute("DELETE FROM playlist WHERE id = @id", ("@id", existing));
            return null;
        }

        var name = RecapNames.Title(period);
        long id;
        if (existing is { } kept)
        {
            id = kept;
            connection.Execute("UPDATE playlist SET modified_at = @now WHERE id = @id", ("@now", now), ("@id", id));
        }
        else
        {
            id = connection.Insert(
                "INSERT INTO playlist (name, name_norm, kind, source, created_at, modified_at) VALUES (@name, @norm, 'generated', @source, @now, @now)",
                ("@name", name), ("@norm", NameNormalizer.Normalize(name)), ("@source", RecapNames.Generator(period.Kind)), ("@now", now));
        }

        var places = Places(data);
        for (var i = 0; i < places.Length; i++)
        {
            // A track hidden by the time the playlist is made again has no row in it.
            var reason = new Explanation(ExplanationKind.RecapTop, Detail: places[i].Plays.ToString(System.Globalization.CultureInfo.InvariantCulture));
            connection.Execute(
                """
                INSERT INTO playlist_item (playlist_id, pos, track_id, added_at, reason_json)
                SELECT @playlist, @pos, t.id, @now, @reason FROM track t LEFT JOIN release r ON r.id = t.release_id WHERE t.id = @track AND t.hidden_at IS NULL AND r.hidden_at IS NULL
                """,
                ("@playlist", id), ("@pos", i), ("@track", places[i].Id), ("@now", now), ("@reason", reason.ToJson()));
        }

        return id;
    }

    private static Recap Open(SqliteConnection connection, Row row)
    {
        var tracks = Places(row.Data);
        return new Recap(row.Id, row.Period, row.Data)
        {
            Artists = Items(connection, row.Data.Artists, ArtistNames),
            Albums = Items(connection, row.Data.Albums, AlbumNames),
            Tracks = Items(connection, tracks, TrackNames),
            NewArtists = Items(connection, row.Data.NewArtists.Select(id => new RecapEntry(id, 0, 0)).ToArray(), ArtistNames),
            PlaylistId = PlaylistOf(connection, row.Id),
            Cover = row.Data.Artists.Count > 0 ? CoverOf(connection, row.Data.Artists[0].Id, tracks) : null,
        };
    }

    private const string ArtistNames =
        """
        SELECT a.id, a.name, NULL, 1 FROM artist a WHERE a.id IN {0}
            AND EXISTS (SELECT 1 FROM recording_artist ra JOIN v_track_visible t ON t.recording_id = ra.recording_id WHERE ra.artist_id = a.id OR ra.credit_id = a.id)
        UNION ALL SELECT -n.num, n.name, NULL, 0 FROM network_artist n WHERE -n.num IN {0}
        """;

    private const string AlbumNames =
        """
        SELECT r.id, r.title, a.name, 1 FROM release r LEFT JOIN artist a ON a.id = r.album_artist_id WHERE r.id IN {0}
            AND EXISTS (SELECT 1 FROM v_track_visible t WHERE t.release_id = r.id)
        """;

    private const string TrackNames =
        """
        SELECT t.id, coalesce(t.title_override, c.title), (SELECT group_concat(name, ', ') FROM (SELECT a.name FROM recording_credit ra JOIN artist a ON a.id = ra.artist_id
            WHERE ra.recording_id = t.recording_id GROUP BY a.id ORDER BY min(ra.position))), EXISTS (SELECT 1 FROM v_track_playable_file f WHERE f.track_id = t.id)
        FROM v_track_visible t JOIN recording c ON c.id = t.recording_id WHERE t.id IN {0}
        UNION ALL SELECT -n.num, n.title, n.artist, 0 FROM network_track n WHERE -n.num IN {0}
        """;

    // What was hidden or deleted since has no row any more; the others keep their order.
    private static RecapItem[] Items(SqliteConnection connection, IReadOnlyList<RecapEntry> entries, string sql)
    {
        if (entries.Count == 0)
        {
            return [];
        }

        // A year may have thousands of new artists, and a statement takes only so many parameters.
        var names = entries.Select(e => e.Id).Chunk(500).SelectMany(part =>
        {
            var (list, parameters) = Sql.InList(part);
            return connection.Query(sql.Replace("{0}", list, StringComparison.Ordinal),
                r => (Id: r.GetInt64(0), Name: r.GetString(1), Artist: r.GetStringOrNull(2), Playable: r.GetBoolean(3)), parameters);
        }).ToDictionary(r => r.Id);
        return entries.Where(e => names.ContainsKey(e.Id)).Select(e => new RecapItem(e.Id, names[e.Id].Name, names[e.Id].Artist, e.Plays, e.PlayedMs) { Playable = names[e.Id].Playable }).ToArray();
    }

    // The cover of the main artist's best track in the recap, or of any track of theirs.
    private static string? CoverOf(SqliteConnection connection, long artist, IReadOnlyList<RecapEntry> tracks)
    {
        var covers = connection.Query(
            """
            SELECT t.id, w.sha256 FROM v_track_visible t LEFT JOIN release r ON r.id = t.release_id
            LEFT JOIN file f ON f.id = (SELECT file_id FROM v_track_playable_file WHERE track_id = t.id) JOIN artwork w ON w.id = coalesce(f.artwork_id, r.artwork_id)
            WHERE t.recording_id IN (SELECT recording_id FROM recording_artist WHERE artist_id = @artist UNION SELECT recording_id FROM recording_artist WHERE credit_id = @artist)
            ORDER BY t.id
            """,
            r => (Track: r.GetInt64(0), Cover: r.GetStringOrNull(1)), ("@artist", artist)).Where(c => c.Cover is not null).ToArray();
        var places = tracks.Select((t, i) => (t.Id, i)).ToDictionary(t => t.Id, t => t.i);
        return covers.OrderBy(c => places.GetValueOrDefault(c.Track, int.MaxValue)).Select(c => c.Cover).FirstOrDefault();
    }

    private static Row Read(SqliteDataReader r)
    {
        var kind = r.GetString(1) == RecapNames.Code(RecapKind.Month) ? RecapKind.Month : RecapKind.Year;
        return new Row(r.GetInt64(0), new RecapPeriod(kind, EditionSchedule.ParseDay(r.GetString(2)), EditionSchedule.ParseDay(r.GetString(3))),
            DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(4)), JsonSerializer.Deserialize(r.GetString(5), RecommendationJson.Default.RecapData) ?? new RecapData(0, 0, 0));
    }

    private static string Write(RecapData data) => JsonSerializer.Serialize(data, RecommendationJson.Default.RecapData);

    private sealed record Row(long Id, RecapPeriod Period, DateTimeOffset GeneratedAt, RecapData Data)
    {
        internal RecapSummary Summary(bool delayed = false) => new(Id, Period, Data.PlayedMs, Data.Plays, Data.Few, delayed);
    }
}
