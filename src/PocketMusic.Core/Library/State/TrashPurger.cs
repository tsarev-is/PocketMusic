using PocketMusic.Core.DataSafety.Publishing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Library.State;

/// <summary>
/// Outcome of a purge.
/// </summary>
/// <param name="DeletedTracks">
/// Tracks that became tombstones (<c>state = 'deleted'</c>).
/// </param>
/// <param name="DeletedFiles">
/// Files removed from the disk.
/// </param>
/// <param name="FailedTracks">
/// Tracks left in the trash because a file could not be deleted.
/// </param>
/// <param name="NoAccess">
/// Whether nothing was done for lack of file access.
/// </param>
public sealed record PurgeResult(int DeletedTracks, int DeletedFiles, int FailedTracks, bool NoAccess)
{
    /// <summary>
    /// Tracks that are in the library again: the file on the disk is not the one that was sent to the trash, so it was not deleted.
    /// </summary>
    public int ReturnedTracks { get; init; }
}

/// <summary>
/// Final deletion of tracks from the trash: their files (unless other tracks need them) and then the track itself, which
/// stays as a tombstone so that the listening history keeps referring to it.
/// </summary>
/// <remarks>
/// Only the very file that was sent to the trash is deleted. When it was changed or found in another place since, nothing is, and the track goes
/// back to the library: the owner did not send these bytes to the trash.
/// </remarks>
public interface ITrashPurger
{
    /// <summary>
    /// Deletes tracks that have been in the trash for <see cref="TrashPurger.RetentionPeriod"/> or longer.
    /// </summary>
    /// <param name="cancellationToken">
    /// Stops before the next track.
    /// </param>
    /// <returns>
    /// The outcome.
    /// </returns>
    Task<PurgeResult> PurgeExpiredAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// «Удалить сейчас»: deletes the given tracks from the trash at once.
    /// </summary>
    /// <param name="trackIds">
    /// Tracks in the trash.
    /// </param>
    /// <param name="cancellationToken">
    /// Stops before the next track.
    /// </param>
    /// <returns>
    /// The outcome.
    /// </returns>
    Task<PurgeResult> PurgeNowAsync(IReadOnlyList<long> trackIds, CancellationToken cancellationToken = default);

    /// <summary>
    /// «Очистить корзину»: deletes every track in the trash.
    /// </summary>
    /// <param name="cancellationToken">
    /// Stops before the next track.
    /// </param>
    /// <returns>
    /// The outcome.
    /// </returns>
    Task<PurgeResult> EmptyTrashAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Bytes «Очистить корзину» would free, for the offer «Очистить корзину (N МБ)» when space runs short.
    /// </summary>
    /// <param name="cancellationToken">
    /// Cancels the query.
    /// </param>
    /// <returns>
    /// Total size of the files only trashed tracks use.
    /// </returns>
    Task<long> GetTrashSizeAsync(CancellationToken cancellationToken = default);
}

/// <inheritdoc cref="ITrashPurger" />
public sealed class TrashPurger : ITrashPurger
{
    /// <summary>
    /// How long a track stays in the trash.
    /// </summary>
    public static readonly TimeSpan RetentionPeriod = TimeSpan.FromDays(30);

    /// <summary>
    /// How often expired tracks are purged while the process lives.
    /// </summary>
    public static readonly TimeSpan Interval = TimeSpan.FromHours(24);

    private readonly IPublishFileSystem _files;
    private readonly FileSwapService? _swaps;
    private readonly LibraryDbWriter _writer;
    private readonly IStorageAccess _storage;
    private readonly IMediaIndexNotifier _mediaIndex;
    private readonly LibraryEvents _events;
    private readonly TimeProvider _time;
    private readonly ILogger<TrashPurger> _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);

    public TrashPurger(LibraryDbWriter writer, IStorageAccess storage, IMediaIndexNotifier mediaIndex, LibraryEvents events, TimeProvider time, ILogger<TrashPurger> logger, IPublishFileSystem files, FileSwapService? swaps = null)
    {
        _files = CollectionFileSystem.Of(files, storage);
        _swaps = swaps;
        _writer = writer;
        _storage = storage;
        _mediaIndex = mediaIndex;
        _events = events;
        _time = time;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<PurgeResult> PurgeExpiredAsync(CancellationToken cancellationToken = default)
    {
        var limit = (_time.GetUtcNow() - RetentionPeriod).ToUnixTimeMilliseconds();
        var entries = await _writer.Database.ReadAsync(
            c => c.Query("SELECT id, trashed_at FROM track WHERE state = 'trashed' AND trashed_at <= @limit", Entry, ("@limit", limit)),
            cancellationToken).ConfigureAwait(false);
        return await PurgeAllAsync(entries, limit, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<PurgeResult> PurgeNowAsync(IReadOnlyList<long> trackIds, CancellationToken cancellationToken = default)
    {
        var chosen = trackIds.ToHashSet();
        var entries = await _writer.Database.ReadAsync(
            c => c.Query("SELECT id, trashed_at FROM track WHERE state = 'trashed'", Entry), cancellationToken).ConfigureAwait(false);
        return await PurgeAsync(entries.Where(entry => chosen.Contains(entry.TrackId)).ToList(), cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<PurgeResult> EmptyTrashAsync(CancellationToken cancellationToken = default)
    {
        var entries = await _writer.Database.ReadAsync(
            c => c.Query("SELECT id, trashed_at FROM track WHERE state = 'trashed'", Entry),
            cancellationToken).ConfigureAwait(false);
        return await PurgeAllAsync(entries, null, cancellationToken).ConfigureAwait(false);
    }

    private static (long TrackId, long? TrashedAt) Entry(SqliteDataReader r) => (r.GetInt64(0), r.GetInt64OrNull(1));

    private async Task<PurgeResult> PurgeAllAsync(IReadOnlyList<(long TrackId, long? TrashedAt)> entries, long? limit, CancellationToken token)
    {
        var tracks = await PurgeAsync(entries, token).ConfigureAwait(false);
        if (_swaps is null) return tracks;
        var copies = await _swaps.PurgeCopiesAsync(null, limit, token).ConfigureAwait(false);
        return new(tracks.DeletedTracks, tracks.DeletedFiles + copies.DeletedFiles,
            tracks.FailedTracks + copies.FailedTracks, tracks.NoAccess || copies.NoAccess) { ReturnedTracks = tracks.ReturnedTracks };
    }

    /// <inheritdoc />
    public Task<long> GetTrashSizeAsync(CancellationToken cancellationToken = default)
    {
        return _writer.Database.ReadAsync(
            c => c.Scalar<long>(
                """
                SELECT coalesce(sum(f.size), 0) FROM file f
                WHERE EXISTS (SELECT 1 FROM track_file tf JOIN track t ON t.id = tf.track_id WHERE tf.file_id = f.id AND t.state = 'trashed')
                  AND NOT EXISTS (SELECT 1 FROM track_file tf JOIN track t ON t.id = tf.track_id WHERE tf.file_id = f.id AND t.state = 'active')
                  AND f.publish_state = 'published'
                """) + c.Scalar<long>(FileSwapService.TrashBytes),
            cancellationToken);
    }

    /// <summary>
    /// Purges expired tracks every <see cref="Interval"/> until <paramref name="cancellationToken"/> is cancelled.
    /// </summary>
    /// <param name="cancellationToken">
    /// Stops the loop.
    /// </param>
    /// <returns>
    /// A task that completes when the loop stops.
    /// </returns>
    public async Task RunPeriodicAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(Interval, _time);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                try
                {
                    if (_swaps is not null) await _swaps.ReconcileAsync(cancellationToken).ConfigureAwait(false);
                    await PurgeExpiredAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    _logger.LogError(exception, "Periodic trash purge failed.");
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    // Each entry is purged as it was chosen: a track that left the trash and came back meanwhile is another entry with days of its own.
    private async Task<PurgeResult> PurgeAsync(IReadOnlyList<(long TrackId, long? TrashedAt)> entries, CancellationToken cancellationToken)
    {
        if (entries.Count == 0)
        {
            return new PurgeResult(0, 0, 0, false);
        }

        if (!_storage.HasCollectionAccess || !_storage.IsMounted)
        {
            _logger.LogInformation("{Code} No file access: {Count} tracks stay in the trash.", LibraryCodes.PurgeFailed, entries.Count);
            return new PurgeResult(0, 0, entries.Count, true);
        }

        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var libraryRoot = Path.GetFullPath(_storage.LibraryRoot);
            var purged = new List<long>();
            var returned = new List<long>();
            var deletedPaths = new List<string>();
            var failed = 0;
            try
            {
                foreach (var (trackId, trashedAt) in entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    // The files are read before the transaction, which would hold up every other change of the library.
                    var read = await ReadFilesAsync(trackId, libraryRoot, cancellationToken).ConfigureAwait(false);

                    // Claim, delete and tombstone in one writer transaction: a restore or a new link to the file is queued
                    // behind it, so it either happens before (and the track is no longer trashed) or after the deletion. A started
                    // deletion is always waited for, its outcome must not be lost; one still queued at the stop deletes nothing.
                    var outcome = await _writer.ExecuteAsync(c =>
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        return PurgeTrack(c, trackId, trashedAt, libraryRoot, read, deletedPaths);
                    }, CancellationToken.None).ConfigureAwait(false);
                    switch (outcome)
                    {
                        case TrackOutcome.Deleted:
                            purged.Add(trackId);
                            break;
                        case TrackOutcome.Returned:
                            returned.Add(trackId);
                            break;
                        case TrackOutcome.Failed:
                            failed++;
                            break;
                    }
                }
            }
            finally
            {
                // Also after a stop halfway: these tracks and files are gone already.
                if (deletedPaths.Count > 0)
                {
                    _mediaIndex.NotifyChanged(deletedPaths);
                }

                if (purged.Count > 0)
                {
                    _events.Raise(new LibraryChange(purged, LibraryChangeKind.Deleted));
                }

                _events.Raise(new LibraryChange(returned, LibraryChangeKind.Restored));
            }

            if (purged.Count > 0 && _swaps is not null)
            {
                await _swaps.ReconcileAsync(cancellationToken).ConfigureAwait(false);
            }

            return new PurgeResult(purged.Count, deletedPaths.Count, failed, false) { ReturnedTracks = returned.Count };
        }
        finally
        {
            _lock.Release();
        }
    }

    // The hashes of the files a purge would delete, with the stamps they were read under. A file that cannot be read has none.
    private async Task<Dictionary<string, (FileStamp Stamp, string Sha)>> ReadFilesAsync(long trackId, string libraryRoot, CancellationToken cancellationToken)
    {
        var files = await _writer.Database.ReadAsync(c => Files(c, trackId), cancellationToken).ConfigureAwait(false);
        var read = new Dictionary<string, (FileStamp Stamp, string Sha)>(StringComparer.Ordinal);
        foreach (var file in files.Where(f => !f.Shared && !f.ReadSince && f.Sha is not null && CollectionPaths.IsInside(f.Path, libraryRoot)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (_files.GetStamp(file.Path) is { } stamp && stamp == file.Stamp)
                {
                    read[file.Path] = (stamp, _files.ComputeSha256(file.Path));
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning($"{LibraryCodes.PurgeFailed} File could not be read ({exception.Message}): {file.Path}");
            }
        }

        return read;
    }

    // What was read of a file after its track went to the trash is another file: also in a library whose earlier version took it into the
    // track without a word. The time the app itself read it for its own changes stays what it was (LibraryIndexer).
    private static List<PlannedFile> Files(SqliteConnection c, long trackId) =>
        [.. Rows(c, trackId).Select(file => file.Shared || !IsUsedUnderAnotherSpelling(c, file) ? file : file with { Shared = true })];

    // A storage that ignores the case of letters opens one file by both paths, and the database keeps them as two. SQLite compares only
    // Latin letters without case, so the names are compared here.
    private static bool IsUsedUnderAnotherSpelling(SqliteConnection c, PlannedFile file) => c.Query(
        """
        SELECT f.path FROM file f WHERE length(f.path) = length(@p) AND f.id <> @f
            AND EXISTS (SELECT 1 FROM track_file tf JOIN track t ON t.id = tf.track_id WHERE tf.file_id = f.id AND t.state = 'active')
        """, r => r.GetString(0), ("@p", file.Path), ("@f", file.Id)).Exists(path => string.Equals(path, file.Path, StringComparison.OrdinalIgnoreCase));

    private static List<PlannedFile> Rows(SqliteConnection c, long trackId) => c.Query(
        """
        SELECT f.id, f.path, f.size, f.mtime,
            EXISTS (SELECT 1 FROM track_file other JOIN track t ON t.id = other.track_id
                    WHERE other.file_id = f.id AND other.track_id <> @t AND t.state <> 'deleted')
            OR EXISTS (SELECT 1 FROM file_swap s WHERE s.expected_file_id=f.id AND s.expected_sha256=f.sha256
                AND s.previous_removed=0 AND s.state IN ('switched','retired','done')),
            f.sha256, coalesce(f.tags_read_at > own.trashed_at, 0),
            EXISTS (SELECT 1 FROM scan_skip s WHERE s.path = f.path), coalesce((SELECT s.size FROM scan_skip s WHERE s.path = f.path), 0),
            coalesce((SELECT s.mtime FROM scan_skip s WHERE s.path = f.path), 0)
        FROM track_file tf JOIN file f ON f.id = tf.file_id JOIN track own ON own.id = tf.track_id
        WHERE tf.track_id = @t
        """,
        r => new PlannedFile(r.GetInt64(0), r.GetString(1), new FileStamp(r.GetInt64(2), r.GetInt64(3)), r.GetBoolean(4), r.GetStringOrNull(5), r.GetBoolean(6),
            r.GetBoolean(7) ? new FileStamp(r.GetInt64(8), r.GetInt64(9)) : null),
        ("@t", trackId));

    // Files are gone for good even when the transaction fails after them: each goes to the list of the caller at once.
    private TrackOutcome PurgeTrack(SqliteConnection c, long trackId, long? trashedAt, string libraryRoot, Dictionary<string, (FileStamp Stamp, string Sha)> read, List<string> deletedPaths)
    {
        if (c.Scalar<long>("SELECT EXISTS (SELECT 1 FROM track WHERE id = @t AND state = 'trashed' AND trashed_at IS @at)", ("@t", trackId), ("@at", trashedAt)) == 0)
        {
            return TrackOutcome.Skipped;
        }

        if (c.Scalar<long>(
                """
                SELECT EXISTS (SELECT 1 FROM track_file tf JOIN enrichment_item i ON i.file_id = tf.file_id WHERE tf.track_id = @t AND i.write_state IN ('copying', 'swapped'))
                    OR EXISTS (SELECT 1 FROM track_file tf JOIN album_change_member m ON m.file_id = tf.file_id JOIN album_change a ON a.id = m.change_id
                        WHERE tf.track_id = @t AND a.state IN ('installing', 'switched'))
                """, ("@t", trackId)) != 0)
        {
            // Its file is changing places with a copy, by itself or with its album: deleted now, the copy or the original would come back as a new track.
            return TrackOutcome.Failed;
        }

        var files = Files(c, trackId);
        var gone = new List<long>();
        var doomed = new List<PlannedFile>();
        var ok = true;

        // Every file is judged before the first one goes: a track that comes back comes back with all it has.
        foreach (var file in files.Where(f => !f.Shared))
        {
            if (!CollectionPaths.IsInside(file.Path, libraryRoot) || CollectionFileSystem.IsBehindLink(file.Path, libraryRoot))
            {
                _logger.LogWarning($"File outside Library/ is not deleted: {file.Path}");
                gone.Add(file.Id);
                continue;
            }

            try
            {
                if (_files.GetStamp(file.Path) is not { } stamp || stamp == file.Rejected)
                {
                    // Gone; what the scan found there and did not take for music is not the file of the track.
                    gone.Add(file.Id);
                }
                else if (file.ReadSince || stamp == file.Stamp && file.Sha is not null && read.TryGetValue(file.Path, out var seen) && seen.Stamp == stamp && seen.Sha != file.Sha)
                {
                    return Return(c, trackId, file);
                }
                else if (stamp != file.Stamp)
                {
                    // Only a scan can tell the same song with other tags from another one: then the track comes back or loses this file.
                    _logger.LogInformation($"Path holds a different file now, left in place until the next scan: {file.Path}");
                    ok = false;
                }
                else if (file.Sha is not null && !(read.TryGetValue(file.Path, out var known) && known.Stamp == stamp))
                {
                    ok = false;
                }
                else
                {
                    doomed.Add(file);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning($"{LibraryCodes.PurgeFailed} File could not be looked at ({exception.Message}): {file.Path}");
                ok = false;
            }
        }

        if (!ok)
        {
            return TrackOutcome.Failed;
        }

        foreach (var file in doomed)
        {
            try
            {
                // The files before it took their time: looked at once more, a changed one stays until a scan tells what it is.
                if (_files.GetStamp(file.Path) is { } last && last != file.Stamp)
                {
                    _logger.LogInformation($"The file changed while the trash was emptied and stays: {file.Path}");
                    ok = false;
                    continue;
                }

                _files.Delete(file.Path);
                deletedPaths.Add(file.Path);
                gone.Add(file.Id);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning("{Code} File could not be deleted ({Reason}): {Path}", LibraryCodes.PurgeFailed, exception.Message, file.Path);
                ok = false;
            }
        }

        if (!ok)
        {
            // The track stays in the trash, linked only to files that still exist; the next purge retries the rest.
            DropFiles(c, gone);
            return TrackOutcome.Failed;
        }

        c.Execute("UPDATE track SET state = 'deleted' WHERE id = @t AND state = 'trashed'", ("@t", trackId));
        c.Execute("DELETE FROM track_file WHERE track_id = @t", ("@t", trackId));
        DropFiles(c, gone);
        var shared = files.Where(f => f.Shared).Select(f => f.Id).ToList();
        if (shared.Count > 0)
        {
            var (list, parameters) = Sql.InList(shared, "f");
            c.Execute($"""
                DELETE FROM file WHERE id IN {list} AND NOT EXISTS (SELECT 1 FROM track_file WHERE file_id = file.id)
                    AND NOT EXISTS (SELECT 1 FROM file_swap s WHERE s.expected_file_id=file.id AND s.expected_sha256=file.sha256
                        AND s.previous_removed=0 AND s.state IN ('switched','retired','done'))
                """, parameters);
        }

        return TrackOutcome.Deleted;
    }

    private TrackOutcome Return(SqliteConnection c, long trackId, PlannedFile file)
    {
        _logger.LogInformation($"The file is not the one that was sent to the trash; the track is back in the library: {file.Path}");
        c.Execute("UPDATE track SET state = 'active', trashed_at = NULL WHERE id = @t", ("@t", trackId));

        // A time of reading from a clock that ran ahead would bring the track back from the trash every time.
        c.Execute("UPDATE file SET tags_read_at = min(tags_read_at, @now) WHERE id = @f", ("@now", _time.GetUtcNow().ToUnixTimeMilliseconds()), ("@f", file.Id));
        if (!file.ReadSince)
        {
            // Changed under the same size and time: without its hash the next scan reads the tags of these bytes.
            c.Execute("UPDATE file SET sha256 = NULL WHERE id = @f", ("@f", file.Id));
        }

        return TrackOutcome.Returned;
    }

    private static void DropFiles(SqliteConnection c, IReadOnlyList<long> fileIds)
    {
        if (fileIds.Count == 0)
        {
            return;
        }

        var (list, parameters) = Sql.InList(fileIds, "f");
        c.Execute($"DELETE FROM track_file WHERE file_id IN {list}", parameters);
        c.Execute($"DELETE FROM file WHERE id IN {list}", parameters);
    }

    private enum TrackOutcome
    {
        Deleted,
        Returned,
        Failed,
        Skipped,
    }

    // ReadSince: read by a scan after the track went to the trash. Rejected: the stamp under which a scan found something else than music at the path.
    private sealed record PlannedFile(long Id, string Path, FileStamp Stamp, bool Shared, string? Sha, bool ReadSince, FileStamp? Rejected);
}
