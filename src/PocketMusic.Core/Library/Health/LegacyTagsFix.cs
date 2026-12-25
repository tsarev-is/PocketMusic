using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Library.Scanning;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Library.Health;

/// <summary>
/// What «Исправить теги» did.
/// </summary>
/// <param name="Fixed">
/// Files whose tags are in Unicode now.
/// </param>
/// <param name="Failed">
/// Files left as they were (the track plays, the file changed or could not be written).
/// </param>
/// <param name="Undo">
/// «Отменить»: the files get their tags back byte for byte.
/// </param>
/// <param name="Unsettled">
/// How many of the failed files could not be read after the write: they may carry the new tags, so «Отменить» covers them too.
/// </param>
public sealed record LegacyTagsResult(int Fixed, int Failed, LibraryUndo Undo, int Unsettled = 0);

/// <summary>
/// «Исправить теги» of «Теги в старой кодировке»: the cp1251 text the index decodes is written into the
/// file in Unicode. The write is safe: a hidden copy takes the new tags, is read back (the tags read without the decoder, the audio is the
/// same byte for byte) and atomically takes the place of the file. A copy of the file before the write stays in the private folder for
/// «Отменить» for a day. The row of the rewrite is written before any copy is made: a process killed in the middle leaves a row that
/// <see cref="RecoverAsync"/> settles by the bytes of the file, so neither the hidden copy nor the copy before the write is ever lost track of.
/// </summary>
/// <param name="writer">
/// The writer of the library database.
/// </param>
/// <param name="files">
/// File operations of the collection.
/// </param>
/// <param name="reader">
/// Reads the tags.
/// </param>
/// <param name="tagWriter">
/// Writes the tags.
/// </param>
/// <param name="directories">
/// The private folders: the copies before the write.
/// </param>
/// <param name="storage">
/// Whether the collection can be written.
/// </param>
/// <param name="playing">
/// The track the player holds: its file is not replaced under it.
/// </param>
/// <param name="media">
/// Tells the system media index about the changed files.
/// </param>
/// <param name="events">
/// Library change events.
/// </param>
/// <param name="time">
/// The clock.
/// </param>
/// <param name="logger">
/// Log.
/// </param>
/// <param name="scanGate">
/// The gate the scanner lists the collection under; a replacement and its reindex happen under it.
/// </param>
public sealed class LegacyTagsFix(LibraryDbWriter writer, IPublishFileSystem files, TagReader reader, TagWriter tagWriter, IAppDirectories directories,
    IStorageAccess storage, IPlayingTracks playing, IMediaIndexNotifier media, LibraryEvents events, TimeProvider time, ILogger<LegacyTagsFix> logger,
    CollectionScanGate? scanGate = null)
{
    private const string PartSuffix = ".pocketmusic.tags";
    private readonly IPublishFileSystem files = CollectionFileSystem.Of(files, storage);
    private static readonly TimeSpan KeepBackup = TimeSpan.FromDays(1);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CollectionScanGate _scanGate = scanGate ?? new CollectionScanGate();

    private sealed record FileRow(long Id, string Path, string? Sha, long? TrackId);

    private sealed record Backup(long FileId, string Path, string BackupPath, string ShaBefore, string ShaAfter, long? TrackId, string PartPath);

    private sealed record Rewrite(string? Path, string PartPath, string? ShaAfter);

    // The rewrite a message stands for: the file and the moment kept in its row. A later rewrite of the same file has a later moment, so an
    // earlier message neither undoes nor discards it. A moment below zero says that the owner asked for «Отменить» and it is not done yet.
    private sealed record Rewritten(long FileId, long Stamp);

    private long _stamp;

    // Unsettled: whether the file carries the new tags could not be read; its row and its copy wait.
    private enum Outcome
    {
        Fixed,
        Left,
        Unsettled,
        Gone,
    }

    private string BackupFolder => Path.Combine(directories.NoBackupDirectory, "legacy-tags");

    /// <summary>
    /// Writes the tags of files in Unicode.
    /// </summary>
    /// <param name="fileIds">
    /// The files of «Теги в старой кодировке».
    /// </param>
    /// <param name="token">
    /// Gives up between files.
    /// </param>
    /// <param name="progress">
    /// Told how many files are behind after each file.
    /// </param>
    /// <returns>
    /// What became of the files, with «Отменить».
    /// </returns>
    public async Task<LegacyTagsResult> FixAsync(IReadOnlyList<long> fileIds, CancellationToken token = default, IProgress<int>? progress = null)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        var written = new List<Rewritten>();
        int done = 0, unsettled = 0, failed = 0;
        try
        {
            await SettleAllAsync(token).ConfigureAwait(false);
            await PruneAsync(token).ConfigureAwait(false);
            var behind = 0;
            foreach (var fileId in fileIds.Distinct())
            {
                token.ThrowIfCancellationRequested();
                switch (await FixOneAsync(fileId, token).ConfigureAwait(false))
                {
                    case Outcome.Fixed:
                        done++;
                        await ClaimAsync(fileId, written).ConfigureAwait(false);
                        break;
                    case Outcome.Unsettled:
                        unsettled++;
                        failed++;
                        await ClaimAsync(fileId, written).ConfigureAwait(false);
                        break;
                    case Outcome.Left:
                        failed++;
                        break;
                }

                progress?.Report(++behind);
            }
        }
        finally
        {
            _gate.Release();
        }

        return new LegacyTagsResult(done, failed, new LibraryUndo(() => TakeBackAsync(written), () => _ = DiscardAsync(written)), unsettled);
    }

    // The rewrite of the file belongs to the message of this run from now on.
    private async Task ClaimAsync(long fileId, List<Rewritten> written)
    {
        var stamp = _stamp = Math.Max(Now, _stamp + 1);
        if (await writer.ExecuteAsync(c => c.Execute("UPDATE legacy_tags_fix SET created_at = @s WHERE file_id = @f", ("@s", stamp), ("@f", fileId)))
            .ConfigureAwait(false) > 0)
        {
            written.Add(new Rewritten(fileId, stamp));
        }
    }

    // «Отменить» of the message. The wish is kept with the rows first: files that cannot be read now get their tags back at a next start, and
    // the screen has to say that they do not have them yet.
    private async Task TakeBackAsync(IReadOnlyList<Rewritten> written)
    {
        await AskBackAsync(written).ConfigureAwait(false);
        var open = await writer.Database.ReadAsync(c => c.Query("SELECT file_id, -created_at FROM legacy_tags_fix WHERE created_at < 0",
            r => new Rewritten(r.GetInt64(0), r.GetInt64(1)))).ConfigureAwait(false);
        if (open.Intersect(written).Any())
        {
            throw new IOException("Files with fixed tags cannot be given back now.");
        }
    }

    private async Task<int> AskBackAsync(IReadOnlyList<Rewritten> written, CancellationToken token = default)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await writer.ExecuteAsync(c =>
            {
                foreach (var (fileId, stamp) in written)
                {
                    c.Execute("UPDATE legacy_tags_fix SET created_at = -created_at WHERE file_id = @f AND created_at = @s", ("@f", fileId), ("@s", stamp));
                }
            }, token).ConfigureAwait(false);
            return await SettleAllAsync(token).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Gives files their tags before «Исправить теги» back, byte for byte. A file that changed since is left alone; one that cannot be read or
    /// written now gets them back at a next start (<see cref="RecoverAsync"/>).
    /// </summary>
    /// <param name="fileIds">
    /// The files.
    /// </param>
    /// <param name="token">
    /// Gives up between files.
    /// </param>
    /// <returns>
    /// The files that got their old tags back.
    /// </returns>
    public async Task<int> UndoAsync(IReadOnlyList<long> fileIds, CancellationToken token = default)
    {
        var rows = await writer.Database.ReadAsync(c => c.Query("SELECT file_id, created_at FROM legacy_tags_fix WHERE created_at > 0",
            r => new Rewritten(r.GetInt64(0), r.GetInt64(1))), token).ConfigureAwait(false);
        return await AskBackAsync(rows.Where(row => fileIds.Contains(row.FileId)).ToList(), token).ConfigureAwait(false);
    }

    /// <summary>
    /// Settles the rewrites a killed process left (at the start of the app): a file that took the new tags is indexed again and keeps
    /// «Отменить», a file that did not is left as it was, and the hidden copy and the copy before the write of it are deleted. An «Отменить»
    /// that could not be carried out before is carried out.
    /// </summary>
    /// <param name="token">
    /// Gives up between files.
    /// </param>
    /// <returns>
    /// A task that completes when every rewrite is settled, or at once while the collection cannot be read.
    /// </returns>
    public async Task RecoverAsync(CancellationToken token = default)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await SettleAllAsync(token).ConfigureAwait(false);

            // The message with «Отменить» went with the process that showed it: nobody else deletes its copies.
            await PruneAsync(token).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private bool StorageReady => storage.HasCollectionAccess && storage.IsMounted;

    private long Now => time.GetUtcNow().ToUnixTimeMilliseconds();

    /// <summary>
    /// Fixes one file.
    /// </summary>
    private async Task<Outcome> FixOneAsync(long fileId, CancellationToken token)
    {
        var row = await writer.Database.ReadAsync(c => c.Query(
            """
            SELECT f.id, f.path, f.sha256,
                (SELECT tf.track_id FROM track_file tf WHERE tf.file_id = f.id ORDER BY tf.is_primary DESC, tf.track_id LIMIT 1)
            FROM file f WHERE f.id = @f AND f.publish_state = 'published'
                AND EXISTS (SELECT 1 FROM track_file tf JOIN track t ON t.id = tf.track_id WHERE tf.file_id = f.id AND t.state = 'active')
            """,
            r => new FileRow(r.GetInt64(0), r.GetString(1), r.GetStringOrNull(2), r.GetInt64OrNull(3)), ("@f", fileId)).FirstOrDefault(), token).ConfigureAwait(false);
        if (row is null)
        {
            return Outcome.Gone;
        }

        if (!StorageReady || (row.TrackId is { } track && playing.IsInUse(track)))
        {
            return Outcome.Left;
        }

        var backup = Path.Combine(BackupFolder, fileId.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".mp3");
        var part = HiddenName.Beside(row.Path, PartSuffix);
        var recorded = false;
        try
        {
            if (!files.FileExists(row.Path))
            {
                return Outcome.Left;
            }

            var fields = reader.ReadLegacyFields(row.Path);
            if (fields.Count == 0)
            {
                // The file was fixed elsewhere: the index catches up.
                return await ReindexAsync(fileId, row.Path, files.ComputeSha256(row.Path), null, token, active: true).ConfigureAwait(false) ? Outcome.Fixed : Outcome.Left;
            }

            var stamp = files.GetStamp(row.Path) ?? throw new FileNotFoundException(null, row.Path);
            var before = files.ComputeSha256(row.Path);
            if (row.Sha is not null && row.Sha != before)
            {
                // The file changed after it was indexed: the scanner reads it again first.
                return Outcome.Left;
            }

            // The row first: whatever is copied after it is found again after a kill.
            await writer.ExecuteAsync(c => c.Execute(
                """
                INSERT OR REPLACE INTO legacy_tags_fix (file_id, part_path, backup_path, sha_before, sha_after, state, created_at)
                VALUES (@f, @part, @b, @before, NULL, 'writing', @now)
                """,
                ("@f", fileId), ("@part", part), ("@b", backup), ("@before", before), ("@now", Now)), token).ConfigureAwait(false);
            recorded = true;
            files.CreateDirectory(BackupFolder);
            files.Delete(backup);
            files.Copy(row.Path, backup, null, token);
            files.Copy(row.Path, part, null, token);
            if (files.ComputeSha256(backup) != before || files.ComputeSha256(part) != before)
            {
                throw new IOException("The copy differs from the file.");
            }

            var audio = AudioOf(part);
            tagWriter.WriteText(part, fields);
            var back = reader.Read(part, reader.Sniff(part), withArtwork: false);
            if (reader.ReadLegacyFields(part).Count > 0 || back.LegacyEncoding || back.ProblemCode is not null || back.ReadInterrupted
                || AudioOf(part) != audio || !Carries(back, fields))
            {
                throw new IOException("The copy does not carry the tags in Unicode.");
            }

            var after = files.ComputeSha256(part);
            await writer.ExecuteAsync(c => c.Execute("UPDATE legacy_tags_fix SET sha_after = @after WHERE file_id = @f",
                ("@after", after), ("@f", fileId)), token).ConfigureAwait(false);
            var replaced = await _scanGate.RunAsync(async () =>
            {
                if (files.GetStamp(row.Path) != stamp || (row.TrackId is { } playingTrack && playing.IsInUse(playingTrack)))
                {
                    return false;
                }

                files.Replace(part, row.Path, after, before);
                await SettleAsync(fileId, token).ConfigureAwait(false);
                return true;
            }, token).ConfigureAwait(false);
            if (!replaced)
            {
                return await SettleAsync(fileId, token).ConfigureAwait(false) ? Outcome.Fixed : Outcome.Left;
            }

            media.NotifyChanged([row.Path]);
            return Outcome.Fixed;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or TagsNotWritableException)
        {
            logger.LogInformation("The tags of a file were not written in Unicode ({ErrorType}).", exception.GetType().Name);
            if (!recorded)
            {
                return Outcome.Left;
            }

            // A failure after the atomic replacement still leaves the file with the new tags: the bytes of the file tell. A file that
            // cannot even be read keeps its row for the next start.
            bool settled;
            try
            {
                settled = await SettleAsync(fileId, token).ConfigureAwait(false);
            }
            catch (Exception again) when (again is IOException or UnauthorizedAccessException)
            {
                logger.LogInformation("The rewrite of tags is settled at the next start ({ErrorType}).", again.GetType().Name);
                return Outcome.Unsettled;
            }

            if (settled)
            {
                media.NotifyChanged([row.Path]);
            }

            return settled ? Outcome.Fixed : Outcome.Left;
        }
    }

    // Settles the open rewrites, then carries out the «Отменить» that is still owed; tells how many files got their old tags back.
    private async Task<int> SettleAllAsync(CancellationToken token)
    {
        if (!StorageReady)
        {
            return 0;
        }

        var open = await writer.Database.ReadAsync(c => c.Query("SELECT file_id FROM legacy_tags_fix WHERE state = 'writing'", r => r.GetInt64(0)),
            token).ConfigureAwait(false);
        foreach (var fileId in open)
        {
            try
            {
                await _scanGate.RunAsync(async () => await SettleAsync(fileId, token).ConfigureAwait(false), token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                logger.LogInformation("An interrupted rewrite of tags waits for the next start ({ErrorType}).", exception.GetType().Name);
            }
        }

        var asked = await writer.Database.ReadAsync(c => c.Query("SELECT file_id FROM legacy_tags_fix WHERE state = 'done' AND created_at < 0",
            r => r.GetInt64(0)), token).ConfigureAwait(false);
        var restored = 0;
        foreach (var fileId in asked)
        {
            if (await RestoreAsync(fileId, token).ConfigureAwait(false))
            {
                restored++;
            }
        }

        return restored;
    }

    /// <summary>
    /// Settles one rewrite by the bytes of the file: with the new tags it is indexed again and the row is done (with «Отменить»);
    /// otherwise the row and both copies go. <see langword="true"/> when the file has the new tags.
    /// </summary>
    private async Task<bool> SettleAsync(long fileId, CancellationToken token)
    {
        var rewrite = await writer.Database.ReadAsync(c => c.Query(
            """
            SELECT f.path, x.part_path, x.sha_after
            FROM legacy_tags_fix x LEFT JOIN file f ON f.id = x.file_id WHERE x.file_id = @f AND x.state = 'writing'
            """,
            r => new Rewrite(r.GetStringOrNull(0), r.GetString(1), r.GetStringOrNull(2)),
            ("@f", fileId)).FirstOrDefault(), token).ConfigureAwait(false);
        if (rewrite is null)
        {
            return false;
        }

        if (!StorageReady)
        {
            // On a card that is away every file looks deleted: the row and the copy before the write wait for it.
            throw new IOException("The collection cannot be read.");
        }

        DeleteQuietly(rewrite.PartPath);
        string? current = null;
        if (rewrite.Path is { } path)
        {
            // Not found is not deleted: a card that goes away looks the same, to the scanner too. The copy waits, however long, until the file
            // is read or the library forgets it.
            current = files.FileExists(path) ? files.ComputeSha256(path) : throw new FileNotFoundException("The file is not found.", path);
        }

        if (rewrite.ShaAfter is { } after && current == after)
        {
            // The replacement happened: the copy before the write stays for «Отменить», and the row waits for the next settling until the
            // index has the new bytes.
            try
            {
                await ReindexAsync(fileId, rewrite.Path!, after, c => c.Execute("UPDATE legacy_tags_fix SET state = 'done' WHERE file_id = @f",
                    ("@f", fileId)), token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                logger.LogInformation("A file with fixed tags waits to be indexed again ({ErrorType}).", exception.GetType().Name);
            }

            return true;
        }

        await ForgetAsync([fileId]).ConfigureAwait(false);
        return false;
    }

    private async Task<bool> RestoreAsync(long fileId, CancellationToken token)
    {
        var saved = await writer.Database.ReadAsync(c => c.Query(
            """
            SELECT x.file_id, f.path, x.backup_path, x.sha_before, x.sha_after,
                (SELECT tf.track_id FROM track_file tf WHERE tf.file_id = f.id ORDER BY tf.is_primary DESC, tf.track_id LIMIT 1), x.part_path
            FROM legacy_tags_fix x JOIN file f ON f.id = x.file_id WHERE x.file_id = @f AND x.state = 'done'
            """,
            r => new Backup(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetInt64OrNull(5), r.GetString(6)), ("@f", fileId)).FirstOrDefault(),
            token).ConfigureAwait(false);
        if (saved is null)
        {
            // The library forgot the file: nothing is owed.
            await ForgetAsync([fileId]).ConfigureAwait(false);
            return false;
        }

        if (!StorageReady || (saved.TrackId is { } track && playing.IsInUse(track)))
        {
            return false;
        }

        var part = HiddenName.Beside(saved.Path, PartSuffix);
        try
        {
            if (!files.FileExists(saved.Path))
            {
                return false;
            }

            if (await IsBackAsync().ConfigureAwait(false))
            {
                // The process ended right after the file came back.
                return true;
            }

            var current = files.ComputeSha256(saved.Path);
            if (current != saved.ShaAfter || !files.FileExists(saved.BackupPath))
            {
                // The file changed after the fix: the old tags would overwrite something else. Nothing is owed any more.
                await writer.ExecuteAsync(c => c.Execute("UPDATE legacy_tags_fix SET created_at = abs(created_at) WHERE file_id = @f", ("@f", fileId)), token)
                    .ConfigureAwait(false);
                return false;
            }

            // What an attempt cut off in the middle left goes first; the name of this one is written before the copy.
            DeleteQuietly(saved.PartPath);
            await writer.ExecuteAsync(c => c.Execute("UPDATE legacy_tags_fix SET part_path = @p WHERE file_id = @f", ("@p", part), ("@f", fileId)), token).ConfigureAwait(false);
            files.Copy(saved.BackupPath, part, null, token);
            if (files.ComputeSha256(part) != saved.ShaBefore)
            {
                throw new IOException("The saved copy differs from the file before the fix.");
            }

            await _scanGate.RunAsync(async () =>
            {
                files.Replace(part, saved.Path, saved.ShaBefore, saved.ShaAfter);
                await ReindexAsync(fileId, saved.Path, saved.ShaBefore, null, token).ConfigureAwait(false);
                return true;
            }, token).ConfigureAwait(false);
            media.NotifyChanged([saved.Path]);
            await ForgetAsync([fileId]).ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogInformation("The tags of a file could not be given back ({ErrorType}).", exception.GetType().Name);
            DeleteQuietly(part);
            try
            {
                // A failure after the atomic replacement: the bytes of the file tell.
                return await IsBackAsync().ConfigureAwait(false);
            }
            catch (Exception again) when (again is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        // Whether the file has its old bytes already; the index catches up then, and the copy goes.
        async Task<bool> IsBackAsync()
        {
            if (!files.FileExists(saved.Path) || files.ComputeSha256(saved.Path) != saved.ShaBefore)
            {
                return false;
            }

            await ReindexAsync(fileId, saved.Path, saved.ShaBefore, null, token).ConfigureAwait(false);
            media.NotifyChanged([saved.Path]);
            await ForgetAsync([fileId]).ConfigureAwait(false);
            return true;
        }
    }

    // also: what commits together with the new facts of the file. active: only while the file has a track outside the trash. What the app did not
    // write itself may be another file, and with the facts of that one the trash would delete it.
    private async Task<bool> ReindexAsync(long fileId, string path, string sha, Action<SqliteConnection>? also, CancellationToken token, bool active = false)
    {
        var stamp = files.GetStamp(path) ?? throw new FileNotFoundException("The file is gone.", path);
        var sniff = reader.Sniff(path);
        var tags = reader.Read(path, sniff);
        var folder = await writer.Database.ReadAsync(c => c.Query(
            "SELECT a.source_path, a.sha256, a.mime, a.width, a.height FROM file f JOIN artwork a ON a.id = f.folder_artwork_id WHERE f.id = @f",
            r => new FolderArtwork(r.GetString(0), new ArtworkFacts(r.GetString(1), r.GetString(2), r.GetInt32OrNull(3), r.GetInt32OrNull(4))),
            ("@f", fileId)).FirstOrDefault(), token).ConfigureAwait(false);
        var request = new IndexRequest(new FileFacts(path, stamp.Size, stamp.MtimeMs, sniff, folder), tags, sha, Provenance.LocalScan);
        var now = Now;
        var done = await writer.ExecuteAsync<(IndexOutcome Outcome, IReadOnlyList<long> Assembled)?>(c =>
        {
            if (active && c.Scalar<long>("SELECT EXISTS (SELECT 1 FROM track_file tf JOIN track t ON t.id = tf.track_id WHERE tf.file_id = @f AND t.state = 'active')",
                ("@f", fileId)) == 0)
            {
                return null;
            }

            var reindexed = EnrichmentStore.Reindex(c, request, fileId, now);
            also?.Invoke(c);
            return reindexed;
        }, token).ConfigureAwait(false);
        if (done is not { } indexed)
        {
            return false;
        }

        LibraryIndexer.RaiseEvents(events, [indexed.Outcome]);
        LibraryIndexer.RaiseAssembled(events, indexed.Assembled);
        return true;
    }

    /// <summary>
    /// Ends «Отменить» of a fix. A file the index has not caught up with keeps its row and its copy for the next settling.
    /// </summary>
    private async Task DiscardAsync(IReadOnlyList<Rewritten> written)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var settled = await writer.Database.ReadAsync(c => c.Query("SELECT file_id, created_at FROM legacy_tags_fix WHERE state = 'done'",
                r => new Rewritten(r.GetInt64(0), r.GetInt64(1)))).ConfigureAwait(false);
            await ForgetAsync([.. settled.Intersect(written).Select(row => row.FileId)]).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Nobody waits for this work; the copies that stayed are deleted when they are a day old.
            logger.LogInformation("The copies before a fix of tags were not deleted ({ErrorType}).", exception.GetType().Name);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Drops the copies of «Отменить» that are no longer offered.
    /// </summary>
    private async Task ForgetAsync(IReadOnlyList<long> fileIds)
    {
        foreach (var fileId in fileIds)
        {
            var backup = await writer.ExecuteAsync(c =>
            {
                var path = c.Scalar<string>("SELECT backup_path FROM legacy_tags_fix WHERE file_id = @f", ("@f", fileId));
                c.Execute("DELETE FROM legacy_tags_fix WHERE file_id = @f", ("@f", fileId));
                return path;
            }).ConfigureAwait(false);
            if (backup is not null)
            {
                DeleteQuietly(backup);
            }
        }
    }

    private async Task PruneAsync(CancellationToken token)
    {
        var limit = Now - (long)KeepBackup.TotalMilliseconds;
        var old = await writer.Database.ReadAsync(c => c.Query("SELECT file_id FROM legacy_tags_fix WHERE state = 'done' AND created_at BETWEEN 0 AND @limit", r => r.GetInt64(0),
            ("@limit", limit)), token).ConfigureAwait(false);
        await ForgetAsync(old).ConfigureAwait(false);
    }

    private static bool Carries(TagSnapshot tags, IReadOnlyDictionary<string, string> fields) => fields.All(field => field.Key switch
    {
        "TIT2" => tags.Title == field.Value,
        "TALB" => tags.Album == field.Value,
        "TPE2" => tags.AlbumArtist == field.Value,
        "TPE1" => tags.Artists.Count > 0,
        "TCON" => tags.Genres.Count > 0,
        _ => true,
    });

    private string AudioOf(string path)
    {
        using var stream = files.OpenRead(path);
        return Mp3Audio.Digest(stream);
    }

    private void DeleteQuietly(string path)
    {
        try
        {
            files.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(exception, "A temporary copy could not be deleted: {Path}", path);
        }
    }
}
