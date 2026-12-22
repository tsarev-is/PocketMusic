using System.IO.Compression;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using PocketMusic.Core.DataSafety.Crypto;
using PocketMusic.Core.Library.Data;

namespace PocketMusic.Core.DataSafety.Backup;

/// <summary>
/// What a built part database holds.
/// </summary>
/// <param name="UserVersion">
/// Schema version.
/// </param>
/// <param name="Tracks">
/// Active tracks.
/// </param>
/// <param name="Playlists">
/// Playlists of the owner.
/// </param>
/// <param name="Files">
/// Published files.
/// </param>
public sealed record PartCounts(int UserVersion, int Tracks, int Playlists, int Files);

/// <summary>
/// Builds the part databases from the live library and writes them into part files.
/// </summary>
public static class PartBuilder
{
    /// <summary>
    /// Makes a consistent copy of the library with only the tables of <paramref name="keep"/> filled: the copy is taken with
    /// <c>VACUUM INTO</c> (one read snapshot, the writer is not blocked), rows of other tables and rows the filters drop are
    /// deleted, and the copy is vacuumed so deleted data is not left in free pages.
    /// </summary>
    /// <param name="sourceDatabase">
    /// Path of <c>library.db</c>.
    /// </param>
    /// <param name="keep">
    /// The part: <see cref="TableClass.Open"/> or <see cref="TableClass.Private"/>.
    /// </param>
    /// <param name="destination">
    /// Path of the part database to create; an existing file is replaced.
    /// </param>
    /// <returns>
    /// The counts for the header.
    /// </returns>
    public static PartCounts BuildDatabase(string sourceDatabase, TableClass keep, string destination)
    {
        var snapshot = destination + ".snapshot";
        try
        {
            TakeSnapshot(sourceDatabase, snapshot);
            return BuildFromSnapshot(snapshot, keep, destination);
        }
        finally
        {
            DeleteDatabaseFiles(snapshot);
        }
    }

    /// <summary>
    /// Takes one consistent copy of the library (one read snapshot, the writer is not blocked) that both parts are derived from,
    /// so that a row committed in the meantime is in neither part or in both.
    /// </summary>
    /// <param name="sourceDatabase">
    /// Path of <c>library.db</c>.
    /// </param>
    /// <param name="snapshot">
    /// Path of the copy to create; an existing file is replaced. It holds private data: delete it when the parts are built.
    /// </param>
    public static void TakeSnapshot(string sourceDatabase, string snapshot)
    {
        DeleteDatabaseFiles(snapshot);
        using var source = Open(sourceDatabase, create: false);
        source.Execute("VACUUM INTO @path", ("@path", snapshot));
    }

    /// <summary>
    /// The same, but only of a library in which no file is on its way between two places: such a row can name a hidden file or bytes nobody checked yet.
    /// </summary>
    /// <param name="sourceDatabase">
    /// Path of <c>library.db</c>.
    /// </param>
    /// <param name="snapshot">
    /// Path of the copy to create.
    /// </param>
    /// <returns>
    /// <see langword="false"/> when files are moving; no copy is left then.
    /// </returns>
    public static bool TakeSettledSnapshot(string sourceDatabase, string snapshot)
    {
        // The library is asked first: a whole copy of it only to find a file on its way is wasted work.
        using (var source = Open(sourceDatabase, create: false))
        {
            if (!IsSettled(source))
            {
                return false;
            }
        }

        TakeSnapshot(sourceDatabase, snapshot);
        using (var copy = Open(snapshot, create: false))
        {
            // The copy itself is asked too: what it holds cannot change any more.
            if (IsSettled(copy))
            {
                return true;
            }
        }

        DeleteDatabaseFiles(snapshot);
        return false;
    }

    private static bool IsSettled(SqliteConnection connection)
    {
        return connection.Scalar<long>("""
            SELECT EXISTS (SELECT 1 FROM enrichment_item WHERE write_state IN ('copying', 'swapped'))
                OR EXISTS (SELECT 1 FROM album_change WHERE state IN ('installing', 'switched'))
            """) == 0;
    }

    /// <summary>
    /// Makes a part database from a snapshot taken by <see cref="TakeSnapshot"/>: only the tables of <paramref name="keep"/> stay
    /// filled and the file is vacuumed.
    /// </summary>
    /// <param name="snapshot">
    /// The snapshot.
    /// </param>
    /// <param name="keep">
    /// The part.
    /// </param>
    /// <param name="destination">
    /// Path of the part database to create; an existing file is replaced.
    /// </param>
    /// <returns>
    /// The counts for the header.
    /// </returns>
    public static PartCounts BuildFromSnapshot(string snapshot, TableClass keep, string destination)
    {
        DeleteDatabaseFiles(destination);
        File.Copy(snapshot, destination);
        using var copy = Open(destination, create: false);
        copy.Execute("PRAGMA foreign_keys = OFF");
        var outside = TableClasses.TablesOutside(copy, keep);
        var triggers = copy.Query("SELECT name, sql FROM sqlite_master WHERE type = 'trigger'", r => (Name: r.GetString(0), Sql: r.GetString(1)));
        using (var transaction = copy.BeginTransaction())
        {
            // Removing rows must not leave traces of them in another table (a trigger notes every deleted listen for the affinity
            // cache, also in the open part): the copy is cut down without triggers, and they come back at the end.
            foreach (var trigger in triggers)
            {
                copy.Execute($"DROP TRIGGER \"{trigger.Name}\"");
            }

            var existing = TableClasses.ListTables(copy).ToHashSet(StringComparer.Ordinal);
            if (existing.Contains("track"))
            {
                // A track that is not yet published is in no part, and neither is anything that refers to it (history, playlist
                // items), so that neither part holds a reference to a track the other part does not have.
                // The ids are fixed first: deleting track_file rows would otherwise make the rest of the tracks look file-less.
                copy.Execute("CREATE TEMP TABLE dropped_track AS SELECT id FROM track WHERE NOT (" + TableClasses.TrackKeepWhere + ")");
                foreach (var table in existing.Where(t => t != "track" && HasColumn(copy, t, "track_id")))
                {
                    copy.Execute($"DELETE FROM \"{table}\" WHERE track_id IN (SELECT id FROM dropped_track)");
                }

                // Optional references (the track a ♥ was set on, the previous track of a play) lose only the reference: the ♥
                // belongs to the recording and the play to its own track.
                foreach (var (table, column) in new[] { ("feedback", "context_track_id"), ("play_event", "prev_track_id") })
                {
                    if (existing.Contains(table) && HasColumn(copy, table, column))
                    {
                        copy.Execute($"UPDATE \"{table}\" SET \"{column}\" = NULL WHERE \"{column}\" IN (SELECT id FROM dropped_track)");
                    }
                }

                copy.Execute("DELETE FROM track WHERE id IN (SELECT id FROM dropped_track)");
                copy.Execute("DROP TABLE dropped_track");
            }

            if (keep == TableClass.Private && existing.Contains("release_offer"))
            {
                // The downloads stay on this phone: a release that was still coming is offered again after a restore.
                copy.Execute("UPDATE release_offer SET status = CASE WHEN status = 'queued' AND owned_track_id IS NULL THEN 'offered' ELSE status END, job_id = NULL WHERE job_id IS NOT NULL");
            }

            if (keep == TableClass.Open)
            {
                // A restored subscription has no episode cache. The first request needs a full response.
                if (existing.Contains("podcast"))
                    copy.Execute("UPDATE podcast SET etag=NULL,last_modified=NULL,refreshed_at=0,attempted_at=0,last_failed=0,failures=0,loaded_image_url=NULL");
                if (existing.Contains("source_account"))
                {
                    // Restored accounts remember that a sign-in existed, without referencing a live device secret.
                    copy.Execute("UPDATE source_account SET secret_ref='needs-login' WHERE secret_ref IS NOT NULL");
                    // A retry deadline belongs to the session of this phone, which never leaves it.
                    if (HasColumn(copy, "source_account", "retry_after_utc"))
                        copy.Execute("UPDATE source_account SET retry_after_utc=NULL");
                }

                if (existing.Contains("file_swap"))
                {
                    // Only copies already in the trash leave the backup. A previous copy the player still holds stays at its
                    // library path; keeping its row and link lets a restore on this phone know the file instead of importing it.
                    copy.Execute("""
                        DELETE FROM file WHERE NOT EXISTS (SELECT 1 FROM track_file WHERE file_id=file.id)
                            AND EXISTS (SELECT 1 FROM file_swap s WHERE s.expected_file_id=file.id AND s.trash_path=file.path
                                AND s.expected_sha256=file.sha256 AND s.state IN ('switched','retired','done'));
                        UPDATE lyrics SET file_id=NULL WHERE file_id NOT IN (SELECT id FROM file);
                        """);
                }

                if (!existing.Contains("displaced_file"))
                {
                    // A library of an earlier version: no original is on its way to the previous copies.
                    copy.Execute("CREATE TEMP TABLE displaced_file (file_id INTEGER)");
                }

                foreach (var filter in TableClasses.OpenFilters.Where(f => existing.Contains(f.Table)))
                {
                    copy.Execute($"DELETE FROM \"{filter.Table}\" WHERE NOT ({filter.KeepWhere})");
                }
                if (existing.Contains("tidy_name") && existing.Contains("album_change_member"))
                {
                    // Only the decision of the owner is kept: the tags of before, the pictures and the copies an undo needs are on this phone. An undo that
                    // still waits for its file was decided all the same.
                    copy.Execute("""
                        UPDATE tidy_name SET state=CASE WHEN undo_pending=1 THEN 'undone' ELSE state END,undo_pending=0,fix_tags=NULL,undo_tags=NULL,
                            wrote_file=0,owns_item=0;
                        UPDATE tidy_cover SET change_id=NULL;
                        UPDATE album_change SET cohort=NULL,candidates=NULL,problem=NULL;
                        UPDATE album_change_member SET edit='{}',undo=NULL,part_path=NULL,aside_path=NULL,tidy_undo=NULL,lesser_of=NULL;
                        """);

                    // What the owner wrote by hand and no file has yet is nowhere else: it goes along with the file it is for and its pictures.
                    Metadata.Enrichment.OwnerEditBackup.Collect(copy);
                }
                if (existing.Contains("external_item") && HasColumn(copy, "external_item", "active_download_id"))
                {
                    copy.Execute("""
                        DELETE FROM external_item WHERE active_download_id IS NOT NULL AND origin='import' AND import_batches='{}';
                        UPDATE external_item SET active_download_id=NULL WHERE active_download_id IS NOT NULL;
                        """);
                }
                if (existing.Contains("app_setting"))
                {
                    copy.CreateFunction<string, bool>("is_secret_setting", Diagnostics.LogRedactor.IsSecret, isDeterministic: true);
                    // Device names, salted IDs and the opt-in belong to this installation. Keep the independent car EQ profile.
                    copy.Execute("DELETE FROM app_setting WHERE is_secret_setting(key) OR key IN ('car.devices', 'car.automatic')");
                }
            }

            foreach (var table in outside)
            {
                copy.Execute($"DELETE FROM \"{table}\"");
            }

            foreach (var trigger in triggers)
            {
                copy.Execute(trigger.Sql);
            }

            transaction.Commit();
        }

        var counts = Count(copy);

        // The statistics of the queries tell how much there was in the tables of the other part, and a restored library counts its own.
        copy.Execute("DROP TABLE IF EXISTS sqlite_stat1; DROP TABLE IF EXISTS sqlite_stat4");
        copy.Execute("VACUUM");
        copy.Execute("PRAGMA journal_mode = DELETE");
        return counts;
    }

    /// <summary>
    /// Writes the open part: header, then the database compressed with Deflate.
    /// </summary>
    /// <param name="database">
    /// The built open database.
    /// </param>
    /// <param name="destination">
    /// Path of the file to create.
    /// </param>
    /// <param name="id">
    /// ID of the snapshot.
    /// </param>
    /// <param name="createdAt">
    /// Time of the snapshot.
    /// </param>
    /// <param name="counts">
    /// What the database holds.
    /// </param>
    /// <param name="privateExpected">
    /// Whether the private part belongs to this pair.
    /// </param>
    /// <param name="workDirectory">
    /// Folder for the temporary compressed copy.
    /// </param>
    /// <param name="privateSha256">
    /// SHA-256 of the finished private part of the pair, or <see langword="null"/> without one.
    /// </param>
    /// <returns>
    /// The header that was written.
    /// </returns>
    public static PartHeader WriteOpenPart(string database, string destination, string id, DateTimeOffset createdAt, PartCounts counts, bool privateExpected, string workDirectory, Platform.IPublishFileSystem files, string? privateSha256 = null)
    {
        var payload = Path.Combine(workDirectory, "open-payload.tmp");
        try
        {
            string hash;
            long length;
            using (var output = new FileStream(payload, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 1024 * 1024))
            {
                using (var deflate = new DeflateStream(output, CompressionLevel.Optimal, leaveOpen: true))
                using (var input = File.OpenRead(database))
                {
                    input.CopyTo(deflate);
                }

                output.Flush();
                length = output.Length;
                output.Position = 0;
                hash = Convert.ToHexStringLower(SHA256.HashData(output));
            }

            var header = new PartHeader(SnapshotPart.Open, id, createdAt, counts.UserVersion, counts.Tracks, counts.Playlists, counts.Files, privateExpected, length, hash, PrivateSha256: privateSha256);
            using var file = files.OpenWrite(destination);
            file.Write(PartFile.EncodeHeader(header));
            using (var input = File.OpenRead(payload))
            {
                input.CopyTo(file);
            }

            file.Flush(flushToDisk: true);
            return header;
        }
        finally
        {
            DeleteQuietly(payload);
        }
    }

    /// <summary>
    /// Writes the private part: header, then the Deflate-compressed database in sealed 1 MiB blocks. The plain database is
    /// never written anywhere except the folder it was built in.
    /// </summary>
    /// <param name="database">
    /// The built private database.
    /// </param>
    /// <param name="destination">
    /// Path of the file to create.
    /// </param>
    /// <param name="id">
    /// ID of the snapshot.
    /// </param>
    /// <param name="createdAt">
    /// Time of the snapshot.
    /// </param>
    /// <param name="counts">
    /// What the open part holds (shown in the preview).
    /// </param>
    /// <param name="dataKey">
    /// The data key.
    /// </param>
    /// <param name="wrap">
    /// The data key wrapped by the owner's password, kept in the header so another phone can open the part.
    /// </param>
    /// <param name="cipher">
    /// The cipher.
    /// </param>
    /// <returns>
    /// The header that was written.
    /// </returns>
    public static PartHeader WritePrivatePart(string database, string destination, string id, DateTimeOffset createdAt, PartCounts counts, byte[] dataKey, PasswordWrapBlock wrap, IAeadCipher cipher, Platform.IPublishFileSystem files)
    {
        var prefix = RandomNumberGenerator.GetBytes(8);
        var header = new PartHeader(SnapshotPart.Private, id, createdAt, counts.UserVersion, counts.Tracks, counts.Playlists, counts.Files, BlockSize: PartFile.BlockSize, NoncePrefix: prefix, Wrap: wrap);
        var headerBytes = PartFile.EncodeHeader(header);
        using var file = files.OpenWrite(destination);
        file.Write(headerBytes);
        using (var blocks = new BlockEncryptingStream(file, cipher, dataKey, prefix, headerBytes))
        {
            using (var deflate = new DeflateStream(blocks, CompressionLevel.Optimal, leaveOpen: true))
            using (var input = File.OpenRead(database))
            {
                input.CopyTo(deflate);
            }

            blocks.Finish();
        }

        file.Flush(flushToDisk: true);
        return header;
    }

    /// <summary>
    /// Unpacks the open part into a database file.
    /// </summary>
    /// <param name="path">
    /// The <c>.pmbak</c> file.
    /// </param>
    /// <param name="destination">
    /// Path of the database file to create.
    /// </param>
    /// <returns>
    /// The header of the part.
    /// </returns>
    /// <exception cref="BackupCorruptException">
    /// The part is damaged.
    /// </exception>
    public static PartHeader ReadOpenPart(string path, string destination, Platform.IPublishFileSystem files)
    {
        using var file = files.OpenRead(path);
        var header = PartFile.ReadHeader(file, out _);
        if (header.Part != SnapshotPart.Open)
        {
            throw new BackupCorruptException("This is not an open part.");
        }

        if (file.Length - file.Position != header.PayloadLength)
        {
            throw new BackupCorruptException("The open part has the wrong length.");
        }

        // The hash is checked on the stream that is unpacked: a file replaced after the catalog looked at it does not pass.
        var start = file.Position;
        if (Convert.ToHexStringLower(SHA256.HashData(file)) != header.PayloadSha256)
        {
            throw new BackupCorruptException("The open part does not match its checksum.");
        }

        file.Position = start;
        try
        {
            using var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 1024);
            using var deflate = new DeflateStream(file, CompressionMode.Decompress);
            deflate.CopyTo(output);
            output.Flush(flushToDisk: true);
        }
        catch (InvalidDataException exception)
        {
            DeleteQuietly(destination);
            throw new BackupCorruptException("The open part cannot be unpacked: " + exception.Message);
        }

        return header;
    }

    /// <summary>
    /// Opens the private part with a key and unpacks it into a database file.
    /// </summary>
    /// <param name="path">
    /// The <c>.pmenc</c> file.
    /// </param>
    /// <param name="destination">
    /// Path of the database file to create; delete it as soon as its rows are copied.
    /// </param>
    /// <param name="keyFor">
    /// Gets the data key from the header (the wrap block): from the password on a new phone, from the stored key on this one.
    /// </param>
    /// <param name="cipher">
    /// The cipher.
    /// </param>
    /// <returns>
    /// The header of the part.
    /// </returns>
    /// <exception cref="BackupCorruptException">
    /// A block does not pass its check or the file is cut.
    /// </exception>
    /// <exception cref="WrongPasswordException">
    /// <paramref name="keyFor"/> says the password is wrong.
    /// </exception>
    public static PartHeader ReadPrivatePart(string path, string destination, Func<PartHeader, byte[]> keyFor, IAeadCipher cipher, Platform.IPublishFileSystem files)
    {
        using var file = files.OpenRead(path);
        var header = PartFile.ReadHeader(file, out var headerBytes);
        if (header.Part != SnapshotPart.Private)
        {
            throw new BackupCorruptException("This is not a private part.");
        }

        var key = keyFor(header);
        try
        {
            using var blocks = new BlockDecryptingStream(file, cipher, key, header.NoncePrefix!, headerBytes);
            using var deflate = new DeflateStream(blocks, CompressionMode.Decompress);
            using var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 1024);
            deflate.CopyTo(output);
            output.Flush(flushToDisk: true);
        }
        catch (Exception exception) when (exception is InvalidDataException or EndOfStreamException)
        {
            DeleteQuietly(destination);
            throw new BackupCorruptException("The private part cannot be unpacked: " + exception.Message);
        }
        catch (BackupCorruptException)
        {
            DeleteQuietly(destination);
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }

        return header;
    }

    /// <summary>
    /// Checks the tag of every block of a private part with the key.
    /// </summary>
    /// <param name="path">
    /// The <c>.pmenc</c> file.
    /// </param>
    /// <param name="key">
    /// The data key.
    /// </param>
    /// <param name="cipher">
    /// The cipher.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the header is readable and every block passes its check.
    /// </returns>
    public static bool VerifyPrivatePart(string path, byte[] key, IAeadCipher cipher, Platform.IPublishFileSystem files)
    {
        try
        {
            using var file = files.OpenRead(path);
            var header = PartFile.ReadHeader(file, out var headerBytes);
            if (header.Part != SnapshotPart.Private)
            {
                return false;
            }

            using var blocks = new BlockDecryptingStream(file, cipher, key, header.NoncePrefix!, headerBytes);
            blocks.CopyTo(Stream.Null);
            return true;
        }
        catch (Exception exception) when (exception is BackupCorruptException or BackupTooNewException or IOException or EndOfStreamException)
        {
            return false;
        }
    }

    /// <summary>
    /// Counts what the part database holds.
    /// </summary>
    /// <param name="connection">
    /// Open connection to the part database.
    /// </param>
    /// <returns>
    /// The counts; a table that does not exist counts zero.
    /// </returns>
    public static PartCounts Count(SqliteConnection connection)
    {
        var tables = TableClasses.ListTables(connection).ToHashSet(StringComparer.Ordinal);
        int CountOf(string table, string where = "")
        {
            return tables.Contains(table) ? (int)(connection.Scalar<long>($"SELECT COUNT(*) FROM \"{table}\" {where}")) : 0;
        }

        return new PartCounts(
            (int)connection.Scalar<long>("PRAGMA user_version"),
            CountOf("track", "WHERE state = 'active'"),
            CountOf("playlist"),
            CountOf("file"));
    }

    /// <summary>
    /// Deletes a SQLite file together with its <c>-wal</c>, <c>-shm</c> and <c>-journal</c> files.
    /// </summary>
    /// <param name="path">
    /// Path of the database.
    /// </param>
    public static void DeleteDatabaseFiles(string path)
    {
        foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
        {
            DeleteQuietly(path + suffix);
        }
    }

    internal static SqliteConnection Open(string path, bool create)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = create ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadWrite,
            Pooling = false,
            DefaultTimeout = 30,
        }.ToString());
        connection.Open();
        return connection;
    }

    private static bool HasColumn(SqliteConnection connection, string table, string column)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM pragma_table_info('{table.Replace("'", "''", StringComparison.Ordinal)}') WHERE name = @column";
        command.Parameters.AddWithValue("@column", column);
        return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) > 0;
    }

    private static void DeleteQuietly(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
