using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.DataSafety.Backup;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Scanning;
using PocketMusic.Core.Library.State;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;

namespace PocketMusic.Core.DataSafety.Publishing;

/// <summary>
/// Replaces primary library files with a recoverable, group-wide commit followed by retirement of the old bytes.
/// </summary>
public sealed partial class FileSwapService
{
    private readonly LibraryDbWriter _writer;
    private readonly IPublishFileSystem _files;
    private readonly IStorageAccess _storage;
    private readonly IAppDirectories _directories;
    private readonly TagReader _tags;
    private readonly LibraryEvents _events;
    private readonly IMediaIndexNotifier _media;
    private readonly M3u8Exporter _playlists;
    private readonly Publisher _publisher;
    private readonly PlaybackFileLeases _leases;
    private readonly CollectionScanGate _scan;
    private readonly ICrashPoint _crash;
    private readonly TimeProvider _clock;
    private readonly ILogger<FileSwapService> _log;
    private readonly SemaphoreSlim _work = new(1, 1);

    /// <summary>
    /// The expected primary version changed.
    /// </summary>
    public const string Changed = "track_changed";
    /// <summary>
    /// The previous copy cannot be restored.
    /// </summary>
    public const string Removed = "previous_removed";
    internal const string Revoked = "grant_revoked";
    internal const string JobCancelled = "download_cancelled";
    internal const string Access = "file_access_required";

    /// <summary>
    /// Creates the shared journal service used by acquisition, library storage and startup.
    /// </summary>
    public FileSwapService(LibraryDbWriter writer, IPublishFileSystem files, IStorageAccess storage,
        IAppDirectories directories, TagReader tags, LibraryEvents events, IMediaIndexNotifier media, M3u8Exporter playlists,
        Publisher publisher, PlaybackFileLeases leases, CollectionScanGate scan, ICrashPoint crash, TimeProvider clock,
        ILogger<FileSwapService> log, Metadata.Outbound.ExternalServices? grants = null)
    {
        _writer = writer;
        _files = files;
        _storage = storage;
        _directories = directories;
        _tags = tags;
        _events = events;
        _media = media;
        _playlists = playlists;
        _publisher = publisher;
        _leases = leases;
        _scan = scan;
        _crash = crash;
        _clock = clock;
        _log = log;
        _leases.Released += OnLeaseReleased;
        // The event follows the committed revocation; its reviews are settled without waiting for another reconciliation.
        if (grants is not null)
            grants.CoverFromSourcesChanged += (_, _) =>
            {
                if (!grants.CoverFromSourcesEnabled)
                    Settle(token => RunAsync(async () =>
                    {
                        await SettlePrivateReviewsAsync(token).ConfigureAwait(false);
                        return true;
                    }, token));
            };
    }

    /// <summary>
    /// Raised when the saved replacement reviews change.
    /// </summary>
    public event Action? ReviewsChanged;

    private bool HasAccess => _storage.HasCollectionAccess && _storage.IsMounted;

    /// <summary>
    /// Reads the current primary version for a candidate. If the scanner has not yet hashed it, records its digest
    /// only while the same indexed file and stamp still apply.
    /// </summary>
    public async Task<FileSwapVersion?> GetVersionAsync(long trackId, CancellationToken token = default)
    {
        await _writer.Ready.WaitAsync(token).ConfigureAwait(false);
        if (!HasAccess) return null;
        var file = await _writer.Database.ReadAsync(c => Primary(c, trackId), token).ConfigureAwait(false);
        if (file is null) return null;
        if (file.Sha is { } known) return new(file.Id, known);
        if (_files.GetStamp(file.Path) != file.Stamp) return null;
        var hash = _files.ComputeSha256(file.Path);
        return await _writer.ExecuteAsync(c => AdoptVersion(c, trackId, file, hash), token).ConfigureAwait(false);
    }

    internal async Task<(FileSwapVersion Version, long Mtime)?> PrepareRepairVersionAsync(long track, FileSwapVersion expected,
        CancellationToken token)
    {
        if (!HasAccess) return null;
        var file = await _writer.Database.ReadAsync(c => Primary(c, track), token).ConfigureAwait(false);
        if (file is null || file.Id != expected.FileId || !IsLibrary(file.Path)
            || _files.GetStamp(file.Path) is not { } stamp || !Valid(file.Path, expected.Sha256))
            return null;
        return await _writer.ExecuteAsync<(FileSwapVersion, long)?>(c =>
        {
            if (!HasAccess || Primary(c, track) != file || _files.GetStamp(file.Path) != stamp) return null;
            if (file.Sha != expected.Sha256 || file.Stamp != stamp)
                c.Execute("UPDATE file SET sha256=@sha,size=@size,mtime=@mtime WHERE id=@id",
                    ("@sha", expected.Sha256), ("@size", stamp.Size), ("@mtime", stamp.MtimeMs), ("@id", file.Id));
            return (expected, stamp.MtimeMs);
        }, token).ConfigureAwait(false);
    }

    private FileSwapVersion? AdoptVersion(SqliteConnection c, long trackId, FileRow file, string sha)
    {
        if (!HasAccess || Primary(c, trackId) != file || _files.GetStamp(file.Path) != file.Stamp) return null;
        c.Execute("UPDATE file SET sha256=@sha WHERE id=@id", ("@sha", sha), ("@id", file.Id));
        return new(file.Id, sha);
    }

    /// <summary>
    /// Registers verified staging files, then attempts the whole replacement or leaves it in review.
    /// </summary>
    public Task<FileSwapResult> ReplaceAsync(FileSwapRequest request, CancellationToken token = default) =>
        RunAsync(async () =>
        {
            if (request.DownloadJobId is { } job && await FindRepairAsync(job, token).ConfigureAwait(false) is { } existing)
                return await ContinueAsync(existing.Id, token).ConfigureAwait(false);
            if (request.Candidates.Count == 0 || request.Candidates.Select(c => c.TrackId).Distinct().Count() != request.Candidates.Count
                || request.Candidates.Select(c => c.StagingPath).Distinct(StringComparer.Ordinal).Count() != request.Candidates.Count
                || (request.Operation is null) != (request.GrantEpoch is null)
                || request.Kind == FileSwapKind.Upgrade && request.Operation is null)
                throw new ArgumentException("Invalid logical replacement request.", nameof(request));

            var candidates = new List<(FileSwapCandidate Candidate, string Hash)>();
            foreach (var candidate in request.Candidates)
            {
                if (!IsStaging(candidate.StagingPath))
                    throw new ArgumentException("Replacement candidates must be in private staging.", nameof(request));
                if (_tags.Sniff(candidate.StagingPath).Status != SniffStatus.Supported)
                    return new(0, "cancelled", PublishCodes.Unsupported, candidates.Count + 1);
                candidates.Add((candidate, _files.ComputeSha256(candidate.StagingPath)));
            }

            var state = candidates.Any(row => row.Candidate.NeedsReview) ? "review" : "pending";
            var id = await _writer.ExecuteAsync(c =>
            {
                var kind = request.Kind.ToString().ToLowerInvariant();
                var created = Now();
                long? parent = candidates.Count == 1 ? null : Insert(c, null, null, null, kind, state, created,
                    operation: request.Operation, epoch: request.GrantEpoch);
                long first = 0;
                for (var index = 0; index < candidates.Count; index++)
                {
                    var (candidate, hash) = candidates[index];
                    if (c.Scalar<long>("SELECT count(*) FROM file_swap WHERE staging_path=@p", ("@p", candidate.StagingPath)) != 0)
                        throw new InvalidOperationException("The staged file already belongs to a replacement.");
                    var child = Insert(c, parent, candidate.TrackId, index + 1, kind, state, created, candidate.Expected,
                        candidate.StagingPath, hash, operation: request.Operation, epoch: request.GrantEpoch,
                        job: request.DownloadJobId, expectedMtime: request.ExpectedMtime);
                    if (index == 0) first = child;
                }
                return parent ?? first;
            }, token).ConfigureAwait(false);
            _crash.Reach("file-swap-recorded");
            if (state == "review") ReviewsChanged?.Invoke();
            return await ContinueAsync(id, token).ConfigureAwait(false);
        }, token);

    /// <summary>
    /// Lists saved staging groups that still await the owner's decision.
    /// </summary>
    public async Task<IReadOnlyList<FileSwapReview>> GetReviewsAsync(CancellationToken token = default)
    {
        await _writer.Ready.WaitAsync(token).ConfigureAwait(false);
        return await _writer.Database.ReadAsync<IReadOnlyList<FileSwapReview>>(c =>
            Read(c, """
                parent_id IS NULL AND (state='review' AND review_as_new=0 OR state='expired' AND error_code='review_expired' AND dismissed=0)
                """).Select(row =>
            {
                var members = Members(c, row);
                var title = c.Scalar<string>("""
                    SELECT CASE WHEN @album THEN coalesce(rel.title,coalesce(t.title_override,r.title))
                        ELSE coalesce(t.title_override,r.title) END
                    FROM track t JOIN recording r ON r.id=t.recording_id
                    LEFT JOIN release rel ON rel.id=t.release_id WHERE t.id=@track
                    """, ("@album", row.TrackId is null), ("@track", members[0].TrackId)) ?? "";
                return new FileSwapReview(row.Id, Enum.Parse<FileSwapKind>(row.Kind, ignoreCase: true), title,
                    Time(row.Created) + TrashPurger.RetentionPeriod, members.Select(member =>
                        new FileSwapCandidate(member.TrackId!.Value, member.Expected!, member.Staging ?? "", true)).ToArray(), Result(row));
            }).ToArray(), token).ConfigureAwait(false);
    }

    /// <summary>
    /// Accepts the staged group. A returned import can be retried against versions the owner has reviewed again.
    /// </summary>
    public Task<FileSwapResult> ApproveReviewAsync(long id, IReadOnlyDictionary<long, FileSwapVersion>? revised = null,
        CancellationToken token = default) => RunAsync(async () =>
    {
        if (!HasAccess) return new(id, "review", Access);
        var original = await _writer.Database.ReadAsync(c => Root(c, id), token).ConfigureAwait(false);
        if (original.State == "review" && Time(original.Created) + TrashPurger.RetentionPeriod <= _clock.GetUtcNow())
            return await ContinueAsync(id, token).ConfigureAwait(false);
        await _writer.ExecuteAsync(c =>
        {
            var root = Root(c, id);
            if (root.State != "review" || root.AsNew) return;
            if (revised is not null)
            {
                var members = Members(c, root);
                if (root.Kind != "import" || root.Error != Changed || revised.Count != members.Count
                    || members.Any(m => !revised.ContainsKey(m.TrackId!.Value)))
                    throw new ArgumentException("Only a returned import accepts revised versions for all its tracks.", nameof(revised));
                foreach (var member in members)
                {
                    var version = revised[member.TrackId!.Value];
                    c.Execute("UPDATE file_swap SET expected_file_id=@file,expected_sha256=@sha WHERE id=@id",
                        ("@file", version.FileId), ("@sha", version.Sha256), ("@id", member.Id));
                }
            }
            SetGroup(c, id, "pending");
        }, token).ConfigureAwait(false);
        ReviewsChanged?.Invoke();
        return await ContinueAsync(id, token).ConfigureAwait(false);
    }, token);

    /// <summary>
    /// Publishes an import review as new library entries.
    /// </summary>
    public Task<FileSwapResult> AddReviewAsNewAsync(long id, CancellationToken token = default) => RunAsync(async () =>
    {
        await _writer.ExecuteAsync(c =>
        {
            var row = Root(c, id);
            if (row is { State: "review", Kind: "import" })
                c.Execute("UPDATE file_swap SET review_as_new=1 WHERE id=@id", ("@id", id));
        }, token).ConfigureAwait(false);
        ReviewsChanged?.Invoke();
        return await ContinueAsync(id, token).ConfigureAwait(false);
    }, token);

    /// <summary>
    /// Removes an expired review the owner has seen from «Нужна проверка».
    /// </summary>
    public async Task DismissReviewAsync(long id, CancellationToken token = default)
    {
        await _writer.Ready.WaitAsync(token).ConfigureAwait(false);
        await _writer.ExecuteAsync(c => c.Execute("UPDATE file_swap SET dismissed=1 WHERE id=@id AND parent_id IS NULL AND state='expired'",
            ("@id", id)), token).ConfigureAwait(false);
        ReviewsChanged?.Invoke();
    }

    /// <summary>
    /// Replays interrupted changes and expires unanswered reviews.
    /// </summary>
    public Task ReconcileAsync(CancellationToken token = default) => RunAsync(async () =>
    {
        await _writer.Ready.WaitAsync(token).ConfigureAwait(false);
        // Downloaded candidates are in the app's private staging: they expire, or go with a revoked grant, without collection access.
        await SettlePrivateReviewsAsync(token).ConfigureAwait(false);
        if (!HasAccess) return true;
        var work = await _writer.Database.ReadAsync(c => Read(c, """
            parent_id IS NULL AND (state IN ('review','pending','switched','retired')
                OR EXISTS (SELECT 1 FROM file_swap member WHERE (member.id=file_swap.id OR member.parent_id=file_swap.id)
                    AND (member.staging_path IS NOT NULL OR (member.state='cancelled' AND member.target_path IS NOT NULL)))
                OR (state='cancelled' AND kind='import'))
            """), token).ConfigureAwait(false);
        foreach (var row in work)
        {
            token.ThrowIfCancellationRequested();
            await ContinueAsync(row.Id, token).ConfigureAwait(false);
        }
        await RetireOrphansAsync(token).ConfigureAwait(false);
        return true;
    }, token);

    /// <summary>
    /// Reads the durable outcome of a replacement, including expired and cancelled reviews.
    /// </summary>
    public async Task<FileSwapResult?> GetStatusAsync(long id, CancellationToken token = default)
    {
        await _writer.Ready.WaitAsync(token).ConfigureAwait(false);
        return await _writer.Database.ReadAsync(c => Read(c, "id=@id", ("@id", id)).Select(Result).SingleOrDefault(), token).ConfigureAwait(false);
    }

    internal Task<List<string>> GetReservedPartsAsync(CancellationToken token) =>
        _writer.Database.ReadAsync(c => c.Query("""
            SELECT target_path FROM file_swap WHERE target_path IS NOT NULL AND state IN ('pending','cancelled')
            """, r => PublishJob.PartPathOf(r.GetString(0))), token);

    internal Task<FileSwapResult?> FindRepairAsync(long job, CancellationToken token = default) =>
        _writer.Database.ReadAsync(c => Read(c, "download_job_id=@job", ("@job", job)).Select(Result).SingleOrDefault(), token);

    internal Task<FileSwapResult> ResumeRepairAsync(long id, CancellationToken token) =>
        RunAsync(() => ContinueAsync(id, token), token);

    private async Task<T> RunAsync<T>(Func<Task<T>> work, CancellationToken token)
    {
        await _writer.Ready.WaitAsync(token).ConfigureAwait(false);
        await _work.WaitAsync(token).ConfigureAwait(false);
        try { return await work().ConfigureAwait(false); }
        finally { _work.Release(); }
    }

    private void OnLeaseReleased() => Settle(ReconcileAsync);

    private void Settle(Func<CancellationToken, Task> work) => _ = Task.Run(async () =>
    {
        try { await work(CancellationToken.None).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _log.LogWarning(ex, "File swap work will be retried.");
        }
    });

    private async Task SettlePrivateReviewsAsync(CancellationToken token)
    {
        var reviews = await _writer.Database.ReadAsync(c => Read(c, "parent_id IS NULL AND state='review' AND kind<>'import'"), token)
            .ConfigureAwait(false);
        var changed = false;
        foreach (var review in reviews)
        {
            var expired = Time(review.Created) + TrashPurger.RetentionPeriod <= _clock.GetUtcNow();
            // The grant is read in the transaction that settles the review, as for a switch.
            var settled = await _writer.ExecuteAsync(c =>
            {
                var root = Root(c, review.Id);
                var revoked = !HasGrant(c, root);
                if (root.State != "review" || !expired && !revoked) return false;
                SetGroup(c, root.Id, expired ? "expired" : "cancelled", expired ? "review_expired" : Revoked);
                return true;
            }, token).ConfigureAwait(false);
            if (!settled) continue;
            await CleanStagingAsync(review, token).ConfigureAwait(false);
            changed = true;
        }
        if (changed) ReviewsChanged?.Invoke();
    }

    private long Now() => _clock.GetUtcNow().ToUnixTimeMilliseconds();

    private static DateTimeOffset Time(long timestamp) => DateTimeOffset.FromUnixTimeMilliseconds(timestamp);

    private bool IsStaging(string path) => Path.IsPathFullyQualified(path) && Path.GetFullPath(path) == path
        && path != _directories.StagingDirectory && CollectionPaths.IsInside(path, _directories.StagingDirectory);

    private string LibraryRoot => CollectionPaths.Library(_storage.CollectionRoot);

    private bool IsLibrary(string path) => path != LibraryRoot && CollectionPaths.IsInLibrary(path, LibraryRoot, checkLinks: false);

    private string TrashPath(long fileId, string path) =>
        Path.Combine(_storage.CollectionRoot, ".trash", "file-swap", fileId.ToString(System.Globalization.CultureInfo.InvariantCulture), Path.GetFileName(path));

    private static FileSwapResult Result(Swap row) =>
        new(row.Id, row.State, row.Error, row.ErrorPosition, AddedAsNew: row.AsNew && row.State == "done");

    private static FileRow? Primary(SqliteConnection c, long track) => c.Query("""
        SELECT f.id,f.path,f.sha256,f.size,f.mtime FROM track t
        JOIN track_file tf ON tf.track_id=t.id AND tf.is_primary=1 JOIN file f ON f.id=tf.file_id
        WHERE t.id=@track AND t.state='active' AND f.publish_state='published'
        """, MapFile, ("@track", track)).SingleOrDefault();

    private static FileRow? FileOf(SqliteConnection c, long file) =>
        c.Query("SELECT id,path,sha256,size,mtime FROM file WHERE id=@id", MapFile, ("@id", file)).SingleOrDefault();

    private static FileRow MapFile(SqliteDataReader row) =>
        new(row.GetInt64(0), row.GetString(1), row.GetStringOrNull(2), new(row.GetInt64(3), row.GetInt64(4)));

    private static Swap Root(SqliteConnection c, long id) =>
        Read(c, "id=@id AND parent_id IS NULL", ("@id", id)).Single();

    private static List<Swap> Members(SqliteConnection c, Swap root) =>
        root.TrackId is null ? Read(c, "parent_id=@id", ("@id", root.Id)) : [root];

    private static List<Swap> Read(SqliteConnection c, string predicate, params (string, object?)[] parameters) => c.Query($"""
        SELECT id,parent_id,track_id,position,kind,state,expected_file_id,expected_sha256,expected_mtime,previous_path,
            trash_path,new_file_id,new_sha256,staging_path,target_path,undo_of,operation,grant_epoch,created_at,
            retired_at,previous_removed,discard_previous,notified,review_as_new,imported,error_code,error_position,media_scanned,added_track_id,dismissed
        FROM file_swap WHERE {predicate} ORDER BY position,id
        """, r => new Swap(r.GetInt64(0), r.GetInt64OrNull(1), r.GetInt64OrNull(2), r.IsDBNull(3) ? null : r.GetInt32(3),
            r.GetString(4), r.GetString(5), r.GetInt64OrNull(6) is { } file ? new(file, r.GetString(7)) : null,
            r.GetInt64OrNull(8), r.GetStringOrNull(9), r.GetStringOrNull(10), r.GetInt64OrNull(11), r.GetStringOrNull(12),
            r.GetStringOrNull(13), r.GetStringOrNull(14), r.GetInt64OrNull(15), r.GetStringOrNull(16), r.GetInt64OrNull(17),
            r.GetInt64(18), r.GetInt64OrNull(19), r.GetBoolean(20), r.GetBoolean(21), r.GetBoolean(22), r.GetBoolean(23),
            r.GetBoolean(24), r.GetStringOrNull(25), r.IsDBNull(26) ? null : r.GetInt32(26), r.GetInt32(27), r.GetInt64OrNull(28), r.GetBoolean(29)), parameters);

    private static long Insert(SqliteConnection c, long? parent, long? track, int? position, string kind, string state, long created,
        FileSwapVersion? expected = null, string? staging = null, string? hash = null, long? undo = null,
        string? operation = null, long? epoch = null, long? job = null, long? expectedMtime = null,
        long? newFile = null, bool discard = false) => c.Insert("""
        INSERT INTO file_swap (parent_id,track_id,position,kind,state,created_at,expected_file_id,expected_sha256,
            staging_path,new_sha256,undo_of,operation,grant_epoch,download_job_id,expected_mtime,new_file_id,discard_previous)
        VALUES (@parent,@track,@pos,@kind,@state,@created,@old,@old_sha,@staging,@sha,@undo,@operation,@epoch,@job,@mtime,@new,@discard)
        """, ("@parent", parent), ("@track", track), ("@pos", position), ("@kind", kind), ("@state", state), ("@created", created),
        ("@old", expected?.FileId), ("@old_sha", expected?.Sha256), ("@staging", staging), ("@sha", hash), ("@undo", undo),
        ("@operation", operation), ("@epoch", epoch), ("@job", job), ("@mtime", expectedMtime), ("@new", newFile), ("@discard", discard));

    // Runs inside the download store's transaction that cancels the job, so a later switch transaction sees the cancellation.
    internal static void CancelRepair(SqliteConnection c, long job) => c.Execute("""
        UPDATE file_swap SET state='cancelled',error_code=@error,error_position=NULL
        WHERE download_job_id=@job AND parent_id IS NULL AND state IN ('review','pending')
        """, ("@error", JobCancelled), ("@job", job));

    private static void SetGroup(SqliteConnection c, long id, string state, string? error = null, int? position = null) =>
        c.Execute("UPDATE file_swap SET state=@state,error_code=@error,error_position=@pos WHERE id=@id OR parent_id=@id",
            ("@state", state), ("@error", error), ("@pos", position), ("@id", id));

    private sealed record FileRow(long Id, string Path, string? Sha, FileStamp Stamp);

    private sealed record Swap(long Id, long? ParentId, long? TrackId, int? Position, string Kind, string State,
        FileSwapVersion? Expected, long? ExpectedMtime, string? PreviousPath, string? TrashPath, long? NewFile, string? NewSha,
        string? Staging, string? Target, long? UndoOf, string? Operation, long? Epoch, long Created, long? Retired,
        bool Removed, bool Discard, bool Notified, bool AsNew, bool Imported, string? Error, int? ErrorPosition, int MediaScanned, long? AddedTrack, bool Dismissed);
}
