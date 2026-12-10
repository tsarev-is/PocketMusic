using System.Text.Json;
using Microsoft.Data.Sqlite;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Search.Text;

namespace PocketMusic.Core.Acquisition;

/// <summary>
/// A recording the owner wants and does not have («Желаемое»).
/// </summary>
/// <param name="Id">
/// The row ID.
/// </param>
/// <param name="Source">
/// The source of the copy that was found (<c>YouTubeMusic</c>).
/// </param>
/// <param name="SourceId">
/// The ID of the copy in its source.
/// </param>
/// <param name="Url">
/// The address of the copy.
/// </param>
/// <param name="Title">
/// The title.
/// </param>
/// <param name="Artist">
/// The artist.
/// </param>
/// <param name="Album">
/// The album.
/// </param>
/// <param name="DurationMs">
/// The duration, when known.
/// </param>
/// <param name="CreatedAt">
/// When it was added.
/// </param>
public sealed record WishlistItem(long Id, string Source, string SourceId, string? Url, string Title, string? Artist, string? Album, long? DurationMs,
    DateTimeOffset CreatedAt)
{
    /// <summary>
    /// The selected edition for an album wish.
    /// </summary>
    public DiscographyEdition? Edition { get; init; }
    /// <summary>
    /// The surface from which the item was added.
    /// </summary>
    public string Origin { get; init; } = "search";
    internal string ImportBatches { get; init; } = "{}";
    // An open-only restore retains the labels without the corresponding private import records.
    internal string ArchivedBatches { get; init; } = "[]";
    /// <summary>
    /// The distinct import sources displayed alongside the item.
    /// </summary>
    public string ImportLabels { get; init; } = "";

    /// <summary>
    /// The last time the listener asked for copies.
    /// </summary>
    public DateTimeOffset? LastSearchedAt { get; init; }
    /// <summary>
    /// The outcome of the last copy search.
    /// </summary>
    public WishlistSearchState SearchState { get; init; }
    /// <summary>
    /// How many matching copies the last search found.
    /// </summary>
    public int CopyCount { get; init; }

    /// <summary>
    /// Creates a wishlist entry for the selected edition of an album.
    /// </summary>
    public static WishlistItem ForEdition(DiscographyEdition edition) => new(0, "Edition", edition.Id, null,
        edition.Title, edition.Artist, null, null, default) { Edition = edition with { CoverUrl = null }, Origin = "discography" };
}

public enum WishlistSearchState { New, Found, NoSource, NeedsChoice, Unavailable }

/// <summary>
/// The wishlist in the library database (<c>external_item</c>, part of the open backup).
/// </summary>
/// <param name="writer">
/// The writer of the library.
/// </param>
/// <param name="time">
/// The clock.
/// </param>
public sealed class WishlistStore(LibraryDbWriter writer, TimeProvider time)
{
    private const string Columns = """
        id, source, source_id, url, title, artist, album, duration_ms, created_at, edition_json,
        origin, last_searched_at, search_state, copy_count, import_batches,
        (SELECT group_concat(value, ' · ') FROM (SELECT DISTINCT value FROM json_each(import_batches))),
        (SELECT json_group_array(key) FROM json_each(import_batches)
         WHERE key NOT IN (SELECT batch_key FROM history_import))
        """;

    /// <summary>
    /// Raised when the list changed.
    /// </summary>
    public event Action? Changed;

    /// <summary>
    /// Adds a recording; a copy that is already in the list is not added twice.
    /// </summary>
    /// <param name="item">
    /// The recording: its <see cref="WishlistItem.Id"/> and <see cref="WishlistItem.CreatedAt"/> are ignored.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when it was added, <see langword="false"/> when it was already there.
    /// </returns>
    public async Task<bool> AddAsync(WishlistItem item)
    {
        return await InsertAsync(item with { CreatedAt = time.GetUtcNow() }, restoring: false).ConfigureAwait(false);
    }

    public Task<bool> RestoreAsync(WishlistItem item) => InsertAsync(item, restoring: true);

    private async Task<bool> InsertAsync(WishlistItem item, bool restoring)
    {
        await writer.Ready.ConfigureAwait(false);
        var added = await writer.ExecuteAsync(c =>
        {
            if (restoring && item.ImportBatches != "{}")
            {
                var batches = c.Scalar<string>("""
                    SELECT json_group_object(key, value) FROM json_each(@batches)
                    WHERE key IN (SELECT batch_key FROM history_import) OR key IN (SELECT value FROM json_each(@archived))
                    """, ("@batches", item.ImportBatches), ("@archived", item.ArchivedBatches))!;
                if (batches == "{}" && item.Origin == "import")
                    return false;
                item = item with { ImportBatches = batches };
            }
            if (item.Edition is null)
            {
                // A recording first saved by an import can subsequently be kept by hand.
                var id = FindRecording(c, item);
                if (restoring && item.Origin == "import" && id is not null)
                {
                    return c.Execute("""
                        UPDATE external_item SET import_batches=json_patch(import_batches,@batches) WHERE id=@id
                        """, ("@batches", item.ImportBatches), ("@id", id)) > 0;
                }
                if (id is not null && c.Execute("""
                    UPDATE external_item SET origin=@origin, source=@source, source_id=@sid, url=@url,
                        artist=@artist, title=@title, album=@album, duration_ms=@duration, recording_key=@key,
                        import_batches=json_patch(import_batches,@batches), created_at=@now,
                        last_searched_at=NULL, search_state=NULL, copy_count=0
                    WHERE id=@id AND origin='import'
                    """, ("@id", id), ("@batches", item.ImportBatches), ("@origin", item.Origin), ("@source", item.Source), ("@sid", item.SourceId),
                    ("@url", item.Url), ("@artist", item.Artist), ("@title", item.Title), ("@album", item.Album),
                    ("@duration", item.DurationMs), ("@key", RecordingKey(item.Artist, item.Title)),
                    ("@now", item.CreatedAt.ToUnixTimeMilliseconds())) > 0)
                    return true;
            }
            return Insert(c, item);
        }).ConfigureAwait(false);
        if (added)
            NotifyChanged();
        return added;
    }

    internal void NotifyChanged() => Changed?.Invoke();

    private static bool Insert(SqliteConnection c, WishlistItem item) => c.Execute(
            """
            INSERT INTO external_item
                (source,source_id,url,title,artist,album,duration_ms,created_at,kind,edition_json,origin,last_searched_at,search_state,copy_count,import_batches,recording_key)
            VALUES (@source,@sid,@url,@title,@artist,@album,@duration,@now,@kind,@edition,@origin,@last,@state,@count,@batches,@key)
            ON CONFLICT(source, source_id) DO NOTHING
            """,
            ("@source", item.Source), ("@sid", item.SourceId), ("@url", item.Url), ("@title", item.Title), ("@artist", item.Artist),
            ("@album", item.Album), ("@duration", item.DurationMs), ("@now", item.CreatedAt.ToUnixTimeMilliseconds()),
            ("@kind", item.Edition is null ? "recording" : "release"),
            ("@edition", item.Edition is { } edition ? JsonSerializer.Serialize(edition, DiscographyJson.Default.DiscographyEdition) : null),
            ("@origin", item.Origin), ("@last", item.LastSearchedAt?.ToUnixTimeMilliseconds()),
            ("@state", item.SearchState.ToString()), ("@count", item.CopyCount), ("@batches", item.ImportBatches),
            ("@key", item.Edition is null ? RecordingKey(item.Artist, item.Title) : null)) > 0;

    private static string RecordingKey(string? artist, string title) =>
        TextNormalizer.Normalize(artist) + "|" + TextNormalizer.Normalize(title);

    private static long? FindRecording(SqliteConnection c, WishlistItem item)
    {
        var exact = c.Scalar<long?>("SELECT id FROM external_item WHERE source=@s AND source_id=@i AND kind='recording'",
            ("@s", item.Source), ("@i", item.SourceId));
        if (exact is not null)
            return exact;
        // Rows carried forward from version 19 acquire the same indexed key as new recordings.
        c.Execute("""
            UPDATE external_item SET recording_key=pm_norm(artist) || '|' || pm_norm(title)
            WHERE recording_key IS NULL AND kind='recording'
            """);
        return c.Scalar<long?>("""
            SELECT id FROM external_item WHERE recording_key=@key AND status='wishlist'
            ORDER BY id LIMIT 1
            """, ("@key", RecordingKey(item.Artist, item.Title)));
    }

    private static WishlistItem Recording(string artist, string title, string? album, long? duration, string? videoId,
        string origin, DateTimeOffset now) =>
        new(0, videoId is null ? "Wishlist" : "YouTubeMusic", videoId ?? RecordingKey(artist, title),
            videoId is null ? null : "https://music.youtube.com/watch?v=" + Uri.EscapeDataString(videoId),
            title, artist, album, duration, now) { Origin = origin };

    private static long GetOrAddRecording(SqliteConnection c, WishlistItem item)
    {
        if (FindRecording(c, item) is { } existing)
        {
            if (item.Url is not null)
                c.Execute("""
                    UPDATE external_item SET source=@s, source_id=@i, url=@url, last_searched_at=NULL, search_state=NULL, copy_count=0
                    WHERE id=@id AND origin IN ('import', 'playlist') AND source='Wishlist' AND url IS NULL
                    """, ("@s", item.Source), ("@i", item.SourceId), ("@url", item.Url), ("@id", existing));
            return existing;
        }
        if (!Insert(c, item))
            throw new InvalidOperationException("The wishlist recording could not be inserted.");
        return c.Scalar<long>("SELECT last_insert_rowid()");
    }

    internal static bool AddImported(SqliteConnection c, string batch, string label, string artist, string title,
        string? album, long? duration, string? videoId, long now)
    {
        var item = Recording(artist, title, album, duration, videoId, "import", DateTimeOffset.FromUnixTimeMilliseconds(now));
        var id = GetOrAddRecording(c, item);
        return c.Execute("""
            UPDATE external_item SET import_batches=json_set(import_batches, '$.' || json_quote(@batch), @label)
            WHERE id=@id AND json_extract(import_batches, '$.' || json_quote(@batch)) IS NULL
            """, ("@id", id), ("@batch", batch), ("@label", label)) > 0;
    }

    internal static void RemoveImport(SqliteConnection c, string batch)
    {
        c.Execute("""
            DELETE FROM external_item WHERE origin='import' AND json_extract(import_batches, '$.' || json_quote(@batch)) IS NOT NULL
            AND json_remove(import_batches, '$.' || json_quote(@batch))='{}'
            """, ("@batch", batch));
        c.Execute("""
            UPDATE external_item SET import_batches=json_remove(import_batches, '$.' || json_quote(@batch))
            WHERE json_extract(import_batches, '$.' || json_quote(@batch)) IS NOT NULL
            """, ("@batch", batch));
    }

    internal async Task<WishlistItem> PlaylistRecordingAsync(string artist, string title, string? videoId)
    {
        await writer.Ready.ConfigureAwait(false);
        var item = await writer.ExecuteAsync(c =>
        {
            var id = GetOrAddRecording(c, Recording(artist, title, null, null, videoId, "playlist", time.GetUtcNow()));
            return c.Query($"SELECT {Columns} FROM external_item WHERE id=@id", Read, ("@id", id)).Single();
        }).ConfigureAwait(false);
        NotifyChanged();
        return item;
    }

    internal async Task SaveSearchAsync(long id, WishlistSearchState state, int count, WishlistItem? expected = null)
    {
        await writer.ExecuteAsync(c => c.Execute("""
            UPDATE external_item SET last_searched_at=@time, search_state=@state, copy_count=@count
            WHERE id=@id AND (@source IS NULL OR (source=@source AND source_id=@sid))
            """, ("@source", expected?.Source), ("@sid", expected?.SourceId), ("@id", id), ("@time", time.GetUtcNow().ToUnixTimeMilliseconds()), ("@state", state.ToString()), ("@count", count))).ConfigureAwait(false);
        Changed?.Invoke();
    }

    /// <summary>
    /// Reads the list, the newest first.
    /// </summary>
    /// <param name="importId">
    /// Limits the list to wishes mentioned by this import.
    /// </param>
    /// <returns>
    /// The items.
    /// </returns>
    public async Task<IReadOnlyList<WishlistItem>> ListAsync(long? importId = null)
    {
        await writer.Ready.ConfigureAwait(false);
        var filter = importId is null ? "" :
            "AND EXISTS (SELECT 1 FROM history_import h, json_each(import_batches) b WHERE h.id=@import AND b.key=h.batch_key)";
        return await writer.Database.ReadAsync(c => c.Query(
            $"SELECT {Columns} FROM external_item WHERE status='wishlist' {filter} ORDER BY created_at DESC, id DESC",
            Read, ("@import", importId))).ConfigureAwait(false);
    }

    private static WishlistItem Read(SqliteDataReader r) =>
            new WishlistItem(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetStringOrNull(3), r.GetString(4),
                r.GetStringOrNull(5), r.GetStringOrNull(6), r.GetInt64OrNull(7), DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(8)))
            {
                Edition = r.GetStringOrNull(9) is { } json ? JsonSerializer.Deserialize(json, DiscographyJson.Default.DiscographyEdition) : null,
                Origin = r.GetString(10),
                LastSearchedAt = r.GetInt64OrNull(11) is { } at ? DateTimeOffset.FromUnixTimeMilliseconds(at) : null,
                SearchState = Enum.TryParse<WishlistSearchState>(r.GetStringOrNull(12), out var state) ? state : WishlistSearchState.New,
                CopyCount = r.GetInt32(13),
                ImportBatches = r.GetString(14),
                ImportLabels = r.GetStringOrNull(15) ?? "",
                ArchivedBatches = r.GetString(16),
            };

    internal Task<WishlistItem?> GetAsync(long id) => writer.Database.ReadAsync(c =>
        c.Query($"SELECT {Columns} FROM external_item WHERE id=@id", Read, ("@id", id)).SingleOrDefault());

    internal Task<bool> TrackAvailableAsync(long track) => writer.Database.ReadAsync(c => c.Scalar<long>("""
        SELECT EXISTS(SELECT 1 FROM track_file tf JOIN file f ON f.id=tf.file_id
            JOIN track t ON t.id=tf.track_id WHERE t.id=@id AND t.state='active' AND f.publish_state='published')
        """, ("@id", track)) != 0);

    /// <summary>
    /// Tells whether a copy is in the list.
    /// </summary>
    /// <param name="source">
    /// The source.
    /// </param>
    /// <param name="sourceId">
    /// The ID of the copy.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when it is.
    /// </returns>
    public async Task<bool> ContainsAsync(string source, string sourceId)
    {
        await writer.Ready.ConfigureAwait(false);
        return await writer.Database.ReadAsync(c => c.Scalar<long?>("SELECT id FROM external_item WHERE source = @s AND source_id = @i",
            ("@s", source), ("@i", sourceId)) is not null).ConfigureAwait(false);
    }

    /// <summary>
    /// Removes an item.
    /// </summary>
    /// <param name="id">
    /// The row ID.
    /// </param>
    /// <returns>
    /// A task that completes when it is removed.
    /// </returns>
    public async Task RemoveAsync(long id)
    {
        await writer.Ready.ConfigureAwait(false);
        if (await writer.ExecuteAsync(c => c.Execute("DELETE FROM external_item WHERE id = @id", ("@id", id))).ConfigureAwait(false) > 0)
            Changed?.Invoke();
    }
}
