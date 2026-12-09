using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Scanning;

namespace PocketMusic.Core.Library.State;

/// <summary>
/// Result of «Найти файл».
/// </summary>
public enum FindFileResult
{
    /// <summary>
    /// «Файл найден»: the track is available again.
    /// </summary>
    Found,

    /// <summary>
    /// «Файл не найден в Music/PocketMusic/Library», with the action «Убрать».
    /// </summary>
    NotFound,
}

/// <summary>
/// Commands that change the state of tracks: hide, trash, restore, delete, find a missing file. Each command is one
/// transaction followed by a <see cref="LibraryChange"/>; «Отменить» in a snackbar runs the reverse command.
/// </summary>
public interface ILibraryCommands
{
    /// <summary>
    /// «Скрыть» tracks: they leave lists, search and mixes; files stay.
    /// </summary>
    /// <param name="trackIds">
    /// Tracks to hide.
    /// </param>
    /// <returns>
    /// A task that completes after the commit.
    /// </returns>
    Task HideTracksAsync(IReadOnlyList<long> trackIds);

    /// <summary>
    /// «Скрыть» an album: it and all its tracks, including files added later, are hidden.
    /// </summary>
    /// <param name="releaseId">
    /// The album.
    /// </param>
    /// <returns>
    /// A task that completes after the commit.
    /// </returns>
    Task HideReleaseAsync(long releaseId);

    /// <summary>
    /// «Вернуть» hidden tracks.
    /// </summary>
    /// <param name="trackIds">
    /// Tracks to show again.
    /// </param>
    /// <returns>
    /// A task that completes after the commit.
    /// </returns>
    Task UnhideTracksAsync(IReadOnlyList<long> trackIds);

    /// <summary>
    /// «Вернуть» a hidden album.
    /// </summary>
    /// <param name="releaseId">
    /// The album.
    /// </param>
    /// <returns>
    /// A task that completes after the commit.
    /// </returns>
    Task UnhideReleaseAsync(long releaseId);

    /// <summary>
    /// «В корзину»: the tracks leave every list and the queue for 30 days.
    /// </summary>
    /// <param name="trackIds">
    /// Tracks to trash.
    /// </param>
    /// <returns>
    /// A task that completes after the commit.
    /// </returns>
    Task TrashTracksAsync(IReadOnlyList<long> trackIds);

    /// <summary>
    /// «В корзину» for an album: all its active tracks.
    /// </summary>
    /// <param name="releaseId">
    /// The album.
    /// </param>
    /// <returns>
    /// A task that completes after the commit.
    /// </returns>
    Task TrashReleaseAsync(long releaseId);

    /// <summary>
    /// «Восстановить» tracks from the trash with their IDs, ♥ and places in playlists.
    /// </summary>
    /// <param name="trackIds">
    /// Tracks in the trash.
    /// </param>
    /// <returns>
    /// A task that completes after the commit.
    /// </returns>
    Task RestoreTracksAsync(IReadOnlyList<long> trackIds);

    /// <summary>
    /// Undoes a restore using the track's original trash timestamp, while the track is still active.
    /// </summary>
    Task UndoRestoreTrackAsync(long trackId, DateTimeOffset? trashedAt);

    /// <summary>
    /// «Удалить сейчас».
    /// </summary>
    /// <param name="trackIds">
    /// Tracks in the trash.
    /// </param>
    /// <returns>
    /// The outcome.
    /// </returns>
    Task<PurgeResult> PurgeNowAsync(IReadOnlyList<long> trackIds);

    /// <summary>
    /// «Очистить корзину».
    /// </summary>
    /// <returns>
    /// The outcome.
    /// </returns>
    Task<PurgeResult> EmptyTrashAsync();

    /// <summary>
    /// «Найти файл»: rescans <c>Library/</c> (or waits for the running scan) and reports whether the track has a file again.
    /// </summary>
    /// <param name="trackId">
    /// A track whose file is missing.
    /// </param>
    /// <returns>
    /// Whether the file was found.
    /// </returns>
    Task<FindFileResult> FindFileAsync(long trackId);

    /// <summary>
    /// «Убрать» a track whose file is missing: it goes to the trash.
    /// </summary>
    /// <param name="trackId">
    /// The track.
    /// </param>
    /// <returns>
    /// A task that completes after the commit.
    /// </returns>
    Task RemoveMissingAsync(long trackId);
}

/// <inheritdoc cref="ILibraryCommands" />
public sealed class LibraryCommands : ILibraryCommands
{
    private readonly LibraryDbWriter _writer;
    private readonly ITrashPurger _purger;
    private readonly ILibraryScanner _scanner;
    private readonly LibraryEvents _events;
    private readonly TimeProvider _time;

    public LibraryCommands(LibraryDbWriter writer, ITrashPurger purger, ILibraryScanner scanner, LibraryEvents events, TimeProvider time)
    {
        _writer = writer;
        _purger = purger;
        _scanner = scanner;
        _events = events;
        _time = time;
    }

    /// <inheritdoc />
    public Task HideTracksAsync(IReadOnlyList<long> trackIds)
    {
        return UpdateTracksAsync(trackIds, "hidden_at = @now", "hidden_at IS NULL AND state <> 'deleted'", LibraryChangeKind.Hidden);
    }

    /// <inheritdoc />
    public Task UnhideTracksAsync(IReadOnlyList<long> trackIds)
    {
        return UpdateTracksAsync(trackIds, "hidden_at = NULL", "hidden_at IS NOT NULL", LibraryChangeKind.Unhidden);
    }

    /// <inheritdoc />
    public Task TrashTracksAsync(IReadOnlyList<long> trackIds)
    {
        return UpdateTracksAsync(trackIds, "state = 'trashed', trashed_at = @now", "state = 'active'", LibraryChangeKind.Trashed);
    }

    /// <inheritdoc />
    public Task RestoreTracksAsync(IReadOnlyList<long> trackIds)
    {
        return UpdateTracksAsync(trackIds, "state = 'active', trashed_at = NULL", "state = 'trashed'", LibraryChangeKind.Restored);
    }

    /// <inheritdoc />
    public async Task UndoRestoreTrackAsync(long trackId, DateTimeOffset? trashedAt)
    {
        var changed = await _writer.ExecuteAsync(c => c.Execute(
            "UPDATE track SET state = 'trashed', trashed_at = @time WHERE id = @id AND state = 'active'",
            ("@id", trackId), ("@time", trashedAt?.ToUnixTimeMilliseconds()))).ConfigureAwait(false);
        if (changed > 0) _events.Raise(new LibraryChange([trackId], LibraryChangeKind.Trashed));
    }

    /// <inheritdoc />
    public Task HideReleaseAsync(long releaseId)
    {
        return UpdateReleaseAsync(releaseId, "hidden_at = @now", LibraryChangeKind.Hidden);
    }

    /// <inheritdoc />
    public Task UnhideReleaseAsync(long releaseId)
    {
        return UpdateReleaseAsync(releaseId, "hidden_at = NULL", LibraryChangeKind.Unhidden);
    }

    /// <inheritdoc />
    public async Task TrashReleaseAsync(long releaseId)
    {
        var ids = await _writer.Database.ReadAsync(
            c => c.Query("SELECT id FROM track WHERE release_id = @r AND state = 'active'", r => r.GetInt64(0), ("@r", releaseId))).ConfigureAwait(false);
        await TrashTracksAsync(ids).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<PurgeResult> PurgeNowAsync(IReadOnlyList<long> trackIds)
    {
        return _purger.PurgeNowAsync(trackIds);
    }

    /// <inheritdoc />
    public Task<PurgeResult> EmptyTrashAsync()
    {
        return _purger.EmptyTrashAsync();
    }

    /// <inheritdoc />
    public async Task<FindFileResult> FindFileAsync(long trackId)
    {
        try
        {
            // A running full scan answers the question; anything narrower cannot, so a full scan follows it (requests
            // made while a scan runs are merged into one scan after it).
            if (_scanner.ActiveScope is { IsFull: true } && _scanner.ActiveRun is { } running)
            {
                await running.ConfigureAwait(false);
            }
            else
            {
                await _scanner.RequestScanAsync(ScanScope.Full).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }

        // Asked of the files themselves: the status view ranks hidden and trashed above missing.
        var available = await _writer.Database.ReadAsync(c => c.Scalar<long>(
            """
            SELECT count(*) FROM track_file tf JOIN file f ON f.id = tf.file_id JOIN track t ON t.id = tf.track_id
            WHERE tf.track_id = @t AND f.publish_state = 'published' AND t.state <> 'deleted'
            """,
            ("@t", trackId))).ConfigureAwait(false);
        return available > 0 ? FindFileResult.Found : FindFileResult.NotFound;
    }

    /// <inheritdoc />
    public Task RemoveMissingAsync(long trackId)
    {
        return TrashTracksAsync([trackId]);
    }

    private async Task UpdateTracksAsync(IReadOnlyList<long> trackIds, string set, string condition, LibraryChangeKind kind)
    {
        if (trackIds.Count == 0)
        {
            return;
        }

        var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
        var changed = await _writer.ExecuteAsync(c =>
        {
            var (list, parameters) = Sql.InList(trackIds);
            var ids = c.Query($"SELECT id FROM track WHERE id IN {list} AND {condition}", r => r.GetInt64(0), parameters);
            if (ids.Count > 0)
            {
                var (changedList, changedParameters) = Sql.InList(ids, "c");
                c.Execute($"UPDATE track SET {set} WHERE id IN {changedList}", [.. changedParameters, ("@now", now)]);
            }

            return ids;
        }).ConfigureAwait(false);
        _events.Raise(new LibraryChange(changed, kind));
    }

    private async Task UpdateReleaseAsync(long releaseId, string set, LibraryChangeKind kind)
    {
        var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
        var tracks = await _writer.ExecuteAsync(c =>
        {
            c.Execute($"UPDATE release SET {set} WHERE id = @r", ("@r", releaseId), ("@now", now));
            return TracksOf(c, releaseId);
        }).ConfigureAwait(false);
        _events.Raise(new LibraryChange(tracks, kind));
    }

    private static List<long> TracksOf(SqliteConnection c, long releaseId)
    {
        return c.Query("SELECT id FROM track WHERE release_id = @r AND state <> 'deleted'", r => r.GetInt64(0), ("@r", releaseId));
    }
}
