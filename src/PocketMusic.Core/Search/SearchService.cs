using System.Diagnostics;
using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Data;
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
    public SearchService(LibraryDatabase database, ISearchIndexStatus index, ILogger<SearchService> logger)
    {
        _database = database;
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
    /// Cancels the request before it starts.
    /// </param>
    /// <param name="offset">
    /// For a type chip: how many of the ranked objects the caller already has; the result then holds the next page.
    /// </param>
    /// <returns>
    /// The results, numbered with the request.
    /// </returns>
    /// <exception cref="SearchFailedException">
    /// The search failed and the index is not damaged.
    /// </exception>
    public virtual async Task<SearchResults> QueryAsync(string text, SearchChip chip, CancellationToken cancellationToken = default, int offset = 0)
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
            var results = await _database.ReadAsync(c => Run(c, plan, text, chip, sequence, offset), cancellationToken).ConfigureAwait(false);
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
        Folders = results.Folders, MoreFolders = results.MoreFolders, CollectionEmpty = results.CollectionEmpty,
        IndexBuilding = true, IndexProgress = state.Progress,
    };

    private SearchResults Run(SqliteConnection connection, QueryPlan plan, string text, SearchChip chip, long sequence, int offset)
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
        var artists = all || chip == SearchChip.Artists ? Rank(connection, SearchKind.Artist, plan, skip, Take(all, SearchTuning.ArtistSection)) : [];
        var albums = all || chip == SearchChip.Albums ? Rank(connection, SearchKind.Album, plan, skip, Take(all, SearchTuning.AlbumSection)) : [];
        var tracks = all || chip == SearchChip.Tracks ? Rank(connection, SearchKind.Track, plan, skip, Take(all, SearchTuning.TrackSection)) : [];
        var playlists = all || chip == SearchChip.Playlists ? Rank(connection, SearchKind.Playlist, plan, skip, Take(all, SearchTuning.PlaylistSection)) : [];
        var folders = all || chip == SearchChip.Folders ? Rank(connection, SearchKind.Folder, plan, skip, Take(all, SearchTuning.FolderSection)) : [];

        var best = all ? PickBest((SearchKind.Artist, artists), (SearchKind.Album, albums), (SearchKind.Track, tracks), (SearchKind.Playlist, playlists), (SearchKind.Folder, folders)) : null;
        var artistItems = Artists(connection, Shown(artists, all, SearchTuning.ArtistSection));
        var albumItems = Albums(connection, Shown(albums, all, SearchTuning.AlbumSection));
        var trackItems = Tracks(connection, Shown(tracks, all, SearchTuning.TrackSection));
        var playlistItems = Playlists(connection, Shown(playlists, all, SearchTuning.PlaylistSection));
        var folderItems = Folders(connection, Shown(folders, all, SearchTuning.FolderSection));

        SearchBest? bestItem = null;
        if (best is var (kind, picked))
        {
            bestItem = new SearchBest(kind, kind switch
            {
                SearchKind.Artist => Artists(connection, [picked.Id])[0],
                SearchKind.Album => Albums(connection, [picked.Id])[0],
                SearchKind.Track => Tracks(connection, [picked.Id])[0],
                SearchKind.Playlist => Playlists(connection, [picked.Id])[0],
                _ => Folders(connection, [picked.Id])[0],
            });
        }

        return new SearchResults
        {
            Sequence = sequence, Query = text, Chip = chip, Best = bestItem,
            Artists = artistItems, MoreArtists = More(artists, all, SearchTuning.ArtistSection),
            Albums = albumItems, MoreAlbums = More(albums, all, SearchTuning.AlbumSection),
            Tracks = trackItems, MoreTracks = More(tracks, all, SearchTuning.TrackSection),
            Playlists = playlistItems, MorePlaylists = More(playlists, all, SearchTuning.PlaylistSection),
            Folders = folderItems, MoreFolders = More(folders, all, SearchTuning.FolderSection),
            CollectionEmpty = connection.Scalar<long>("SELECT NOT EXISTS (SELECT 1 FROM track WHERE state <> 'deleted')") == 1,
            IndexBuilding = incomplete,
        };
    }

    // One more than is shown tells whether there is more.
    private static int Take(bool all, int section) => (all ? section : SearchTuning.ChipPage) + 1;

    private static List<long> Shown(List<Ranked> ranked, bool all, int section)
    {
        return ranked.Take(all ? section : SearchTuning.ChipPage).Select(r => r.Id).ToList();
    }

    private static bool More(List<Ranked> ranked, bool all, int section) => ranked.Count > (all ? section : SearchTuning.ChipPage);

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
            SearchKind.Playlist => ("playlist", "e.kind IN ('manual','imported')", "e.sort_key"),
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

    private static List<SearchArtist> Artists(SqliteConnection connection, IReadOnlyList<long> ids)
    {
        return Ordered(connection, ids, a => a.Id, list => connection.Query(
            $"""
            SELECT a.id, a.name, {SearchVisibility.ArtistTrackCount("a.id")}, {SearchVisibility.ArtistAlbumCount("a.id")}
            FROM artist a WHERE a.id IN {list.List}
            """,
            r => new SearchArtist(r.GetInt64(0), r.GetString(1), r.GetInt32(2), r.GetInt32(3)), list.Parameters));
    }

    private static List<SearchAlbum> Albums(SqliteConnection connection, IReadOnlyList<long> ids)
    {
        return Ordered(connection, ids, a => a.Id, list => connection.Query(
            $"""
            SELECT r.id, r.title, coalesce(aa.name, ''), art.sha256, {SearchVisibility.AlbumTrackCount("r.id")}, r.date
            FROM release r LEFT JOIN artist aa ON aa.id = r.album_artist_id LEFT JOIN artwork art ON art.id = r.artwork_id
            WHERE r.id IN {list.List}
            """,
            r => new SearchAlbum(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetStringOrNull(3), r.GetInt32(4), r.GetStringOrNull(5)), list.Parameters));
    }

    private static List<SearchTrack> Tracks(SqliteConnection connection, IReadOnlyList<long> ids)
    {
        return Ordered(connection, ids, t => t.Id, list => connection.Query(
            $"""
            SELECT t.id, coalesce(t.title_override, rec.title),
                coalesce((SELECT group_concat(name, ', ') FROM (SELECT a.name FROM recording_artist ra JOIN artist a ON a.id = ra.artist_id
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
                r.GetString(6) == "missing", r.GetInt64OrNull(7)), list.Parameters));
    }

    private static List<SearchPlaylist> Playlists(SqliteConnection connection, IReadOnlyList<long> ids)
    {
        return Ordered(connection, ids, p => p.Id, list => connection.Query(
            $"""
            SELECT p.id, p.name,
                (SELECT count(*) FROM playlist_item pi JOIN v_track_status st ON st.track_id = pi.track_id
                    WHERE pi.playlist_id = p.id AND st.status IN ('visible', 'missing')), p.cover_path
            FROM playlist p WHERE p.id IN {list.List}
            """,
            r => new SearchPlaylist(r.GetInt64(0), r.GetString(1), r.GetInt32(2), r.GetStringOrNull(3)), list.Parameters));
    }

    private static List<SearchFolder> Folders(SqliteConnection connection, IReadOnlyList<long> ids)
    {
        return Ordered(connection, ids, f => f.Id, list => connection.Query(
            $"""
            SELECT sf.id, sf.path,
                (SELECT count(DISTINCT v.id) FROM file f JOIN track_file tf ON tf.file_id = f.id JOIN v_track_visible v ON v.id = tf.track_id
                    WHERE f.path >= sf.path || '/' AND f.path < sf.path || '0')
            FROM search_folder sf WHERE sf.id IN {list.List}
            """,
            r => new SearchFolder(r.GetInt64(0), r.GetString(1), r.GetString(1)[(r.GetString(1).LastIndexOf('/') + 1)..], r.GetInt32(2)), list.Parameters));
    }

    // Reads the rows of the IDs and returns them in the order of the IDs.
    private static List<T> Ordered<T>(SqliteConnection connection, IReadOnlyList<long> ids, Func<T, long> id, Func<(string List, (string Name, object? Value)[] Parameters), List<T>> read)
    {
        if (ids.Count == 0)
        {
            return [];
        }

        var rows = read(Sql.InList(ids)).ToDictionary(id);
        return ids.Where(rows.ContainsKey).Select(i => rows[i]).ToList();
    }

    private static string Number(double value) => value.ToString("0.0###", CultureInfo.InvariantCulture);

    private sealed record Ranked(long Id, double Score, double Bonus, bool Strong);
}
