using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.DataSafety.Publishing;

/// <summary>
/// Takes the originals of files whose tags or place the app changed into the store of previous copies of <see cref="FileSwapService"/>: they are listed,
/// given back and, 30 days later, purged there like any other previous copy. Nothing else deletes them.
/// </summary>
internal sealed class PreviousCopies(LibraryDbWriter writer, IPublishFileSystem files, IStorageAccess storage, ICrashPoint crash, TimeProvider time, ILogger logger)
{
    /// <summary>
    /// Crash point: the stored copy is complete, the hidden file it was made from is still there.
    /// </summary>
    public const string CrashStored = "original.stored";

    /// <summary>
    /// Crash point: the hidden file is gone, the copy is not listed yet.
    /// </summary>
    public const string CrashCleared = "original.cleared";

    private const string PartSuffix = ".pocketmusic.part";
    private readonly IPublishFileSystem files = CollectionFileSystem.Of(files, storage);
    private readonly SemaphoreSlim _work = new(1, 1);

    private sealed record Displaced(long FileId, long NewFileId, string Path, string Sha, string NewSha, string Previous);

    /// <summary>
    /// The most the store may hold; what does not fit waits where it is.
    /// </summary>
    public long Limit { get; set; } = QualityReplacements.PreviousCopiesLimit;

    /// <summary>
    /// Whether originals of this size still fit into the store.
    /// </summary>
    /// <param name="c">
    /// The connection.
    /// </param>
    /// <param name="bytes">
    /// Their size.
    /// </param>
    /// <returns>
    /// <see langword="false"/> when the change has to wait.
    /// </returns>
    public bool HasRoom(SqliteConnection c, long bytes) => FileSwapService.PreviousBytes(c, []) + bytes <= Limit;

    /// <summary>
    /// Records an original that waits under a hidden name. From here on it belongs to the store, wherever the process ends.
    /// </summary>
    /// <param name="c">
    /// The connection of the transaction that also forgets the hidden name in the journal of the change.
    /// </param>
    /// <param name="newFile">
    /// The file that took its place.
    /// </param>
    /// <param name="place">
    /// The hidden name.
    /// </param>
    /// <param name="stamp">
    /// Size and time of the original.
    /// </param>
    /// <param name="sha">
    /// Its SHA-256, read under that name.
    /// </param>
    /// <param name="newSha">
    /// The SHA-256 of the new file, read in its place.
    /// </param>
    /// <param name="previous">
    /// The path the original had in the library.
    /// </param>
    /// <param name="now">
    /// The time.
    /// </param>
    public static void Register(SqliteConnection c, long newFile, string place, FileStamp stamp, string sha, string newSha, string previous, long now)
    {
        // The facts of the sound are those of the new file. The tags are read again should the original come back.
        var file = Clone(c, "file", "id", newFile, null, ("path", place), ("size", stamp.Size), ("mtime", stamp.MtimeMs), ("sha256", sha), ("publish_state", "publishing"),
            ("missing_since", null), ("tag_digest", null), ("facts_read_at", null));
        Clone(c, "provenance", "file_id", newFile, file);
        c.Execute("DELETE FROM file_analysis WHERE file_id = @f", ("@f", file));
        Clone(c, "file_analysis", "file_id", newFile, file, ("content_sha", sha), ("lookup_requested", 0));
        Clone(c, "lyrics_offset", "file_id", newFile, file);

        // Given back, it keeps its names: nobody tidies it again.
        c.Execute("INSERT INTO tidy_name (file_id, state, created_at, updated_at) VALUES (@f, 'kept', @now, @now)", ("@f", file), ("@now", now));
        c.Execute(
            """
            INSERT INTO displaced_file (file_id, new_file_id, sha256, new_sha256, previous_path, created_at) VALUES (@f, @new, @sha, @newSha, @previous, @now)
            """, ("@f", file), ("@new", newFile), ("@sha", sha), ("@newSha", newSha), ("@previous", previous), ("@now", now));
    }

    /// <summary>
    /// Brings the recorded originals from their hidden names into the store. What cannot go now stays where it is until the next call.
    /// </summary>
    /// <param name="token">
    /// Gives up between files.
    /// </param>
    /// <returns>
    /// <see langword="false"/> when some stayed.
    /// </returns>
    public async Task<bool> BringHomeAsync(CancellationToken token)
    {
        await _work.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await StoreAllAsync(token).ConfigureAwait(false);
        }
        finally
        {
            _work.Release();
        }
    }

    private async Task<bool> StoreAllAsync(CancellationToken token)
    {
        var waiting = await writer.Database.ReadAsync(c => c.Query(
            "SELECT d.file_id, d.new_file_id, f.path, d.sha256, d.new_sha256, d.previous_path FROM displaced_file d JOIN file f ON f.id = d.file_id ORDER BY d.file_id",
            r => new Displaced(r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5))), token).ConfigureAwait(false);
        var all = true;
        foreach (var item in waiting)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                all &= await StoreAsync(item, token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                all = false;
                logger.LogWarning($"MD-001 The original of file {item.NewFileId} waits beside it ({exception.GetType().Name}).");
            }
        }

        return all;
    }

    private async Task<bool> StoreAsync(Displaced item, CancellationToken token)
    {
        var home = FileSwapService.TrashPath(storage.CollectionRoot, item.FileId, item.Previous);
        if (!Is(home, item.Sha))
        {
            if (files.FileExists(home) || !Is(item.Path, item.Sha))
            {
                // Either the store has another file there, or the original is not under its name: nothing is moved or forgotten on a guess.
                logger.LogWarning($"MD-001 The original of file {item.NewFileId} was not found under its hidden name.");
                return false;
            }

            files.CreateDirectory(Path.GetDirectoryName(home)!);
            var part = HiddenName.Beside(home, PartSuffix);
            files.CopyNew(item.Path, part, static () => { }, token);
            try
            {
                files.Move(part, home);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // The next try makes a copy of its own.
                if (Is(part, item.Sha) && Is(item.Path, item.Sha))
                {
                    files.Delete(part);
                }

                throw;
            }

            if (!Is(home, item.Sha))
            {
                throw new IOException("The stored copy differs from the original.");
            }
        }

        crash.Reach(CrashStored);
        if (item.Path != home && Is(item.Path, item.Sha))
        {
            files.Delete(item.Path);
            files.DeleteDirectoryIfEmpty(Path.GetDirectoryName(item.Path)!);
        }

        crash.Reach(CrashCleared);
        var stamp = files.GetStamp(home) ?? throw new FileNotFoundException(null, home);
        return await writer.ExecuteAsync(c =>
        {
            if (c.Scalar<long?>("SELECT track_id FROM track_file WHERE file_id = @f ORDER BY is_primary DESC, track_id LIMIT 1", ("@f", item.NewFileId)) is not { } track)
            {
                return false;
            }

            var now = time.GetUtcNow().ToUnixTimeMilliseconds();
            c.Execute("UPDATE file SET path = @p, size = @s, mtime = @m WHERE id = @f", ("@p", home), ("@s", stamp.Size), ("@m", stamp.MtimeMs), ("@f", item.FileId));
            c.Execute(
                """
                INSERT INTO file_swap (track_id, position, kind, state, expected_file_id, expected_sha256, previous_path, trash_path, new_file_id, new_sha256,
                    created_at, retired_at, notified, media_scanned, displaced)
                SELECT @track, 1, 'manual', 'done', file_id, sha256, previous_path, @home, new_file_id, new_sha256, created_at, @now, 1, 2, 1
                FROM displaced_file WHERE file_id = @f
                """, ("@track", track), ("@home", home), ("@now", now), ("@f", item.FileId));
            c.Execute("DELETE FROM displaced_file WHERE file_id = @f", ("@f", item.FileId));
            return true;
        }, token).ConfigureAwait(false);
    }

    private bool Is(string path, string sha) => files.FileExists(path) && files.ComputeSha256(path) == sha;

    // Copies the rows of one file to another: every column but those given.
    private static long Clone(SqliteConnection c, string table, string key, long from, long? to, params (string Column, object? Value)[] given)
    {
        var columns = c.Query($"SELECT name FROM pragma_table_info('{table}') WHERE name NOT IN ('id', '{key}')", r => r.GetString(0));
        var values = given.ToDictionary(g => g.Column, g => g.Value);
        var names = (to is null ? columns : [key, .. columns]).ToList();
        var selected = names.Select(name => name == key && to is not null ? "@to" : values.ContainsKey(name) ? "@" + name : name);
        return c.Insert($"INSERT INTO {table} ({string.Join(',', names)}) SELECT {string.Join(',', selected)} FROM {table} WHERE {key} = @from",
            [("@from", from), .. to is null ? Array.Empty<(string, object?)>() : [("@to", to)], .. values.Select(v => ("@" + v.Key, v.Value))]);
    }
}
