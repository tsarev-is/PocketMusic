using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Lyrics;
using PocketMusic.Core.Search.Text;

namespace PocketMusic.Core.Search.Index;

/// <summary>
/// Writes the search entries of tracks, artists, albums, playlists and folders from the library tables.
/// </summary>
/// <remarks>
/// Every method rebuilds the entry of an object from the current state of the source tables, so the same code serves the
/// incremental refresh (<see cref="Flush"/>, called by the library writer just before a transaction commits) and the rebuild.
/// Hidden and trashed tracks keep their entries: the readers filter them, so hiding needs no refresh. The lyrics of a track are
/// entries of <see cref="SearchSchema.LyricsTable"/>, one per line (<see cref="SearchSchema.LyricsRowBase"/>).
/// </remarks>
public static class SearchIndexWriter
{
    /// <summary>
    /// Key of the library folder in <c>search_meta</c>.
    /// </summary>
    public const string LibraryRootKey = "library_root";

    private const int Chunk = 400;

    /// <summary>
    /// Refreshes the entries of everything that changed in the current transaction.
    /// </summary>
    /// <param name="connection">
    /// The writing connection inside its transaction.
    /// </param>
    /// <returns>
    /// <see langword="false"/> when the index could not be updated and was marked stale; the caller's changes are not affected.
    /// </returns>
    public static bool Flush(SqliteConnection connection)
    {
        List<(string Kind, long Id, string Extra)> dirty;
        try
        {
            dirty = connection.Query(
                "SELECT kind, id, extra FROM search_dirty",
                r => (r.GetString(0), r.GetInt64(1), r.GetString(2)));
        }
        catch (SqliteException exception) when (exception.SqliteErrorCode == 1)
        {
            // The database is older than the search migration.
            return true;
        }

        if (dirty.Count == 0)
        {
            return true;
        }

        try
        {
            RefreshTracks(connection, dirty.Where(d => d.Kind == "track").Select(d => d.Id).ToList());
            RefreshReleases(connection, dirty.Where(d => d.Kind == "release").Select(d => d.Id).ToList());
            RefreshArtists(connection, dirty.Where(d => d.Kind == "artist").Select(d => d.Id).ToList());
            RefreshPlaylists(connection, dirty.Where(d => d.Kind == "playlist").Select(d => d.Id).ToList());
            RefreshFolders(connection, dirty.Where(d => d.Kind == "folder").Select(d => d.Extra));
            if (dirty.Any(d => d.Kind is "release" or "artist"))
            {
                if (connection.Execute("UPDATE search_meta SET value = hex(randomblob(8)) WHERE key = 'names_token'") == 0)
                {
                    connection.Execute("INSERT INTO search_meta(key, value) VALUES ('names_token', hex(randomblob(8)))");
                }
            }

            connection.Execute("DELETE FROM search_dirty");
            return true;
        }
        catch (SqliteException)
        {
            // A damaged FTS table must not roll back the library change. The maintainer rebuilds a stale index.
            connection.Execute("DELETE FROM search_dirty");
            SetMeta(connection, "build_state", "stale");
            return false;
        }
    }

    /// <summary>
    /// Gives every recent query its real normal form as key; queries that become equal keep the newest.
    /// </summary>
    /// <param name="connection">
    /// The writing connection.
    /// </param>
    public static void NormalizeHistory(SqliteConnection connection)
    {
        var rows = connection.Query("SELECT id, query, query_norm FROM search_history ORDER BY id", r => (Id: r.GetInt64(0), Query: r.GetString(1), Key: r.GetStringOrNull(2)));
        var wanted = new Dictionary<string, long>(StringComparer.Ordinal);
        var remove = new List<long>();
        foreach (var row in rows)
        {
            var key = TextNormalizer.Normalize(row.Query);
            if (key.Length == 0)
            {
                remove.Add(row.Id);
                continue;
            }

            if (wanted.TryGetValue(key, out var older))
            {
                remove.Add(older);
            }

            wanted[key] = row.Id;
        }

        foreach (var id in remove)
        {
            connection.Execute("DELETE FROM search_history WHERE id = @id", ("@id", id));
        }

        foreach (var (key, id) in wanted)
        {
            if (rows.First(r => r.Id == id).Key != key)
            {
                connection.Execute("UPDATE search_history SET query_norm = @key WHERE id = @id", ("@key", key), ("@id", id));
            }
        }
    }

    /// <summary>
    /// Empties every search table (before a rebuild).
    /// </summary>
    /// <param name="connection">
    /// The writing connection.
    /// </param>
    public static void ClearAll(SqliteConnection connection)
    {
        foreach (var (table, _, _) in SearchSchema.Tables)
        {
            connection.Execute($"DELETE FROM {table}");
        }

        connection.Execute("DELETE FROM search_folder");
        connection.Execute("DELETE FROM search_name");
        connection.Execute("DELETE FROM search_dirty");
    }

    /// <summary>
    /// Reads a value of <c>search_meta</c>.
    /// </summary>
    /// <param name="connection">
    /// A connection.
    /// </param>
    /// <param name="key">
    /// The key.
    /// </param>
    /// <returns>
    /// The value, or <see langword="null"/>.
    /// </returns>
    public static string? Meta(SqliteConnection connection, string key)
    {
        return connection.Query("SELECT value FROM search_meta WHERE key = @k", r => r.GetString(0), ("@k", key)).FirstOrDefault();
    }

    /// <summary>
    /// Writes a value of <c>search_meta</c>.
    /// </summary>
    /// <param name="connection">
    /// The writing connection.
    /// </param>
    /// <param name="key">
    /// The key.
    /// </param>
    /// <param name="value">
    /// The value.
    /// </param>
    public static void SetMeta(SqliteConnection connection, string key, string value)
    {
        connection.Execute(
            "INSERT INTO search_meta(key, value) VALUES (@k, @v) ON CONFLICT(key) DO UPDATE SET value = excluded.value",
            ("@k", key), ("@v", value));
    }

    /// <summary>
    /// Refreshes the entries of tracks.
    /// </summary>
    /// <param name="connection">
    /// The writing connection.
    /// </param>
    /// <param name="ids">
    /// Track IDs; a track that does not exist or is deleted loses its entries.
    /// </param>
    public static void RefreshTracks(SqliteConnection connection, IReadOnlyCollection<long> ids)
    {
        foreach (var part in ids.Chunk(Chunk))
        {
            using var fts = new Entry(connection, "track_fts", 8);
            using var lyricLines = new Entry(connection, SearchSchema.LyricsTable, 1);
            using var names = new NameEntry(connection);
            var (list, parameters) = Sql.InList(part);
            var found = new HashSet<long>();
            var rows = connection.Query(
                $"""
                SELECT t.id, coalesce(t.title_override, rec.title), r.title, aa.name,
                    (SELECT group_concat(name, char(10)) FROM (SELECT a.name FROM recording_artist ra JOIN artist a ON a.id = ra.artist_id
                        WHERE ra.recording_id = t.recording_id ORDER BY ra.position, a.id)),
                    {(JointCredits.Available(connection) ? "(SELECT group_concat(a.name, char(10)) FROM recording_artist ra JOIN artist a ON a.id = ra.credit_id WHERE ra.recording_id = t.recording_id AND ra.credit_lead = 1)" : "NULL")},
                    (SELECT group_concat(genre, char(10)) FROM track_genre WHERE track_id = t.id),
                    l.plain, l.synced_lrc
                FROM track t JOIN recording rec ON rec.id = t.recording_id
                LEFT JOIN release r ON r.id = t.release_id LEFT JOIN artist aa ON aa.id = r.album_artist_id
                LEFT JOIN lyrics l ON l.recording_id = t.recording_id
                WHERE t.state <> 'deleted' AND t.id IN {list}
                """,
                r => (Id: r.GetInt64(0), Title: r.GetStringOrNull(1), Album: r.GetStringOrNull(2), AlbumArtist: r.GetStringOrNull(3),
                    Artists: r.GetStringOrNull(4), Credits: r.GetStringOrNull(5), Genres: r.GetStringOrNull(6), Lyrics: new LyricsText(r.GetStringOrNull(7), r.GetStringOrNull(8))),
                parameters);
            foreach (var row in rows)
            {
                found.Add(row.Id);
                var title = TextNormalizer.Normalize(row.Title);
                var album = TextNormalizer.Normalize(row.Album);
                var artistNames = (row.Artists ?? row.AlbumArtist ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .Select(TextNormalizer.Normalize).Where(n => n.Length > 0).ToList();

                // The words of a joint credit as it is written, when an artist of it is known by another spelling.
                var known = artistNames.SelectMany(TextNormalizer.Words).ToHashSet(StringComparer.Ordinal);
                artistNames.AddRange(TextNormalizer.Words(TextNormalizer.Normalize(row.Credits)).Where(known.Add));
                var artist = string.Join(' ', artistNames);
                var tags = string.Join(' ', (row.Genres ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .Select(TextNormalizer.Normalize).Where(n => n.Length > 0));
                fts.Put(row.Id, title, artist, album, "", Join(TranslitKey.Compute(title), TranslitKey.Compute(artist), TranslitKey.Compute(album)),
                    Join(WordStems.StemText(title), WordStems.StemText(artist), WordStems.StemText(album)), tags, "");
                names.Put(SearchKind.Track, row.Id, title);

                // The lines of the lyrics: one entry per line, in their own table.
                lyricLines.RemoveRange(SearchSchema.LyricsRow(row.Id, 0), SearchSchema.LyricsRow(row.Id, SearchSchema.LyricsLinesPerTrack - 1));
                var lines = LyricsLines.SearchLines(row.Lyrics);
                for (var line = 0; line < lines.Count && line < SearchSchema.LyricsLinesPerTrack; line++)
                {
                    if (lines[line].Length > 0)
                    {
                        lyricLines.Insert(SearchSchema.LyricsRow(row.Id, line), SearchSchema.LyricsText(lines[line]));
                    }
                }
            }

            foreach (var id in part.Where(id => !found.Contains(id)))
            {
                fts.Remove(id);
                lyricLines.RemoveRange(SearchSchema.LyricsRow(id, 0), SearchSchema.LyricsRow(id, SearchSchema.LyricsLinesPerTrack - 1));
                names.Remove(SearchKind.Track, id);
            }
        }
    }

    /// <summary>
    /// Refreshes the entries of albums.
    /// </summary>
    /// <param name="connection">
    /// The writing connection.
    /// </param>
    /// <param name="ids">
    /// Release IDs; a release that does not exist loses its entries.
    /// </param>
    public static void RefreshReleases(SqliteConnection connection, IReadOnlyCollection<long> ids)
    {
        foreach (var part in ids.Chunk(Chunk))
        {
            using var fts = new Entry(connection, "album_fts", 4);
            using var names = new NameEntry(connection);
            var (list, parameters) = Sql.InList(part);
            var found = new HashSet<long>();
            var rows = connection.Query(
                $"SELECT r.id, r.title, aa.name FROM release r LEFT JOIN artist aa ON aa.id = r.album_artist_id WHERE r.id IN {list}",
                r => (Id: r.GetInt64(0), Title: r.GetStringOrNull(1), Artist: r.GetStringOrNull(2)),
                parameters);
            foreach (var row in rows)
            {
                found.Add(row.Id);
                var title = TextNormalizer.Normalize(row.Title);
                var artist = TextNormalizer.Normalize(row.Artist);
                fts.Put(row.Id, title, artist, Join(TranslitKey.Compute(title), TranslitKey.Compute(artist)),
                    Join(WordStems.StemText(title), WordStems.StemText(artist)));
                names.Put(SearchKind.Album, row.Id, title);
            }

            foreach (var id in part.Where(id => !found.Contains(id)))
            {
                fts.Remove(id);
                names.Remove(SearchKind.Album, id);
            }
        }
    }

    /// <summary>
    /// Refreshes the entries of artists.
    /// </summary>
    /// <param name="connection">
    /// The writing connection.
    /// </param>
    /// <param name="ids">
    /// Artist IDs; an artist that does not exist loses its entries.
    /// </param>
    public static void RefreshArtists(SqliteConnection connection, IReadOnlyCollection<long> ids)
    {
        foreach (var part in ids.Chunk(Chunk))
        {
            using var fts = new Entry(connection, "artist_fts", 4);
            using var names = new NameEntry(connection);
            var (list, parameters) = Sql.InList(part);
            var found = new HashSet<long>();
            var aliases = ArtistMerge.Available(connection)
                ? "(SELECT group_concat(name, char(10)) FROM artist_search_alias WHERE artist_id=a.id)" : "NULL";
            var rows = connection.Query($"SELECT id, name, {aliases} FROM artist a WHERE id IN {list}",
                r => (Id: r.GetInt64(0), Name: r.GetStringOrNull(1), Aliases: r.GetStringOrNull(2)), parameters);
            foreach (var row in rows)
            {
                found.Add(row.Id);
                var name = TextNormalizer.Normalize(row.Name);
                var normalized = (row.Aliases ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .Select(TextNormalizer.Normalize).Where(alias => alias != name).Distinct();
                fts.Put(row.Id, name, string.Join('\n', normalized), TranslitKey.Compute(name), WordStems.StemText(name));
                names.Put(SearchKind.Artist, row.Id, name);
            }

            foreach (var id in part.Where(id => !found.Contains(id)))
            {
                fts.Remove(id);
                names.Remove(SearchKind.Artist, id);
            }
        }
    }

    /// <summary>
    /// Refreshes the entries of playlists of the owner (generated playlists are not searched).
    /// </summary>
    /// <param name="connection">
    /// The writing connection.
    /// </param>
    /// <param name="ids">
    /// Playlist IDs; a playlist that does not exist loses its entries.
    /// </param>
    public static void RefreshPlaylists(SqliteConnection connection, IReadOnlyCollection<long> ids)
    {
        foreach (var part in ids.Chunk(Chunk))
        {
            using var fts = new Entry(connection, "playlist_fts", 3);
            using var names = new NameEntry(connection);
            var (list, parameters) = Sql.InList(part);
            var found = new HashSet<long>();
            var rows = connection.Query(
                $"SELECT id, name FROM playlist WHERE kind IN ('manual','imported','smart') AND id IN {list}",
                r => (Id: r.GetInt64(0), Name: r.GetStringOrNull(1)),
                parameters);
            foreach (var row in rows)
            {
                found.Add(row.Id);
                var name = TextNormalizer.Normalize(row.Name);
                fts.Put(row.Id, name, TranslitKey.Compute(name), WordStems.StemText(name));
                names.Put(SearchKind.Playlist, row.Id, name);
            }

            foreach (var id in part.Where(id => !found.Contains(id)))
            {
                fts.Remove(id);
                names.Remove(SearchKind.Playlist, id);
            }
        }
    }

    /// <summary>
    /// Refreshes the entries of the folders above the given file paths.
    /// </summary>
    /// <param name="connection">
    /// The writing connection.
    /// </param>
    /// <param name="paths">
    /// Paths of files that were added, moved or removed.
    /// </param>
    public static void RefreshFolders(SqliteConnection connection, IEnumerable<string> paths)
    {
        var root = Meta(connection, LibraryRootKey)?.TrimEnd('/');
        if (string.IsNullOrEmpty(root))
        {
            return;
        }

        var folders = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            if (!path.StartsWith(root + "/", StringComparison.Ordinal))
            {
                continue;
            }

            var directory = path[..path.LastIndexOf('/')];
            while (directory.Length > root.Length)
            {
                folders.Add(directory);
                directory = directory[..directory.LastIndexOf('/')];
            }
        }

        if (folders.Count == 0)
        {
            return;
        }

        using var fts = new Entry(connection, "folder_fts", 3);
        using var names = new NameEntry(connection);
        foreach (var folder in folders)
        {
            var exists = connection.Scalar<long>(
                "SELECT EXISTS(SELECT 1 FROM file WHERE path >= @from AND path < @to)",
                ("@from", folder + "/"), ("@to", folder + "0")) == 1;
            var id = connection.Query("SELECT id FROM search_folder WHERE path = @p", r => r.GetInt64(0), ("@p", folder)).FirstOrDefault();
            if (!exists)
            {
                if (id != 0)
                {
                    fts.Remove(id);
                    names.Remove(SearchKind.Folder, id);
                    connection.Execute("DELETE FROM search_folder WHERE id = @id", ("@id", id));
                }

                continue;
            }

            if (id == 0)
            {
                id = connection.Insert("INSERT INTO search_folder(path) VALUES (@p)", ("@p", folder));
            }

            var name = TextNormalizer.Normalize(folder[(folder.LastIndexOf('/') + 1)..]);
            fts.Put(id, name, TranslitKey.Compute(name), WordStems.StemText(name));
            names.Put(SearchKind.Folder, id, name);
        }
    }

    private static string Join(params string[] parts) => string.Join(' ', parts.Where(p => p.Length > 0));

    /// <summary>
    /// Prepared delete and insert of one FTS5 table keyed by rowid.
    /// </summary>
    private sealed class Entry : IDisposable
    {
        private readonly SqliteCommand _delete;
        private readonly SqliteCommand _insert;
        private readonly int _columns;
        private readonly string _table;
        private SqliteCommand? _findRange;

        public Entry(SqliteConnection connection, string table, int columns)
        {
            _columns = columns;
            _table = table;
            _delete = connection.CreateCommand();
            _delete.CommandText = $"DELETE FROM {table} WHERE rowid = @id";
            _delete.Parameters.Add("@id", SqliteType.Integer);
            _insert = connection.CreateCommand();
            _insert.CommandText = $"INSERT INTO {table} (rowid, {SearchSchema.Tables.First(t => t.Table == table).Columns}) VALUES (@id, {string.Join(", ", Enumerable.Range(0, columns).Select(i => "@c" + i))})";
            _insert.Parameters.Add("@id", SqliteType.Integer);
            for (var i = 0; i < columns; i++)
            {
                _insert.Parameters.Add("@c" + i, SqliteType.Text);
            }
        }

        public void Put(long id, params string[] values)
        {
            Remove(id);
            Insert(id, values);
        }

        // The entries of a range of rowids go one by one, found in the content table of the index. A DELETE with a rowid range
        // on the FTS5 table itself scans the index, and on a damaged index that scan hides the damage from the writes that
        // follow instead of failing, so the index would not be marked for a rebuild.
        public void RemoveRange(long from, long to)
        {
            _findRange ??= CreateRangeFind();
            _findRange.Parameters["@from"].Value = from;
            _findRange.Parameters["@to"].Value = to;
            var ids = new List<long>();
            using (var reader = _findRange.ExecuteReader())
            {
                while (reader.Read())
                {
                    ids.Add(reader.GetInt64(0));
                }
            }

            foreach (var id in ids)
            {
                Remove(id);
            }
        }

        public void Insert(long id, params string[] values)
        {
            _insert.Parameters["@id"].Value = id;
            for (var i = 0; i < _columns; i++)
            {
                _insert.Parameters["@c" + i].Value = values[i];
            }

            _insert.ExecuteNonQuery();
        }

        public void Remove(long id)
        {
            _delete.Parameters["@id"].Value = id;
            _delete.ExecuteNonQuery();
        }

        public void Dispose()
        {
            _delete.Dispose();
            _findRange?.Dispose();
            _insert.Dispose();
        }

        private SqliteCommand CreateRangeFind()
        {
            var command = _delete.Connection!.CreateCommand();
            command.CommandText = $"SELECT id FROM {_table}_content WHERE id BETWEEN @from AND @to";
            command.Parameters.Add("@from", SqliteType.Integer);
            command.Parameters.Add("@to", SqliteType.Integer);
            return command;
        }
    }

    /// <summary>
    /// Prepared writes of <c>name_tri</c>, whose rowid is <c>id * 8 + kind</c>.
    /// </summary>
    private sealed class NameEntry : IDisposable
    {
        private readonly SqliteCommand _delete;
        private readonly SqliteCommand _insert;

        public NameEntry(SqliteConnection connection)
        {
            _delete = connection.CreateCommand();
            _delete.CommandText = "DELETE FROM name_tri WHERE rowid = @id; DELETE FROM search_name WHERE key = @id";
            _delete.Parameters.Add("@id", SqliteType.Integer);
            _insert = connection.CreateCommand();
            _insert.CommandText = "INSERT INTO name_tri(rowid, kind, ref_id, name) VALUES (@id, @kind, @ref, @name); INSERT INTO search_name(key, name) VALUES (@id, @name)";
            _insert.Parameters.Add("@id", SqliteType.Integer);
            _insert.Parameters.Add("@kind", SqliteType.Integer);
            _insert.Parameters.Add("@ref", SqliteType.Integer);
            _insert.Parameters.Add("@name", SqliteType.Text);
        }

        public void Put(SearchKind kind, long id, string name)
        {
            Remove(kind, id);
            if (name.Length == 0)
            {
                return;
            }

            _insert.Parameters["@id"].Value = RowId(kind, id);
            _insert.Parameters["@kind"].Value = (int)kind;
            _insert.Parameters["@ref"].Value = id;
            _insert.Parameters["@name"].Value = name;
            _insert.ExecuteNonQuery();
        }

        public void Remove(SearchKind kind, long id)
        {
            _delete.Parameters["@id"].Value = RowId(kind, id);
            _delete.ExecuteNonQuery();
        }

        public void Dispose()
        {
            _delete.Dispose();
            _insert.Dispose();
        }

        private static long RowId(SearchKind kind, long id) => id * 8 + (int)kind;
    }
}
