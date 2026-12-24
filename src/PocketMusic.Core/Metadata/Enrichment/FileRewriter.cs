using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.DataSafety.Backup;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Library.Layout;
using PocketMusic.Core.Library.Scanning;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;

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
    /// The disk has no room for the copy. The tags are in the library, and the write waits for the room without using its tries up.
    /// </summary>
    NoSpace,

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
public sealed partial class FileRewriter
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
    private const long CoverReserve = 2L * 1024 * 1024;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _passes = new();
    private Task _pass = Task.CompletedTask;
    private Task? _nextPass;
    private readonly CollectionScanGate _scanGate;
    private readonly IUploadingFiles? _uploads;
    private readonly M3u8Exporter? _playlists;
    private readonly SavedPictures? _pictures;
    private readonly string _stage;
    private readonly PlaybackFileLeases? _leases;
    private readonly PreviousCopies _originals;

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
    /// <param name="uploads">
    /// The files peers receive now: they are rewritten later.
    /// </param>
    /// <param name="playlists">
    /// The playlist files in the collection, which name the files by their paths.
    /// </param>
    /// <param name="pictureFolder">
    /// The private folder where the pictures a change of an album takes out of the files are kept for its undo, and where the files with their new tags are
    /// made; without it no picture is changed.
    /// </param>
    /// <param name="leases">
    /// The files the player has open or prepared: they are neither replaced nor removed under it.
    /// </param>
    public FileRewriter(LibraryDbWriter writer, IPublishFileSystem files, TagReader reader, TagWriter tagWriter, IMediaIndexNotifier media, LibraryEvents events,
        IStorageAccess storage, ICrashPoint crash, IPlayingTracks playing, TimeProvider time, ILogger<FileRewriter> logger,
        CollectionScanGate? scanGate = null, IUploadingFiles? uploads = null, M3u8Exporter? playlists = null,
        string? pictureFolder = null, PlaybackFileLeases? leases = null)
    {
        _leases = leases;
        _pictures = pictureFolder is null ? null : new SavedPictures(pictureFolder, files);
        _stage = Path.Combine(pictureFolder ?? Path.Combine(Path.GetTempPath(), "pocketmusic-rewrite"), "copies");
        _uploads = uploads;
        _playlists = playlists;
        _scanGate = scanGate ?? new CollectionScanGate();
        _writer = writer;
        _files = CollectionFileSystem.Of(files, storage);
        _reader = reader;
        _tagWriter = tagWriter;
        _media = media;
        _events = events;
        _storage = storage;
        _crash = crash;
        _playing = playing;
        _time = time;
        _logger = logger;
        _originals = new PreviousCopies(writer, files, storage, crash, time, logger);
    }

    /// <summary>
    /// The most the store of previous copies may hold; a change whose originals do not fit waits.
    /// </summary>
    internal long PreviousCopiesLimit
    {
        get => _originals.Limit;
        set => _originals.Limit = value;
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

    internal async Task<ApplyResult> PlanAsync(long fileId, TagEdit edit, string? summary, CancellationToken cancellationToken, bool automatic, string? source = null)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await PlanUnderGateAsync(fileId, edit, summary, cancellationToken, automatic, source).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<ApplyResult> PlanUnderGateAsync(long fileId, TagEdit edit, string? summary, CancellationToken cancellationToken, bool automatic, string? source)
    {
        await SettleFirstAsync(fileId, cancellationToken).ConfigureAwait(false);
        source ??= await SourceOfAsync(fileId, cancellationToken).ConfigureAwait(false);
        edit = await WithOwnWordsAsync(fileId, edit, cancellationToken).ConfigureAwait(false);
        var editPlan = source is null ? null : await ReadEditAsync(fileId, edit, cancellationToken).ConfigureAwait(false);
        if (editPlan is null)
            return ApplyResult.Superseded;
        if (_files.ComputeSha256(editPlan.Request.Facts.Path) != source)
        {
            // The edition was found for the file that was here before. The scanner reads this one, and it is looked up by itself.
            await ReadAgainAsync(fileId).ConfigureAwait(false);
            return ApplyResult.Superseded;
        }

        var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
        var json = JsonSerializer.Serialize(edit, TagEditJson.Default.TagEdit);
        var (outcome, assembled, result) = await _writer.ExecuteAsync(c =>
        {
            if (!IsOf(c, fileId, source!))
                return ((IndexOutcome?)null, (IReadOnlyList<long>)Array.Empty<long>(), ApplyResult.Superseded);
            var identity = automatic ? FingerprintIdentity(c, fileId) : null;
            if (automatic && c.Scalar<long>($"SELECT EXISTS (SELECT 1 FROM file f WHERE f.id = @f AND {AlbumChangeRules.OwnerKeeps})", ("@f", fileId)) == 1)
            {
                // The owner decided about the names while they were looked up.
                EnrichmentStore.SetOutcome(c, fileId, EnrichmentOutcome.Kept, null, false, now);
                return ((IndexOutcome?)null, (IReadOnlyList<long>)Array.Empty<long>(), ApplyResult.Superseded);
            }

            if (RejectSuperseded(c, fileId, edit, identity, now))
                return ((IndexOutcome?)null, (IReadOnlyList<long>)Array.Empty<long>(), ApplyResult.Superseded);
            if (editPlan.AlreadyTagged)
            {
                EnrichmentStore.SetOutcome(c, fileId, EnrichmentOutcome.Found, summary, false, now);
                return (null, Array.Empty<long>(), ApplyResult.CatalogueOnly);
            }
            var (indexed, tracks) = QueueEdit(c, fileId, editPlan, json, summary, now, source!, writeTags: identity == null);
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
            var plans = new List<(long File, EditPlan Plan, string Source, string Json)>();
            foreach (var fileId in files)
            {
                await SettleFirstAsync(fileId, default).ConfigureAwait(false);
                var source = await SourceOfAsync(fileId, default).ConfigureAwait(false);
                var own = await WithOwnWordsAsync(fileId, edit, default).ConfigureAwait(false);
                var plan = source is null ? null : await ReadEditAsync(fileId, own, default).ConfigureAwait(false);
                if (plan is null || !TagWriter.CanWrite(plan.Request.Facts.Container.Container))
                    return false;
                if (_files.ComputeSha256(plan.Request.Facts.Path) != source)
                {
                    await ReadAgainAsync(fileId).ConfigureAwait(false);
                    return false;
                }

                plans.Add((fileId, plan, source!, JsonSerializer.Serialize(own, TagEditJson.Default.TagEdit)));
            }

            var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
            var indexed = await _writer.ExecuteAsync(c =>
            {
                if (!album.SequenceEqual(AlbumFiles(c, releaseId)) || !plans.TrueForAll(p => IsOf(c, p.File, p.Source)))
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
                    return QueueEdit(c, item.File, item.Plan, item.Json, summary, now, item.Source);
                }).ToList();
            }).ConfigureAwait(false);
            if (indexed is null)
                return false;
            LibraryIndexer.RaiseEvents(_events, indexed.Select(i => i.Outcome).ToList());
            LibraryIndexer.RaiseAssembled(_events, indexed.SelectMany(i => i.Assembled).Distinct().ToList());
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogInformation($"An album could not be bound to its edition ({exception.GetType().Name}).");
            return false;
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
    /// <summary>
    /// A correction the owner made on another device: whether it may still be written over what is here, and what is noted with it. Both run in the
    /// transaction that puts it into the library.
    /// </summary>
    internal sealed record EditWatch(Func<SqliteConnection, long, bool> Allows, Action<SqliteConnection, long> Done);

    internal sealed record OwnerPlan(ApplyResult Result, TagSnapshot? Before, bool FromCatalogue)
    {
        internal WaitingEdit? Waiting { get; init; }

        /// <summary>
        /// Where the file was when the edit was planned, after an earlier write of it was finished.
        /// </summary>
        public string? Path { get; init; }

        /// <summary>
        /// The cover of before, as the part of an edit that puts it back; <see langword="null"/> when it is not known.
        /// </summary>
        public TagEdit? Cover { get; init; }
    }

    /// <summary>
    /// An owner edit with what is needed to take it back while the file has none of it.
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
    internal sealed record WaitingEdit(string Written, string? Earlier, string? EarlierState, string? Digest, FileFacts Facts, string? Sha)
    {
        /// <summary>
        /// Whether the earlier edit belongs to the automatic work and waits for its conditions.
        /// </summary>
        public bool EarlierAutomatic { get; init; }

        /// <summary>
        /// The bytes the earlier edit was made for.
        /// </summary>
        public string? EarlierSource { get; init; }

        /// <summary>
        /// The revision of the owner's edits before this one; 0 when the owner never edited the file.
        /// </summary>
        public long EarlierRevision { get; init; }

        /// <summary>
        /// Whether the owner had chosen the cover of the file before this edit.
        /// </summary>
        public bool EarlierCover { get; init; }

        /// <summary>
        /// How the enrichment had ended before this edit, or <see langword="null"/> when it had no record of the file.
        /// </summary>
        public string? EarlierOutcome { get; init; }

        /// <summary>
        /// The words of the owner no file had before this edit.
        /// </summary>
        public string? EarlierWords { get; init; }

        /// <summary>
        /// When the tags were corrected before, for the sync with another device.
        /// </summary>
        public Sync.SyncChanges.Note? EarlierNote { get; init; }

        /// <summary>
        /// The SHA-256 of the file those words were for.
        /// </summary>
        public string? EarlierWordsSource { get; init; }

        /// <summary>
        /// The same as the file keeps it.
        /// </summary>
        public string EarlierCoarse { get; init; } = "pending";
    }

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
    /// <param name="keepCover">
    /// Saves the front cover of the file at the path it is given, with the tags it was read with, for the undo of a new one.
    /// </param>
    /// <param name="watch">
    /// What an edit of another device brings with it.
    /// </param>
    /// <returns>
    /// The plan.
    /// </returns>
    internal async Task<OwnerPlan> PlanOwnerEditAsync(long fileId, TagEdit edit, CancellationToken token, Func<string, TagSnapshot, TagEdit?>? keepCover = null,
        EditWatch? watch = null)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await PlanOwnerEditUnderGateAsync(fileId, edit, (c, file, now) => OwnerEdits.Record(c, file, now, edit.CoverPath is not null), null, token, keepCover, watch)
                .ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    // record: what else the same transaction saves. source: the bytes the edit is for, when it may go into no others.
    private async Task<OwnerPlan> PlanOwnerEditUnderGateAsync(long fileId, TagEdit edit, Action<SqliteConnection, long, long> record, string? source, CancellationToken token,
        Func<string, TagSnapshot, TagEdit?>? keepCover = null, EditWatch? watch = null)
    {
        await SettleFirstAsync(fileId, token).ConfigureAwait(false);
        var earlier = await _writer.Database.ReadAsync(c => c.Query(
            """
            SELECT write_tags, write_state, write_automatic, write_source FROM enrichment_item
            WHERE file_id = @f AND write_tags IS NOT NULL AND (write_state = 'pending' OR write_state IS NULL)
            """,
            r => (Json: r.GetString(0), State: r.GetStringOrNull(1), Automatic: r.GetBoolean(2), Source: r.GetStringOrNull(3)), ("@f", fileId)).FirstOrDefault(), token).ConfigureAwait(false);
        var pending = TagEdit.Parse(earlier.Json);
        var fromCatalogue = !StorageReady;
        var (stale, staleFix) = (earlier.Json is not null && pending is null, false);
        var owner = source is null;
        var words = default((string? Tags, string? Source, string? Read));
        if (owner)
        {
            words = await _writer.Database.ReadAsync(c => c.Query(
                "SELECT o.edit_tags, o.edit_source, f.sha256 FROM file f LEFT JOIN owner_edit o ON o.file_id = f.id WHERE f.id = @f",
                r => (r.GetStringOrNull(0), r.GetStringOrNull(1), r.GetStringOrNull(2)), ("@f", fileId)).FirstOrDefault(), token).ConfigureAwait(false);
            source = fromCatalogue ? words.Read : await HashOfAsync(fileId, token).ConfigureAwait(false);
            if (pending is not null && (pending.Tidy || earlier.Source is not null) && !fromCatalogue && earlier.Source != source)
            {
                // What waits is for the bytes it was decided from, and the file that is there now is another one: a fix of names is over. What the owner
                // wrote before goes along when the library has read this very file as the same track.
                (stale, staleFix) = (true, pending.Tidy);
                pending = words.Read == source ? TagEdit.Parse(words.Tags) : null;
            }
        }

        // Without the folder a fix that waits keeps the bytes it was decided from, whatever the library knows of the file now.
        var bound = owner && fromCatalogue && pending is { Tidy: true } ? earlier.Source : source;

        // What was before the edit, on top of the tags in the file.
        var known = await _writer.Database.ReadAsync(c => CatalogueTags.OnlyHere(c, fileId), token).ConfigureAwait(false);
        known = known is null ? pending : pending is null ? known : TagEdit.Merge(known, pending);
        var merged = known is null ? edit : TagEdit.Merge(known, edit);
        EditPlan plan;
        TagSnapshot before;
        var disk = default(TagSnapshot);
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
            disk = ReadTags(read.Request.Facts.Path, read.Request.Facts.Container);
            before = known?.ApplyTo(disk) ?? disk;
            plan = read;
        }

        // The picture of before is the one that still waits for the file, while it is there, or else the one in the file.
        var cover = edit.CoverPath is null ? null
            : pending is { SetsCover: true } && SavedPictures.Renew(pending.PicturePaths, _time.GetUtcNow().UtcDateTime) ? pending
            : disk is null ? null : keepCover?.Invoke(plan.Request.Facts.Path, disk);
        var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
        var writable = TagWriter.CanWrite(plan.Request.Facts.Container.Container);
        var mergedJson = JsonSerializer.Serialize(merged, TagEditJson.Default.TagEdit);
        var digest = default(string);
        var revision = 0L;
        var ownCover = false;
        var (former, coarse) = (default(string), "pending");
        var isAllowed = true;
        var noted = default(Sync.SyncChanges.Note);
        var (outcome, assembled) = await _writer.ExecuteAsync(c =>
        {
            if (watch?.Allows(c, fileId) == false)
            {
                isAllowed = false;
                return default;
            }

            noted = Sync.SyncChanges.TagsOf(c, fileId);
            digest = c.Scalar<string>("SELECT tag_digest FROM file WHERE id = @f", ("@f", fileId));
            revision = OwnerEdits.RevisionOf(c, fileId);
            ownCover = c.Scalar<long?>("SELECT cover FROM owner_edit WHERE file_id = @f", ("@f", fileId)) == 1;
            former = c.Scalar<string>("SELECT outcome FROM enrichment_item WHERE file_id = @f", ("@f", fileId));
            coarse = c.Scalar<string>("SELECT enrichment_state FROM file WHERE id = @f", ("@f", fileId)) ?? coarse;
            c.Execute("INSERT OR IGNORE INTO enrichment_item(file_id,outcome,created_at,updated_at) VALUES(@file,'kept',@now,@now)",
                ("@file", fileId), ("@now", now));
            if (staleFix)
            {
                c.Execute("DELETE FROM tidy_name WHERE file_id = @f AND state = 'fixed'", ("@f", fileId));
            }

            var indexed = EnrichmentStore.Reindex(c, plan.Request, fileId, now);
            // A container that cannot be written keeps the owner's edit as the overlay of its catalogue values (no write job).
            c.Execute(
                """
                UPDATE enrichment_item SET write_state = @state, write_tags = @t, write_target = NULL, write_part = NULL, write_old = NULL,
                    write_sha = NULL, write_old_sha = NULL, write_failures = 0, write_automatic = 0, write_source = @source
                WHERE file_id = @f
                """,
                ("@state", writable ? "pending" : null), ("@t", mergedJson), ("@source", bound), ("@f", fileId));
            EnrichmentStore.SetOutcome(c, fileId, EnrichmentOutcome.Kept, null, false, now);
            record(c, fileId, now);
            if (owner)
            {
                // Kept apart from what it is merged with: a fix may come to nothing and an identification may be replaced, the words of the owner stay.
                // An earlier version kept them for a file that takes no tags in the overlay alone.
                var former = words.Tags ?? (!writable && revision > 0 ? earlier.Json : null);
                var own = (fromCatalogue || pending is not null) && TagEdit.Parse(former) is { } written ? TagEdit.Merge(written, edit) : edit;
                OwnerEdits.Keep(c, fileId, JsonSerializer.Serialize(own, TagEditJson.Default.TagEdit), source);
                // A cover, a year or a number alone is no correction of what the sync carries.
                if (edit.Title is not null || edit.Artist is not null || edit.Album is not null || edit.AlbumArtist is not null)
                    Sync.SyncChanges.Decided(c, Sync.SyncChanges.Tags, fileId, now);
            }

            watch?.Done(c, fileId);
            return indexed;
        }, token).ConfigureAwait(false);
        if (!isAllowed)
        {
            return new OwnerPlan(ApplyResult.Superseded, null, fromCatalogue);
        }

        LibraryIndexer.RaiseEvents(_events, [outcome]);
        LibraryIndexer.RaiseAssembled(_events, assembled);
        var result = !writable ? ApplyResult.CatalogueOnly : fromCatalogue ? ApplyResult.Waiting : ApplyResult.Write;
        return new OwnerPlan(result, before, fromCatalogue)
        {
            Path = plan.Request.Facts.Path, Cover = cover,
            Waiting = !stale ? new WaitingEdit(mergedJson, earlier.Json, earlier.State, digest, plan.Request.Facts, plan.Request.Sha256)
            {
                EarlierAutomatic = earlier.Automatic, EarlierSource = earlier.Source, EarlierRevision = revision, EarlierCover = ownCover, EarlierOutcome = former, EarlierCoarse = coarse,
                EarlierWords = words.Tags, EarlierWordsSource = words.Source, EarlierNote = noted,
            } : null,
        };
    }

    /// <summary>
    /// Takes back an owner edit while it still waits for its file: the library has the tags of before again and the edit that waited before it, and the
    /// file, which has none of it, is not written at all.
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
                c.Execute(
                    """
                    UPDATE enrichment_item SET write_state = @state, write_tags = @t, write_automatic = @auto, write_source = @source, write_failures = 0,
                        updated_at = @now
                    WHERE file_id = @f
                    """,
                    ("@state", waiting.EarlierState), ("@t", waiting.Earlier), ("@auto", waiting.EarlierAutomatic ? 1 : 0), ("@source", waiting.EarlierSource),
                    ("@now", now), ("@f", fileId));

                // The edit never happened: the file belongs to the work it belonged to before.
                c.Execute(waiting is { EarlierRevision: 0, EarlierWords: null } ? "DELETE FROM owner_edit WHERE file_id = @f" : "UPDATE owner_edit SET revision = @r, cover = @c WHERE file_id = @f",
                    ("@f", fileId), ("@r", waiting.EarlierRevision), ("@c", waiting.EarlierCover));
                OwnerEdits.Keep(c, fileId, waiting.EarlierWords, waiting.EarlierWordsSource);
                Sync.SyncChanges.PutBack(c, fileId, waiting.EarlierNote);
                c.Execute(waiting.EarlierOutcome is null ? "DELETE FROM enrichment_item WHERE file_id = @f" : "UPDATE enrichment_item SET outcome = @o WHERE file_id = @f",
                    ("@f", fileId), ("@o", waiting.EarlierOutcome));
                c.Execute("UPDATE file SET enrichment_state = @s WHERE id = @f", ("@s", waiting.EarlierCoarse), ("@f", fileId));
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

    // A rewrite whose files are not in order yet is finished before anything new is planned for the file: its journal alone knows where the file of before and
    // the copy are, and the new plan would take its place.
    private async Task SettleFirstAsync(long fileId, CancellationToken token)
    {
        if (!await TrySettleFirstAsync(fileId, token).ConfigureAwait(false))
        {
            throw new IOException("An earlier write of the file is not finished.");
        }
    }

    private async Task<bool> TrySettleFirstAsync(long fileId, CancellationToken token)
    {
        if (await LoadJobAsync(fileId, token).ConfigureAwait(false) is not { State: not "pending" } job)
        {
            return true;
        }

        if (!StorageReady || IsHeld(job))
        {
            return false;
        }

        await _scanGate.RunAsync(() => SettleHeldAsync(job, token), token).ConfigureAwait(false);
        return await LoadJobAsync(fileId, token).ConfigureAwait(false) is null or { State: "pending" };
    }

    // What the owner wrote by hand and the file does not have goes along with an edition: the write of the edition takes the place of theirs. An edition is
    // planned only for the file the library has read as this track, and that is the file the words go into, whatever was known of its bytes when they were
    // written. A container that cannot be written has them as its overlay.
    private async Task<TagEdit> WithOwnWordsAsync(long fileId, TagEdit edit, CancellationToken token)
    {
        var (words, overlay) = await _writer.Database.ReadAsync(c => (
            c.Scalar<string>("SELECT edit_tags FROM owner_edit WHERE file_id = @f", ("@f", fileId)),
            c.Scalar<string>("SELECT write_tags FROM enrichment_item WHERE file_id = @f AND write_state IS NULL", ("@f", fileId))), token).ConfigureAwait(false);
        if (TagEdit.Parse(words) is { } own)
        {
            // What the owner typed or cleared wins, field by field.
            return TagEdit.Merge(edit, own);
        }

        // An earlier version kept the words in the overlay alone, together with what an identification gave.
        return TagEdit.Parse(overlay) is { } shown ? TagEdit.Merge(shown, edit) : edit;
    }

    // What a read the disk cut off gave is not what the file says: nothing is planned, stored or closed by it.
    private TagSnapshot ReadTags(string path, SniffResult sniff) => _reader.Read(path, sniff) is { ReadInterrupted: false } tags
        ? tags : throw new IOException("The tags of the file could not be read to the end.");

    // The same for a read that settles something: tags that did not parse do not say what the file has.
    private TagSnapshot ReadKnownTags(string path, SniffResult sniff) => ReadTags(path, sniff) is { ProblemCode: null } tags
        ? tags : throw new IOException("The tags of the file could not be read.");

    // A file that could not be read now is not one of a kind that takes no tags.
    private SniffResult Sniff(string path) => _reader.Sniff(path) is { Status: not SniffStatus.Unreadable } sniff
        ? sniff : throw new IOException("The kind of the file could not be read.");

    private static IReadOnlyList<(long Id, int Links)> AlbumFiles(SqliteConnection c, long releaseId) => c.Query("""
        SELECT DISTINCT f.id, (SELECT count(*) FROM track_file links WHERE links.file_id=f.id)
        FROM release l LEFT JOIN release_group g ON g.id=l.release_group_id
        JOIN track t ON t.release_id=l.id JOIN track_file tf ON tf.track_id=t.id JOIN file f ON f.id=tf.file_id
        WHERE l.id=@id AND l.mbid IS NULL AND g.mbid IS NULL AND t.state='active' AND f.publish_state='published'
        ORDER BY f.id
        """, r => (r.GetInt64(0), r.GetInt32(1)), ("@id", releaseId));

    private sealed record EditPlan(IndexRequest Request, bool AlreadyTagged);

    // The bytes the library has a file for, when the file on the disk still looks like them.
    private async Task<string?> SourceOfAsync(long fileId, CancellationToken token)
    {
        var row = await _writer.Database.ReadAsync(c => c.Query("SELECT path, size, mtime, sha256 FROM file WHERE id = @f AND publish_state = 'published'",
            r => (Path: r.GetString(0), Stamp: new FileStamp(r.GetInt64(1), r.GetInt64(2)), Sha: r.GetStringOrNull(3)), ("@f", fileId)).FirstOrDefault(), token).ConfigureAwait(false);
        return row.Path is null ? null : await SourceAsync(fileId, row.Path, row.Stamp, row.Sha, token).ConfigureAwait(false);
    }

    private static bool IsOf(SqliteConnection c, long fileId, string sha) =>
        c.Scalar<long>("SELECT EXISTS (SELECT 1 FROM file WHERE id = @f AND sha256 = @sha)", ("@f", fileId), ("@sha", sha)) == 1;

    // Other bytes may be there with the same size and time: the scanner does not trust those for this file any more.
    private Task ReadAgainAsync(long fileId) => _writer.ExecuteAsync(c => c.Execute("UPDATE file SET mtime = 0 WHERE id = @f", ("@f", fileId)));

    /// <summary>
    /// Reads the tags an edition is looked up by, together with the hash of the very bytes they are from.
    /// </summary>
    /// <param name="fileId">
    /// The file.
    /// </param>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// The tags and the SHA-256, or <see langword="null"/> when the file is not the one the library knows: the scanner reads it first.
    /// </returns>
    /// <exception cref="IOException">
    /// The file could not be read.
    /// </exception>
    internal async Task<(TagSnapshot Tags, string Source)?> ReadSourceAsync(long fileId, CancellationToken token)
    {
        var path = await _writer.Database.ReadAsync(c => c.Scalar<string>("SELECT path FROM file WHERE id = @f", ("@f", fileId)), token).ConfigureAwait(false)
            ?? throw new FileNotFoundException();
        if (await SourceOfAsync(fileId, token).ConfigureAwait(false) is { } source)
        {
            var tags = ReadTags(path, Sniff(path));
            if (_files.ComputeSha256(path) == source)
            {
                return (tags, source);
            }
        }

        await ReadAgainAsync(fileId).ConfigureAwait(false);
        return null;
    }

    private async Task<string?> HashOfAsync(long fileId, CancellationToken token)
    {
        var path = await _writer.Database.ReadAsync(c => c.Scalar<string>("SELECT path FROM file WHERE id = @f", ("@f", fileId)), token).ConfigureAwait(false);
        return path is not null && _files.FileExists(path) ? _files.ComputeSha256(path) : null;
    }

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
        var sniff = Sniff(row.Path);
        var tags = ReadTags(row.Path, sniff);
        var request = new IndexRequest(new FileFacts(row.Path, row.Size, row.Mtime, sniff, row.Folder),
            edit.ApplyTo(tags), row.Sha, Provenance.LocalScan);
        return new(request, tags.ProblemCode is null && edit.IsAlreadyIn(tags));
    }

    private static (IndexOutcome Outcome, IReadOnlyList<long> Assembled) QueueEdit(
        SqliteConnection c, long fileId, EditPlan plan, string json, string? summary, long now, string source, bool writeTags = true)
    {
        var indexed = EnrichmentStore.Reindex(c, plan.Request, fileId, now);
        if (writeTags)
        {
            c.Execute(
                """
                UPDATE enrichment_item SET write_state = 'pending', write_tags = @t, write_target = NULL, write_part = NULL, write_old = NULL, write_sha = NULL,
                    write_old_sha = NULL, write_failures = 0, write_automatic = 0, write_source = @source
                WHERE file_id = @f
                """,
                ("@source", source), ("@t", json), ("@f", fileId));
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
    /// <param name="mayGoOn">
    /// Asked before the file is touched when the write belongs to the automatic work: whether it may go on now (the switch is on, the app is off the
    /// screen, no music plays). Without it such a write waits for the job that asks.
    /// </param>
    /// <returns>
    /// What became of the write.
    /// </returns>
    public async Task<RewriteResult> RunAsync(long fileId, CancellationToken cancellationToken, Func<bool>? mayGoOn = null)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await RunUnderGateAsync(fileId, mayGoOn, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<RewriteResult> RunUnderGateAsync(long fileId, Func<bool>? mayGoOn, CancellationToken cancellationToken)
    {
        var job = await LoadJobAsync(fileId, cancellationToken).ConfigureAwait(false);
        if (job is null)
        {
            return RewriteResult.NothingToDo;
        }

        if (IsHeld(job) || !StorageReady)
        {
            // The player holds the file, or a peer receives it: it is rewritten after the track changes or the transfer ends.
            return RewriteResult.Deferred;
        }

        if (job.State != "pending")
        {
            // The new file is in its place and the old one could not go while somebody held it, or a try was given up and its copy has to be settled.
            await _scanGate.RunAsync(() => SettleHeldAsync(job, cancellationToken), cancellationToken).ConfigureAwait(false);
            return await LoadJobAsync(fileId, cancellationToken).ConfigureAwait(false) is null ? RewriteResult.Done : RewriteResult.Deferred;
        }

        if (await IsRefusedAsync(job).ConfigureAwait(false))
        {
            await WithdrawFixAsync(fileId).ConfigureAwait(false);
            return RewriteResult.NothingToDo;
        }

        return MayWrite(job, mayGoOn) ? await RewriteAsync(job, mayGoOn, cancellationToken).ConfigureAwait(false) : RewriteResult.Deferred;
    }

    private static bool MayWrite(Job job, Func<bool>? mayGoOn) => !job.Automatic || mayGoOn?.Invoke() == true;

    /// <summary>
    /// Writes every file that waits for it (after the track of the player changed, and at the start).
    /// </summary>
    /// <param name="cancellationToken">
    /// Gives up.
    /// </param>
    /// <param name="mayGoOn">
    /// Given by the automatic work alone: its own writes are tried too, as long as it says yes. Without it they stay in the queue.
    /// </param>
    /// <returns>
    /// A task that completes when every waiting file was tried.
    /// </returns>
    public async Task RunWaitingAsync(CancellationToken cancellationToken, Func<bool>? mayGoOn = null)
    {
        await _writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        if (StorageReady)
        {
            await _originals.BringHomeAsync(cancellationToken).ConfigureAwait(false);
        }

        var waiting = await _writer.Database.ReadAsync(c => c.Query(
            """
            SELECT file_id FROM enrichment_item WHERE write_state = 'pending' AND (write_automatic = 0 OR @automatic) OR write_state IN ('copying', 'swapped') ORDER BY file_id
            """, r => r.GetInt64(0), ("@automatic", mayGoOn is not null)), cancellationToken).ConfigureAwait(false);
        foreach (var fileId in waiting)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await RunAsync(fileId, cancellationToken, mayGoOn).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
            {
                // One file never keeps the others waiting: its write stays queued.
                _logger.LogWarning(exception, $"MD-001 The waiting tags of file {fileId} could not be written.");
            }
        }
    }

    /// <summary>
    /// Asks for a pass over the writes of the owner that wait, after the player or a peer let go of a file. Files are let go faster than they are written:
    /// one such pass goes at a time, and whatever asks during it shares the one after it.
    /// </summary>
    /// <returns>
    /// A task that completes with the pass that sees everything let go before the call.
    /// </returns>
    public Task WriteWaitingAsync()
    {
        lock (_passes)
        {
            if (_nextPass is not null)
            {
                return _nextPass;
            }

            return _pass.IsCompleted ? _pass = Task.Run(() => RunWaitingAsync(CancellationToken.None)) : _nextPass = FollowAsync(_pass);
        }
    }

    private Task FollowAsync(Task before) => Task.Run(async () =>
    {
        // How the pass before ended is told to those who asked for it.
        await before.ContinueWith(static _ => { }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).ConfigureAwait(false);
        lock (_passes)
        {
            (_pass, _nextPass) = (_nextPass!, null);
        }

        await RunWaitingAsync(CancellationToken.None).ConfigureAwait(false);
    });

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
                    await _scanGate.RunAsync(() => SettleHeldAsync(job, cancellationToken), cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
            {
                // Its journal stays, and the other files are put in order all the same.
                _logger.LogWarning(exception, $"MD-001 The rewrite of file {fileId} that a killed process left could not be finished.");
            }
            finally
            {
                _gate.Release();
            }
        }

        var albums = await RecoverAlbumsAsync(cancellationToken).ConfigureAwait(false);
        await _originals.BringHomeAsync(cancellationToken).ConfigureAwait(false);
        var settled = albums && (open.Count == 0 || await _writer.Database.ReadAsync(c =>
            c.Scalar<long>("SELECT COUNT(*) FROM enrichment_item WHERE write_state IN ('copying', 'swapped')") == 0,
            cancellationToken).ConfigureAwait(false));
        if (settled)
        {
            await CleanStageAsync(cancellationToken).ConfigureAwait(false);
        }

        return settled;
    }

    private bool IsHeld(Job job) => job.TrackId is { } trackId && _playing.IsInUse(trackId)
        || new[] { job.Path, job.Old }.OfType<string>().Any(path => _leases?.IsHeld(path) == true || _uploads?.IsUploading(path) == true);

    // Runs a short destructive step while the player may not open the file; false when the player has it.
    private bool RunUnheld(string path, Action step)
    {
        if (_leases is not null)
        {
            return _leases.TryRunUnleased(path, step);
        }

        step();
        return true;
    }

    // Deletes a file that is still the one with these bytes. Another file is left alone, and nothing is deleted under the player.
    private bool DeleteVerified(string path, string sha)
    {
        var seen = _files.GetStamp(path);
        return seen is null || _files.ComputeSha256(path) != sha || RunUnheld(path, () =>
        {
            if (_files.GetStamp(path) != seen)
            {
                throw new IOException("The file changed before it could be removed.");
            }

            _files.Delete(path);
        });
    }

    private bool StorageReady => _storage.HasCollectionAccess && _storage.IsMounted;

    private async Task<RewriteResult> RewriteAsync(Job job, Func<bool>? mayGoOn, CancellationToken cancellationToken)
    {
        if (TagEdit.Parse(job.Tags ?? "{}") is not { } edit)
        {
            _logger.LogWarning($"MD-001 The waiting tags of file {job.FileId} are damaged; the file stays as it is until it is edited again.");
            return RewriteResult.Deferred;
        }

        TagSnapshot current;
        string target;
        try
        {
            if (!_files.FileExists(job.Path))
            {
                return RewriteResult.Deferred;
            }

            if (edit.Tidy && await HoldTidyAsync(job, edit, cancellationToken).ConfigureAwait(false) is { } held)
            {
                return held;
            }

            var sniff = Sniff(job.Path);
            if (!TagWriter.CanWrite(sniff.Container))
            {
                // The library keeps the identification; the file keeps its tags, as nothing can be written into it.
                await ClearAsync(job.FileId, keepWords: true, overlay: !edit.Tidy).ConfigureAwait(false);
                return RewriteResult.Unwritable;
            }

            current = ReadTags(job.Path, sniff);
            if (edit.Tidy)
            {
                (edit, target) = await TidyTargetAsync(job, edit, current, cancellationToken).ConfigureAwait(false);
            }
            else target = edit.TargetPath is { } wanted && wanted != job.Path
                && CollectionPaths.IsInLibrary(wanted, _storage.LibraryRoot, checkLinks: false)
                ? FreePath(job.FileId, wanted, job.Path)
                : edit.TargetPath is not null ? job.Path : TargetOf(job.FileId, job.Path, current, edit.ApplyTo(current));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogInformation("The file of an enriched track could not be read ({ErrorType}); the rewrite waits.", exception.GetType().Name);
            return RewriteResult.Deferred;
        }

        if (target == job.Path && current.ProblemCode is null && edit.IsAlreadyIn(current))
        {
            if (WaitsForName(edit, target))
            {
                await WaitForNameAsync(job.FileId, edit, job.Source).ConfigureAwait(false);
                return RewriteResult.Deferred;
            }

            await ClearAsync(job.FileId, finished: true).ConfigureAwait(false);
            return RewriteResult.Done;
        }

        var part = HiddenName.Beside(target, PartSuffix);
        var copySha = default(string);
        var originalSha = string.Empty;
        void DropCopy()
        {
            // Only the finished copy of this try, as its bytes say. One that could not be finished was removed by the storage, which knows its own.
            if (copySha is not null)
            {
                RemoveCopyQuietly(part, copySha, job.Path, originalSha);
            }

            DeleteQuietly(StageOf(part));
        }

        FileStamp originalStamp;
        try
        {
            originalStamp = _files.GetStamp(job.Path) ?? throw new FileNotFoundException(null, job.Path);
            if (!HasSpace(target, originalStamp.Size, edit))
            {
                _logger.LogInformation("The disk has no room for a file with its new tags; the write waits.");
                return RewriteResult.NoSpace;
            }

            originalSha = _files.ComputeSha256(job.Path);
            if (job.Source != originalSha && (edit.Tidy || job.Undo))
            {
                // Another program put another file under this name while the fix waited: the fix was made for the one before. A fix that does not say
                // which file it is for is for none. What the owner wrote waits on.
                await ForgetFixAsync(job.FileId).ConfigureAwait(false);
                return await LoadJobAsync(job.FileId, cancellationToken).ConfigureAwait(false) is null ? RewriteResult.NothingToDo : RewriteResult.Deferred;
            }

            if (job.Sha is null && job.Source != originalSha)
            {
                job = job with { Sha = await SourceOfAsync(job.FileId, cancellationToken).ConfigureAwait(false) };
            }

            if (job.Source != originalSha && await WriteForAnotherAsync(job, originalSha, cancellationToken).ConfigureAwait(false) is { } other)
            {
                return other == RewriteResult.Done && await LoadJobAsync(job.FileId, cancellationToken).ConfigureAwait(false) is { State: "pending" } own
                    ? await RewriteAsync(own, mayGoOn, cancellationToken).ConfigureAwait(false) : RewriteResult.Deferred;
            }

            // The name and the hash of the copy are in the journal before it exists: a restart removes exactly this copy.
            var copy = FinishCopy(job.Path, originalSha, part, edit, cancellationToken);
            if (!edit.Tidy && !copy.Whole && !await HasRoomAsync(_files.GetStamp(job.Path)?.Size ?? 0, cancellationToken).ConfigureAwait(false))
            {
                // The original has to be kept, and the previous copies are full: the file is left as it is until some of them are purged.
                DropCopy();
                return RewriteResult.Deferred;
            }

            if (!await SaveJournalAsync(job.FileId, "copying", target, part, null, copy.Sha, originalSha, whole: copy.Whole).ConfigureAwait(false))
            {
                // The track was deleted for good while its copy was made. From here on the deletion waits for the rewrite.
                DropCopy();
                return RewriteResult.NothingToDo;
            }

            _crash.Reach(CrashPlanned);
            _files.CreateDirectory(Path.GetDirectoryName(target)!);
            PutCopy(copy, part, cancellationToken);
            copySha = copy.Sha;
            DeleteQuietly(copy.Source);
            _crash.Reach(CrashCopied);
        }
        catch (DocumentNameRejectedException exception)
        {
            _logger.LogWarning(exception, "MD-001 The provider cannot preserve the tag rewrite filename.");
            DropCopy();
            if (edit.Tidy && target != job.Path)
            {
                // The tidy names go into the file all the same, under the name it has.
                var here = JsonSerializer.Serialize(edit with { TargetPath = job.Path }, TagEditJson.Default.TagEdit);
                await SaveTidyEditAsync(job.FileId, here).ConfigureAwait(false);
                return await RewriteAsync(job with { Tags = here }, mayGoOn, cancellationToken).ConfigureAwait(false);
            }

            await ClearAsync(job.FileId).ConfigureAwait(false);
            return RewriteResult.Unwritable;
        }
        catch (TagsNotWritableException)
        {
            DropCopy();
            await ClearAsync(job.FileId).ConfigureAwait(false);
            return RewriteResult.Unwritable;
        }
        catch (OperationCanceledException)
        {
            // The stop of a background job: the copy goes, the write stays queued for the next run in this process or the next.
            await GiveUpCopyAsync(job, copySha, originalSha, DropCopy).ConfigureAwait(false);
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogInformation("The copy with the new tags could not be made ({ErrorType}); it is tried again later.", exception.GetType().Name);
            if (copySha is not null)
            {
                await GiveUpCopyAsync(job, copySha, originalSha, DropCopy).ConfigureAwait(false);
                return RewriteResult.Deferred;
            }

            // Asked before the copies go, too: they may be all that fills the disk.
            var full = IsShortOfSpace(exception, job, target, edit, copies: 1);
            DropCopy();
            if (full || IsShortOfSpace(exception, job, target, edit, copies: 2))
            {
                // That is no failure of this file.
                await SaveJournalAsync(job.FileId, "pending", null, null, null, null, null).ConfigureAwait(false);
                return RewriteResult.NoSpace;
            }

            return await FailedAsync(job.FileId).ConfigureAwait(false);
        }

        // The player may have started the track, or a peer asked for it, while the copy was made. The file is not replaced under them.
        if (IsHeld(job))
        {
            await GiveUpCopyAsync(job, copySha, originalSha, DropCopy).ConfigureAwait(false);
            return RewriteResult.Deferred;
        }

        // The scanner does not list the collection between the move and the reindex: it would take the new path for a new track.
        return await _scanGate.RunAsync(async () =>
        {
            // The wait for the scanner may have been long: from here on no transfer of the file begins, and the player and the owner are asked again.
            using var hold = _uploads?.TryHold([job.Path]);
            if (_uploads is not null && hold is null || IsHeld(job) || !MayWrite(job, mayGoOn))
            {
                await GiveUpCopyAsync(job, copySha, originalSha, DropCopy).ConfigureAwait(false);
                return RewriteResult.Deferred;
            }

            if (await IsRefusedAsync(job).ConfigureAwait(false))
            {
                DropCopy();
                await WithdrawFixAsync(job.FileId).ConfigureAwait(false);
                return RewriteResult.NothingToDo;
            }

            try
            {
                // Every name and both hashes are recorded before anything is moved. Nothing is written over: a file that keeps its place steps aside first.
                var samePath = target == job.Path;
                var aside = HiddenName.Beside(job.Path, AsideSuffix);
                if (!await SaveJournalAsync(job.FileId, "swapped", target, part, samePath ? null : job.Path, copySha, originalSha, aside).ConfigureAwait(false))
                {
                    throw new IOException("The library does not have the file any more.");
                }

                _crash.Reach(CrashSwapped);

                // Its size and time alone do not tell that the file is the same.
                hold?.Changed();
                if (!_files.FileExists(job.Path) || _files.ComputeSha256(job.Path) != originalSha || _files.GetStamp(job.Path) != originalStamp)
                {
                    throw new IOException("The original changed while its copy was made.");
                }

                PlaceCopy(part, target, copySha!, samePath ? aside : null, originalSha);
                _crash.Reach(CrashRenamed);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _logger.LogInformation("The copy could not take its place ({ErrorType}); the file stays as it was.", exception.GetType().Name);
                if (await LoadJobAsync(job.FileId, cancellationToken).ConfigureAwait(false) is not { } failed)
                {
                    // The app itself removed the file from the library while its copy was made: nobody needs the copy.
                    DropCopy();
                    return RewriteResult.NothingToDo;
                }

                await SettleAsync(failed, cancellationToken).ConfigureAwait(false);
                return RewriteResult.Deferred;
            }

            try
            {
                if (await LoadJobAsync(job.FileId, cancellationToken).ConfigureAwait(false) is not { } placed)
                {
                    return RewriteResult.NothingToDo;
                }

                return await CompleteAsync(placed, cancellationToken).ConfigureAwait(false) ? RewriteResult.Done : RewriteResult.Deferred;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // The files have changed places and the journal says so: the next run finishes from there.
                _logger.LogWarning($"MD-001 The new file could not be read in its place ({exception.GetType().Name}); the rewrite is finished later.");
                return RewriteResult.Deferred;
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    // The file is not the one the write was decided for: what it does with the write, or nothing when the write may go on.
    private async Task<RewriteResult?> WriteForAnotherAsync(Job job, string found, CancellationToken token)
    {
        if (job.Sha != found)
        {
            // Nothing goes into a file the library has not read. The scanner reads it first. What an edition gave belongs to the file before and is dropped;
            // the words of the owner wait, and stay with the track they were written for when this one is another recording.
            await _writer.ExecuteAsync(c =>
            {
                c.Execute("UPDATE file SET mtime = 0 WHERE id = @f", ("@f", job.FileId));
                if (OwnWords(c, job) != job.Tags)
                {
                    DropWrite(c, job.FileId);
                }
            }, token).ConfigureAwait(false);
            return RewriteResult.Deferred;
        }

        // The library read this very file as the same track: the words of the owner go into it, and nothing else does. A write an earlier version queued
        // without a hash was for the file the library has.
        return job.Source is null || !await _writer.ExecuteAsync(c =>
        {
            if (OwnWords(c, job) == job.Tags)
            {
                return false;
            }

            DropWrite(c, job.FileId);
            return true;
        }, token).ConfigureAwait(false) ? null : RewriteResult.Done;
    }

    private static string? OwnWords(SqliteConnection c, Job job) => c.Scalar<string>("SELECT edit_tags FROM owner_edit WHERE file_id = @f", ("@f", job.FileId));

    // The copy of this try is given up. When the original is not the file it was made from any more, it may be the last one with that sound: the journal
    // stays, and the next run puts it in order.
    private async Task GiveUpCopyAsync(Job job, string? copySha, string originalSha, Action drop)
    {
        if (copySha is not null && !IsStill(job.Path, originalSha))
        {
            _logger.LogWarning($"MD-001 The original of file {job.FileId} changed while its copy was made; the copy stays until it is settled.");
            await ReadAgainAsync(job.FileId).ConfigureAwait(false);
            return;
        }

        drop();
        await SaveJournalAsync(job.FileId, "pending", null, null, null, null, null).ConfigureAwait(false);
    }

    private bool IsStill(string path, string sha)
    {
        try
        {
            return _files.FileExists(path) && _files.ComputeSha256(path) == sha;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // The copy is made in the private folder first and then beside its place, and both folders are on one volume of the phone as a rule: there is room for
    // the two, each with a new cover, before the first is begun.
    private bool HasSpace(string target, long size, TagEdit edit, int copies = 2) =>
        Math.Min(_files.GetFreeSpace(_stage), _files.GetFreeSpace(target)) >= copies * (size + PictureSize(edit) + CoverReserve);

    // An Ogg file has its pictures as text, a third longer.
    private long PictureSize(TagEdit edit) => edit.PicturePaths.Sum(path => _files.GetStamp(path)?.Size ?? 0) * 4 / 3;

    private bool IsShortOfSpace(Exception cause, Job job, string target, TagEdit edit, int copies)
    {
        const int NoSpaceLeft = 28;
        try
        {
            return (cause.HResult & 0xFFFF) == NoSpaceLeft || !HasSpace(target, _files.GetStamp(job.Path)?.Size ?? 0, edit, copies);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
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

    private async Task<bool> SettleHeldAsync(Job job, CancellationToken cancellationToken)
    {
        using var hold = _uploads?.TryHold([.. new[] { job.Path, job.Target, job.Old }.OfType<string>().Distinct()]);
        if (_uploads is not null && hold is null)
        {
            return false;
        }

        hold?.Changed();
        await SettleAsync(job, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static bool FollowOriginal(SqliteConnection c, long fileId, string place, FileStamp stamp, string? sha) => c.Execute(
        """
        UPDATE file SET path = @p, size = @s, mtime = @m, sha256 = coalesce(@sha, sha256), publish_state = 'published', missing_since = NULL
        WHERE id = @f AND NOT EXISTS (SELECT 1 FROM file WHERE path = @p AND id <> @f)
        """,
        ("@sha", sha), ("@p", place), ("@s", stamp.Size), ("@m", stamp.MtimeMs), ("@f", fileId)) > 0;

    // False when the library has the new file as another one: then this file keeps its original.
    private async Task<bool> CompleteAsync(Job job, CancellationToken cancellationToken)
    {
        var target = job.Target ?? job.Path;
        var stamp = _files.GetStamp(target) ?? throw new FileNotFoundException("The rewritten file is gone.", target);
        var sniff = Sniff(target);
        var tags = ReadKnownTags(target, sniff);
        var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
        var folder = await _writer.Database.ReadAsync(c => c.Query(
            "SELECT a.source_path, a.sha256, a.mime, a.width, a.height FROM file f JOIN artwork a ON a.id = f.folder_artwork_id WHERE f.id = @f",
            r => new FolderArtwork(r.GetString(0), new ArtworkFacts(r.GetString(1), r.GetString(2), r.GetInt32OrNull(3), r.GetInt32OrNull(4))), ("@f", job.FileId)), cancellationToken).ConfigureAwait(false);
        var request = new IndexRequest(new FileFacts(target, stamp.Size, stamp.MtimeMs, sniff, folder.FirstOrDefault()), tags, job.JournalSha ?? _files.ComputeSha256(target),
            Provenance.LocalScan, ReplacesFileId: job.FileId);

        // The journal stays until the old file is gone: a start after a kill finds it and finishes the job.
        if (TagEdit.Parse(job.Tags ?? "{}") is not { } edit)
        {
            // The hashes tell the new file and the original apart without the damaged tags. The original is kept with the previous copies.
            _logger.LogWarning($"MD-001 The tags of a finished rewrite of file {job.FileId} are damaged; its original is kept.");
            (edit, job) = (new TagEdit(), job with { Whole = false });
        }

        var completed = await _writer.ExecuteAsync(c =>
        {
            if (c.Scalar<long>("SELECT EXISTS (SELECT 1 FROM file WHERE path = @p AND id <> @f AND publish_state <> 'missing')", ("@p", target), ("@f", job.FileId)) == 1)
            {
                // The index would give the new file to that one, and the original of this one would go with nothing in its place.
                return ((IndexOutcome Outcome, IReadOnlyList<long> Assembled)?)null;
            }

            var reindexed = EnrichmentStore.Reindex(c, request, job.FileId, now);
            FollowFile(c, job, target, edit.Tidy);
            return reindexed;
        }, cancellationToken).ConfigureAwait(false);
        if (completed is not var (outcome, assembled))
        {
            _logger.LogWarning($"MD-001 The new place of file {job.FileId} belongs to another file of the library; the original stays.");
            await KeepOriginalAsync(job).ConfigureAwait(false);
            return false;
        }

        LibraryIndexer.RaiseEvents(_events, [outcome]);
        if (outcome is { Kind: IndexOutcomeKind.Updated, TrackId: { } rewritten })
        {
            // The same name with other bytes: the shared catalogue has to show the new size. A moved file is announced as an added one.
            _events.Raise(new LibraryChange([rewritten], LibraryChangeKind.Updated) { PrimaryFilesChanged = true });
        }

        LibraryIndexer.RaiseAssembled(_events, assembled);
        _crash.Reach(CrashIndexed);

        var changed = new List<string> { target };
        switch (await RetireOriginalAsync(job, edit, target, changed, cancellationToken).ConfigureAwait(false))
        {
            case Retired.TakenBack:
                return true;
            case Retired.Done when WaitsForName(edit, target):
                await WaitForNameAsync(job.FileId, edit, request.Sha256).ConfigureAwait(false);
                break;
            case Retired.Done:
                await ClearAsync(job.FileId, finished: true).ConfigureAwait(false);
                break;
        }

        _media.NotifyChanged(changed);
        if (job.Old is not null && outcome.TrackId is { } moved)
        {
            await RefreshPlaylistsAsync(moved).ConfigureAwait(false);
        }

        return true;
    }

    private string TargetOf(long fileId, string path, TagSnapshot before, TagSnapshot after)
    {
        var root = _storage.LibraryRoot;
        var oldRelative = LibraryLayout.GetRelativePath(LayoutFor(path, before));
        var newRelative = LibraryLayout.GetRelativePath(LayoutFor(path, after));
        if (oldRelative == newRelative || !CollectionPaths.IsInLibrary(path, root, checkLinks: false) || !IsWhereTheAppPutIt(fileId, path, Path.Combine(root, oldRelative)))
        {
            return path;
        }

        return FreePath(fileId, Path.Combine(root, newRelative), path);
    }

    /// <summary>
    /// Whether the folders of a file are the app's and not the owner's: only then the file follows the folder template.
    /// </summary>
    /// <param name="fileId">
    /// The file.
    /// </param>
    /// <param name="path">
    /// Its path.
    /// </param>
    /// <param name="template">
    /// Its path by the tags it has now.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when it lies by the template, a number after a taken name included, or where its publication left it. A file the app
    /// brought without a record of the place counts too; one that a scan found somewhere else does not.
    /// </returns>
    private bool IsWhereTheAppPutIt(long fileId, string path, string template)
    {
        if (string.Equals(Path.GetDirectoryName(path), Path.GetDirectoryName(template), StringComparison.OrdinalIgnoreCase))
        {
            var name = Path.GetFileNameWithoutExtension(path);
            var wanted = Path.GetFileNameWithoutExtension(template);
            if (name.StartsWith(wanted, StringComparison.OrdinalIgnoreCase) && NumberAfterName().IsMatch(name[wanted.Length..]))
            {
                return true;
            }
        }

        return _writer.Database.Read(c => c.Scalar<long>(
            """
            SELECT CASE WHEN EXISTS (SELECT 1 FROM publish_job WHERE file_id = @f AND state = 'published' AND part_sha256 IS NOT NULL)
                THEN EXISTS (SELECT 1 FROM publish_job WHERE file_id = @f AND state = 'published' AND part_sha256 IS NOT NULL AND target_path = @p)
                ELSE EXISTS (SELECT 1 FROM provenance WHERE file_id = @f AND source <> 'local_scan')
                    AND NOT EXISTS (SELECT 1 FROM provenance WHERE file_id = @f AND source = 'local_scan')
                    AND NOT EXISTS (SELECT 1 FROM file_swap WHERE new_file_id = @f) END
            """, ("@f", fileId), ("@p", path))) == 1;
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"^( \(\d+\))?$")]
    private static partial System.Text.RegularExpressions.Regex NumberAfterName();

    /// <summary>
    /// The place of a moved file: existing folders keep the spelling the storage gives them, and a name that differs from the
    /// file's own only in letter case keeps the file where it is.
    /// </summary>
    /// <param name="fileId">
    /// The file.
    /// </param>
    /// <param name="wanted">
    /// Path by the new tags.
    /// </param>
    /// <param name="path">
    /// Current path of the file.
    /// </param>
    /// <returns>
    /// The path the file takes; <paramref name="path"/> when it stays.
    /// </returns>
    private string FreePath(long fileId, string wanted, string path)
    {
        // The shared storage ignores letter case: the new name would be the file itself, and a folder spelled otherwise is the same folder.
        var root = _storage.LibraryRoot;
        wanted = WithStorageCase(wanted, root);
        if (string.Equals(wanted, path, StringComparison.OrdinalIgnoreCase))
            return path;
        var free = LibraryLayout.NextFreePath(wanted, candidate =>
            !string.Equals(candidate, path, StringComparison.OrdinalIgnoreCase)
                && (_files.FileExists(candidate) || _writer.Database.Read(c => IsReserved(c, candidate, [fileId]))));
        return string.Equals(free, path, StringComparison.OrdinalIgnoreCase) ? path : free;
    }

    private string WithStorageCase(string wanted, string root) =>
        Path.Combine(new CasePath(_files, root).DirectoryPath(Path.GetDirectoryName(wanted)!), Path.GetFileName(wanted));

    private static LayoutRequest LayoutFor(string path, TagSnapshot tags)
    {
        var descriptor = TrackDescriptor.From(path, tags);
        return new LayoutRequest(descriptor.Artists[0].Name, descriptor.Title, Path.GetExtension(path), descriptor.AlbumArtist.Name, tags.Album, tags.Year,
            tags.TrackNumber, tags.DiscNumber, tags.DiscTotal ?? 1);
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
                i.write_automatic, i.write_source, i.write_aside, i.write_whole,
                EXISTS (SELECT 1 FROM tidy_name n WHERE n.file_id = i.file_id AND n.undo_pending = 1),
                EXISTS (SELECT 1 FROM owner_edit o WHERE o.file_id = i.file_id),
                (SELECT tf.track_id FROM track_file tf WHERE tf.file_id = i.file_id ORDER BY tf.is_primary DESC, tf.track_id LIMIT 1)
            FROM enrichment_item i JOIN file f ON f.id = i.file_id WHERE i.file_id = @f AND i.write_state IS NOT NULL
            """,
            r => new Job(r.GetInt64(0), r.GetString(1), r.GetStringOrNull(2), r.GetString(3), r.GetStringOrNull(4), r.GetStringOrNull(5), r.GetStringOrNull(6),
                r.GetStringOrNull(7), r.GetStringOrNull(8), r.GetStringOrNull(9), r.GetInt64OrNull(16), r.GetBoolean(10), r.GetStringOrNull(11))
            {
                Aside = r.GetStringOrNull(12), Whole = r.GetBoolean(13), Undo = r.GetBoolean(14), Owned = r.GetBoolean(15),
            },
            ("@f", fileId)), cancellationToken).ConfigureAwait(false);
        return rows.Count == 0 ? null : rows[0];
    }

    // False when the library does not have the file any more.
    private Task<bool> SaveJournalAsync(long fileId, string state, string? target, string? part, string? old, string? sha, string? oldSha, string? aside = null, bool? whole = null)
    {
        return _writer.ExecuteAsync(c => c.Execute(
            """
            UPDATE enrichment_item SET write_state = @s, write_target = @t, write_part = @p, write_old = @o, write_sha = @h, write_old_sha = @oh, write_aside = @a,
                write_whole = coalesce(@whole, write_whole)
            WHERE file_id = @f
            """,
            ("@whole", whole), ("@a", aside), ("@s", state), ("@t", target), ("@p", part), ("@o", old), ("@h", sha), ("@oh", oldSha), ("@f", fileId)) > 0);
    }

    // finished: the file has everything the edit asked for, so an undo of a fix that waited for it is complete.
    // keepWords: what the owner wrote is in no file yet, so it is kept.
    // overlay: no file can have the tags, so they stay with the library.
    private Task ClearAsync(long fileId, bool finished = false, bool keepWords = false, bool overlay = false)
    {
        return _writer.ExecuteAsync(c =>
        {
            c.Execute(
                """
                UPDATE enrichment_item SET write_state = NULL, write_tags = CASE WHEN @overlay THEN write_tags END, write_target = NULL, write_part = NULL,
                    write_old = NULL, write_sha = NULL, write_old_sha = NULL, write_failures = 0, write_automatic = 0, write_source = NULL, write_aside = NULL
                WHERE file_id = @f
                """, ("@overlay", overlay), ("@f", fileId));
            if (!keepWords)
            {
                OwnerEdits.Settle(c, fileId);
            }

            c.Execute(finished
                ? "UPDATE tidy_name SET state = 'undone', undo_pending = 0, updated_at = @now WHERE file_id = @f AND undo_pending = 1 AND state = 'fixed'"
                : "UPDATE tidy_name SET undo_pending = 0, updated_at = @now WHERE file_id = @f AND undo_pending = 1",
                ("@now", _time.GetUtcNow().ToUnixTimeMilliseconds()), ("@f", fileId));
        });
    }

    /// <summary>
    /// A file with a rewrite in progress. <paramref name="JournalSha"/> is the hash of the finished copy, which is how a restart recognises
    /// it; <paramref name="Sha"/> is the hash the library has for the file's old content.
    /// </summary>
    private sealed record Job(long FileId, string Path, string? Sha, string State, string? Tags, string? Target, string? Part, string? Old, string? JournalSha, string? OldSha, long? TrackId,
        bool Automatic = false, string? Source = null)
    {
        /// <summary>
        /// The hidden name the file of before waits under.
        /// </summary>
        public string? Aside { get; init; }

        /// <summary>
        /// Whether the copy was read and has the sound and every untouched tag of the original, so that the original may be deleted.
        /// </summary>
        public bool Whole { get; init; }

        /// <summary>
        /// «Вернуть как было» of a fix: the file it replaces is the copy the app made, not an original.
        /// </summary>
        public bool Undo { get; init; }

        /// <summary>
        /// The owner edited the tags of the file by hand.
        /// </summary>
        public bool Owned { get; init; }
    }
}
