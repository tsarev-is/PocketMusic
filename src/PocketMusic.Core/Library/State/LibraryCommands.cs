using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Indexing;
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
    /// Hides or trashes the selection and captures affected visibility and pins for one undo.
    /// </summary>
    /// <param name="trackIds">
    /// Tracks affected by this operation.
    /// </param>
    /// <param name="trash">
    /// Whether to move the tracks to the trash.
    /// </param>
    /// <param name="albumToHide">
    /// Edition to hide together with its tracks, when invoked from an album.
    /// </param>
    /// <returns>
    /// One undo operation for the selection.
    /// </returns>
    Task<LibraryUndo> ChangeVisibilityAsync(IReadOnlyList<long> trackIds, bool trash, long? albumToHide = null);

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
    /// Shows the chosen tracks and keeps the original album and track flags for one undo.
    /// </summary>
    Task<LibraryUndo> UnhideWithUndoAsync(IReadOnlyList<long> trackIds, long? releaseId);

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
    /// Puts tracks into the trash, or takes them out of it, as another device decided it.
    /// </summary>
    /// <param name="trackIds">
    /// The tracks.
    /// </param>
    /// <param name="trash">
    /// Into the trash, not out of it.
    /// </param>
    /// <param name="allows">
    /// Asked about each track in the transaction of the change: what the owner did to it meanwhile stays.
    /// </param>
    /// <param name="done">
    /// Told of each changed track in the same transaction.
    /// </param>
    /// <returns>
    /// The tracks that were changed.
    /// </returns>
    Task<IReadOnlyList<long>> MoveTracksAsync(IReadOnlyList<long> trackIds, bool trash, Func<SqliteConnection, long, bool> allows, Action<SqliteConnection, long> done) =>
        throw new NotSupportedException();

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
    public async Task<LibraryUndo> ChangeVisibilityAsync(IReadOnlyList<long> trackIds, bool trash, long? albumToHide = null)
    {
        if (trash) await _scanner.NameFilesAsync(trackIds).ConfigureAwait(false);
        var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
        var result = await _writer.ExecuteAsync(c =>
        {
            var ids = new List<long>();
            if (albumToHide is long album && !trash)
            {
                if (c.Execute("UPDATE release SET hidden_at=@now WHERE id=@id AND hidden_at IS NULL", ("@now",now), ("@id",album)) > 0)
                    ids.AddRange(TracksOf(c, album));
            }
            else
            {
                foreach (var chunk in trackIds.Distinct().Chunk(500))
                {
                    var (list, parameters) = Sql.InList(chunk);
                    var condition = trash ? "state='active'" : "state='active' AND hidden_at IS NULL";
                    var set = trash ? "state='trashed',trashed_at=@now" : "hidden_at=@now";
                    ids.AddRange(c.Query($"UPDATE track SET {set} WHERE id IN {list} AND {condition} RETURNING id",
                        r => r.GetInt64(0), [.. parameters, ("@now",now)]));
                }
            }
            return (ids, pins: PinService.RemoveUnavailable(c));
        }).ConfigureAwait(false);
        _events.Raise(new(result.ids, trash ? LibraryChangeKind.Trashed : LibraryChangeKind.Hidden));
        return new LibraryUndo(async () =>
        {
            IReadOnlyList<long> assembled = [];
            await _writer.ExecuteAsync(c =>
            {
                if (albumToHide is long album && !trash)
                {
                    if (c.Execute("UPDATE release SET hidden_at=NULL WHERE id=@id AND hidden_at=@now", ("@id",album), ("@now",now)) > 0)
                        assembled = AssembleShownAlbum(c, album, _time.GetUtcNow().ToUnixTimeMilliseconds());
                }
                else foreach (var chunk in result.ids.Chunk(500))
                {
                    var (list, parameters) = Sql.InList(chunk);
                    var update = trash ? "state='active',trashed_at=NULL" : "hidden_at=NULL";
                    var condition = trash ? "state='trashed' AND trashed_at=@now" : "hidden_at=@now";
                    c.Execute($"UPDATE track SET {update} WHERE id IN {list} AND {condition}", [.. parameters, ("@now",now)]);
                }
                foreach (var pin in result.pins) PinService.Restore(c, pin);
            }).ConfigureAwait(false);
            _events.Raise(new(result.ids, trash ? LibraryChangeKind.Restored : LibraryChangeKind.Unhidden));
            LibraryIndexer.RaiseAssembled(_events, assembled);
        });
    }

    public Task HideTracksAsync(IReadOnlyList<long> trackIds)
    {
        return UpdateTracksAsync(trackIds, "hidden_at = @now", "hidden_at IS NULL AND state <> 'deleted'", LibraryChangeKind.Hidden);
    }

    /// <inheritdoc />
    public async Task<LibraryUndo> UnhideWithUndoAsync(IReadOnlyList<long> trackIds, long? releaseId)
    {
        var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
        var result = await _writer.ExecuteAsync(c =>
        {
            var (list, parameters) = Sql.InList(trackIds);
            var prior = c.Query($"SELECT id,hidden_at FROM track WHERE id IN {list} AND hidden_at IS NOT NULL",
                r => (Id: r.GetInt64(0), Hidden: r.GetInt64(1)), parameters);
            c.Execute($"UPDATE track SET hidden_at=NULL WHERE id IN {list} AND hidden_at IS NOT NULL", parameters);

            long? albumHidden = null;
            List<long> others = [];
            IReadOnlyList<long> assembled = [];
            if (releaseId is long album && c.Scalar<long?>("SELECT hidden_at FROM release WHERE id=@id", ("@id", album)) is long hidden)
            {
                albumHidden = hidden;
                // Only tracks hidden by the album need a new flag when the album becomes visible.
                others = c.Query($"""
                    UPDATE track SET hidden_at=@now WHERE release_id=@id AND state='active'
                        AND hidden_at IS NULL AND id NOT IN {list} RETURNING id
                    """, r => r.GetInt64(0), [.. parameters, ("@id", album), ("@now", now)]);
                c.Execute("UPDATE release SET hidden_at=NULL WHERE id=@id", ("@id", album));
                assembled = AssembleShownAlbum(c, album, now);
            }
            return (prior, albumHidden, others, assembled);
        }).ConfigureAwait(false);
        _events.Raise(new(trackIds, LibraryChangeKind.Unhidden));
        LibraryIndexer.RaiseAssembled(_events, result.assembled);
        return new LibraryUndo(async () =>
        {
            await _writer.ExecuteAsync(c =>
            {
                if (result.albumHidden is long hidden)
                {
                    c.Execute("UPDATE release SET hidden_at=@hidden WHERE id=@id AND hidden_at IS NULL", ("@id", releaseId), ("@hidden", hidden));
                    var (list, parameters) = Sql.InList(result.others);
                    c.Execute($"UPDATE track SET hidden_at=NULL WHERE id IN {list} AND hidden_at=@now", [.. parameters, ("@now", now)]);
                }
                foreach (var (id, time) in result.prior)
                    c.Execute("UPDATE track SET hidden_at=@time WHERE id=@id AND hidden_at IS NULL", ("@id", id), ("@time", time));
                PinService.RemoveUnavailable(c);
            }).ConfigureAwait(false);
            _events.Raise(new(trackIds, LibraryChangeKind.Hidden));
        });
    }

    /// <inheritdoc />
    public Task UnhideTracksAsync(IReadOnlyList<long> trackIds)
    {
        return UpdateTracksAsync(trackIds, "hidden_at = NULL", "hidden_at IS NOT NULL", LibraryChangeKind.Unhidden);
    }

    /// <inheritdoc />
    public async Task TrashTracksAsync(IReadOnlyList<long> trackIds)
    {
        await _scanner.NameFilesAsync(trackIds).ConfigureAwait(false);
        await UpdateTracksAsync(trackIds, Trashed, "state = 'active'", LibraryChangeKind.Trashed).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task RestoreTracksAsync(IReadOnlyList<long> trackIds)
    {
        return UpdateTracksAsync(trackIds, Restored, "state = 'trashed'", LibraryChangeKind.Restored);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<long>> MoveTracksAsync(IReadOnlyList<long> trackIds, bool trash, Func<SqliteConnection, long, bool> allows,
        Action<SqliteConnection, long> done)
    {
        if (!trash)
            return await UpdateTracksAsync(trackIds, Restored, "state = 'trashed'", LibraryChangeKind.Restored, allows, done).ConfigureAwait(false);
        await _scanner.NameFilesAsync(trackIds).ConfigureAwait(false);
        return await UpdateTracksAsync(trackIds, Trashed, "state = 'active'", LibraryChangeKind.Trashed, allows, done).ConfigureAwait(false);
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
        return UpdateReleaseAsync(releaseId, "hidden_at = NULL", LibraryChangeKind.Unhidden, assemble: true);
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

    private const string Trashed = "state = 'trashed', trashed_at = @now";
    private const string Restored = "state = 'active', trashed_at = NULL";

    private async Task<IReadOnlyList<long>> UpdateTracksAsync(IReadOnlyList<long> trackIds, string set, string condition, LibraryChangeKind kind,
        Func<SqliteConnection, long, bool>? allows = null, Action<SqliteConnection, long>? done = null)
    {
        if (trackIds.Count == 0)
        {
            return [];
        }

        var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
        var changed = await _writer.ExecuteAsync(c =>
        {
            var (list, parameters) = Sql.InList(trackIds);
            var ids = c.Query($"SELECT id FROM track WHERE id IN {list} AND {condition}", r => r.GetInt64(0), parameters);
            if (allows is not null)
            {
                ids.RemoveAll(id => !allows(c, id));
            }

            if (ids.Count > 0)
            {
                var (changedList, changedParameters) = Sql.InList(ids, "c");
                c.Execute($"UPDATE track SET {set} WHERE id IN {changedList}", [.. changedParameters, ("@now", now)]);
                if (done is not null)
                {
                    ids.ForEach(id => done(c, id));
                }
            }

            if (kind is LibraryChangeKind.Hidden or LibraryChangeKind.Trashed)
                PinService.RemoveUnavailable(c);
            return ids;
        }).ConfigureAwait(false);
        _events.Raise(new LibraryChange(changed, kind));
        return changed;
    }

    private async Task UpdateReleaseAsync(long releaseId, string set, LibraryChangeKind kind, bool assemble = false)
    {
        var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
        var (tracks, assembled) = await _writer.ExecuteAsync(c =>
        {
            c.Execute($"UPDATE release SET {set} WHERE id = @r", ("@r", releaseId), ("@now", now));
            if (kind == LibraryChangeKind.Hidden) PinService.RemoveUnavailable(c);
            var tracks = TracksOf(c, releaseId);
            IReadOnlyList<long> assembled = assemble ? AssembleShownAlbum(c, releaseId, now) : [];
            return (tracks, assembled);
        }).ConfigureAwait(false);
        _events.Raise(new LibraryChange(tracks, kind));
        LibraryIndexer.RaiseAssembled(_events, assembled);
    }

    /// <summary>
    /// The rule «Сборник без признака» over an album that is shown again: a track of a compilation without tags that stayed in its
    /// hidden album joins the compilation.
    /// </summary>
    private static IReadOnlyList<long> AssembleShownAlbum(SqliteConnection c, long releaseId, long now)
    {
        return CompilationAssembly.Assemble(c, c.Query("SELECT title_norm FROM release WHERE id = @r", r => r.GetString(0), ("@r", releaseId)), now);
    }

    private static List<long> TracksOf(SqliteConnection c, long releaseId)
    {
        return c.Query("SELECT id FROM track WHERE release_id = @r AND state <> 'deleted'", r => r.GetInt64(0), ("@r", releaseId));
    }
}
