using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Library.Layout;
using PocketMusic.Core.Library.Scanning;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Metadata.Enrichment;

/// <summary>
/// How an attempt to write the found tags into the file ended.
/// </summary>
public enum RewriteResult
{
    /// <summary>
    /// There was nothing to write.
    /// </summary>
    NothingToDo,

    /// <summary>
    /// The file has the new tags (and its new place, when the folder template asks for one).
    /// </summary>
    Done,

    /// <summary>
    /// The file could not be rewritten now (the track plays, the disk refused); the tags are in the library and the write is repeated later.
    /// </summary>
    Deferred,

    /// <summary>
    /// The container cannot be written; the tags stay in the library only.
    /// </summary>
    Unwritable,
}

/// <summary>
/// Writes the tags that identification found into the file of a track and moves the file where the folder template puts it, safely: the
/// work is done on a copy, the copy is checked by reading it back, and the file is replaced by renames that a journal in
/// <c>enrichment_item</c> lets a restart finish or undo. The library is updated first, so that the
/// track, its playlists and its history never wait for the file.
/// </summary>
public sealed class FileRewriter
{
    /// <summary>
    /// The crash point after the plan of a rewrite is saved.
    /// </summary>
    public const string CrashPlanned = "enrich.planned";

    /// <summary>
    /// The crash point after the copy with the new tags is finished and checked.
    /// </summary>
    public const string CrashCopied = "enrich.copied";

    /// <summary>
    /// The crash point after the journal says the finished copy goes to its place.
    /// </summary>
    public const string CrashSwapped = "enrich.swapped";

    /// <summary>
    /// The crash point after the copy took the place of the file.
    /// </summary>
    public const string CrashRenamed = "enrich.renamed";

    /// <summary>
    /// The crash point after the library follows the new file.
    /// </summary>
    public const string CrashIndexed = "enrich.indexed";

    private readonly LibraryDbWriter _writer;
    private readonly IPublishFileSystem _files;
    private readonly TagReader _reader;
    private readonly TagWriter _tagWriter;
    private readonly IMediaIndexNotifier _media;
    private readonly LibraryEvents _events;
    private readonly IStorageAccess _storage;
    private readonly ICrashPoint _crash;
    private readonly IPlayingTracks _playing;
    private readonly TimeProvider _time;
    private readonly ILogger<FileRewriter> _logger;
    private const string PartSuffix = ".pocketmusic.rewrite";
    private const int MaxFailures = 5;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CollectionScanGate _scanGate;

    /// <summary>
    /// Creates the rewriter.
    /// </summary>
    /// <param name="writer">
    /// The writer of the library database.
    /// </param>
    /// <param name="files">
    /// File operations; the renames are <see cref="AtomicRename"/>.
    /// </param>
    /// <param name="reader">
    /// Reads the tags.
    /// </param>
    /// <param name="tagWriter">
    /// Writes the tags.
    /// </param>
    /// <param name="media">
    /// Tells the system media index about the new names.
    /// </param>
    /// <param name="events">
    /// Library change events.
    /// </param>
    /// <param name="storage">
    /// The collection root.
    /// </param>
    /// <param name="crash">
    /// The crash points of the tests.
    /// </param>
    /// <param name="playing">
    /// The track the player holds.
    /// </param>
    /// <param name="time">
    /// The clock.
    /// </param>
    /// <param name="logger">
    /// Log.
    /// </param>
    /// <param name="scanGate">
    /// The gate the scanner lists the collection under; a move and its reindex happen under it.
    /// </param>
    public FileRewriter(LibraryDbWriter writer, IPublishFileSystem files, TagReader reader, TagWriter tagWriter, IMediaIndexNotifier media, LibraryEvents events,
        IStorageAccess storage, ICrashPoint crash, IPlayingTracks playing, TimeProvider time, ILogger<FileRewriter> logger,
        CollectionScanGate? scanGate = null)
    {
        _scanGate = scanGate ?? new CollectionScanGate();
        _writer = writer;
        _files = files;
        _reader = reader;
        _tagWriter = tagWriter;
        _media = media;
        _events = events;
        _storage = storage;
        _crash = crash;
        _playing = playing;
        _time = time;
        _logger = logger;
    }

    internal enum ApplyResult { CatalogueOnly, Write, Superseded, Waiting }

    private static string? FingerprintIdentity(SqliteConnection c, long fileId) => c.Scalar<string>("""
        SELECT acoustid_recording_mbid FROM file_analysis WHERE file_id=@f AND identity_by_fingerprint=1
        """, ("@f", fileId));

    private static bool RejectSuperseded(SqliteConnection c, long fileId, TagEdit edit, string? identity, long now)
    {
        if (identity == null || string.Equals(edit.RecordingMbid, identity, StringComparison.OrdinalIgnoreCase)) return false;
        EnrichmentStore.SetOutcome(c, fileId, EnrichmentOutcome.NeedsReview, null, false, now);
        return true;
    }

    // Check before fetching artwork and again in the final catalogue transaction in case a lookup finished in between.
    internal Task<bool> RejectSupersededAsync(long fileId, TagEdit edit, CancellationToken token) =>
        _writer.ExecuteAsync(c => RejectSuperseded(c, fileId, edit, FingerprintIdentity(c, fileId),
            _time.GetUtcNow().ToUnixTimeMilliseconds()), token);

    internal async Task<ApplyResult> PlanAsync(long fileId, TagEdit edit, string? summary, CancellationToken cancellationToken, bool automatic)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await PlanUnderGateAsync(fileId, edit, summary, cancellationToken, automatic).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<ApplyResult> PlanUnderGateAsync(long fileId, TagEdit edit, string? summary, CancellationToken cancellationToken, bool automatic)
    {
        var editPlan = await ReadEditAsync(fileId, edit, cancellationToken).ConfigureAwait(false);
        if (editPlan is null)
            return ApplyResult.Superseded;

        var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
        var json = JsonSerializer.Serialize(edit, TagEditJson.Default.TagEdit);
        var (outcome, assembled, result) = await _writer.ExecuteAsync(c =>
        {
            var identity = automatic ? FingerprintIdentity(c, fileId) : null;
            if (RejectSuperseded(c, fileId, edit, identity, now))
                return ((IndexOutcome?)null, (IReadOnlyList<long>)Array.Empty<long>(), ApplyResult.Superseded);
            if (editPlan.AlreadyTagged)
            {
                EnrichmentStore.SetOutcome(c, fileId, EnrichmentOutcome.Found, summary, false, now);
                return (null, Array.Empty<long>(), ApplyResult.CatalogueOnly);
            }
            var (indexed, tracks) = QueueEdit(c, fileId, editPlan, json, summary, now, writeTags: identity == null);
            return (indexed, tracks, identity == null ? ApplyResult.Write : ApplyResult.CatalogueOnly);
        }, cancellationToken).ConfigureAwait(false);
        if (outcome != null)
        {
            LibraryIndexer.RaiseEvents(_events, [outcome]);
            LibraryIndexer.RaiseAssembled(_events, assembled);
        }
        return result;
    }

    internal async Task<bool> ApplyAlbumBindingAsync(long releaseId, TagEdit edit, string? summary)
    {
        await _writer.Ready.ConfigureAwait(false);
        await _gate.WaitAsync().ConfigureAwait(false);
        IReadOnlyList<long> files;
        try
        {
            var album = await _writer.Database.ReadAsync(c => AlbumFiles(c, releaseId)).ConfigureAwait(false);
            files = album.Select(f => f.Id).ToArray();
            if (files.Count == 0 || !StorageReady)
                return false;
            // A shared file has only one set of tags and the indexer keeps its separate album links.
            if (album.Any(f => f.Links != 1))
                return false;
            var plans = new List<(long File, EditPlan Plan)>();
            foreach (var fileId in files)
            {
                var plan = await ReadEditAsync(fileId, edit, default).ConfigureAwait(false);
                if (plan is null || !TagWriter.CanWrite(plan.Request.Facts.Container.Container))
                    return false;
                plans.Add((fileId, plan));
            }

            var json = JsonSerializer.Serialize(edit, TagEditJson.Default.TagEdit);
            var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
            var indexed = await _writer.ExecuteAsync(c =>
            {
                if (!album.SequenceEqual(AlbumFiles(c, releaseId)))
                    return null;
                // Keep the local album's identity when reindexing has no existing copy of this edition to merge into.
                c.Execute("""
                    UPDATE release AS local SET mbid=@edition WHERE local.id=@id AND NOT EXISTS (
                        SELECT 1 FROM release tagged WHERE tagged.mbid=@edition
                        AND tagged.album_artist_id=local.album_artist_id AND tagged.title_norm=local.title_norm)
                    """, ("@id", releaseId), ("@edition", edit.ReleaseMbid));
                return plans.Select(item =>
                {
                    c.Execute("""
                        INSERT OR IGNORE INTO enrichment_item(file_id,outcome,created_at,updated_at)
                        VALUES(@file,'found',@now,@now)
                        """, ("@file", item.File), ("@now", now));
                    return QueueEdit(c, item.File, item.Plan, json, summary, now);
                }).ToList();
            }).ConfigureAwait(false);
            if (indexed is null)
                return false;
            LibraryIndexer.RaiseEvents(_events, indexed.Select(i => i.Outcome).ToList());
            LibraryIndexer.RaiseAssembled(_events, indexed.SelectMany(i => i.Assembled).Distinct().ToList());
        }
        finally
        {
            _gate.Release();
        }

        var writable = true;
        foreach (var fileId in files)
            writable &= await RunAsync(fileId, default).ConfigureAwait(false) != RewriteResult.Unwritable;
        return writable;
    }

    /// <summary>
    /// The outcome of planning an owner edit.
    /// </summary>
    /// <param name="Result">
    /// <see cref="ApplyResult.Superseded"/> when the file is gone; <see cref="ApplyResult.CatalogueOnly"/> for a container whose tags cannot be
    /// written; <see cref="ApplyResult.Waiting"/> when the file cannot be read now and the write waits for the access; otherwise
    /// <see cref="ApplyResult.Write"/>.
    /// </param>
    /// <param name="Before">
    /// The tags the library had before the edit (the file with what still waits to be written into it).
    /// </param>
    /// <param name="FromCatalogue">
    /// Whether <paramref name="Before"/> comes from the catalogue because the file cannot be read.
    /// </param>
    internal sealed record OwnerPlan(ApplyResult Result, TagSnapshot? Before, bool FromCatalogue)
    {
        internal WaitingEdit? Waiting { get; init; }
    }

    /// <summary>
    /// An owner edit saved without its file, with what is needed to take it back while the file has none of it.
    /// </summary>
    /// <param name="Written">
    /// The edit as it waits.
    /// </param>
    /// <param name="Earlier">
    /// The edit that waited before it.
    /// </param>
    /// <param name="EarlierState">
    /// The state of the earlier edit.
    /// </param>
    /// <param name="Digest">
    /// The digest of the tags the library read from the file.
    /// </param>
    /// <param name="Facts">
    /// The file.
    /// </param>
    /// <param name="Sha">
    /// The SHA-256 of the file.
    /// </param>
    internal sealed record WaitingEdit(string Written, string? Earlier, string? EarlierState, string? Digest, FileFacts Facts, string? Sha);

    /// <summary>
    /// Saves the owner's tags («Изменить теги») in the library at once and queues the write into the file: the same safe rewrite and folder template as the tags of the enrichment, and the file is no longer enriched on its own.
    /// An edit that still waits to be written (the track plays, the folder grant is gone, the container keeps its tags in the library only)
    /// is merged with the new one, so that no earlier edit is lost. Planning, writing and recovering are serialized.
    /// </summary>
    /// <param name="fileId">
    /// The file.
    /// </param>
    /// <param name="edit">
    /// The owner's tags.
    /// </param>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// The plan.
    /// </returns>
    internal async Task<OwnerPlan> PlanOwnerEditAsync(long fileId, TagEdit edit, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var earlier = await _writer.Database.ReadAsync(c => c.Query(
                "SELECT write_tags, write_state FROM enrichment_item WHERE file_id = @f AND write_tags IS NOT NULL AND (write_state = 'pending' OR write_state IS NULL)",
                r => (Json: r.GetString(0), State: r.GetStringOrNull(1)), ("@f", fileId)).FirstOrDefault(), token).ConfigureAwait(false);
            var pending = earlier.Json is { } json ? JsonSerializer.Deserialize(json, TagEditJson.Default.TagEdit) : null;
            var merged = pending is null ? edit : TagEdit.Merge(pending, edit);
            var fromCatalogue = !StorageReady;
            EditPlan plan;
            TagSnapshot before;
            if (fromCatalogue)
            {
                if (await _writer.Database.ReadAsync(c => CatalogueTags.Read(c, fileId), token).ConfigureAwait(false) is not { } catalogue)
                    return new OwnerPlan(ApplyResult.Superseded, null, true);
                before = catalogue.Tags;
                plan = new EditPlan(new IndexRequest(catalogue.Facts, merged.ApplyTo(catalogue.Tags), catalogue.Sha, Provenance.LocalScan), false);
            }
            else
            {
                if (await ReadEditAsync(fileId, merged, token).ConfigureAwait(false) is not { } read)
                    return new OwnerPlan(ApplyResult.Superseded, null, false);
                var disk = _reader.Read(read.Request.Facts.Path, read.Request.Facts.Container);
                before = pending?.ApplyTo(disk) ?? disk;
                plan = read;
            }

            var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
            var writable = TagWriter.CanWrite(plan.Request.Facts.Container.Container);
            var mergedJson = JsonSerializer.Serialize(merged, TagEditJson.Default.TagEdit);
            var digest = default(string);
            var (outcome, assembled) = await _writer.ExecuteAsync(c =>
            {
                digest = c.Scalar<string>("SELECT tag_digest FROM file WHERE id = @f", ("@f", fileId));
                c.Execute("INSERT OR IGNORE INTO enrichment_item(file_id,outcome,created_at,updated_at) VALUES(@file,'kept',@now,@now)",
                    ("@file", fileId), ("@now", now));
                var indexed = EnrichmentStore.Reindex(c, plan.Request, fileId, now);
                // A container that cannot be written keeps the owner's edit as the overlay of its catalogue values (no write job).
                c.Execute(
                    """
                    UPDATE enrichment_item SET write_state = @state, write_tags = @t, write_target = NULL, write_part = NULL, write_old = NULL,
                        write_sha = NULL, write_old_sha = NULL, write_failures = 0
                    WHERE file_id = @f
                    """,
                    ("@state", writable ? "pending" : null), ("@t", mergedJson), ("@f", fileId));
                EnrichmentStore.SetOutcome(c, fileId, EnrichmentOutcome.Kept, null, false, now);
                return indexed;
            }, token).ConfigureAwait(false);
            LibraryIndexer.RaiseEvents(_events, [outcome]);
            LibraryIndexer.RaiseAssembled(_events, assembled);
            var result = !writable ? ApplyResult.CatalogueOnly : fromCatalogue ? ApplyResult.Waiting : ApplyResult.Write;
            return new OwnerPlan(result, before, fromCatalogue)
            {
                Waiting = fromCatalogue ? new WaitingEdit(mergedJson, earlier.Json, earlier.State, digest, plan.Request.Facts, plan.Request.Sha256) : null,
            };
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Takes back an owner edit that was saved without its file, while it still waits: the library has the tags of before again and the edit
    /// that waited before it, and the file, which has none of it, is not written at all.
    /// </summary>
    /// <param name="fileId">
    /// The file.
    /// </param>
    /// <param name="plan">
    /// The plan of the edit.
    /// </param>
    /// <returns>
    /// <see langword="false"/> when the edit does not wait any more, or the file or the edit changed since: it has to be undone by another edit.
    /// </returns>
    internal async Task<bool> WithdrawOwnerEditAsync(long fileId, OwnerPlan plan)
    {
        if (plan is not { Waiting: { } waiting, Before: { } before })
        {
            return false;
        }

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
            var restored = await _writer.ExecuteAsync(c =>
            {
                if (c.Scalar<long>(
                    """
                    SELECT EXISTS (SELECT 1 FROM enrichment_item e JOIN file f ON f.id = e.file_id WHERE f.id = @f AND e.write_tags = @written
                        AND (e.write_state = 'pending' OR e.write_state IS NULL) AND f.path = @path AND f.size = @size AND f.mtime = @mtime)
                    """, ("@f", fileId), ("@written", waiting.Written), ("@path", waiting.Facts.Path), ("@size", waiting.Facts.Size), ("@mtime", waiting.Facts.MtimeMs)) == 0)
                {
                    return ((IndexOutcome Outcome, IReadOnlyList<long> Assembled)?)null;
                }

                var indexed = EnrichmentStore.Reindex(c, new IndexRequest(waiting.Facts, before, waiting.Sha, Provenance.LocalScan), fileId, now);
                c.Execute("UPDATE file SET tag_digest = @digest WHERE id = @f", ("@digest", waiting.Digest), ("@f", fileId));
                c.Execute("UPDATE enrichment_item SET write_state = @state, write_tags = @t, write_failures = 0, updated_at = @now WHERE file_id = @f",
                    ("@state", waiting.EarlierState), ("@t", waiting.Earlier), ("@now", now), ("@f", fileId));
                return indexed;
            }).ConfigureAwait(false);
            if (restored is not { } done)
            {
                return false;
            }

            LibraryIndexer.RaiseEvents(_events, [done.Outcome]);
            LibraryIndexer.RaiseAssembled(_events, done.Assembled);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static IReadOnlyList<(long Id, int Links)> AlbumFiles(SqliteConnection c, long releaseId) => c.Query("""
        SELECT DISTINCT f.id, (SELECT count(*) FROM track_file links WHERE links.file_id=f.id)
        FROM release l LEFT JOIN release_group g ON g.id=l.release_group_id
        JOIN track t ON t.release_id=l.id JOIN track_file tf ON tf.track_id=t.id JOIN file f ON f.id=tf.file_id
        WHERE l.id=@id AND l.mbid IS NULL AND g.mbid IS NULL AND t.state='active' AND f.publish_state='published'
        ORDER BY f.id
        """, r => (r.GetInt64(0), r.GetInt32(1)), ("@id", releaseId));

    private sealed record EditPlan(IndexRequest Request, bool AlreadyTagged);

    private async Task<EditPlan?> ReadEditAsync(long fileId, TagEdit edit, CancellationToken token)
    {
        var rows = await _writer.Database.ReadAsync(c => c.Query(
            """
            SELECT f.path, f.size, f.mtime, f.sha256, a.source_path, a.sha256, a.mime, a.width, a.height
            FROM file f LEFT JOIN artwork a ON a.id = f.folder_artwork_id WHERE f.id = @f
            """,
            r => (Path: r.GetString(0), Size: r.GetInt64(1), Mtime: r.GetInt64(2), Sha: r.GetStringOrNull(3),
                Folder: r.GetStringOrNull(4) is { } folder ? new FolderArtwork(folder, new ArtworkFacts(r.GetString(5), r.GetString(6), r.GetInt32OrNull(7), r.GetInt32OrNull(8))) : null),
            ("@f", fileId)), token).ConfigureAwait(false);
        if (rows.Count == 0 || !_files.FileExists(rows[0].Path))
            return null;

        var row = rows[0];
        var sniff = _reader.Sniff(row.Path);
        var tags = _reader.Read(row.Path, sniff);
        var request = new IndexRequest(new FileFacts(row.Path, row.Size, row.Mtime, sniff, row.Folder),
            edit.ApplyTo(tags), row.Sha, Provenance.LocalScan);
        return new(request, edit.IsAlreadyIn(tags));
    }

    private static (IndexOutcome Outcome, IReadOnlyList<long> Assembled) QueueEdit(
        SqliteConnection c, long fileId, EditPlan plan, string json, string? summary, long now, bool writeTags = true)
    {
        var indexed = EnrichmentStore.Reindex(c, plan.Request, fileId, now);
        if (writeTags)
        {
            c.Execute(
                """
                UPDATE enrichment_item SET write_state = 'pending', write_tags = @t, write_target = NULL, write_part = NULL, write_old = NULL, write_sha = NULL,
                    write_old_sha = NULL, write_failures = 0
                WHERE file_id = @f
                """,
                ("@t", json), ("@f", fileId));
        }
        EnrichmentStore.SetOutcome(c, fileId, EnrichmentOutcome.Found, summary, false, now);
        return indexed;
    }

    /// <summary>
    /// Writes the tags of one file now, unless the player holds it.
    /// </summary>
    /// <param name="fileId">
    /// The file.
    /// </param>
    /// <param name="cancellationToken">
    /// Gives up.
    /// </param>
    /// <returns>
    /// What became of the write.
    /// </returns>
    public async Task<RewriteResult> RunAsync(long fileId, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var job = await LoadJobAsync(fileId, cancellationToken).ConfigureAwait(false);
            if (job is not { State: "pending" })
            {
                return RewriteResult.NothingToDo;
            }

            if (job.TrackId is { } trackId && _playing.IsInUse(trackId))
            {
                // The player holds the file: it is rewritten after the track changes, and the playback is not interrupted.
                return RewriteResult.Deferred;
            }

            if (!StorageReady)
            {
                return RewriteResult.Deferred;
            }

            return await RewriteAsync(job, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Writes every file that waits for it (after the track of the player changed, and at the start).
    /// </summary>
    /// <param name="cancellationToken">
    /// Gives up.
    /// </param>
    /// <returns>
    /// A task that completes when every waiting file was tried.
    /// </returns>
    public async Task RunWaitingAsync(CancellationToken cancellationToken)
    {
        await _writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        var waiting = await _writer.Database.ReadAsync(c => c.Query("SELECT file_id FROM enrichment_item WHERE write_state = 'pending' ORDER BY file_id", r => r.GetInt64(0)), cancellationToken).ConfigureAwait(false);
        foreach (var fileId in waiting)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await RunAsync(fileId, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Finishes or undoes the rewrites a killed process left, so that every file is whole again. It runs once the collection can be
    /// read: with the volume unmounted every file would look gone and the journal would be wrongly closed.
    /// </summary>
    /// <param name="cancellationToken">
    /// Gives up.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the collection was readable and every journal row is settled; <see langword="false"/> when it has to be tried again.
    /// </returns>
    public async Task<bool> RecoverAsync(CancellationToken cancellationToken)
    {
        await _writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        if (!StorageReady)
        {
            return false;
        }

        var open = await _writer.Database.ReadAsync(c => c.Query("SELECT file_id FROM enrichment_item WHERE write_state IN ('copying', 'swapped') ORDER BY file_id", r => r.GetInt64(0)), cancellationToken).ConfigureAwait(false);
        foreach (var fileId in open)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (await LoadJobAsync(fileId, cancellationToken).ConfigureAwait(false) is { } job)
                {
                    await _scanGate.RunAsync(async () =>
                    {
                        await SettleAsync(job, cancellationToken).ConfigureAwait(false);
                        return true;
                    }, cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                _gate.Release();
            }
        }

        return open.Count == 0 || await _writer.Database.ReadAsync(c =>
            c.Scalar<long>("SELECT COUNT(*) FROM enrichment_item WHERE write_state IN ('copying', 'swapped')") == 0,
            cancellationToken).ConfigureAwait(false);
    }

    private bool StorageReady => _storage.HasCollectionAccess && _storage.IsMounted;

    private async Task<RewriteResult> RewriteAsync(Job job, CancellationToken cancellationToken)
    {
        var edit = JsonSerializer.Deserialize(job.Tags ?? "{}", TagEditJson.Default.TagEdit) ?? new TagEdit();
        TagSnapshot current;
        string target;
        try
        {
            if (!_files.FileExists(job.Path))
            {
                return RewriteResult.Deferred;
            }

            var sniff = _reader.Sniff(job.Path);
            if (!TagWriter.CanWrite(sniff.Container))
            {
                // The library keeps the identification; the file keeps its tags, as nothing can be written into it.
                await ClearAsync(job.FileId).ConfigureAwait(false);
                return RewriteResult.Unwritable;
            }

            current = _reader.Read(job.Path, sniff);
            target = edit.TargetPath is { } wanted && wanted != job.Path
                && CollectionPaths.IsInLibrary(wanted, CollectionPaths.Library(_storage.CollectionRoot), checkLinks: false)
                ? FreePath(wanted, job.Path)
                : edit.TargetPath is not null ? job.Path : TargetOf(job.Path, current, edit.ApplyTo(current));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogInformation("The file of an enriched track could not be read ({ErrorType}); the rewrite waits.", exception.GetType().Name);
            return RewriteResult.Deferred;
        }

        if (target == job.Path && edit.IsAlreadyIn(current))
        {
            await ClearAsync(job.FileId).ConfigureAwait(false);
            return RewriteResult.Done;
        }

        var part = HiddenName(target, PartSuffix);
        await SaveJournalAsync(job.FileId, "copying", target, part, null, null, null).ConfigureAwait(false);
        _crash.Reach(CrashPlanned);
        FileStamp originalStamp;
        string originalSha;
        string copySha;
        try
        {
            _files.CreateDirectory(Path.GetDirectoryName(target)!);
            _files.Delete(part);
            originalStamp = _files.GetStamp(job.Path) ?? throw new FileNotFoundException(null, job.Path);
            _files.Copy(job.Path, part, null, cancellationToken);
            originalSha = _files.ComputeSha256(job.Path);
            if (_files.ComputeSha256(part) != originalSha)
            {
                throw new IOException("The copy differs from the file.");
            }

            _tagWriter.Write(part, edit, job.Path);
            var back = _reader.Read(part, _reader.Sniff(part));
            if (!edit.IsAlreadyIn(back) || back.ProblemCode is not null || back.ReadInterrupted)
            {
                throw new IOException("The copy does not carry the new tags.");
            }

            copySha = _files.ComputeSha256(part);
            await SaveJournalAsync(job.FileId, "copying", target, part, null, copySha, originalSha).ConfigureAwait(false);
            _crash.Reach(CrashCopied);
        }
        catch (DocumentNameRejectedException exception)
        {
            _logger.LogWarning(exception, "MD-001 The provider cannot preserve the tag rewrite filename.");
            DeleteQuietly(part);
            await ClearAsync(job.FileId).ConfigureAwait(false);
            return RewriteResult.Unwritable;
        }
        catch (TagsNotWritableException)
        {
            DeleteQuietly(part);
            await ClearAsync(job.FileId).ConfigureAwait(false);
            return RewriteResult.Unwritable;
        }
        catch (OperationCanceledException)
        {
            // The stop of a background job: the copy goes, the write stays queued for the next run in this process or the next.
            DeleteQuietly(part);
            await SaveJournalAsync(job.FileId, "pending", null, null, null, null, null).ConfigureAwait(false);
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogInformation("The copy with the new tags could not be made ({ErrorType}); it is tried again later.", exception.GetType().Name);
            DeleteQuietly(part);
            return await FailedAsync(job.FileId).ConfigureAwait(false);
        }

        // The player may have started the track while the copy was made. The file is not replaced under it.
        if (job.TrackId is { } trackId && _playing.IsInUse(trackId))
        {
            DeleteQuietly(part);
            await SaveJournalAsync(job.FileId, "pending", null, null, null, null, null).ConfigureAwait(false);
            return RewriteResult.Deferred;
        }

        // The scanner does not list the collection between the move and the reindex: it would take the new path for a new track.
        return await _scanGate.RunAsync(async () =>
        {
            try
            {
                // Record both hashes before moving anything. The storage adapter journals the delete
                // and rename separately when the document provider cannot replace an existing name.
                var samePath = target == job.Path;
                await SaveJournalAsync(job.FileId, "swapped", target, part, samePath ? null : job.Path, copySha, originalSha).ConfigureAwait(false);
                _crash.Reach(CrashSwapped);
                if (_files.GetStamp(job.Path) != originalStamp)
                {
                    DeleteQuietly(part);
                    await SaveJournalAsync(job.FileId, "pending", null, null, null, null, null).ConfigureAwait(false);
                    return RewriteResult.Deferred;
                }
                if (samePath)
                {
                    _files.Replace(part, target, copySha, originalSha);
                }
                else
                {
                    _files.Move(part, target);
                }

                _crash.Reach(CrashRenamed);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _logger.LogInformation("The copy could not take its place ({ErrorType}); the file stays as it was.", exception.GetType().Name);
                await SettleAsync((await LoadJobAsync(job.FileId, cancellationToken).ConfigureAwait(false))!, cancellationToken).ConfigureAwait(false);
                return RewriteResult.Deferred;
            }

            await CompleteAsync((await LoadJobAsync(job.FileId, cancellationToken).ConfigureAwait(false))!, cancellationToken).ConfigureAwait(false);
            return RewriteResult.Done;
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// A try of the copy failed: it is made again later, and given up after a few tries (a refusal that does not pass).
    /// </summary>
    private async Task<RewriteResult> FailedAsync(long fileId)
    {
        var failures = await _writer.ExecuteAsync(c =>
        {
            c.Execute(
                """
                UPDATE enrichment_item SET write_state = 'pending', write_target = NULL, write_part = NULL, write_old = NULL, write_sha = NULL, write_old_sha = NULL,
                    write_failures = write_failures + 1
                WHERE file_id = @f
                """,
                ("@f", fileId));
            return c.Scalar<long>("SELECT write_failures FROM enrichment_item WHERE file_id = @f", ("@f", fileId));
        }).ConfigureAwait(false);
        if (failures >= MaxFailures)
        {
            _logger.LogWarning("{Code} The tags of a file could not be written after {Tries} tries; the file keeps its tags.", "MD-001", failures);
            await ClearAsync(fileId).ConfigureAwait(false);
            return RewriteResult.Unwritable;
        }

        return RewriteResult.Deferred;
    }

    private async Task SettleAsync(Job job, CancellationToken cancellationToken)
    {
        var target = job.Target ?? job.Path;
        try
        {
            if (job.State == "swapped")
            {
                // The copy is finished and was on its way to its place: it goes on when it can be recognised, and nothing else is guessed.
                try
                {
                    if (_files.FileExists(target) && job.JournalSha is not null && _files.ComputeSha256(target) == job.JournalSha)
                    {
                        await CompleteAsync(job, cancellationToken).ConfigureAwait(false);
                        return;
                    }

                    if (job.Old is null && job.Part is not null && !_files.FileExists(job.Part) && job.JournalSha is not null
                        && _files.FileExists(target) && _files.ComputeSha256(target) != job.OldSha)
                    {
                        // A complete replacement may have been rescued under a suffix. Never apply the old edit to a foreign file.
                        var verified = _files.List(Path.GetDirectoryName(target)!).FirstOrDefault(entry =>
                            !entry.IsDirectory && DocumentRenameJournal.IsSuffixed(entry.Path, target)
                            && _files.ComputeSha256(entry.Path) == job.JournalSha);
                        if (verified is null) await ClearAsync(job.FileId).ConfigureAwait(false);
                        else
                        {
                            await SaveJournalAsync(job.FileId, "swapped", verified.Path, job.Part, null, job.JournalSha, job.OldSha).ConfigureAwait(false);
                            await CompleteAsync(job with { Target = verified.Path }, cancellationToken).ConfigureAwait(false);
                        }
                        return;
                    }

                    if (job.Part is not null && job.JournalSha is not null && _files.FileExists(job.Part) && _files.ComputeSha256(job.Part) == job.JournalSha)
                    {
                        if (job.Old is null)
                        {
                            var originalHash = _files.FileExists(target) ? _files.ComputeSha256(target) : string.Empty;
                            if (originalHash.Length > 0 && job.OldSha is not null && originalHash != job.OldSha)
                                throw new IOException("The original changed during the rewrite.");
                            _files.Replace(job.Part, target, job.JournalSha, originalHash);
                        }
                        else if (!_files.FileExists(target))
                        {
                            _files.Move(job.Part, target);
                        }
                        else
                        {
                            throw new IOException("The new place of the file is taken.");
                        }

                        await CompleteAsync(job, cancellationToken).ConfigureAwait(false);
                        return;
                    }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    if (!_files.FileExists(job.Path)) throw;
                    _logger.LogInformation("The copy could not be placed ({ErrorType}); the original stays and the write is tried again later.", exception.GetType().Name);
                }
            }

            // Nothing of the library was touched, or the copy cannot be finished: the half-made copy goes, the original is whole where it was.
            if (job.Part is not null)
            {
                _files.Delete(job.Part);
            }

            if (!_files.FileExists(job.Path))
            {
                // The volume is readable and the file is not on it: there is nothing to rewrite, and the scanner reports it as missing.
                await ClearAsync(job.FileId).ConfigureAwait(false);
                return;
            }

            await SaveJournalAsync(job.FileId, "pending", null, null, null, null, null).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The row stays: the next start settles it again.
            _logger.LogWarning("{Code} A file rewrite could not be settled ({ErrorType}).", "MD-001", exception.GetType().Name);
        }
    }

    private async Task CompleteAsync(Job job, CancellationToken cancellationToken)
    {
        var target = job.Target ?? job.Path;
        var stamp = _files.GetStamp(target) ?? throw new FileNotFoundException("The rewritten file is gone.", target);
        var sniff = _reader.Sniff(target);
        var tags = _reader.Read(target, sniff);
        var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
        var folder = await _writer.Database.ReadAsync(c => c.Query(
            "SELECT a.source_path, a.sha256, a.mime, a.width, a.height FROM file f JOIN artwork a ON a.id = f.folder_artwork_id WHERE f.id = @f",
            r => new FolderArtwork(r.GetString(0), new ArtworkFacts(r.GetString(1), r.GetString(2), r.GetInt32OrNull(3), r.GetInt32OrNull(4))), ("@f", job.FileId)), cancellationToken).ConfigureAwait(false);
        var request = new IndexRequest(new FileFacts(target, stamp.Size, stamp.MtimeMs, sniff, folder.FirstOrDefault()), tags, job.JournalSha ?? _files.ComputeSha256(target),
            Provenance.LocalScan, ReplacesFileId: job.FileId);

        // The journal stays until the old file is gone: a start after a kill finds it and finishes the job.
        var (outcome, assembled) = await _writer.ExecuteAsync(c => EnrichmentStore.Reindex(c, request, job.FileId, now), cancellationToken).ConfigureAwait(false);
        LibraryIndexer.RaiseEvents(_events, [outcome]);
        LibraryIndexer.RaiseAssembled(_events, assembled);
        _crash.Reach(CrashIndexed);

        var changed = new List<string> { target };
        var cleared = true;
        if (job.Old is { } gone && gone != target)
        {
            try
            {
                if (_files.FileExists(gone))
                {
                    // Only the file the rewrite replaced is deleted: another file may have arrived at that path since.
                    if (job.OldSha is not null && _files.ComputeSha256(gone) == job.OldSha)
                    {
                        _files.Delete(gone);
                        changed.Add(gone);
                        _files.DeleteDirectoryIfEmpty(Path.GetDirectoryName(gone)!);
                    }
                    else
                    {
                        _logger.LogInformation("The old path of a rewritten file holds another file now; it is left alone.");
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                cleared = false;
                _logger.LogInformation("The old file of a rewrite could not be deleted ({ErrorType}); the next start deletes it.", exception.GetType().Name);
            }
        }

        if (cleared)
        {
            await ClearAsync(job.FileId).ConfigureAwait(false);
        }

        _media.NotifyChanged(changed);
    }

    private string TargetOf(string path, TagSnapshot before, TagSnapshot after)
    {
        var root = CollectionPaths.Library(_storage.CollectionRoot);
        var oldRelative = LibraryLayout.GetRelativePath(LayoutFor(path, before));
        var newRelative = LibraryLayout.GetRelativePath(LayoutFor(path, after));
        if (oldRelative == newRelative || !CollectionPaths.IsInLibrary(path, root, checkLinks: false))
        {
            return path;
        }

        return FreePath(Path.Combine(root, newRelative), path);
    }

    /// <summary>
    /// The place of a moved file: existing folders keep the spelling the storage gives them, and a name that differs from the
    /// file's own only in letter case keeps the file where it is.
    /// </summary>
    /// <param name="wanted">
    /// Path by the new tags.
    /// </param>
    /// <param name="path">
    /// Current path of the file.
    /// </param>
    /// <returns>
    /// The path the file takes; <paramref name="path"/> when it stays.
    /// </returns>
    private string FreePath(string wanted, string path)
    {
        // The shared storage ignores letter case: the new name would be the file itself, and a folder spelled otherwise is the same folder.
        var root = CollectionPaths.Library(_storage.CollectionRoot);
        wanted = Path.Combine(new CasePath(_files, root).DirectoryPath(Path.GetDirectoryName(wanted)!), Path.GetFileName(wanted));
        if (string.Equals(wanted, path, StringComparison.OrdinalIgnoreCase))
            return path;
        return LibraryLayout.NextFreePath(wanted, candidate =>
            !string.Equals(candidate, path, StringComparison.OrdinalIgnoreCase) && _files.FileExists(candidate));
    }

    private static LayoutRequest LayoutFor(string path, TagSnapshot tags)
    {
        var descriptor = TrackDescriptor.From(path, tags);
        return new LayoutRequest(descriptor.Artists[0].Name, descriptor.Title, Path.GetExtension(path), descriptor.AlbumArtist.Name, tags.Album, tags.Year,
            tags.TrackNumber, tags.DiscNumber, tags.DiscTotal ?? 1);
    }

    private static string HiddenName(string target, string suffix)
    {
        return Path.Combine(Path.GetDirectoryName(target) ?? string.Empty, "." + Path.GetFileName(target) + suffix);
    }

    private void DeleteQuietly(string path)
    {
        try
        {
            _files.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(exception, "{Path} could not be deleted.", path);
        }
    }

    private async Task<Job?> LoadJobAsync(long fileId, CancellationToken cancellationToken)
    {
        var rows = await _writer.Database.ReadAsync(c => c.Query(
            """
            SELECT i.file_id, f.path, f.sha256, i.write_state, i.write_tags, i.write_target, i.write_part, i.write_old, i.write_sha, i.write_old_sha,
                (SELECT tf.track_id FROM track_file tf WHERE tf.file_id = i.file_id ORDER BY tf.is_primary DESC, tf.track_id LIMIT 1)
            FROM enrichment_item i JOIN file f ON f.id = i.file_id WHERE i.file_id = @f AND i.write_state IS NOT NULL
            """,
            r => new Job(r.GetInt64(0), r.GetString(1), r.GetStringOrNull(2), r.GetString(3), r.GetStringOrNull(4), r.GetStringOrNull(5), r.GetStringOrNull(6),
                r.GetStringOrNull(7), r.GetStringOrNull(8), r.GetStringOrNull(9), r.GetInt64OrNull(10)),
            ("@f", fileId)), cancellationToken).ConfigureAwait(false);
        return rows.Count == 0 ? null : rows[0];
    }

    private Task SaveJournalAsync(long fileId, string state, string? target, string? part, string? old, string? sha, string? oldSha)
    {
        return _writer.ExecuteAsync(c => c.Execute(
            "UPDATE enrichment_item SET write_state = @s, write_target = @t, write_part = @p, write_old = @o, write_sha = @h, write_old_sha = @oh WHERE file_id = @f",
            ("@s", state), ("@t", target), ("@p", part), ("@o", old), ("@h", sha), ("@oh", oldSha), ("@f", fileId)));
    }

    private Task ClearAsync(long fileId)
    {
        return _writer.ExecuteAsync(c => c.Execute(
            "UPDATE enrichment_item SET write_state = NULL, write_tags = NULL, write_target = NULL, write_part = NULL, write_old = NULL, write_sha = NULL, write_old_sha = NULL, write_failures = 0 WHERE file_id = @f",
            ("@f", fileId)));
    }

    /// <summary>
    /// A file with a rewrite in progress. <paramref name="JournalSha"/> is the hash of the finished copy, which is how a restart recognises
    /// it; <paramref name="Sha"/> is the hash the library has for the file's old content.
    /// </summary>
    private sealed record Job(long FileId, string Path, string? Sha, string State, string? Tags, string? Target, string? Part, string? Old, string? JournalSha, string? OldSha, long? TrackId);
}
