using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;

namespace PocketMusic.Core.Library.Import;

/// <summary>
/// A file to put into a new batch.
/// </summary>
/// <param name="DisplayName">
/// Name shown in the sheet.
/// </param>
/// <param name="SourceRef">
/// The <c>content://</c> address or the path.
/// </param>
/// <param name="Size">
/// Size when known.
/// </param>
/// <param name="State">
/// The state the item starts in.
/// </param>
/// <param name="ParentId">
/// The archive it comes from.
/// </param>
/// <param name="StagingPath">
/// The private copy when it exists already.
/// </param>
/// <param name="Kind">
/// What the item is when known.
/// </param>
/// <param name="Reason">
/// Reason of an item that starts in an end state.
/// </param>
public sealed record NewImportItem(
    string DisplayName,
    string SourceRef,
    long? Size,
    ImportItemState State,
    long? ParentId = null,
    string? StagingPath = null,
    ImportKind Kind = ImportKind.Other,
    string? Reason = null)
{
    internal long? InboxModified { get; init; }

    /// <summary>
    /// SHA-256 of a picture from an archive: it tells apart the pictures the library does not take.
    /// </summary>
    internal string? Sha256 { get; init; }
}

/// <summary>
/// <c>import_batch</c> and <c>import_item</c>: every change is one transaction of the library database writer, and every
/// commit raises <see cref="Changed"/>.
/// </summary>
public sealed class ImportStore
{
    private const string ItemColumns =
        "id, batch_id, parent_id, display_name, source_ref, staging_path, sha256, size, kind, state, reason, detail, publish_job_id, track_id";

    // Files the strip counts: archives that were unpacked, images that are covers, entries of an archive that were skipped and
    // duplicates are not files of the owner. A file the owner chose himself that was skipped (a WMA) is one: it is in the total.
    private const string Counted =
        "NOT (i.kind = 'image' AND i.state <> 'failed') AND i.state <> 'duplicate' AND NOT (i.state = 'skipped' AND i.parent_id IS NOT NULL) " +
        "AND NOT (i.kind = 'zip' AND i.state = 'done')";

    // What counts as an error, for the strip and for the summary alike: only the failed files. A skipped file (an unsupported
    // format) is not an error; the summary names it separately.
    private const string Failure = "i.state = 'failed'";

    private readonly LibraryDbWriter _writer;
    private readonly TimeProvider _time;
    private readonly string _session = Guid.NewGuid().ToString("N");

    /// <summary>
    /// Creates the store.
    /// </summary>
    /// <param name="writer">
    /// The single writer of the library database.
    /// </param>
    /// <param name="time">
    /// Clock.
    /// </param>
    public ImportStore(LibraryDbWriter writer, TimeProvider time)
    {
        _writer = writer;
        _time = time;
    }

    /// <summary>
    /// Raised (on any thread) after a change was committed.
    /// </summary>
    public event EventHandler? Changed;

    /// <summary>
    /// Creates a batch with its first items in one transaction.
    /// </summary>
    /// <param name="origin">
    /// Where the files come from.
    /// </param>
    /// <param name="items">
    /// The files.
    /// </param>
    /// <returns>
    /// The batch ID and the item IDs in the order of <paramref name="items"/>.
    /// </returns>
    public async Task<(long BatchId, IReadOnlyList<long> ItemIds)> CreateBatchAsync(ImportOrigin origin, IReadOnlyList<NewImportItem> items)
    {
        var created = await CreateBatchesAsync([(origin, items)]).ConfigureAwait(false);
        return created[0];
    }

    /// <summary>
    /// Creates several batches with all their items in one transaction: a kill leaves all of them or none.
    /// </summary>
    /// <param name="batches">
    /// The origin and the items of each batch.
    /// </param>
    /// <returns>
    /// The IDs of the batches and of their items, in the order given.
    /// </returns>
    public async Task<IReadOnlyList<(long BatchId, IReadOnlyList<long> ItemIds)>> CreateBatchesAsync(
        IReadOnlyList<(ImportOrigin Origin, IReadOnlyList<NewImportItem> Items)> batches)
    {
        await _writer.Ready.ConfigureAwait(false);
        var now = Now();
        var result = await _writer.ExecuteAsync(c =>
        {
            var created = new List<(long, IReadOnlyList<long>)>();
            foreach (var (origin, items) in batches)
            {
                var batchId = c.Insert(
                    "INSERT INTO import_batch (origin, created_at, session) VALUES (@o, @now, @s)",
                    ("@o", OriginName(origin)), ("@now", now), ("@s", _session));
                var ids = items.Select(item => InsertItem(c, batchId, item, now)).ToList();
                Recount(c, batchId);
                created.Add((batchId, ids));
            }

            return (IReadOnlyList<(long, IReadOnlyList<long>)>)created;
        }).ConfigureAwait(false);
        RaiseChanged();
        return result;
    }

    /// <summary>
    /// Adds items to a batch (the entries of an unpacked archive).
    /// </summary>
    /// <param name="batchId">
    /// The batch.
    /// </param>
    /// <param name="items">
    /// The items.
    /// </param>
    /// <returns>
    /// The IDs of the new items.
    /// </returns>
    public async Task<IReadOnlyList<long>> AddItemsAsync(long batchId, IReadOnlyList<NewImportItem> items)
    {
        await _writer.Ready.ConfigureAwait(false);
        var now = Now();
        var ids = await _writer.ExecuteAsync(c =>
        {
            var created = items.Select(item => InsertItem(c, batchId, item, now)).ToList();
            Recount(c, batchId);
            return (IReadOnlyList<long>)created;
        }).ConfigureAwait(false);
        RaiseChanged();
        return ids;
    }

    /// <summary>
    /// The data of an item is in staging.
    /// </summary>
    /// <param name="itemId">
    /// The item.
    /// </param>
    /// <param name="stagingPath">
    /// The private copy.
    /// </param>
    /// <param name="sha256">
    /// SHA-256 of the copy.
    /// </param>
    /// <param name="size">
    /// Size of the copy.
    /// </param>
    /// <returns>
    /// A task that completes after the commit.
    /// </returns>
    public Task SetStagedAsync(long itemId, string stagingPath, string sha256, long size)
    {
        return Run(
            itemId,
            "UPDATE import_item SET state = 'staged', staging_path = @p, sha256 = @h, size = @s, reason = NULL, detail = NULL WHERE id = @id",
            ("@p", stagingPath), ("@h", sha256), ("@s", size));
    }

    /// <summary>
    /// Records a received copy: it is staged, unless a copy of the same bytes waits already, in which case this item is a duplicate.
    /// The look for the other copy and the change of the state are one transaction, so two receives of the same bytes at the same
    /// moment leave exactly one copy.
    /// </summary>
    /// <param name="itemId">
    /// The item.
    /// </param>
    /// <param name="stagingPath">
    /// Where the copy lies.
    /// </param>
    /// <param name="sha256">
    /// Hash of the bytes.
    /// </param>
    /// <param name="size">
    /// Number of bytes.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the item became a duplicate and its copy is to be deleted.
    /// </returns>
    public async Task<bool> StageOrDuplicateAsync(long itemId, string stagingPath, string sha256, long size)
    {
        await _writer.Ready.ConfigureAwait(false);
        var duplicate = await _writer.ExecuteAsync(c =>
        {
            var other = c.Scalar<long?>(
                "SELECT id FROM import_item WHERE sha256 = @h AND id <> @id AND staging_path IS NOT NULL " +
                "AND state IN ('staged', 'waiting_access', 'extracting', 'publishing') ORDER BY id LIMIT 1",
                ("@h", sha256), ("@id", itemId));
            if (other is not null)
            {
                c.Execute("UPDATE import_item SET state = 'duplicate', staging_path = NULL, sha256 = @h, size = @s, reason = NULL, detail = NULL WHERE id = @id",
                    ("@h", sha256), ("@s", size), ("@id", itemId));
            }
            else
            {
                c.Execute(
                    "UPDATE import_item SET state = 'staged', staging_path = @p, sha256 = @h, size = @s, reason = NULL, detail = NULL WHERE id = @id",
                    ("@p", stagingPath), ("@h", sha256), ("@s", size), ("@id", itemId));
            }

            var batch = c.Scalar<long?>("SELECT batch_id FROM import_item WHERE id = @id", ("@id", itemId));
            if (batch is { } id)
            {
                Recount(c, id);
            }

            return other is not null;
        }).ConfigureAwait(false);
        RaiseChanged();
        return duplicate;
    }

    /// <summary>
    /// Changes the state of an item and what goes with it.
    /// </summary>
    /// <param name="itemId">
    /// The item.
    /// </param>
    /// <param name="state">
    /// The new state.
    /// </param>
    /// <param name="reason">
    /// Reason; <see langword="null"/> clears it.
    /// </param>
    /// <param name="detail">
    /// Text of the reason; <see langword="null"/> clears it.
    /// </param>
    /// <param name="trackId">
    /// The track of the imported file.
    /// </param>
    /// <param name="publishJobId">
    /// The journal row.
    /// </param>
    /// <param name="clearStaging">
    /// Whether the staging path is forgotten (the file is deleted).
    /// </param>
    /// <returns>
    /// A task that completes after the commit.
    /// </returns>
    public Task SetStateAsync(
        long itemId,
        ImportItemState state,
        string? reason = null,
        string? detail = null,
        long? trackId = null,
        long? publishJobId = null,
        bool clearStaging = false)
    {
        return Run(
            itemId,
            "UPDATE import_item SET state = @st, reason = @r, detail = @d, track_id = COALESCE(@t, track_id), " +
            "publish_job_id = COALESCE(@j, publish_job_id), staging_path = CASE WHEN @cs = 1 THEN NULL ELSE staging_path END WHERE id = @id",
            ("@st", StateName(state)), ("@r", reason), ("@d", detail), ("@t", trackId), ("@j", publishJobId), ("@cs", clearStaging ? 1 : 0));
    }

    /// <summary>
    /// Records where the staging copy of an item is (written, or renamed), so that a crash leaves a path to clean up.
    /// </summary>
    /// <param name="itemId">
    /// The item.
    /// </param>
    /// <param name="stagingPath">
    /// The staging file that is being written.
    /// </param>
    /// <returns>
    /// A task that completes after the commit.
    /// </returns>
    public Task SetStagingPathAsync(long itemId, string stagingPath)
    {
        return Run(itemId, "UPDATE import_item SET staging_path = @p WHERE id = @id", ("@p", stagingPath));
    }

    /// <summary>
    /// The queue stops for lack of access: every item that was ready waits for it.
    /// </summary>
    /// <returns>
    /// A task that completes after the commit.
    /// </returns>
    public async Task MarkWaitingAccessAsync()
    {
        await _writer.Ready.ConfigureAwait(false);
        var changed = await _writer.ExecuteAsync(c => c.Execute("UPDATE import_item SET state = 'waiting_access' WHERE state = 'staged'")).ConfigureAwait(false);
        if (changed > 0)
        {
            RaiseChanged();
        }
    }

    /// <summary>
    /// «Повторить»: a failed item waits in the queue again and its batch is no longer finished.
    /// </summary>
    /// <param name="itemId">
    /// The item.
    /// </param>
    /// <returns>
    /// A task that completes after the commit.
    /// </returns>
    public async Task ReopenAsync(long itemId)
    {
        await _writer.Ready.ConfigureAwait(false);
        await _writer.ExecuteAsync(c =>
        {
            c.Execute("UPDATE import_item SET state = 'staged', reason = NULL, detail = NULL WHERE id = @id AND state = 'failed'", ("@id", itemId));
            var batch = c.Scalar<long?>("SELECT batch_id FROM import_item WHERE id = @id", ("@id", itemId));
            if (batch is { } id)
            {
                c.Execute("UPDATE import_batch SET summarized = 0 WHERE id = @b", ("@b", id));
                Recount(c, id);
            }
        }).ConfigureAwait(false);
        RaiseChanged();
    }

    /// <summary>
    /// A held file the copy check found to be another recording goes back to the queue, to be published as a new track.
    /// </summary>
    /// <param name="itemId">
    /// The item.
    /// </param>
    /// <param name="stagingPath">
    /// Where the held file is.
    /// </param>
    /// <returns>
    /// A task that completes after the commit.
    /// </returns>
    public async Task RequeueHeldAsync(long itemId, string stagingPath)
    {
        await _writer.Ready.ConfigureAwait(false);
        await _writer.ExecuteAsync(c => Requeue(c, itemId, stagingPath)).ConfigureAwait(false);
        RaiseChanged();
    }

    /// <summary>
    /// Puts a held file back in the queue inside the caller's transaction, so that its release and its return commit together.
    /// </summary>
    /// <param name="c">
    /// The open transaction of the writer.
    /// </param>
    /// <param name="itemId">
    /// The item.
    /// </param>
    /// <param name="stagingPath">
    /// Where the held file is.
    /// </param>
    internal static void Requeue(SqliteConnection c, long itemId, string stagingPath)
    {
        c.Execute("UPDATE import_item SET state = 'staged', reason = NULL, detail = NULL, staging_path = @p WHERE id = @id",
            ("@p", stagingPath), ("@id", itemId));
        if (c.Scalar<long?>("SELECT batch_id FROM import_item WHERE id = @id", ("@id", itemId)) is { } batch)
        {
            Recount(c, batch);
        }
    }

    /// <summary>
    /// Records what an item is.
    /// </summary>
    /// <param name="itemId">
    /// The item.
    /// </param>
    /// <param name="kind">
    /// The kind.
    /// </param>
    /// <returns>
    /// A task that completes after the commit.
    /// </returns>
    public Task SetKindAsync(long itemId, ImportKind kind)
    {
        return Run(itemId, "UPDATE import_item SET kind = @k WHERE id = @id", ("@k", KindName(kind)));
    }

    /// <summary>
    /// Records that the publication of an item has started: its journal row is found again after a crash.
    /// </summary>
    /// <param name="itemId">
    /// The item.
    /// </param>
    /// <returns>
    /// A task that completes after the commit.
    /// </returns>
    public Task SetPublishingAsync(long itemId)
    {
        return Run(itemId, "UPDATE import_item SET state = 'publishing', reason = NULL, detail = NULL WHERE id = @id");
    }

    /// <summary>
    /// Reads an item.
    /// </summary>
    /// <param name="itemId">
    /// The item.
    /// </param>
    /// <returns>
    /// The item, or <see langword="null"/>.
    /// </returns>
    public async Task<ImportItem?> GetItemAsync(long itemId)
    {
        await _writer.Ready.ConfigureAwait(false);
        return await _writer.Database.ReadAsync(c =>
            c.Query($"SELECT {ItemColumns} FROM import_item WHERE id = @id", MapItem, ("@id", itemId)).FirstOrDefault()).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads the items of one batch.
    /// </summary>
    /// <param name="batchId">
    /// The batch.
    /// </param>
    /// <returns>
    /// The items in the order they were created.
    /// </returns>
    public async Task<IReadOnlyList<ImportItem>> GetItemsAsync(long batchId)
    {
        await _writer.Ready.ConfigureAwait(false);
        return await _writer.Database.ReadAsync(c =>
            (IReadOnlyList<ImportItem>)c.Query($"SELECT {ItemColumns} FROM import_item WHERE batch_id = @b ORDER BY id", MapItem, ("@b", batchId))).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads every item.
    /// </summary>
    /// <returns>
    /// The items in the order they were created.
    /// </returns>
    public async Task<IReadOnlyList<ImportItem>> GetAllItemsAsync()
    {
        await _writer.Ready.ConfigureAwait(false);
        return await _writer.Database.ReadAsync(c =>
            (IReadOnlyList<ImportItem>)c.Query($"SELECT {ItemColumns} FROM import_item ORDER BY id", MapItem)).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads the batches.
    /// </summary>
    /// <returns>
    /// The batches in the order they were created.
    /// </returns>
    public async Task<IReadOnlyList<ImportBatch>> GetBatchesAsync()
    {
        await _writer.Ready.ConfigureAwait(false);
        return await _writer.Database.ReadAsync(c => (IReadOnlyList<ImportBatch>)ReadBatches(c, "ORDER BY id")).ConfigureAwait(false);
    }

    internal async Task<ImportBatch?> GetBatchAsync(long batchId)
    {
        await _writer.Ready.ConfigureAwait(false);
        return await _writer.Database.ReadAsync(c => ReadBatches(c, "WHERE id = @b", ("@b", batchId)).FirstOrDefault()).ConfigureAwait(false);
    }

    private static List<ImportBatch> ReadBatches(SqliteConnection c, string which, params (string Name, object? Value)[] parameters) => c.Query(
        "SELECT id, origin, created_at, total, published, failed, errors_seen, summarized FROM import_batch " + which,
        r => new ImportBatch(r.GetInt64(0), ParseOrigin(r.GetString(1)), r.GetInt64(2), r.GetInt32(3), r.GetInt32(4), r.GetInt32(5), r.GetInt32(6), r.GetInt32(7) == 1),
        parameters);

    /// <summary>
    /// The items that wait for the queue: staged or waiting for access, oldest first.
    /// </summary>
    /// <returns>
    /// The items.
    /// </returns>
    public async Task<IReadOnlyList<ImportItem>> GetQueuedAsync()
    {
        await _writer.Ready.ConfigureAwait(false);
        return await _writer.Database.ReadAsync(c =>
            (IReadOnlyList<ImportItem>)c.Query(
                $"SELECT {ItemColumns} FROM import_item WHERE state IN ('staged', 'waiting_access') ORDER BY id", MapItem)).ConfigureAwait(false);
    }

    /// <summary>
    /// Finds another item with the same content that is still waiting in staging.
    /// </summary>
    /// <param name="sha256">
    /// SHA-256 of the data.
    /// </param>
    /// <param name="exceptItemId">
    /// The item that was just received.
    /// </param>
    /// <returns>
    /// The earlier item, or <see langword="null"/>.
    /// </returns>
    public async Task<ImportItem?> FindWaitingBySha256Async(string sha256, long exceptItemId)
    {
        await _writer.Ready.ConfigureAwait(false);
        return await _writer.Database.ReadAsync(c => c.Query(
            $"SELECT {ItemColumns} FROM import_item WHERE sha256 = @h AND id <> @id AND staging_path IS NOT NULL " +
            "AND state IN ('staged', 'waiting_access', 'extracting', 'publishing') ORDER BY id LIMIT 1",
            MapItem, ("@h", sha256), ("@id", exceptItemId)).FirstOrDefault()).ConfigureAwait(false);
    }

    /// <summary>
    /// The journal row that carries a file, found by the file's path (the item's link to it may not have been saved before a crash).
    /// </summary>
    /// <param name="sourcePath">
    /// The path the publication was given.
    /// </param>
    /// <param name="itemId">
    /// The item: only a publication that began after the item was made is the item's.
    /// </param>
    /// <returns>
    /// The newest job of that path: its ID, state, error code and the track, or <see langword="null"/> when there is none.
    /// </returns>
    public async Task<JournalFact?> FindJournalFactAsync(string sourcePath, long itemId)
    {
        await _writer.Ready.ConfigureAwait(false);

        // Only a publication that began after the item was made is the item's: the path of an original may be used again.
        return await _writer.Database.ReadAsync(c => FindJournalFact(
            c, "source_path = @p AND j.created_at >= (SELECT created_at FROM import_item WHERE id = @i)", ("@p", sourcePath), ("@i", itemId))).ConfigureAwait(false);
    }

    /// <summary>
    /// The journal row with the given ID.
    /// </summary>
    /// <param name="jobId">
    /// Job ID.
    /// </param>
    /// <returns>
    /// The fact, or <see langword="null"/>.
    /// </returns>
    public async Task<JournalFact?> GetJournalFactAsync(long jobId)
    {
        await _writer.Ready.ConfigureAwait(false);
        return await _writer.Database.ReadAsync(c => FindJournalFact(c, "id = @i", ("@i", jobId))).ConfigureAwait(false);
    }

    /// <summary>
    /// Puts the items a crash left half way back where they can be done again.
    /// </summary>
    /// <returns>
    /// The items whose copying was cut off (they have failed now; their partial files are to be deleted) and the items still in a
    /// state of work (<c>publishing</c>, <c>waiting_access</c>) whose journal rows have to be looked at.
    /// </returns>
    public async Task<(IReadOnlyList<ImportItem> CutOff, IReadOnlyList<ImportItem> InWork)> RecoverAsync()
    {
        await _writer.Ready.ConfigureAwait(false);
        var report = await _writer.ExecuteAsync(c =>
        {
            // Only what another process left: a batch of this session is being received or unpacked right now.
            var cutOff = c.Query(
                $"SELECT {ItemColumns} FROM import_item WHERE state = 'receiving' AND batch_id IN (SELECT id FROM import_batch WHERE session IS NOT @s) ORDER BY id",
                MapItem, ("@s", _session));

            // An archive that was being unpacked is unpacked again from its start; what it had produced is dropped.
            const string foreignExtracting =
                "state = 'extracting' AND batch_id IN (SELECT id FROM import_batch WHERE session IS NOT @s)";
            c.Execute($"DELETE FROM import_item WHERE parent_id IN (SELECT id FROM import_item WHERE {foreignExtracting})", ("@s", _session));
            c.Execute($"UPDATE import_item SET state = 'staged' WHERE {foreignExtracting}", ("@s", _session));
            foreach (var batch in c.Query("SELECT id FROM import_batch", r => r.GetInt64(0)))
            {
                Recount(c, batch);
            }

            var inWork = c.Query($"SELECT {ItemColumns} FROM import_item WHERE state IN ('publishing', 'waiting_access') ORDER BY id", MapItem);
            return ((IReadOnlyList<ImportItem>)cutOff, (IReadOnlyList<ImportItem>)inWork);
        }).ConfigureAwait(false);
        RaiseChanged();
        return report;
    }

    /// <summary>
    /// The owner has opened the sheet: the failures of every batch are seen.
    /// </summary>
    /// <returns>
    /// A task that completes after the commit.
    /// </returns>
    public async Task MarkErrorsSeenAsync()
    {
        await _writer.Ready.ConfigureAwait(false);
        await _writer.ExecuteAsync(c => c.Execute("UPDATE import_batch SET errors_seen = failed WHERE errors_seen <> failed")).ConfigureAwait(false);
        RaiseChanged();
    }

    /// <summary>
    /// The summary of a finished batch has been shown.
    /// </summary>
    /// <param name="batchId">
    /// The batch.
    /// </param>
    /// <returns>
    /// A task that completes after the commit.
    /// </returns>
    public async Task MarkSummarizedAsync(long batchId)
    {
        await _writer.Ready.ConfigureAwait(false);
        await _writer.ExecuteAsync(c => c.Execute("UPDATE import_batch SET summarized = 1 WHERE id = @b", ("@b", batchId))).ConfigureAwait(false);
        RaiseChanged();
    }

    /// <summary>
    /// «Очистить»: the rows of finished items disappear, and batches without rows with them.
    /// </summary>
    /// <returns>
    /// A task that completes after the commit.
    /// </returns>
    public async Task ClearFinishedAsync()
    {
        await _writer.Ready.ConfigureAwait(false);
        await _writer.ExecuteAsync(c =>
        {
            c.Execute("""
                DELETE FROM import_item
                WHERE state IN ('done', 'duplicate', 'already_in_library', 'skipped', 'failed')
                  AND batch_id NOT IN (SELECT id FROM import_batch WHERE origin = 'first_run_move' AND summarized = 0)
                """);
            c.Execute("DELETE FROM app_state WHERE key GLOB 'inbox_mtime:*' AND key NOT IN (SELECT 'inbox_mtime:' || id FROM import_item)");
            c.Execute("DELETE FROM import_batch WHERE id NOT IN (SELECT batch_id FROM import_item)");
            foreach (var batch in c.Query("SELECT id FROM import_batch", r => r.GetInt64(0)))
            {
                Recount(c, batch);
            }
        }).ConfigureAwait(false);
        RaiseChanged();
    }

    /// <summary>
    /// Whether any of the batches still has work (an item that is not in an end state).
    /// </summary>
    /// <param name="batchId">
    /// The batch.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when an item of the batch is not finished.
    /// </returns>
    public async Task<bool> HasOpenItemsAsync(long batchId)
    {
        await _writer.Ready.ConfigureAwait(false);
        return await _writer.Database.ReadAsync(c => c.Scalar<long>(
            "SELECT COUNT(*) FROM import_item WHERE batch_id = @b AND state NOT IN ('done', 'duplicate', 'already_in_library', 'skipped', 'failed')",
            ("@b", batchId)) > 0).ConfigureAwait(false);
    }

    /// <summary>
    /// The tracks a batch published, with the albums they belong to.
    /// </summary>
    /// <param name="batchId">
    /// The batch.
    /// </param>
    /// <returns>
    /// One entry per distinct track: its ID and release.
    /// </returns>
    public async Task<IReadOnlyList<(long TrackId, long? ReleaseId)>> GetBatchTracksAsync(long batchId)
    {
        await _writer.Ready.ConfigureAwait(false);
        return await _writer.Database.ReadAsync(c =>
            (IReadOnlyList<(long, long?)>)c.Query(
                "SELECT DISTINCT t.id, t.release_id FROM import_item i JOIN track t ON t.id = i.track_id " +
                "WHERE i.batch_id = @b AND i.state IN ('done', 'already_in_library') ORDER BY t.id",
                r => (r.GetInt64(0), r.GetInt64OrNull(1)), ("@b", batchId))).ConfigureAwait(false);
    }

    private async Task Run(long itemId, string sql, params (string Name, object? Value)[] parameters)
    {
        await _writer.Ready.ConfigureAwait(false);
        await _writer.ExecuteAsync(c =>
        {
            c.Execute(sql, [.. parameters, ("@id", itemId)]);
            var batch = c.Scalar<long?>("SELECT batch_id FROM import_item WHERE id = @id", ("@id", itemId));
            if (batch is { } id)
            {
                Recount(c, id);
            }
        }).ConfigureAwait(false);
        RaiseChanged();
    }

    private static long InsertItem(SqliteConnection c, long batchId, NewImportItem item, long now)
    {
        var id = c.Insert(
            "INSERT INTO import_item (batch_id, parent_id, display_name, source_ref, staging_path, size, sha256, kind, state, reason, created_at) " +
            "VALUES (@b, @p, @n, @s, @sp, @z, @h, @k, @st, @r, @now)",
            ("@b", batchId), ("@p", item.ParentId), ("@n", item.DisplayName), ("@s", item.SourceRef), ("@sp", item.StagingPath),
            ("@z", item.Size), ("@h", item.Sha256), ("@k", KindName(item.Kind)), ("@st", StateName(item.State)), ("@r", item.Reason), ("@now", now));
        if (item.InboxModified is { } modified)
            c.Execute("INSERT OR REPLACE INTO app_state(key, value) VALUES ('inbox_mtime:' || @id, @mtime)",
                ("@id", id), ("@mtime", modified));
        return id;
    }

    // Not a song whose original went with its import and whose track left the library since: it was put into Inbox again. Imports of earlier
    // versions did not forget the original, see ForgetInboxAsync.
    internal Task<bool> AlreadyReceivedInboxAsync(string path, Platform.FileStamp stamp) => _writer.Database.ReadAsync(c =>
        c.Scalar<long>("""
            SELECT EXISTS (SELECT 1 FROM import_item i JOIN import_batch b ON i.batch_id = b.id
                JOIN app_state a ON a.key = 'inbox_mtime:' || i.id
                WHERE b.origin = 'picker' AND i.source_ref = @p AND i.size = @size
                AND CAST(a.value AS INTEGER) = @mtime AND i.state <> 'failed'
                AND NOT (b.summarized = 1 AND i.kind = 'audio' AND i.sha256 IS NOT NULL AND i.state IN ('done', 'already_in_library') AND i.reason IS NOT @kept
                    AND EXISTS (SELECT 1 FROM track t WHERE t.id = i.track_id AND t.state <> 'active')))
            """, ("@p", path), ("@size", stamp.Size), ("@mtime", stamp.MtimeMs), ("@kept", ImportReasons.SourceNotRemoved)) != 0);

    /// <summary>
    /// The originals are gone from Inbox: a file that appears there under the same name and time was put there again.
    /// </summary>
    internal Task ForgetInboxAsync(IReadOnlyList<ImportItem> items) => _writer.ExecuteAsync(c =>
    {
        foreach (var item in items)
            c.Execute("DELETE FROM app_state WHERE key = 'inbox_mtime:' || @id", ("@id", item.Id));
    });

    private static void Recount(SqliteConnection c, long batchId)
    {
        c.Execute(
            "UPDATE import_batch SET " +
            $"total = (SELECT COUNT(*) FROM import_item i WHERE i.batch_id = import_batch.id AND {Counted}), " +
            $"published = (SELECT COUNT(*) FROM import_item i WHERE i.batch_id = import_batch.id AND {Counted} AND i.state IN ('done', 'already_in_library')), " +
            $"failed = (SELECT COUNT(*) FROM import_item i WHERE i.batch_id = import_batch.id AND {Counted} AND {Failure}) " +
            "WHERE id = @b",
            ("@b", batchId));
        c.Execute("UPDATE import_batch SET errors_seen = MIN(errors_seen, failed) WHERE id = @b", ("@b", batchId));
    }

    internal Task<bool> InboxHasPendingTracksAsync(string folder)
    {
        var prefix = folder + Path.DirectorySeparatorChar;
        return _writer.Database.ReadAsync(c => c.Scalar<long>(
            """
            SELECT EXISTS(SELECT 1 FROM import_item WHERE parent_id IS NULL AND kind <> 'image'
                AND state IN ('receiving', 'staged', 'waiting_access', 'publishing', 'extracting')
                AND substr(source_ref, 1, length(@p)) = @p AND instr(substr(source_ref, length(@p) + 1), '/') = 0)
            """, ("@p", prefix)) != 0);
    }

    internal Task<bool> IsBandcampArchiveAsync(long archiveId, CancellationToken token) =>
        _writer.Database.ReadAsync(c => c.Scalar<long>(
            """
            SELECT EXISTS (SELECT 1 FROM import_item i JOIN publish_job p ON p.id=i.publish_job_id
                           WHERE i.parent_id=@archive AND p.state='published'
                               AND p.provenance_source_id GLOB 'BandcampArchive:*')
            """, ("@archive", archiveId)) != 0, token);

    internal Task<List<long>> InboxTracksAsync(string folder, string collectionFolder) => _writer.Database.ReadAsync(c => c.Query(
        """
        SELECT tf.track_id FROM track_file tf JOIN file f ON f.id = tf.file_id
            WHERE substr(f.path, 1, length(@library)) = @library AND instr(substr(f.path, length(@library) + 1), '/') = 0
        UNION
        SELECT tf.track_id FROM track_file tf JOIN provenance p ON p.file_id = tf.file_id
            WHERE p.source = 'inbox' AND p.source_id = @folder
        UNION
        SELECT tf.track_id FROM track_file tf JOIN publish_job j ON j.file_id = tf.file_id
            WHERE j.kind = 'inbox' AND j.state = 'published' AND (j.provenance_source_id = @folder OR
                (substr(j.source_path, 1, length(@p)) = @p AND instr(substr(j.source_path, length(@p) + 1), '/') = 0))
        UNION
        SELECT i.track_id FROM import_item i WHERE i.parent_id IS NULL AND i.track_id IS NOT NULL AND i.kind = 'audio'
            AND substr(i.source_ref, 1, length(@p)) = @p AND instr(substr(i.source_ref, length(@p) + 1), '/') = 0
        """, r => r.GetInt64(0), ("@folder", folder), ("@p", folder + Path.DirectorySeparatorChar), ("@library", collectionFolder + Path.DirectorySeparatorChar)));

    internal Task<Dictionary<long, string>> PublishedHashesAsync(long batchId) => _writer.Database.ReadAsync(c => c.Query(
        """
        SELECT i.id, j.source_sha256 FROM import_item i JOIN publish_job j ON j.id = i.publish_job_id
        WHERE i.batch_id = @b AND j.state = 'published'
        """, r => (Id: r.GetInt64(0), Hash: r.GetString(1)), ("@b", batchId)).ToDictionary(i => i.Id, i => i.Hash));

    internal async Task MarkOriginalsKeptAsync(IEnumerable<ImportItem> items)
    {
        await _writer.ExecuteAsync(c =>
        {
            foreach (var item in items)
                c.Execute("""
                    UPDATE import_item SET
                      detail = CASE WHEN state IN ('failed', 'skipped') THEN @r ELSE NULL END,
                      reason = CASE WHEN state IN ('failed', 'skipped') THEN reason ELSE @r END
                    WHERE id = @id
                    """, ("@r", ImportReasons.SourceNotRemoved), ("@id", item.Id));
        }).ConfigureAwait(false);
        RaiseChanged();
    }

    /// <summary>
    /// Takes back <see cref="MarkOriginalsKeptAsync"/> for published items: their originals are gone now.
    /// </summary>
    internal async Task MarkOriginalsRemovedAsync(IEnumerable<ImportItem> items)
    {
        await _writer.ExecuteAsync(c =>
        {
            foreach (var item in items)
                c.Execute("UPDATE import_item SET reason = CASE state WHEN 'already_in_library' THEN @a END WHERE id = @id AND reason = @r",
                    ("@a", ImportReasons.AlreadyInLibrary), ("@id", item.Id), ("@r", ImportReasons.SourceNotRemoved));
        }).ConfigureAwait(false);
        RaiseChanged();
    }

    // The published items of finished batches whose original stayed because it could not be deleted.
    internal Task<List<ImportItem>> KeptOriginalsAsync() => _writer.Database.ReadAsync(c => c.Query(
        $"""
        SELECT {ItemColumns} FROM import_item WHERE reason = @r AND parent_id IS NULL AND state IN ('done', 'already_in_library')
            AND batch_id IN (SELECT id FROM import_batch WHERE origin = 'picker' AND summarized = 1)
        """, MapItem, ("@r", ImportReasons.SourceNotRemoved)));

    // Where the library holds these very bytes for a track that is not in the trash.
    internal Task<List<string>> LibraryCopiesAsync(string sha256) => _writer.Database.ReadAsync(c => c.Query(
        """
        SELECT path FROM file WHERE sha256 = @h AND publish_state = 'published'
            AND EXISTS (SELECT 1 FROM track_file tf JOIN track t ON t.id = tf.track_id WHERE tf.file_id = file.id AND t.state = 'active')
        """, r => r.GetString(0), ("@h", sha256)));

    private static JournalFact? FindJournalFact(SqliteConnection c, string where, params (string Name, object? Value)[] parameters)
    {
        var rows = c.Query(
            "SELECT j.id, j.state, j.error_code, j.cleaned, j.part_sha256 IS NULL AND j.state = 'published', " +
            "(SELECT tf.track_id FROM track_file tf WHERE tf.file_id = j.file_id ORDER BY tf.is_primary DESC, tf.track_id LIMIT 1) " +
            $"FROM publish_job j WHERE j.{where} ORDER BY j.id DESC LIMIT 1",
            r => new JournalFact(r.GetInt64(0), r.GetString(1), r.GetStringOrNull(2), r.GetInt32(3) == 1, r.GetInt64OrNull(5), r.GetInt32(4) == 1),
            parameters);
        return rows.Count == 0 ? null : rows[0];
    }

    private void RaiseChanged()
    {
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private long Now()
    {
        return _time.GetUtcNow().ToUnixTimeMilliseconds();
    }

    private static ImportItem MapItem(SqliteDataReader r)
    {
        return new ImportItem(
            r.GetInt64(0), r.GetInt64(1), r.GetInt64OrNull(2), r.GetString(3), r.GetString(4), r.GetStringOrNull(5), r.GetStringOrNull(6),
            r.GetInt64OrNull(7), ParseKind(r.GetString(8)), ParseState(r.GetString(9)), r.GetStringOrNull(10), r.GetStringOrNull(11),
            r.GetInt64OrNull(12), r.GetInt64OrNull(13));
    }

    internal static string OriginName(ImportOrigin origin) => origin switch
    {
        ImportOrigin.Share => "share",
        ImportOrigin.Picker => "picker",
        ImportOrigin.FirstRunMove => "first_run_move",
        _ => "first_run_copy",
    };

    private static ImportOrigin ParseOrigin(string name) => name switch
    {
        "share" => ImportOrigin.Share,
        "picker" => ImportOrigin.Picker,
        "first_run_move" => ImportOrigin.FirstRunMove,
        _ => ImportOrigin.FirstRunCopy,
    };

    internal static string KindName(ImportKind kind) => kind switch
    {
        ImportKind.Audio => "audio",
        ImportKind.Zip => "zip",
        ImportKind.Image => "image",
        _ => "other",
    };

    private static ImportKind ParseKind(string name) => name switch
    {
        "audio" => ImportKind.Audio,
        "zip" => ImportKind.Zip,
        "image" => ImportKind.Image,
        _ => ImportKind.Other,
    };

    internal static string StateName(ImportItemState state) => state switch
    {
        ImportItemState.Receiving => "receiving",
        ImportItemState.Staged => "staged",
        ImportItemState.WaitingAccess => "waiting_access",
        ImportItemState.Extracting => "extracting",
        ImportItemState.Publishing => "publishing",
        ImportItemState.Done => "done",
        ImportItemState.Duplicate => "duplicate",
        ImportItemState.AlreadyInLibrary => "already_in_library",
        ImportItemState.Skipped => "skipped",
        _ => "failed",
    };

    private static ImportItemState ParseState(string name) => name switch
    {
        "receiving" => ImportItemState.Receiving,
        "staged" => ImportItemState.Staged,
        "waiting_access" => ImportItemState.WaitingAccess,
        "extracting" => ImportItemState.Extracting,
        "publishing" => ImportItemState.Publishing,
        "done" => ImportItemState.Done,
        "duplicate" => ImportItemState.Duplicate,
        "already_in_library" => ImportItemState.AlreadyInLibrary,
        "skipped" => ImportItemState.Skipped,
        _ => ImportItemState.Failed,
    };
}

/// <summary>
/// What the publication journal knows about a file.
/// </summary>
/// <param name="JobId">
/// Journal row.
/// </param>
/// <param name="State">
/// <c>publish_job.state</c>.
/// </param>
/// <param name="ErrorCode">
/// Error of a failed job.
/// </param>
/// <param name="Cleaned">
/// Whether staging and the moved source are dealt with.
/// </param>
/// <param name="TrackId">
/// The track of a published job.
/// </param>
/// <param name="IsDuplicate">
/// Whether the job ended as a duplicate of a file that was already published (it has no copy of its own).
/// </param>
public sealed record JournalFact(long JobId, string State, string? ErrorCode, bool Cleaned, long? TrackId, bool IsDuplicate = false)
{
    /// <summary>
    /// Whether the job ended in the library.
    /// </summary>
    public bool IsPublished => State == "published";

    /// <summary>
    /// Whether the job ended with an error.
    /// </summary>
    public bool IsFailed => State == "failed";
}
