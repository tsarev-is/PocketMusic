using System.Text.Json;
using Microsoft.Data.Sqlite;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Search.Text;
using PocketMusic.Core.Sources.Imports;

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
    public WishlistKind Kind { get; init; }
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
    /// Which copies the nightly recheck downloads for the item.
    /// </summary>
    public WishlistMode Mode { get; init; }

    /// <summary>
    /// The last nightly check.
    /// </summary>
    public DateTimeOffset? RecheckedAt { get; init; }

    /// <summary>
    /// The nights in a row in which a source did not answer.
    /// </summary>
    internal int RecheckFailures { get; init; }

    /// <summary>
    /// The quality of the best sure copy below the target («MP3 128»), for <see cref="WishlistSearchState.BelowTarget"/>.
    /// </summary>
    public string? FoundBelowTarget { get; init; }

    internal long? ActiveDownloadId { get; init; }

    /// <summary>
    /// The track a download of this wish published.
    /// </summary>
    internal long? OwnedTrackId { get; init; }

    // The refused copies go with the item through «Убрано · Отменить».
    internal string Rejections { get; init; } = "[]";

    /// <summary>
    /// Whether the last search was the nightly one («искали ночью»).
    /// </summary>
    public bool SearchedAtNight => RecheckedAt is { } night && (LastSearchedAt is not { } day || night > day);

    /// <summary>
    /// Creates a wishlist entry for the selected edition of an album.
    /// </summary>
    public static WishlistItem ForEdition(DiscographyEdition edition) => new(0, "Edition", edition.Id, null,
        edition.Title, edition.Artist, null, null, default) { Edition = edition with { CoverUrl = null }, Origin = "discography", Kind = WishlistKind.Release };
}

public enum WishlistKind { Recording, Release }

public enum WishlistSearchState { New, Found, NoSource, NeedsChoice, Unavailable, BelowTarget }

/// <summary>
/// Which copies the nightly recheck downloads for a track of «Желаемое».
/// </summary>
public enum WishlistMode
{
    /// <summary>
    /// «Любая копия»: any sure copy.
    /// </summary>
    Any,

    /// <summary>
    /// «Копия лучше»: only a sure copy that reaches the quality target.
    /// </summary>
    Better,
}

/// <summary>
/// The wishlist in the library database (<c>external_item</c>, part of the open backup).
/// </summary>
/// <param name="writer">
/// The writer of the library.
/// </param>
/// <param name="time">
/// The clock.
/// </param>
public sealed partial class WishlistStore(LibraryDbWriter writer, TimeProvider time)
{
    private const string Columns = """
        id, source, source_id, url, title, artist, album, duration_ms, created_at, edition_json,
        origin, last_searched_at, search_state, copy_count, import_batches,
        (SELECT group_concat(value, ' · ') FROM (SELECT DISTINCT value FROM json_each(import_batches))),
        (SELECT json_group_array(key) FROM json_each(import_batches)
         WHERE key NOT IN (SELECT batch_key FROM history_import UNION SELECT batch_key FROM transfer_batch)), kind,
        recheck_mode, recheck_at, recheck_failures, found_below_target,
        (SELECT json_group_array(json_array(source, source_id)) FROM wishlist_rejection WHERE item_id=external_item.id),
        active_download_id, owned_track_id
        """;

    /// <summary>
    /// Raised when the list changed.
    /// </summary>
    public event Action? Changed;

    internal TimeProvider Time => time;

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

    /// <summary>
    /// Adds a song heard elsewhere (the song on air of a station) by its artist and title; nothing is looked up.
    /// </summary>
    /// <param name="artist">
    /// The artist, when the station named one.
    /// </param>
    /// <param name="title">
    /// The title.
    /// </param>
    /// <param name="origin">
    /// Where it was heard: <c>radio</c>.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when it was added, <see langword="false"/> when it was already there.
    /// </returns>
    public Task<bool> AddHeardAsync(string? artist, string title, string origin) =>
        AddAsync(new WishlistItem(0, "Wishlist", RecordingKey(artist, title), null, title, artist, null, null, time.GetUtcNow()) { Origin = origin });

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
                    WHERE (key IN (SELECT batch_key FROM history_import UNION SELECT batch_key FROM transfer_batch)
                        OR key IN (SELECT value FROM json_each(@archived)))
                        AND key NOT IN (SELECT batch_key FROM transfer_removed_batch)
                    """, ("@batches", item.ImportBatches), ("@archived", item.ArchivedBatches))!;
                if (batches == "{}" && item.Origin == "import")
                    return false;
                item = item with { ImportBatches = batches };
            }
            if (item.Kind == WishlistKind.Recording)
            {
                // A recording first saved by an import can subsequently be kept by hand.
                var id = FindRecording(c, item);
                if (restoring && item.Origin == "import" && id is not null)
                {
                    c.Execute("""
                        UPDATE external_item SET import_batches=json_patch(import_batches,@batches) WHERE id=@id
                        """, ("@batches", item.ImportBatches), ("@id", id));
                    RestoreContributions(c, item, id.Value);
                    return true;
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
            if (item.Kind == WishlistKind.Release && FindRelease(c, item) is long release)
            {
                var updated = c.Execute("""
                    UPDATE external_item SET origin=CASE WHEN @restoring=0 THEN @origin ELSE origin END,
                        edition_json=coalesce(edition_json,@edition), import_batches=json_patch(import_batches,@batches)
                    WHERE id=@id AND (
                        (@restoring=0 AND origin<>@origin) OR (edition_json IS NULL AND @edition IS NOT NULL)
                        OR json_patch(import_batches,@batches)<>import_batches)
                    """, ("@id", release), ("@restoring", restoring ? 1 : 0), ("@origin", item.Origin),
                    ("@edition", EditionJson(item.Edition)), ("@batches", item.ImportBatches)) > 0;
                if (restoring && updated)
                    RestoreContributions(c, item, release);
                return updated;
            }
            if (!Insert(c, item))
                return false;
            if (restoring)
            {
                var id = c.Scalar<long>("SELECT last_insert_rowid()");
                c.Execute("""
                    INSERT OR IGNORE INTO wishlist_rejection (item_id, source, source_id)
                    SELECT @id, json_extract(value,'$[0]'), json_extract(value,'$[1]') FROM json_each(@rejections)
                    """, ("@id", id), ("@rejections", item.Rejections));
                RestoreContributions(c, item, id);
                // The download of the wish went on while it was away: without the link the nightly check would queue the recording again.
                c.Execute("""
                    UPDATE external_item SET active_download_id=j.id,
                        owned_track_id=CASE WHEN external_item.kind='recording' THEN coalesce(external_item.owned_track_id,j.track_id) END
                    FROM download_job j WHERE external_item.id=@id AND j.id=@job
                    """, ("@id", id), ("@job", item.ActiveDownloadId));
            }
            return true;
        }).ConfigureAwait(false);
        if (added)
            NotifyChanged();
        return added;
    }

    internal void NotifyChanged() => Changed?.Invoke();

    private static void RestoreContributions(SqliteConnection c, WishlistItem item, long id) => c.Execute("""
        UPDATE transfer_item SET state='applied',wishlist_id=@id WHERE wishlist_id=@previous AND state='removed_by_owner'
        AND batch_key IN (SELECT key FROM json_each(@batches) JOIN transfer_batch ON batch_key=key)
        """, ("@id", id), ("@previous", item.Id), ("@batches", item.ImportBatches));

    private static bool Insert(SqliteConnection c, WishlistItem item) => c.Execute(
            """
            INSERT INTO external_item
                (source,source_id,url,title,artist,album,duration_ms,created_at,kind,edition_json,origin,last_searched_at,search_state,copy_count,import_batches,recording_key,release_key,
                 recheck_mode,recheck_at,recheck_failures,found_below_target,owned_track_id)
            VALUES (@source,@sid,@url,@title,@artist,@album,@duration,@now,@kind,@edition,@origin,@last,@state,@count,@batches,@key,@release,@mode,@recheck,@failures,@below,@owned)
            ON CONFLICT(source, source_id) DO NOTHING
            """,
            ("@source", item.Source), ("@sid", item.SourceId), ("@url", item.Url), ("@title", item.Title), ("@artist", item.Artist),
            ("@album", item.Album), ("@duration", item.DurationMs), ("@now", item.CreatedAt.ToUnixTimeMilliseconds()),
            ("@kind", item.Kind == WishlistKind.Recording ? "recording" : "release"),
            ("@edition", EditionJson(item.Edition)),
            ("@origin", item.Origin), ("@last", item.LastSearchedAt?.ToUnixTimeMilliseconds()),
            ("@state", item.SearchState.ToString()), ("@count", item.CopyCount), ("@batches", item.ImportBatches),
            ("@key", item.Kind == WishlistKind.Recording ? RecordingKey(item.Artist, item.Title) : null),
            ("@release", item.Kind == WishlistKind.Release ? ReleaseKey(item.Artist, item.Title) : null),
            ("@mode", ModeName(item.Mode)), ("@recheck", item.RecheckedAt?.ToUnixTimeMilliseconds()), ("@failures", item.RecheckFailures),
            ("@below", item.FoundBelowTarget), ("@owned", item.OwnedTrackId)) > 0;

    private static string? EditionJson(DiscographyEdition? edition) =>
        edition is null ? null : JsonSerializer.Serialize(edition, DiscographyJson.Default.DiscographyEdition);

    private static string ReleaseKey(string? artist, string title) =>
        DiscographyMatching.AlbumKey(artist ?? "") + "|" + DiscographyMatching.AlbumKey(title);

    private static long? FindRelease(SqliteConnection c, WishlistItem item)
    {
        if (c.Scalar<long?>("SELECT id FROM external_item WHERE source=@s AND source_id=@id AND kind='release'",
            ("@s", item.Source), ("@id", item.SourceId)) is long exact)
            return exact;
        foreach (var legacy in c.Query("SELECT id,artist,title FROM external_item WHERE kind='release' AND release_key IS NULL",
            r => (Id: r.GetInt64(0), Artist: r.GetStringOrNull(1), Title: r.GetString(2))))
            c.Execute("UPDATE external_item SET release_key=@key WHERE id=@id", ("@key", ReleaseKey(legacy.Artist, legacy.Title)), ("@id", legacy.Id));
        var matches = c.Query("""
            SELECT id FROM external_item WHERE kind='release' AND status='wishlist' AND release_key=@key
            AND (@edition=0 OR edition_json IS NULL) LIMIT 2
            """,
            r => r.GetInt64(0), ("@key", ReleaseKey(item.Artist, item.Title)), ("@edition", item.Edition is null ? 0 : 1));
        return matches.Count == 1 ? matches[0] : null;
    }

    internal static long AddImportedRelease(SqliteConnection c, string batch, string label, string source,
        string? sourceId, string artist, string title, long now)
    {
        var item = new WishlistItem(0, source, sourceId ?? ReleaseKey(artist, title), null, title, artist, null,
            null, DateTimeOffset.FromUnixTimeMilliseconds(now)) { Kind = WishlistKind.Release, Origin = "import" };
        var id = FindRelease(c, item);
        if (id is null)
        {
            if (!Insert(c, item))
                throw new InvalidOperationException("The wishlist album could not be inserted.");
            id = c.Scalar<long>("SELECT last_insert_rowid()");
        }
        AddBatch(c, id.Value, batch, label);
        return id.Value;
    }

    private static bool AddBatch(SqliteConnection c, long id, string batch, string label) => c.Execute("""
        UPDATE external_item SET import_batches=json_set(import_batches, '$.' || json_quote(@batch), @label)
        WHERE id=@id AND json_extract(import_batches, '$.' || json_quote(@batch)) IS NULL
        """, ("@id", id), ("@batch", batch), ("@label", label)) > 0;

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

    internal static (long Id, bool Added) AddImported(SqliteConnection c, string batch, string label, PlannedPair pair, long now)
    {
        // A rejected local candidate may be a different recording with a different length.
        var item = Recording(pair.Artist, pair.Title, pair.Album, pair.ExportDurationMs is > 0 ? pair.ExportDurationMs : null,
            pair.VideoId, "import", DateTimeOffset.FromUnixTimeMilliseconds(now));
        var id = GetOrAddRecording(c, item);
        return (id, AddBatch(c, id, batch, label));
    }

    internal static void AttachDownload(SqliteConnection c, long id, long job, DiscographyEdition? edition) =>
        c.Execute("""
            UPDATE external_item SET active_download_id=@job,edition_json=coalesce(@edition,edition_json),
                search_state=CASE WHEN @edition IS NOT NULL AND edition_json IS NULL THEN NULL ELSE search_state END,
                last_searched_at=CASE WHEN @edition IS NOT NULL AND edition_json IS NULL THEN NULL ELSE last_searched_at END,
                copy_count=CASE WHEN @edition IS NOT NULL AND edition_json IS NULL THEN 0 ELSE copy_count END
            WHERE id=@id
            """, ("@id", id), ("@job", job), ("@edition", EditionJson(edition)));

    internal static void RemoveImport(SqliteConnection c, string batch)
    {
        c.Execute("""
            DELETE FROM external_item WHERE origin='import' AND json_extract(import_batches, '$.' || json_quote(@batch)) IS NOT NULL
            AND json_remove(import_batches, '$.' || json_quote(@batch))='{}'
            AND NOT EXISTS (SELECT 1 FROM download_job j WHERE j.id=external_item.active_download_id
                AND j.state NOT IN ('imported','failed','cancelled'))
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
            UPDATE external_item SET last_searched_at=@time, search_state=@state, copy_count=@count, recheck_failures=0, recheck_failed_on=NULL, found_below_target=NULL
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

    internal async Task<List<WishlistItem>> TransferItemsAsync(string batch)
    {
        await writer.Ready.ConfigureAwait(false);
        return await writer.Database.ReadAsync(c => c.Query($"""
            SELECT {Columns} FROM external_item WHERE status='wishlist' AND active_download_id IS NULL
            AND json_extract(import_batches, '$.' || json_quote(@batch)) IS NOT NULL
            """, Read, ("@batch", batch))).ConfigureAwait(false);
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
                Kind = r.GetString(17) == "release" ? WishlistKind.Release : WishlistKind.Recording,
                Mode = r.GetString(18) == BetterMode ? WishlistMode.Better : WishlistMode.Any,
                RecheckedAt = r.GetInt64OrNull(19) is { } night ? DateTimeOffset.FromUnixTimeMilliseconds(night) : null,
                RecheckFailures = r.GetInt32(20),
                FoundBelowTarget = r.GetStringOrNull(21),
                Rejections = r.GetString(22),
                ActiveDownloadId = r.GetInt64OrNull(23),
                OwnedTrackId = r.GetInt64OrNull(24),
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
        return await writer.Database.ReadAsync(c => c.Scalar<long?>("""
            SELECT id FROM external_item WHERE (source=@s AND source_id=@i)
            OR (@s='Edition' AND kind='release' AND json_extract(edition_json,'$.id')=@i) LIMIT 1
            """, ("@s", source), ("@i", sourceId)) is not null).ConfigureAwait(false);
    }

    /// <summary>
    /// Removes an item.
    /// </summary>
    /// <param name="id">
    /// The row ID.
    /// </param>
    /// <returns>
    /// The item as it was when it was removed, for «Вернуть»: a list on the screen may be older, without the download it has got since.
    /// <see langword="null"/> when it was not there.
    /// </returns>
    public Task<WishlistItem?> RemoveAsync(long id) => RemoveCoreAsync(id, owner: true);

    internal Task RemoveAcquiredAsync(long id) => RemoveCoreAsync(id, owner: false);

    /// <summary>
    /// Removes a wish whose track is in the collection, unless the owner chose another mode since it was judged.
    /// </summary>
    internal Task RemoveAcquiredAsync(long id, WishlistMode mode) => RemoveCoreAsync(id, owner: false,
        c => c.Scalar<long>("SELECT count(*) FROM external_item WHERE id=@id AND recheck_mode=@mode", ("@id", id), ("@mode", ModeName(mode))) != 0);

    /// <summary>
    /// Removes a wish «Любая копия» whose own download was published.
    /// </summary>
    internal Task RemovePublishedAsync(long id, long job) => RemoveCoreAsync(id, owner: false,
        c => c.Scalar<long>("SELECT count(*) FROM external_item WHERE id=@id AND recheck_mode='any' AND active_download_id=@job", ("@id", id), ("@job", job)) != 0);

    private async Task<WishlistItem?> RemoveCoreAsync(long id, bool owner, Func<SqliteConnection, bool>? still = null)
    {
        await writer.Ready.ConfigureAwait(false);
        var removed = await writer.ExecuteAsync(c =>
        {
            if (still?.Invoke(c) == false || c.Query($"SELECT {Columns} FROM external_item WHERE id=@id", Read, ("@id", id)) is not [var item])
                return null;
            if (owner)
                c.Execute("""
                    UPDATE transfer_item SET state='removed_by_owner'
                    WHERE wishlist_id=@id AND state IN ('applied','observed') AND batch_key IN (
                        SELECT j.key FROM external_item x,json_each(x.import_batches) j WHERE x.id=@id)
                    """, ("@id", id));
            else
                c.Execute("UPDATE transfer_item SET wishlist_id=NULL WHERE wishlist_id=@id AND state IN ('applied','observed')", ("@id", id));
            c.Execute("DELETE FROM external_item WHERE id=@id", ("@id", id));
            return item;
        }).ConfigureAwait(false);
        if (removed is not null)
            Changed?.Invoke();
        return removed;
    }
}
