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
public sealed record PurgeResult(int DeletedTracks, int DeletedFiles, int FailedTracks, bool NoAccess);

/// <summary>
/// Final deletion of tracks from the trash: their files (unless other tracks need them) and then the track itself, which
/// stays as a tombstone so that the listening history keeps referring to it.
/// </summary>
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
        _files = files;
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
        var ids = await _writer.Database.ReadAsync(
            c => c.Query("SELECT id FROM track WHERE state = 'trashed' AND trashed_at <= @limit", r => r.GetInt64(0), ("@limit", limit)),
            cancellationToken).ConfigureAwait(false);
        return await PurgeAllAsync(ids, limit, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<PurgeResult> PurgeNowAsync(IReadOnlyList<long> trackIds, CancellationToken cancellationToken = default)
    {
        return PurgeAsync(trackIds, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<PurgeResult> EmptyTrashAsync(CancellationToken cancellationToken = default)
    {
        var ids = await _writer.Database.ReadAsync(
            c => c.Query("SELECT id FROM track WHERE state = 'trashed'", r => r.GetInt64(0)),
            cancellationToken).ConfigureAwait(false);
        return await PurgeAllAsync(ids, null, cancellationToken).ConfigureAwait(false);
    }

    private async Task<PurgeResult> PurgeAllAsync(IReadOnlyList<long> ids, long? limit, CancellationToken token)
    {
        var tracks = await PurgeAsync(ids, token).ConfigureAwait(false);
        if (_swaps is null) return tracks;
        var copies = await _swaps.PurgeCopiesAsync(null, limit, token).ConfigureAwait(false);
        return new(tracks.DeletedTracks, tracks.DeletedFiles + copies.DeletedFiles,
            tracks.FailedTracks + copies.FailedTracks, tracks.NoAccess || copies.NoAccess);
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

    private async Task<PurgeResult> PurgeAsync(IReadOnlyList<long> trackIds, CancellationToken cancellationToken)
    {
        if (trackIds.Count == 0)
        {
            return new PurgeResult(0, 0, 0, false);
        }

        if (!_storage.HasCollectionAccess || !_storage.IsMounted)
        {
            _logger.LogInformation("{Code} No file access: {Count} tracks stay in the trash.", LibraryCodes.PurgeFailed, trackIds.Count);
            return new PurgeResult(0, 0, trackIds.Count, true);
        }

        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var libraryRoot = Path.GetFullPath(CollectionPaths.Library(_storage.CollectionRoot));
            var purged = new List<long>();
            var deletedPaths = new List<string>();
            var failed = 0;
            try
            {
                foreach (var trackId in trackIds.Distinct())
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    // Claim, delete and tombstone in one writer transaction: a restore or a new link to the file is queued
                    // behind it, so it either happens before (and the track is no longer trashed) or after the deletion. A started
                    // deletion is always waited for, its outcome must not be lost; one still queued at the stop deletes nothing.
                    var outcome = await _writer.ExecuteAsync(c =>
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        return PurgeTrack(c, trackId, libraryRoot, deletedPaths);
                    }, CancellationToken.None).ConfigureAwait(false);
                    switch (outcome)
                    {
                        case TrackOutcome.Deleted:
                            purged.Add(trackId);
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
            }

            if (purged.Count > 0 && _swaps is not null)
            {
                await _swaps.ReconcileAsync(cancellationToken).ConfigureAwait(false);
            }

            return new PurgeResult(purged.Count, deletedPaths.Count, failed, false);
        }
        finally
        {
            _lock.Release();
        }
    }

    // Files are gone for good even when the transaction fails after them: each goes to the list of the caller at once.
    private TrackOutcome PurgeTrack(SqliteConnection c, long trackId, string libraryRoot, List<string> deletedPaths)
    {
        if (c.Scalar<string>("SELECT state FROM track WHERE id = @t", ("@t", trackId)) != "trashed")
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

        var files = c.Query(
            """
            SELECT f.id, f.path, f.size, f.mtime,
                EXISTS (SELECT 1 FROM track_file other JOIN track t ON t.id = other.track_id
                        WHERE other.file_id = f.id AND other.track_id <> @t AND t.state <> 'deleted')
                OR EXISTS (SELECT 1 FROM file_swap s WHERE s.expected_file_id=f.id AND s.expected_sha256=f.sha256
                    AND s.previous_removed=0 AND s.state IN ('switched','retired','done'))
            FROM track_file tf JOIN file f ON f.id = tf.file_id
            WHERE tf.track_id = @t
            """,
            r => new PlannedFile(r.GetInt64(0), r.GetString(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4) == 1),
            ("@t", trackId));

        var gone = new List<long>();
        var ok = true;
        foreach (var file in files.Where(f => !f.Shared))
        {
            if (!CollectionPaths.IsInside(file.Path, libraryRoot))
            {
                _logger.LogWarning("File outside Library/ is not deleted: {Path}", file.Path);
                gone.Add(file.Id);
                continue;
            }

            try
            {
                var stamp = _files.GetStamp(file.Path);
                if (stamp is null)
                {
                    gone.Add(file.Id);
                    continue;
                }

                if (stamp.Value.Size != file.Size || stamp.Value.MtimeMs != file.MtimeMs)
                {
                    // Another file took the path since it was indexed: it is not this track's audio.
                    _logger.LogInformation("Path holds a different file now, left in place: {Path}", file.Path);
                    gone.Add(file.Id);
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
        Failed,
        Skipped,
    }

    private sealed record PlannedFile(long Id, string Path, long Size, long MtimeMs, bool Shared);
}
