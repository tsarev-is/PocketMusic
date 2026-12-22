using System.Diagnostics;
using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.SmartPlaylists;
using PocketMusic.Core.Lyrics;
using PocketMusic.Core.Search.Index;

namespace PocketMusic.Core.Search;

/// <summary>
/// Searches the collection: plans the query, matches it against the FTS5 index, ranks the objects of every type and builds the
/// sections of the results. Nothing here uses the network.
/// </summary>
public class SearchService
{
    private readonly LibraryDatabase _database;
    private readonly ISearchIndexStatus _index;
    private readonly ILogger<SearchService> _logger;
    private readonly TimeProvider _clock;
    private readonly SmartPlaylistService? _smartLists;
    private long _sequence;

    /// <summary>
    /// Creates the service.
    /// </summary>
    /// <param name="database">
    /// The library database; queries run on their own reading connections.
    /// </param>
    /// <param name="index">
    /// The state of the index.
    /// </param>
    /// <param name="logger">
    /// The logger.
    /// </param>
    /// <param name="clock">
    /// The phone clock for smart playlist counts.
    /// </param>
    /// <param name="smartLists">
    /// The shared provider of counts for smart playlists.
    /// </param>
    public SearchService(LibraryDatabase database, ISearchIndexStatus index, ILogger<SearchService> logger, TimeProvider? clock = null,
        SmartPlaylistService? smartLists = null)
    {
        _database = database;
        _clock = clock ?? TimeProvider.System;
        _smartLists = smartLists;
        _index = index;
        _logger = logger;
    }

    /// <summary>
    /// Number of the latest request.
    /// </summary>
    public long LatestSequence => Interlocked.Read(ref _sequence);

    /// <summary>
    /// Tells whether a request is still the latest one.
    /// </summary>
    /// <param name="sequence">
    /// <see cref="SearchResults.Sequence"/> of a result.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when no newer request was made.
    /// </returns>
    public bool IsLatest(long sequence) => Interlocked.Read(ref _sequence) == sequence;

    /// <summary>
    /// Searches the collection.
    /// </summary>
    /// <param name="text">
    /// The query as typed.
    /// </param>
    /// <param name="chip">
    /// The type filter.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels the request: before it starts and between the portions of what it reads.
    /// </param>
    /// <param name="offset">
    /// For a type chip: how many of the ranked objects the caller already has; the result then holds the next page.
    /// </param>
    /// <param name="count">
    /// For a type chip: how many objects the caller shows and wants again; a page is never smaller than usual.
    /// </param>
    /// <returns>
    /// The results, numbered with the request.
    /// </returns>
    /// <exception cref="SearchFailedException">
    /// The search failed and the index is not damaged.
    /// </exception>
    public virtual async Task<SearchResults> QueryAsync(string text, SearchChip chip, CancellationToken cancellationToken = default, int offset = 0, int count = 0)
    {
        // A page of an earlier answer is not a new request, so it never makes a newer answer stale.
        var sequence = offset > 0 ? Interlocked.Read(ref _sequence) : Interlocked.Increment(ref _sequence);
        var plan = QueryPlanner.Plan(text);
        if (plan.IsEmpty)
        {
            return SearchResults.None(sequence);
        }

        var watch = Stopwatch.StartNew();
        try
        {
            var state = _index.Current;
            var results = await _database.ReadAsync(c => Run(c, plan, text, chip, sequence, offset, Math.Max(SearchTuning.ChipPage, count), cancellationToken), cancellationToken).ConfigureAwait(false);
            _logger.LogInformation("PM_PERF search {ElapsedMs:F1} ms chars={Length}", watch.Elapsed.TotalMilliseconds, plan.Normalized.Length);
            return state.IsBuilding ? Building(results, state) : results;
        }
        catch (SqliteException exception) when (exception.SqliteErrorCode == 11)
        {
            _logger.LogWarning(exception, "The search index is damaged.");
            _index.RequestRecovery();
            return new SearchResults { Sequence = sequence, Query = text, Chip = chip, IndexBuilding = true };
        }
        catch (SqliteException exception)
        {
            throw new SearchFailedException(exception);
        }
    }

    private static SearchResults Building(SearchResults results, SearchIndexState state) => new()
    {
        Sequence = results.Sequence, Query = results.Query, Chip = results.Chip, Best = results.Best,
        Artists = results.Artists, MoreArtists = results.MoreArtists, Albums = results.Albums, MoreAlbums = results.MoreAlbums,
        Tracks = results.Tracks, MoreTracks = results.MoreTracks, Playlists = results.Playlists, MorePlaylists = results.MorePlaylists,
        Folders = results.Folders, MoreFolders = results.MoreFolders, Lyrics = results.Lyrics, MoreLyrics = results.MoreLyrics,
        CollectionEmpty = results.CollectionEmpty,
        IndexBuilding = true, IndexProgress = state.Progress,
    };

    private SearchResults Run(SqliteConnection connection, QueryPlan plan, string text, SearchChip chip, long sequence, int offset, int page, CancellationToken token)
    {
        var buildState = SearchIndexWriter.Meta(connection, "build_state");
        if (buildState == "stale")
        {
            _index.RequestRecovery();
            return new SearchResults { Sequence = sequence, Query = text, Chip = chip, IndexBuilding = true };
        }

        // A build that is not finished (or failed) means the results may be incomplete, whatever the live state says.
        var incomplete = buildState != "ready";
        if (incomplete && buildState == "building")
        {
            _index.RequestResume();
        }

        var all = chip == SearchChip.All;
        var skip = all ? 0 : offset;
        var artists = all || chip == SearchChip.Artists ? Rank(connection, SearchKind.Artist, plan, skip, Take(all, SearchTuning.ArtistSection, page)) : [];
        var albums = all || chip == SearchChip.Albums ? Rank(connection, SearchKind.Album, plan, skip, Take(all, SearchTuning.AlbumSection, page)) : [];
        var tracks = all || chip == SearchChip.Tracks ? Rank(connection, SearchKind.Track, plan, skip, Take(all, SearchTuning.TrackSection, page)) : [];
        var playlists = all || chip == SearchChip.Playlists ? Rank(connection, SearchKind.Playlist, plan, skip, Take(all, SearchTuning.PlaylistSection, page)) : [];
        var folders = all || chip == SearchChip.Folders ? Rank(connection, SearchKind.Folder, plan, skip, Take(all, SearchTuning.FolderSection, page)) : [];
        var lyrics = all || chip == SearchChip.Lyrics ? RankLyrics(connection, plan, skip, Take(all, SearchTuning.LyricsSection, page), token) : [];
        token.ThrowIfCancellationRequested();

        var best = all ? PickBest((SearchKind.Artist, artists), (SearchKind.Album, albums), (SearchKind.Track, tracks), (SearchKind.Playlist, playlists), (SearchKind.Folder, folders)) : null;
        var artistItems = Artists(connection, Shown(artists, all, SearchTuning.ArtistSection, page), token);
        var albumItems = Albums(connection, Shown(albums, all, SearchTuning.AlbumSection, page), token);
        var trackItems = Tracks(connection, Shown(tracks, all, SearchTuning.TrackSection, page), token);
        var playlistItems = Playlists(connection, Shown(playlists, all, SearchTuning.PlaylistSection, page), token);
        var folderItems = Folders(connection, Shown(folders, all, SearchTuning.FolderSection, page), token);

        SearchBest? bestItem = null;
        if (best is var (kind, picked))
        {
            bestItem = new SearchBest(kind, kind switch
            {
                SearchKind.Artist => Artists(connection, [picked.Id], token)[0],
                SearchKind.Album => Albums(connection, [picked.Id], token)[0],
                SearchKind.Track => Tracks(connection, [picked.Id], token)[0],
                SearchKind.Playlist => Playlists(connection, [picked.Id], token)[0],
                _ => Folders(connection, [picked.Id], token)[0],
            });
        }

        return new SearchResults
        {
            Sequence = sequence, Query = text, Chip = chip, Best = bestItem,
            Artists = artistItems, MoreArtists = More(artists, all, SearchTuning.ArtistSection, page),
            Albums = albumItems, MoreAlbums = More(albums, all, SearchTuning.AlbumSection, page),
            Tracks = trackItems, MoreTracks = More(tracks, all, SearchTuning.TrackSection, page),
            Playlists = playlistItems, MorePlaylists = More(playlists, all, SearchTuning.PlaylistSection, page),
            Folders = folderItems, MoreFolders = More(folders, all, SearchTuning.FolderSection, page),
            Lyrics = LyricsHits(connection, lyrics.Take(all ? SearchTuning.LyricsSection : page).ToList(), token),
            MoreLyrics = lyrics.Count > (all ? SearchTuning.LyricsSection : page),
            CollectionEmpty = connection.Scalar<long>("SELECT NOT EXISTS (SELECT 1 FROM track WHERE state <> 'deleted')") == 1,
            IndexBuilding = incomplete,
        };
    }

    // One more than is shown tells whether there is more.
    private static int Take(bool all, int section, int page) => (all ? section : page) + 1;

    private static List<long> Shown(List<Ranked> ranked, bool all, int section, int page)
    {
        return ranked.Take(all ? section : page).Select(r => r.Id).ToList();
    }

    private static bool More(List<Ranked> ranked, bool all, int section, int page) => ranked.Count > (all ? section : page);

    // «Лучший результат»: a match of the original query beats a fuzzy one (translit, word form, layout, typo, substring), then the
    // name bonus (exact, then prefix) decides; equal candidates go by type: artist, album, track, playlist, folder.
    private static (SearchKind Kind, Ranked Item)? PickBest(params (SearchKind Kind, List<Ranked> List)[] lists)
    {
        (SearchKind, Ranked)? best = null;
        foreach (var (kind, list) in lists)
        {
            if (list.Count > 0 && (best is null || Better(list[0], best.Value.Item2)))
            {
                best = (kind, list[0]);
            }
        }

        return best;
    }

    private static bool Better(Ranked a, Ranked b) =>
        a.Strong != b.Strong ? a.Strong : a.Bonus > b.Bonus;

    // Every match of the original query outranks every match of the other variants, so when the original query alone fills the
    // list the other variants cannot change it and are not looked up.
    private static List<Ranked> Rank(SqliteConnection connection, SearchKind kind, QueryPlan plan, int skip, int take)
    {
        var limit = skip + take;
        if (!plan.IsShort && plan.Variants.Count > 1)
        {
            var strict = RankPlan(connection, kind, plan.OriginalOnly(), limit);
            if (strict.Count >= limit)
            {
                return strict.Skip(skip).ToList();
            }
        }

        return RankPlan(connection, kind, plan, limit).Skip(skip).ToList();
    }

    private static List<Ranked> RankPlan(SqliteConnection connection, SearchKind kind, QueryPlan plan, int limit)
    {
        var rows = RankPlan(connection, kind, plan, limit, prefilter: true);

        // Hidden objects among the best candidates may leave too few: look at all candidates then.
        return rows.Count >= limit || plan.IsShort ? rows : RankPlan(connection, kind, plan, limit, prefilter: false);
    }

    private static List<Ranked> RankPlan(SqliteConnection connection, SearchKind kind, QueryPlan plan, int limit, bool prefilter)
    {
        var parameters = new List<(string, object?)>();
        string Param(object? value)
        {
            var name = "@p" + parameters.Count.ToString(CultureInfo.InvariantCulture);
            parameters.Add((name, value));
            return name;
        }

        var (entity, visible, sort) = kind switch
        {
            SearchKind.Track => ("track", TrackVisible, "e.sort_key"),
            SearchKind.Artist => ("artist", SearchVisibility.ArtistHasTracks("e.id"), "e.sort_name"),
            SearchKind.Album => ("release", "e.hidden_at IS NULL AND " + SearchVisibility.AlbumHasTracks("e.id"), "e.sort_key"),
            SearchKind.Playlist => ("playlist", "e.kind IN ('manual','imported','smart')", "e.sort_key"),
            _ => ("search_folder", "EXISTS (SELECT 1 FROM file f JOIN track_file tf ON tf.file_id = f.id JOIN v_track_visible v ON v.id = tf.track_id WHERE f.path >= e.path || '/' AND f.path < e.path || '0')",
                "(SELECT n.name FROM search_name n WHERE n.key = e.id * 8 + 4)"),
        };

        if (plan.IsShort && kind is SearchKind.Track or SearchKind.Album)
        {
            return RankShortByIndex(connection, kind, plan, limit);
        }

        // MATERIALIZED and CROSS JOIN keep the candidates as the outer loop; otherwise, with a small LIMIT, SQLite may walk all the
        // tracks and recompute the candidates for each of them.
        // The best candidates by score are checked for visibility; checking all candidates of a common word costs several times as much.
        var candidates = SearchMatcher.Candidates(kind, plan, scored: true, Param);
        // Every candidate whose score ties with the last one kept stays, so the tie-breakers (name, ID) decide among all of them.
        var keep = Math.Max(SearchTuning.BonusCandidates, limit);
        var top = prefilter && !plan.IsShort
            ? $"SELECT id, score, bonus FROM base WHERE score >= coalesce((SELECT score FROM base ORDER BY score DESC LIMIT 1 OFFSET {keep - 1}), -1.0)"
            : "SELECT id, score, bonus FROM base";
        var sql = $"""
            WITH base AS MATERIALIZED ({candidates}), top AS MATERIALIZED ({top})
            SELECT e.id AS id, t.score AS total, t.bonus AS bonus, CASE WHEN t.score - t.bonus >= {Number(SearchTuning.OriginalFloor)} - 0.000001 OR {(plan.IsShort ? "1" : "0")} THEN 1 ELSE 0 END AS strong
            FROM top t CROSS JOIN {entity} e ON e.id = t.id
            WHERE {visible}
            ORDER BY total DESC, {sort}, e.id
            LIMIT {limit}
            """;
        return connection.Query(sql, r => new Ranked(r.GetInt64(0), r.GetDouble(1), r.GetDouble(2), r.GetInt32(3) == 1), [.. parameters]);
    }

    // A track is visible when it is active and not hidden, and its album is not hidden (a set of a few rows, built once per query).
    private const string TrackVisible =
        "e.state = 'active' AND e.hidden_at IS NULL AND (e.release_id IS NULL OR e.release_id NOT IN (SELECT id FROM release WHERE hidden_at IS NOT NULL))";

    // One or two characters match thousands of tracks. Walking the sort index and testing membership in the FTS result stops
    // after the first rows instead of sorting every candidate: names that start with the query first, then the others.
    private static List<Ranked> RankShortByIndex(SqliteConnection connection, SearchKind kind, QueryPlan plan, int limit)
    {
        var table = SearchSchema.Table(kind);
        var variant = plan.Variants[0];
        var (entity, index, visible) = kind == SearchKind.Track
            ? ("track", "ix_track_visible_name", TrackVisible)
            : ("release", "ix_release_sort", "e.hidden_at IS NULL AND " + SearchVisibility.AlbumHasTracks("e.id"));
        var anchored = plan.Match(variant, kind, anchored: true);
        var plain = plan.Match(variant, kind);
        var result = new List<Ranked>();
        foreach (var ids in connection.Query(
            $"""
            SELECT e.id FROM {entity} e INDEXED BY {index}
            WHERE e.id IN (SELECT rowid FROM {table} WHERE {table} MATCH @match) AND {visible}
            ORDER BY e.sort_key, e.id LIMIT @limit
            """,
            r => r.GetInt64(0), ("@match", anchored), ("@limit", limit)))
        {
            result.Add(new Ranked(ids, SearchTuning.ShortPrefixBonus, SearchTuning.ShortPrefixBonus, true));
        }

        if (result.Count < limit)
        {
            foreach (var id in connection.Query(
                $"""
                SELECT e.id FROM {entity} e INDEXED BY {index}
                WHERE e.id IN (SELECT rowid FROM {table} WHERE {table} MATCH @match)
                  AND e.id NOT IN (SELECT rowid FROM {table} WHERE {table} MATCH @anchored) AND {visible}
                ORDER BY e.sort_key, e.id LIMIT @limit
                """,
                r => r.GetInt64(0), ("@match", plain), ("@anchored", anchored), ("@limit", limit - result.Count)))
            {
                result.Add(new Ranked(id, 0, 0, true));
            }
        }

        return result;
    }

    // The tracks that have a line of lyrics with the query, best expression first (the words in a row, the same in the other
    // keyboard layout, then the words of one line in any order); within one expression the tracks follow one fixed order (LyricsOf).
    // The order is the same for every page: a later expression adds tracks only after the earlier one has given all of its own.
    private static List<LyricsRow> RankLyrics(SqliteConnection connection, QueryPlan plan, int skip, int take, CancellationToken token)
    {
        var need = skip + take;
        var found = new List<LyricsRow>();
        var seen = new HashSet<long>();
        foreach (var match in plan.LyricsMatches())
        {
            if (found.Count >= need)
            {
                break;
            }

            found.AddRange(LyricsOf(connection, match, seen, need - found.Count, token));
        }

        return found.Skip(skip).Take(take).ToList();
    }

    // The tracks one expression finds, each with its first matching line. The index hands the lines out track by track (the row
    // number of a line starts with its track). A line of a song matches a few lines: all of them are read and the tracks go by name.
    // A common word matches tens of thousands of lines, and looking at each costs more than the whole budget of a request: its tracks
    // go in the order of the library, and reading stops when the page is full. The index decides which of the two it is, so the pages
    // of one query always follow the same order.
    private static List<LyricsRow> LyricsOf(SqliteConnection connection, string match, HashSet<long> seen, int need, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var lines = connection.CreateCommand();
        lines.CommandText = $"SELECT rowid FROM {SearchSchema.LyricsTable} WHERE {SearchSchema.LyricsTable} MATCH @match ORDER BY rowid";
        lines.Parameters.AddWithValue("@match", match);
        using var reader = lines.ExecuteReader();

        var last = -1L;
        bool Next(out long track, out long rowId)
        {
            rowId = reader.GetInt64(0);
            track = (rowId - SearchSchema.LyricsRowBase) / SearchSchema.LyricsLinesPerTrack;
            if (track == last || seen.Contains(track))
            {
                return false;
            }

            last = track;
            return true;
        }

        var first = new List<(long Track, long RowId)>();
        var read = 0;
        while (read <= SearchTuning.LyricsRankedLines && reader.Read())
        {
            read++;
            if (Next(out var track, out var rowId))
            {
                first.Add((track, rowId));
            }
        }

        var rows = new List<LyricsRow>();
        if (first.Count == 0)
        {
            return rows;
        }

        if (read <= SearchTuning.LyricsRankedLines)
        {
            var rowOf = first.ToDictionary(line => line.Track, line => line.RowId);
            rows = connection.Query(
                $"""
                SELECT e.id FROM json_each(@tracks) j CROSS JOIN track e ON e.id = j.value
                WHERE {TrackVisible}
                ORDER BY e.sort_key, e.id
                LIMIT @limit
                """,
                r => r.GetInt64(0), ("@tracks", JsonList(rowOf.Keys)), ("@limit", need))
                .Select(id => new LyricsRow(id, rowOf[id], match)).ToList();
        }
        else
        {
            // The visible ones of a batch are looked up at once: a query for each of thousands of tracks builds the set of hidden albums
            // every time and cannot be stopped. A short section asks for few, so it does not read lines it will not show.
            using var candidates = Candidates().GetEnumerator();
            while (rows.Count < need)
            {
                token.ThrowIfCancellationRequested();
                var batch = new List<(long Track, long RowId)>();
                var size = Math.Clamp(need - rows.Count, SearchTuning.LyricsSmallBatch, SearchTuning.ChipPage);
                while (batch.Count < size && candidates.MoveNext())
                {
                    batch.Add(candidates.Current);
                }

                if (batch.Count == 0)
                {
                    break;
                }

                var visible = connection.Query(
                    $"SELECT e.id FROM json_each(@tracks) j CROSS JOIN track e ON e.id = j.value WHERE {TrackVisible}",
                    r => r.GetInt64(0), ("@tracks", JsonList(batch.Select(line => line.Track)))).ToHashSet();
                rows.AddRange(batch.Where(line => visible.Contains(line.Track)).Take(need - rows.Count).Select(line => new LyricsRow(line.Track, line.RowId, match)));
            }
        }

        seen.UnionWith(rows.Select(row => row.Track));
        return rows;

        IEnumerable<(long Track, long RowId)> Candidates()
        {
            foreach (var line in first)
            {
                yield return line;
            }

            while (reader.Read())
            {
                if (Next(out var track, out var rowId))
                {
                    yield return (track, rowId);
                }
            }
        }
    }

    private static string JsonList(IEnumerable<long> ids) => "[" + string.Join(',', ids.Select(id => id.ToString(CultureInfo.InvariantCulture))) + "]";

    // The found line as it is written, with the matched words marked: highlight() marks them in the normalised line of the index,
    // and the marks are carried over word by word.
    private static List<SearchLyricsHit> LyricsHits(SqliteConnection connection, IReadOnlyList<LyricsRow> ranked, CancellationToken token) =>
        InPortions(ranked, portion => LyricsHits(connection, portion), token);

    private static List<SearchLyricsHit> LyricsHits(SqliteConnection connection, LyricsRow[] ranked)
    {
        var ids = ranked.Select(r => r.Track).ToList();
        var tracks = Tracks(connection, ids, CancellationToken.None).ToDictionary(t => t.Id);
        // A song is cut into lines for the one line its row shows; the others are not kept.
        var lineOf = ranked.ToDictionary(r => r.Track, r => (int)((r.RowId - SearchSchema.LyricsRowBase) % SearchSchema.LyricsLinesPerTrack));
        var (trackList, trackParameters) = Sql.InList(ids, "t");
        var lyrics = connection.Query(
            $"SELECT t.id, l.plain, l.synced_lrc FROM track t JOIN lyrics l ON l.recording_id = t.recording_id WHERE t.id IN {trackList}",
            r => (Id: r.GetInt64(0), Line: LyricsLines.From(new LyricsText(r.GetStringOrNull(1), r.GetStringOrNull(2))).ElementAtOrDefault(lineOf[r.GetInt64(0)])), trackParameters)
            .ToDictionary(row => row.Id, row => row.Line);
        // One pass over the matches of each expression. The plus keeps the list of rows out of the index plan: with it the index would
        // run the expression again for every row, and an unfinished word makes each run collect all of its matches.
        var marked = new Dictionary<long, string>();
        foreach (var group in ranked.GroupBy(r => r.Match))
        {
            var rowIds = group.Select(r => r.RowId).ToList();
            var (list, parameters) = Sql.InList(rowIds);
            foreach (var (rowId, text) in connection.Query(
                $"""
                SELECT rowid, highlight({SearchSchema.LyricsTable}, {SearchSchema.LyricsColumn}, char(1), char(2)) FROM {SearchSchema.LyricsTable}
                WHERE {SearchSchema.LyricsTable} MATCH @match AND rowid >= @first AND rowid <= @last AND +rowid IN {list}
                """,
                r => (r.GetInt64(0), r.GetString(1)), [.. parameters, ("@match", group.Key), ("@first", rowIds.Min()), ("@last", rowIds.Max())]))
            {
                marked[rowId] = text;
            }
        }

        var hits = new List<SearchLyricsHit>();
        foreach (var row in ranked)
        {
            if (tracks.TryGetValue(row.Track, out var track) && lyrics.GetValueOrDefault(row.Track) is { } line
                && marked.TryGetValue(row.RowId, out var text))
            {
                hits.Add(new SearchLyricsHit(track, line.Text, LyricsMatch.Ranges(line.Text, text), lineOf[row.Track], (long?)line.Time?.TotalMilliseconds));
            }
        }

        return hits;
    }

    private sealed record LyricsRow(long Track, long RowId, string Match);

    private static List<SearchArtist> Artists(SqliteConnection connection, IReadOnlyList<long> ids, CancellationToken token)
    {
        return Ordered(ids, a => a.Id, list => connection.Query(
            $"""
            SELECT a.id, a.name, {SearchVisibility.ArtistTrackCount("a.id")}, {SearchVisibility.ArtistAlbumCount("a.id")}, a.mbid
            FROM artist a WHERE a.id IN {list.List}
            """,
            r => new SearchArtist(r.GetInt64(0), r.GetString(1), r.GetInt32(2), r.GetInt32(3), r.GetStringOrNull(4)), list.Parameters), token);
    }

    private static List<SearchAlbum> Albums(SqliteConnection connection, IReadOnlyList<long> ids, CancellationToken token)
    {
        return Ordered(ids, a => a.Id, list => connection.Query(
            $"""
            SELECT r.id, r.title, coalesce(aa.name, ''), art.sha256, {SearchVisibility.AlbumTrackCount("r.id")}, r.date
            FROM release r LEFT JOIN artist aa ON aa.id = r.album_artist_id LEFT JOIN artwork art ON art.id = r.artwork_id
            WHERE r.id IN {list.List}
            """,
            r => new SearchAlbum(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetStringOrNull(3), r.GetInt32(4), r.GetStringOrNull(5)), list.Parameters), token);
    }

    private static List<SearchTrack> Tracks(SqliteConnection connection, IReadOnlyList<long> ids, CancellationToken token)
    {
        return Ordered(ids, t => t.Id, list => connection.Query(
            $"""
            SELECT t.id, coalesce(t.title_override, rec.title),
                coalesce((SELECT group_concat(name, ', ') FROM (SELECT a.name FROM recording_credit ra JOIN artist a ON a.id = ra.artist_id
                    WHERE ra.recording_id = t.recording_id ORDER BY ra.position, a.id)), aa.name, ''),
                coalesce(r.title, ''),
                coalesce(rec.duration_ms, (SELECT f.duration_ms FROM track_file tf JOIN file f ON f.id = tf.file_id
                    WHERE tf.track_id = t.id ORDER BY tf.is_primary DESC, f.id LIMIT 1), 0),
                art.sha256, st.status, t.release_id
            FROM track t JOIN recording rec ON rec.id = t.recording_id LEFT JOIN release r ON r.id = t.release_id
            LEFT JOIN artist aa ON aa.id = r.album_artist_id LEFT JOIN artwork art ON art.id = r.artwork_id
            JOIN v_track_status st ON st.track_id = t.id
            WHERE t.id IN {list.List}
            """,
            r => new SearchTrack(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt64(4), r.GetStringOrNull(5),
                r.GetString(6) == "missing", r.GetInt64OrNull(7)), list.Parameters), token);
    }

    private List<SearchPlaylist> Playlists(SqliteConnection connection, IReadOnlyList<long> ids, CancellationToken token)
    {
        var rows = Ordered(ids, p => p.Id, list => connection.Query(
            $"""
            SELECT p.id, p.name,
                (SELECT count(*) FROM playlist_item pi JOIN v_track_status st ON st.track_id = pi.track_id
                    WHERE pi.playlist_id = p.id AND st.status IN ('visible', 'missing')), p.cover_path,p.kind
            FROM playlist p WHERE p.id IN {list.List}
            """,
            r => new SearchPlaylist(r.GetInt64(0), r.GetString(1), r.GetInt32(2), r.GetStringOrNull(3)) { Smart = r.GetString(4) == "smart" }, list.Parameters), token);
        for (int i = 0; i < rows.Count; i++)
            if (rows[i].Smart)
                rows[i] = rows[i] with { Tracks = SmartPlaylistService.Count(connection, rows[i].Id, _clock, _smartLists) };
        return rows;
    }

    private static List<SearchFolder> Folders(SqliteConnection connection, IReadOnlyList<long> ids, CancellationToken token)
    {
        return Ordered(ids, f => f.Id, list => connection.Query(
            $"""
            SELECT sf.id, sf.path,
                (SELECT count(DISTINCT v.id) FROM file f JOIN track_file tf ON tf.file_id = f.id JOIN v_track_visible v ON v.id = tf.track_id
                    WHERE f.path >= sf.path || '/' AND f.path < sf.path || '0')
            FROM search_folder sf WHERE sf.id IN {list.List}
            """,
            r => new SearchFolder(r.GetInt64(0), r.GetString(1), r.GetString(1)[(r.GetString(1).LastIndexOf('/') + 1)..], r.GetInt32(2)), list.Parameters), token);
    }

    // Reads the rows of the IDs and returns them in the order of the IDs.
    private static List<T> Ordered<T>(IReadOnlyList<long> ids, Func<T, long> id, Func<(string List, (string Name, object? Value)[] Parameters), List<T>> read,
        CancellationToken token) => InPortions(ids, portion =>
        {
            var rows = read(Sql.InList(portion)).ToDictionary(id);
            return portion.Where(rows.ContainsKey).Select(i => rows[i]);
        }, token);

    /// <summary>
    /// Reads the details of a long list page by page: a list of thousands of rows is never one query, and a request that was replaced
    /// stops after the page it reads.
    /// </summary>
    /// <typeparam name="TKey">
    /// What a row is read by.
    /// </typeparam>
    /// <typeparam name="T">
    /// The row.
    /// </typeparam>
    /// <param name="keys">
    /// The rows to read, in their order.
    /// </param>
    /// <param name="read">
    /// Reads one page.
    /// </param>
    /// <param name="token">
    /// Stops the reading between the pages.
    /// </param>
    /// <returns>
    /// The rows of every page.
    /// </returns>
    internal static List<T> InPortions<TKey, T>(IReadOnlyList<TKey> keys, Func<TKey[], IEnumerable<T>> read, CancellationToken token)
    {
        var result = new List<T>(keys.Count);
        foreach (var portion in keys.Chunk(SearchTuning.ChipPage))
        {
            token.ThrowIfCancellationRequested();
            result.AddRange(read(portion));
        }

        return result;
    }

    private static string Number(double value) => value.ToString("0.0###", CultureInfo.InvariantCulture);

    private sealed record Ranked(long Id, double Score, double Bonus, bool Strong);
}
