using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.SmartPlaylists;
using PocketMusic.Core.Recommendations.Editions;

namespace PocketMusic.Core.Library.Ui;

/// <summary>
/// Provides counts, ordered pages and navigation indices for one library list.
/// </summary>
public interface ILibraryListSource<T>
{
    /// <summary>
    /// Returns the number of matching objects.
    /// </summary>
    Task<int> CountAsync();
    /// <summary>
    /// Returns a page starting at the zero-based offset.
    /// </summary>
    Task<IReadOnlyList<T>> GetPageAsync(int offset);
    /// <summary>
    /// Finds an object in display order, returning -1 when absent.
    /// </summary>
    Task<int> IndexOfAsync(long id);
    /// <summary>
    /// Returns the first display index of each available alphabet bucket.
    /// </summary>
    Task<IReadOnlyDictionary<string, int>> BucketsAsync();
    /// <summary>
    /// Counts matching objects and sums their duration.
    /// </summary>
    Task<ListTotals> TotalsAsync();
}

/// <summary>
/// Reads indexed pages and retains the eight most recently used offsets.
/// </summary>
public sealed class LibraryListSource(LibraryDatabase database, ListSpec spec, TimeProvider? clock = null, SmartPlaylistService? smartLists = null) : ILibraryListSource<ListRow>
{
    /// <summary>
    /// Maximum number of rows fetched by one page query.
    /// </summary>
    public const int PageSize = 200;
    private readonly ListQuery query = new(spec);
    private readonly bool plainNames = spec.Section == Section.Tracks && spec.State.Sort == ListSort.Name
        && spec.State.Active.Count == 0 && string.IsNullOrWhiteSpace(spec.Query) && !spec.Favorites
        && spec.Limit == null && spec.Artist == null && spec.Album == null && spec.Playlist == null && spec.Track == null && spec.Folder == null
        && spec.Genre == null;
    private const string VisibleNames = " FROM track t INDEXED BY ix_track_visible_name LEFT JOIN release r ON r.id=t.release_id " +
        "WHERE t.state='active' AND t.hidden_at IS NULL AND r.hidden_at IS NULL";

    private Task<R> ReadAsync<R>(Func<SqliteConnection, ListQuery, R> read) => database.ReadAsync(c =>
    {
        if (spec.Section == Section.Folders || spec.Folder != null) FolderTree.Register(c);
        if (spec.Section == Section.Tracks && spec.Playlist is long id &&
            SmartRuleCompiler.Load(c, id, clock ?? TimeProvider.System) is { } smart)
            return read(c, new ListQuery(spec, smart));
        // The history finds a mix by the number its card has now.
        if (spec.Section == Section.History && !string.IsNullOrWhiteSpace(spec.Query))
            return read(c, new ListQuery(spec, mixes: EditionStore.ReadNumbers(c, (clock ?? TimeProvider.System).GetLocalNow().DateTime)));
        return read(c, query);
    });
    private readonly Dictionary<int, Task<IReadOnlyList<ListRow>>> pages = [];
    private readonly LinkedList<int> recent = [];
    private string Fields => "id,title,subtitle,kind,duration,status,release_id,album,album_artist,disc,number,cover,tracks,albums,path,date,stamp,release_type,"
        + (spec.Section == Section.Tracks ? "entry_id," : "NULL,")
        + (spec.Section is Section.Artists or Section.History ? "artist_mbid" : "NULL");

    private static ListRow Read(SqliteDataReader r) => new(r.GetInt64(0), r.GetString(1), r.GetString(2),
        Enum.Parse<Section>(r.GetString(3)), r.GetInt64(4), r.GetString(5), r.GetInt64OrNull(6),
        r.GetStringOrNull(7) ?? "", r.GetStringOrNull(8) ?? "", r.GetInt32OrNull(9) ?? 1, r.GetInt32OrNull(10) ?? 0,
        r.GetStringOrNull(11), r.GetInt32(12), r.GetInt32(13), r.GetStringOrNull(14), r.GetStringOrNull(15),
        r.GetInt64OrNull(16) ?? 0, r.GetStringOrNull(17), r.GetInt64OrNull(18), r.GetStringOrNull(19));

    /// <inheritdoc />
    public Task<int> CountAsync() => ReadAsync((c, sql) => sql.DirectSelection?.Count(c) ?? c.Scalar<int>("SELECT count(*)" + sql.From, sql.Parameters));
    /// <inheritdoc />
    public Task<ListTotals> TotalsAsync() => ReadAsync((c, sql) => sql.DirectSelection?.Totals(c) ?? c.Query(
        "SELECT count(*),coalesce(sum(duration),0)" + sql.From, r => new ListTotals(r.GetInt32(0), r.GetInt64(1)), sql.Parameters)[0]);

    /// <inheritdoc />
    public Task<IReadOnlyList<ListRow>> GetPageAsync(int offset)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        lock (pages)
        {
            recent.Remove(offset);
            recent.AddFirst(offset);
            if (pages.TryGetValue(offset, out var cached) && !cached.IsFaulted) return cached;
            if (recent.Count > 8)
            {
                pages.Remove(recent.Last!.Value);
                recent.RemoveLast();
            }
            return pages[offset] = ReadAsync<IReadOnlyList<ListRow>>((c, sql) =>
            {
                (string, object?)[] args = [.. sql.Parameters, ("@offset", offset)];
                if (!plainNames)
                {
                    var rows = c.Query("SELECT " + Fields + sql.From + sql.Order + " LIMIT 200 OFFSET @offset", Read, args);
                    for (int i = 0; i < rows.Count; i++)
                    {
                        if (rows[i] is { Kind: Section.Playlists, Status: "smart" } row)
                            rows[i] = row with { Tracks = SmartPlaylistService.Count(c, row.Id, clock ?? TimeProvider.System, smartLists) };
                    }
                    // A mix that was played, and its playlist, are called by the number the mix has now.
                    if (spec.Section == Section.History || spec.Section == Section.Playlists && spec.Playlist != null)
                    {
                        var mixes = EditionStore.MixPlaylistNames(c, [.. rows.Where(r => r.Kind == Section.Playlists && r.Id > 0).Select(r => r.Id)],
                            (clock ?? TimeProvider.System).GetLocalNow().DateTime);
                        for (int i = 0; i < rows.Count && mixes.Count > 0; i++)
                        {
                            if (rows[i].Kind == Section.Playlists && mixes.TryGetValue(rows[i].Id, out var name))
                                rows[i] = rows[i] with { Title = name };
                        }
                    }
                    return rows;
                }
                var direction = spec.State.Descending ? " DESC" : "";
                var ids = c.Query("SELECT t.id" + VisibleNames + $" ORDER BY t.sort_key{direction},t.id LIMIT 200 OFFSET @offset",
                    r => r.GetInt64(0), args);
                if (ids.Count == 0) return [];
                var (list, parameters) = Sql.InList(ids);
                return c.Query("SELECT " + Fields + sql.From + " WHERE id IN " + list + sql.Order, Read, parameters);
            });
        }
    }

    /// <inheritdoc />
    public Task<int> IndexOfAsync(long id) => IndexOfAsync(id, "id");

    /// <summary>
    /// Finds a particular occurrence in a playlist, including an unmatched import.
    /// </summary>
    public Task<int> IndexOfEntryAsync(long entryId) => IndexOfAsync(entryId, "entry_id");

    private Task<int> IndexOfAsync(long id, string column) => ReadAsync((c, sql) => c.Scalar<int?>(
        $"SELECT idx FROM (SELECT {column},row_number() OVER ({sql.Order})-1 idx {sql.From}) WHERE {column}=@id",
        [.. sql.Parameters, ("@id", id)]) ?? -1);

    /// <inheritdoc />
    public Task<IReadOnlyDictionary<string, int>> BucketsAsync() => ReadAsync<IReadOnlyDictionary<string, int>>((c, sql) =>
    {
        // The sort key starts with the script class. Its next character determines the actual position,
        // even when punctuation precedes a letter. Several runs can share the catch-all bucket: it leads to the digits and signs (class 2),
        // which no letter leads to, and to another run only without them.
        var from = plainNames ? " FROM (SELECT t.sort_key,t.id" + VisibleNames + ")" : sql.From;
        var starts = c.Query($"""
            SELECT script,initial,min(idx) FROM (
                SELECT substr(sort_key,1,1) script,substr(sort_key,2,1) initial,row_number() OVER ({sql.Order})-1 idx {from}
            ) GROUP BY script,initial ORDER BY min(idx)
            """,
            r => (Script: r.GetStringOrNull(0), Letter: r.GetStringOrNull(1)?.ToUpperInvariant(), Index: r.GetInt32(2)), sql.Parameters);
        var signs = starts.FindIndex(group => group.Script == "2");
        var buckets = new Dictionary<string, int>();
        for (var i = 0; i < starts.Count; i++)
        {
            if (starts[i].Letter is [>= 'А' and <= 'Я' or >= 'A' and <= 'Z'] letter)
                buckets.TryAdd(letter, starts[i].Index);
            else if (signs < 0 || i == signs)
                buckets.TryAdd("#", starts[i].Index);
        }
        return buckets;
    });

    /// <summary>
    /// Reads IDs in display order, optionally restricting them to playable tracks.
    /// </summary>
    public Task<List<long>> IdsAsync(bool playable = false) => ReadAsync((c, sql) => sql.DirectSelection?.Tracks(c) ?? c.Query(
        "SELECT id" + sql.From + (playable ? " WHERE status='visible'" : "") + sql.Order, r => r.GetInt64(0), sql.Parameters));

    /// <summary>
    /// Reads playlist entries in display order. Unmatched imports have a negative track ID.
    /// </summary>
    public Task<List<(long Track, long Entry)>> EntriesAsync(bool playableOnly = true) => ReadAsync((c, sql) => c.Query(
        "SELECT id,entry_id" + sql.From + (playableOnly ? " WHERE status='visible'" : "") + sql.Order,
        r => (r.GetInt64(0), r.GetInt64(1)), sql.Parameters));
}

/// <summary>
/// Creates list sources and queries the metadata used by library screens.
/// </summary>
public sealed class LibraryCatalogue(LibraryDatabase database, TimeProvider? time = null, SmartPlaylistService? smartLists = null)
{
    internal SmartPlaylistService? SmartLists { get; } = smartLists;

    /// <summary>
    /// Checks whether an artist is an individual catalog entry and can have a discography.
    /// </summary>
    public Task<bool> IsNormalArtistAsync(long id) => database.ReadAsync(c => c.Scalar<string>(
        "SELECT kind FROM artist WHERE id=@id AND NOT EXISTS(SELECT 1 FROM credit_part WHERE credit_id=@id)", ("@id", id)) == "normal");

    /// <summary>
    /// Creates an independent page cache for the given list specification.
    /// </summary>
    public LibraryListSource List(ListSpec spec) => new(database, spec, time, SmartLists);

    /// <summary>
    /// Expands the albums in display order. Unnumbered tracks follow the numbered tracks on their disc in ID order.
    /// </summary>
    public Task<List<long>> TrackIdsForAlbumsAsync(IReadOnlyList<long> albumIds, bool playableOnly) =>
        albumIds.Count == 0 ? Task.FromResult(new List<long>()) : database.ReadAsync(c => c.Query($"""
            SELECT t.id FROM json_each(@albums) a JOIN v_track_visible t ON t.release_id=a.value
            {(playableOnly ? "JOIN v_track_playable_file f ON f.track_id=t.id" : "")}
            ORDER BY a.key,coalesce(t.disc_no,1),CASE WHEN t.track_no>0 THEN t.track_no END NULLS LAST,t.id
            """, r => r.GetInt64(0), ("@albums", Sql.IdArray(albumIds.Distinct()))));

    /// <summary>
    /// Returns credited artists in credit order for a track.
    /// </summary>
    public Task<List<(long Id, string Name)>> ArtistsAsync(long track) => database.ReadAsync(c => c.Query("""
        SELECT a.id,a.name FROM recording_artist ra JOIN artist a ON a.id=ra.artist_id
        JOIN track t ON t.recording_id=ra.recording_id WHERE t.id=@id GROUP BY a.id ORDER BY min(ra.position),a.id
        """, r => (r.GetInt64(0), r.GetString(1)), ("@id", track)));

    /// <summary>
    /// Returns distinct formats present in the visible library.
    /// </summary>
    public Task<List<string>> FormatsAsync() => database.ReadAsync(c => c.Query("""
        SELECT DISTINCT lower(f.codec) FROM file f JOIN v_track_playable_file pf ON pf.file_id=f.id
        JOIN v_track_visible t ON t.id=pf.track_id ORDER BY 1
        """, r => r.GetString(0)));

    /// <summary>
    /// Checks whether the track recording has stored lyrics.
    /// </summary>
    public Task<bool> HasLyricsAsync(long track) => database.ReadAsync(c => c.Scalar<int>(
        "SELECT EXISTS(SELECT 1 FROM track t JOIN lyrics l ON l.recording_id=t.recording_id WHERE t.id=@id AND l.outcome IN ('synced','plain'))", ("@id", track)) != 0);

    /// <summary>
    /// Returns up to five favorites or frequently played tracks, falling back to the latest release.
    /// </summary>
    public Task<List<long>> ArtistPicksAsync(long artist) => database.ReadAsync(c =>
    {
        const string tracks = """
             FROM v_track_visible t JOIN recording_artist ra ON ra.recording_id=t.recording_id
             JOIN v_track_playable_file pf ON pf.track_id=t.id LEFT JOIN release r ON r.id=t.release_id
             LEFT JOIN feedback fb ON fb.target_type='recording' AND fb.kind='like' AND fb.target_id=t.recording_id
             LEFT JOIN listen_stats ls ON ls.track_id=t.id WHERE (ra.artist_id=@id OR ra.credit_id=@id)
            """;
        var picks = c.Query("SELECT DISTINCT t.id" + tracks + " AND (fb.id IS NOT NULL OR ls.play_count>0) ORDER BY fb.created_at_utc DESC, ls.play_count DESC, t.id LIMIT 5",
            r => r.GetInt64(0), ("@id", artist));
        if (picks.Count != 0) return picks;
        return c.Query("SELECT DISTINCT t.id" + tracks + " AND r.id=(SELECT r.id" + tracks +
            " ORDER BY r.date DESC,r.created_at DESC,r.id DESC LIMIT 1) ORDER BY t.disc_no,t.track_no,t.id LIMIT 5",
            r => r.GetInt64(0), ("@id", artist));
    });

    /// <summary>
    /// Counts visible releases by type for an artist.
    /// </summary>
    public Task<List<(string Type, int Count)>> TypesAsync(long artist) => database.ReadAsync(c =>
    {
        var query = new ListQuery(new(Section.Albums, new(ListSort.Year), Artist: artist));
        return c.Query("SELECT release_type,count(*)" + query.From + " GROUP BY release_type ORDER BY release_type",
            r => (r.GetString(0), r.GetInt32(1)), query.Parameters);
    });

    internal static List<string> PlaylistCovers(SqliteConnection c, long id) => c.Query("""
        SELECT a.sha256 FROM playlist_item pi JOIN v_track_visible t ON t.id=pi.track_id JOIN release r ON r.id=t.release_id
        JOIN artwork a ON a.id=r.artwork_id WHERE pi.playlist_id=@id GROUP BY a.id ORDER BY min(pi.pos) LIMIT 4
        """, r => r.GetString(0), ("@id", id));

    /// <summary>
    /// Returns up to four distinct artwork hashes in playlist or release order.
    /// </summary>
    public Task<List<string>> CoversAsync(long id, Section section) => database.ReadAsync(c =>
        section == Section.Playlists ? PlaylistCovers(c, id) : c.Query("""
            SELECT a.sha256 FROM release r JOIN artwork a ON a.id=r.artwork_id
            WHERE (r.album_artist_id=@id OR r.album_artist_id IN (SELECT credit_id FROM credit_part WHERE artist_id=@id))
            AND EXISTS(SELECT 1 FROM v_track_visible t WHERE t.release_id=r.id) GROUP BY a.id ORDER BY max(r.date) DESC LIMIT 4
            """, r => r.GetString(0), ("@id", id)));

    public Task<(long Artist, string? ArtistMbid, string? GroupMbid, string? ReleaseMbid)> AlbumIdentityAsync(long id) =>
        database.ReadAsync(c => c.Query("""
            SELECT a.id,a.mbid,g.mbid,r.mbid FROM release r JOIN artist a ON a.id=r.album_artist_id
            LEFT JOIN release_group g ON g.id=r.release_group_id WHERE r.id=@id
            """, r => (r.GetInt64(0), r.GetStringOrNull(1), r.GetStringOrNull(2), r.GetStringOrNull(3)), ("@id", id)).FirstOrDefault());

    /// <summary>
    /// Reads disc count, common format and record label for an edition.
    /// </summary>
    public Task<(int Discs, string Format, string? Label, bool Partial)> AlbumFactsAsync(long id) => database.ReadAsync(c =>
    {
        var formats = c.Query("""
            SELECT DISTINCT f.codec,f.bitrate FROM v_track_visible t JOIN v_track_playable_file pf ON t.id=pf.track_id
            JOIN file f ON f.id=pf.file_id WHERE t.release_id=@id
            """, r => Presentation.FormatLabel.Of(r.GetString(0), r.GetInt32OrNull(1)), ("@id", id)).Distinct().ToList();
        // Hiding the tracks of one disc does not take the headings of the discs away.
        return (c.Scalar<int>("SELECT count(distinct coalesce(disc_no,1)) FROM track WHERE release_id=@id AND state='active'", ("@id", id)),
            formats.Count == 1 ? formats[0] : "", c.Scalar<string>("SELECT label FROM release WHERE id=@id", ("@id", id)),
            // One track, or a number without its track. Numbers from 101 carry the disc in them and say nothing about gaps.
            c.Scalar<int>("""
                SELECT (SELECT count(*) FROM track WHERE release_id=@id AND state='active')=1 OR EXISTS (
                    SELECT 1 FROM track WHERE release_id=@id AND state='active' AND track_no>0 GROUP BY coalesce(disc_no,1)
                    HAVING max(track_no)>count(DISTINCT track_no) AND max(track_no)<100)
                """, ("@id", id)) == 1);
    });

    /// <summary>
    /// Resolves one common edition, or null if tracks are mixed or unknown.
    /// </summary>
    public Task<long?> CommonReleaseAsync(IReadOnlyList<long> tracks) => database.ReadAsync<long?>(c =>
    {
        long? result = null;
        foreach (var chunk in tracks.Distinct().Chunk(500))
        {
            var (list, parameters) = Sql.InList(chunk);
            var groups = c.Query("SELECT release_id,count(*) FROM track WHERE id IN " + list + " GROUP BY release_id",
                r => (Release: r.GetInt64OrNull(0), Count: r.GetInt32(1)), parameters);
            if (groups.Count != 1 || groups[0].Count != chunk.Length || groups[0].Release is not long id) return null;
            if (result != null && result != id) return null;
            result = id;
        }
        return result;
    });

    /// <summary>
    /// Whether the album itself is hidden, and not its tracks one by one.
    /// </summary>
    public Task<bool> IsAlbumHiddenAsync(long album) => database.ReadAsync(c =>
        c.Scalar<long>("SELECT count(*) FROM release WHERE id=@id AND hidden_at IS NOT NULL", ("@id", album)) > 0);

    /// <summary>
    /// Returns the artists of an album: the credited one, or each of those a joint credit names.
    /// </summary>
    public Task<List<(long Id, string Name)>> AlbumArtistsAsync(long album) => database.ReadAsync(c => c.Query("""
        SELECT a.id,a.name FROM release r LEFT JOIN credit_part p ON p.credit_id=r.album_artist_id
        JOIN artist a ON a.id=coalesce(p.artist_id,r.album_artist_id) WHERE r.id=@id ORDER BY p.position
        """, r => (r.GetInt64(0), r.GetString(1)), ("@id", album)));
}
