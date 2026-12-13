using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Search.Index;
using PocketMusic.Core.Search.Text;

namespace PocketMusic.Core.Search;

/// <summary>
/// A recent query.
/// </summary>
/// <param name="Id">
/// ID of the entry.
/// </param>
/// <param name="Query">
/// The query as the owner typed it.
/// </param>
public sealed record RecentQuery(long Id, string Query);

/// <summary>
/// A recently opened artist, album, playlist or folder.
/// </summary>
/// <param name="Kind">
/// Type of the object.
/// </param>
/// <param name="Id">
/// ID of the object; zero for a folder.
/// </param>
/// <param name="Path">
/// Path of a folder; <see langword="null"/> for other types.
/// </param>
/// <param name="Title">
/// Name as shown.
/// </param>
/// <param name="Subtitle">
/// Second line: the album artist, the track count or the folder name.
/// </param>
/// <param name="Cover">
/// Hash of the cover, or <see langword="null"/>.
/// </param>
/// <param name="ArtistMbid">
/// The MusicBrainz ID when this is an artist and the ID is known.
/// </param>
public sealed record RecentObject(SearchKind Kind, long Id, string? Path, string Title, string Subtitle, string? Cover, string? ArtistMbid = null);

/// <summary>
/// A genre of the collection.
/// </summary>
/// <param name="Name">
/// Genre as tagged.
/// </param>
/// <param name="Tracks">
/// Visible tracks with the genre.
/// </param>
/// <param name="Covers">
/// Hashes of up to three covers of the genre.
/// </param>
public sealed record SearchGenre(string Name, int Tracks, IReadOnlyList<string> Covers);

/// <summary>
/// Recent queries and recently opened objects. Both stay on the phone, in the private part of a backup.
/// </summary>
public sealed class SearchHistory
{
    private readonly LibraryDbWriter _writer;
    private readonly LibraryDatabase _database;
    private readonly TimeProvider _time;

    /// <summary>
    /// Creates the history.
    /// </summary>
    /// <param name="writer">
    /// The library writer.
    /// </param>
    /// <param name="database">
    /// The library database (for reads).
    /// </param>
    /// <param name="time">
    /// The clock.
    /// </param>
    public SearchHistory(LibraryDbWriter writer, LibraryDatabase database, TimeProvider time)
    {
        _writer = writer;
        _database = database;
        _time = time;
    }

    /// <summary>
    /// Raised after the history changed.
    /// </summary>
    public event Action? Changed;

    /// <summary>
    /// Remembers a query; the same query (after normalisation) moves to the top.
    /// </summary>
    /// <param name="query">
    /// The query as typed.
    /// </param>
    /// <returns>
    /// A task that completes after the write.
    /// </returns>
    public async Task RecordQueryAsync(string query)
    {
        var key = TextNormalizer.Normalize(query);
        if (key.Length == 0)
        {
            return;
        }

        var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
        await _writer.ExecuteAsync(c =>
        {
            c.Execute("DELETE FROM search_history WHERE query_norm = @key", ("@key", key));
            c.Execute(
                "INSERT INTO search_history(query, query_norm, scope, at) VALUES (@query, @key, 'collection', @now)",
                ("@query", query.Trim()), ("@key", key), ("@now", now));
            c.Execute(
                "DELETE FROM search_history WHERE id NOT IN (SELECT id FROM search_history ORDER BY id DESC LIMIT @limit)",
                ("@limit", SearchTuning.RecentQueries));
        }).ConfigureAwait(false);
        Changed?.Invoke();
    }

    /// <summary>
    /// Remembers an artist, album, playlist or folder that was opened from the results.
    /// </summary>
    /// <param name="kind">
    /// Type of the object.
    /// </param>
    /// <param name="id">
    /// ID of the object; ignored for a folder.
    /// </param>
    /// <param name="path">
    /// Path of the folder.
    /// </param>
    /// <returns>
    /// A task that completes after the write.
    /// </returns>
    public async Task RecordObjectAsync(SearchKind kind, long id, string? path = null)
    {
        if (kind == SearchKind.Track)
        {
            return;
        }

        var key = kind == SearchKind.Folder ? path ?? "" : id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var type = TypeName(kind);
        var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
        await _writer.ExecuteAsync(c =>
        {
            c.Execute("DELETE FROM search_recent_object WHERE object_type = @type AND object_id = @id", ("@type", type), ("@id", key));
            c.Execute("INSERT INTO search_recent_object(object_type, object_id, at) VALUES (@type, @id, @now)", ("@type", type), ("@id", key), ("@now", now));
            c.Execute(
                "DELETE FROM search_recent_object WHERE rowid NOT IN (SELECT rowid FROM search_recent_object ORDER BY rowid DESC LIMIT @limit)",
                ("@limit", SearchTuning.RecentObjects));
        }).ConfigureAwait(false);
        Changed?.Invoke();
    }

    // The first start reads the lists while the migrations still run: wait for the schema rather than fail on a missing table.
    private async Task<T> ReadAsync<T>(Func<SqliteConnection, T> read)
    {
        await _writer.Ready.ConfigureAwait(false);
        return await _database.ReadAsync(read).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads the recent queries, the newest first.
    /// </summary>
    /// <returns>
    /// Up to 20 queries.
    /// </returns>
    public Task<IReadOnlyList<RecentQuery>> QueriesAsync()
    {
        return ReadAsync<IReadOnlyList<RecentQuery>>(c => c.Query(
            "SELECT id, query FROM search_history ORDER BY id DESC LIMIT @limit",
            r => new RecentQuery(r.GetInt64(0), r.GetString(1)),
            ("@limit", SearchTuning.RecentQueries)));
    }

    /// <summary>
    /// Reads the recently opened objects, the newest first, without those that were deleted or hidden.
    /// </summary>
    /// <returns>
    /// Up to 10 objects.
    /// </returns>
    public Task<IReadOnlyList<RecentObject>> ObjectsAsync()
    {
        return ReadAsync<IReadOnlyList<RecentObject>>(c =>
        {
            var rows = c.Query(
                "SELECT object_type, object_id FROM search_recent_object ORDER BY rowid DESC LIMIT @limit",
                r => (Type: r.GetString(0), Key: r.GetString(1)),
                ("@limit", SearchTuning.RecentObjects));
            var result = new List<RecentObject>();
            foreach (var (type, key) in rows)
            {
                if (Resolve(c, type, key) is { } item)
                {
                    result.Add(item);
                }
            }

            return result;
        });
    }

    /// <summary>
    /// Removes one recent query.
    /// </summary>
    /// <param name="id">
    /// ID of the entry.
    /// </param>
    /// <returns>
    /// A task that completes after the write.
    /// </returns>
    public async Task RemoveQueryAsync(long id)
    {
        await _writer.ExecuteAsync(c => c.Execute("DELETE FROM search_history WHERE id = @id", ("@id", id))).ConfigureAwait(false);
        Changed?.Invoke();
    }

    /// <summary>
    /// Removes both lists in one transaction.
    /// </summary>
    /// <returns>
    /// A task that completes after the write.
    /// </returns>
    public async Task ClearAsync()
    {
        await _writer.ExecuteAsync(c =>
        {
            c.Execute("DELETE FROM search_history");
            c.Execute("DELETE FROM search_recent_object");
        }).ConfigureAwait(false);
        Changed?.Invoke();
    }

    /// <summary>
    /// Reads the genres of the collection by the number of tracks.
    /// </summary>
    /// <returns>
    /// The genres of visible tracks, the biggest first.
    /// </returns>
    public Task<IReadOnlyList<SearchGenre>> GenresAsync()
    {
        return ReadAsync<IReadOnlyList<SearchGenre>>(c => c.Query(
            """
            SELECT min(g.genre), count(DISTINCT t.id),
                (SELECT group_concat(sha, ',') FROM (
                    SELECT DISTINCT art.sha256 AS sha FROM track_genre g2 JOIN v_track_visible t2 ON t2.id = g2.track_id
                    JOIN release r ON r.id = t2.release_id JOIN artwork art ON art.id = r.artwork_id
                    WHERE pm_norm(g2.genre) = pm_norm(g.genre) AND art.sha256 IS NOT NULL ORDER BY t2.added_at DESC LIMIT 3))
            FROM track_genre g JOIN v_track_visible t ON t.id = g.track_id
            WHERE pm_norm(g.genre) <> ''
            GROUP BY pm_norm(g.genre) ORDER BY 2 DESC, pm_norm(g.genre)
            """,
            r => new SearchGenre(r.GetString(0).Trim(), r.GetInt32(1), (r.GetStringOrNull(2) ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries))));
    }

    private static string TypeName(SearchKind kind) => kind switch
    {
        SearchKind.Artist => "artist",
        SearchKind.Album => "album",
        SearchKind.Playlist => "playlist",
        _ => "folder",
    };

    private static RecentObject? Resolve(SqliteConnection c, string type, string key)
    {
        switch (type)
        {
            case "artist" when long.TryParse(key, out var id):
                return c.Query(
                    $"SELECT a.name, {SearchVisibility.ArtistTrackCount("a.id")}, a.mbid FROM artist a WHERE a.id = @id",
                    r => (Name: r.GetString(0), Tracks: r.GetInt32(1), Mbid: r.GetStringOrNull(2)), ("@id", id))
                    .Where(a => a.Tracks > 0).Select(a => new RecentObject(SearchKind.Artist, id, null, a.Name, "", null, a.Mbid)).FirstOrDefault();
            case "album" when long.TryParse(key, out var id):
                return c.Query(
                    $"""
                    SELECT r.title, coalesce(aa.name, ''), art.sha256, {SearchVisibility.AlbumTrackCount("r.id")}
                    FROM release r LEFT JOIN artist aa ON aa.id = r.album_artist_id LEFT JOIN artwork art ON art.id = r.artwork_id
                    WHERE r.id = @id AND r.hidden_at IS NULL
                    """,
                    r => (Title: r.GetString(0), Artist: r.GetString(1), Cover: r.GetStringOrNull(2), Tracks: r.GetInt32(3)), ("@id", id))
                    .Where(a => a.Tracks > 0).Select(a => new RecentObject(SearchKind.Album, id, null, a.Title, a.Artist, a.Cover)).FirstOrDefault();
            case "playlist" when long.TryParse(key, out var id):
                return c.Query("SELECT name FROM playlist WHERE id = @id AND kind IN ('manual','imported','smart')", r => r.GetString(0), ("@id", id))
                    .Select(name => new RecentObject(SearchKind.Playlist, id, null, name, "", null)).FirstOrDefault();
            case "folder":
                var visible = c.Scalar<long>(
                    """
                    SELECT EXISTS (SELECT 1 FROM file f JOIN track_file tf ON tf.file_id = f.id JOIN v_track_visible v ON v.id = tf.track_id
                        WHERE f.path >= @from AND f.path < @to)
                    """,
                    ("@from", key + "/"), ("@to", key + "0")) == 1;
                return visible ? new RecentObject(SearchKind.Folder, 0, key, key[(key.LastIndexOf('/') + 1)..], "", null) : null;
            default:
                return null;
        }
    }
}
