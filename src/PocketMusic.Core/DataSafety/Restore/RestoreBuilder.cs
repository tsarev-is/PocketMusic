using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using PocketMusic.Core.Metadata.CoverArt;
using PocketMusic.Core.Metadata.Enrichment;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.DataSafety.Backup;
using PocketMusic.Core.DataSafety.Crypto;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.DataSafety.Restore;

/// <summary>
/// Builds <c>library.restore.db</c> from a snapshot without touching the current database: unpacks the open part, adds the
/// rows of the private part, brings the schema to the current version, binds the file rows to the files on the phone and
/// carries over the state of this phone (first-run flags, unfinished publications, backup statuses).
/// </summary>
public sealed class RestoreBuilder
{
    /// <summary>
    /// Name of the database that is being built, beside <c>library.db</c>.
    /// </summary>
    public const string RestoreDatabaseName = "library.restore.db";

    private readonly IPublishFileSystem _files;
    private readonly LibraryDatabase _current;
    private readonly IMigrationRunner _migrations;
    private readonly IAppDirectories _directories;
    private readonly IStorageAccess _storage;
    private readonly BackupKeys _keys;
    private readonly FileBinder _binder;
    private readonly TimeProvider _time;
    private readonly ILogger<RestoreBuilder> _logger;

    /// <summary>
    /// Creates the builder.
    /// </summary>
    /// <param name="current">
    /// The library database in use (read, never written).
    /// </param>
    /// <param name="migrations">
    /// The forward-only migrations.
    /// </param>
    /// <param name="directories">
    /// App folders.
    /// </param>
    /// <param name="storage">
    /// Access to the collection folder.
    /// </param>
    /// <param name="keys">
    /// Keys of the private part of this phone.
    /// </param>
    /// <param name="binder">
    /// Binds file rows to files.
    /// </param>
    /// <param name="time">
    /// The clock.
    /// </param>
    /// <param name="logger">
    /// Logger.
    /// </param>
    public RestoreBuilder(
        LibraryDatabase current,
        IMigrationRunner migrations,
        IAppDirectories directories,
        IStorageAccess storage,
        BackupKeys keys,
        FileBinder binder,
        TimeProvider time,
        ILogger<RestoreBuilder> logger, IPublishFileSystem files)
    {
        _files = files;
        _current = current;
        _migrations = migrations;
        _directories = directories;
        _storage = storage;
        _keys = keys;
        _binder = binder;
        _time = time;
        _logger = logger;
    }

    /// <summary>
    /// Path of the database that is being built.
    /// </summary>
    public string RestorePath => Path.Combine(_directories.DatabaseDirectory, RestoreDatabaseName);

    /// <summary>
    /// Builds the database. When anything goes wrong no <c>library.restore.db</c> is left and the current database is as it was.
    /// </summary>
    /// <param name="snapshot">
    /// The snapshot to restore.
    /// </param>
    /// <param name="password">
    /// The password of the private part, or <see langword="null"/> to use this phone's key.
    /// </param>
    /// <param name="includeHistory">
    /// <see langword="false"/> for «Восстановить без истории»: the private part is not read.
    /// </param>
    /// <param name="progress">
    /// Receives the stage.
    /// </param>
    /// <param name="cancellationToken">
    /// Stops the build between steps.
    /// </param>
    /// <returns>
    /// The result; on <see cref="RestoreStatus.Ready"/> the caller owns <see cref="RestoreBuildResult.DataKey"/> and wipes it.
    /// </returns>
    public Task<RestoreBuildResult> BuildAsync(SnapshotEntry snapshot, string? password, bool includeHistory, IProgress<RestoreProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        return Task.Run(() => Build(snapshot, password, includeHistory, progress, cancellationToken), CancellationToken.None);
    }

    private RestoreBuildResult Build(SnapshotEntry snapshot, string? password, bool includeHistory, IProgress<RestoreProgress>? progress, CancellationToken cancellationToken)
    {
        if (snapshot.Open is not { IsOk: true } open)
        {
            return new RestoreBuildResult(snapshot.Open?.Status switch
            {
                PartStatus.NewerVersion => RestoreStatus.NewerVersion,
                PartStatus.Unreadable => RestoreStatus.Failed,
                _ => RestoreStatus.Corrupt,
            });
        }

        if (open.Header!.UserVersion > _migrations.LatestVersion)
        {
            return new RestoreBuildResult(RestoreStatus.NewerVersion);
        }

        var wantPrivate = includeHistory && snapshot.Private is { IsOk: true };
        byte[]? storedKey = null;
        byte[]? adoptedKey = null;
        PasswordWrapBlock? wrap = null;
        var temporaryPrivate = Path.Combine(_directories.WorkDirectory, "restore-private.tmp");
        var ready = false;
        try
        {
            if (wantPrivate && password is null)
            {
                storedKey = _keys.TryGetDataKey(out var unavailable);
                if (storedKey is null)
                {
                    return new RestoreBuildResult(unavailable ? RestoreStatus.Failed : RestoreStatus.PasswordRequired);
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            Directory.CreateDirectory(_directories.DatabaseDirectory);
            Directory.CreateDirectory(_directories.WorkDirectory);
            PartBuilder.DeleteDatabaseFiles(RestorePath);
            progress?.Report(new RestoreProgress(RestoreStage.Unpacking, 0));

            // What is restored is what is read now, not what the catalog saw earlier: the open part is checked against its
            // checksum while it is unpacked, and its header decides the snapshot's ID and schema.
            var openHeader = PartBuilder.ReadOpenPart(open.Path, RestorePath, _files);
            if (openHeader.Id != snapshot.Id)
            {
                throw new BackupCorruptException("The open part is not the snapshot that was chosen: it was replaced.");
            }

            if (openHeader.UserVersion > _migrations.LatestVersion)
            {
                return new RestoreBuildResult(RestoreStatus.NewerVersion);
            }

            if (wantPrivate)
            {
                var privatePath = snapshot.Private!.Path;
                if (openHeader.PrivateSha256 is { } expected && _files.ComputeSha256(privatePath) != expected)
                {
                    throw new BackupCorruptException("The private part is not the one recorded in the open part.");
                }

                progress?.Report(new RestoreProgress(RestoreStage.Decrypting, 0.3));
                try
                {
                    PartBuilder.ReadPrivatePart(
                        privatePath,
                        temporaryPrivate,
                        header =>
                        {
                            CheckSameSnapshot(header, openHeader);
                            var derived = password is null
                                ? (byte[])storedKey!.Clone()
                                : PasswordWrap.Unwrap(header.Wrap!, password, _keys.Cipher);
                            adoptedKey = (byte[])derived.Clone();
                            wrap = header.Wrap;
                            return derived;
                        },
                        _keys.Cipher, _files);
                }
                catch (WrongPasswordException)
                {
                    return new RestoreBuildResult(RestoreStatus.WrongPassword);
                }
                catch (NotSupportedException exception)
                {
                    _logger.LogWarning(exception, "The key of the private part is derived in a way this app does not know.");
                    return new RestoreBuildResult(RestoreStatus.NewerVersion);
                }
                catch (SnapshotMismatchException mismatch)
                {
                    return new RestoreBuildResult(mismatch.Status);
                }
                catch (BackupCorruptException) when (password is null)
                {
                    // This phone's key is not the key of that part (another phone or an older key): the password is needed.
                    return new RestoreBuildResult(RestoreStatus.PasswordRequired);
                }

                using var restore = PartBuilder.Open(RestorePath, create: false);
                CopyPrivateRows(restore, temporaryPrivate);
                PartBuilder.DeleteDatabaseFiles(temporaryPrivate);
            }

            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(new RestoreProgress(RestoreStage.Migrating, 0));
            using (var connection = PartBuilder.Open(RestorePath, create: false))
            {
                _migrations.ApplyAsync(connection, cancellationToken).GetAwaiter().GetResult();
            }

            progress?.Report(new RestoreProgress(RestoreStage.Binding, 0));
            BindResult binding;
            using (var connection = PartBuilder.Open(RestorePath, create: false))
            {
                binding = _binder.Bind(connection, CollectionPaths.Library(_storage.CollectionRoot), _time.GetUtcNow().ToUnixTimeMilliseconds(), cancellationToken);
                if (HasCoverSchema(connection))
                {
                    CoverRestore.Bind(connection, _files, Path.GetDirectoryName(_directories.DatabaseDirectory)!, cancellationToken);
                    connection.Execute("INSERT OR IGNORE INTO operation_grant VALUES ('CoverFromSources', 0, 1), ('QualityUpgrade', 0, 0), ('SoulseekWishlist', 0, 0), ('WishlistRecheck', 0, 0)");
                }

                var lost = OwnerEditBackup.Restore(connection, Path.Combine(_directories.NoBackupDirectory, OwnerEditBackup.CoverFolder),
                    CollectionPaths.Library(_storage.CollectionRoot), _time.GetUtcNow().ToUnixTimeMilliseconds());
                if (lost != 0)
                {
                    _logger.LogWarning($"{lost} edits of the owner wait without their picture: the backup does not have it.");
                }

                // The backup omits both refresh queues, even when it includes a copy of the caches.
                if (connection.Scalar<long>("SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = 'affinity_dirty'") != 0)
                {
                    Recommendations.Taste.AffinityStore.Invalidate(connection);
                }

                SetRestoreDone(connection);
                connection.Execute("PRAGMA journal_mode = DELETE");
            }

            SqliteConnection.ClearAllPools();
            ready = true;
            var dataKey = adoptedKey;
            adoptedKey = null;
            return new RestoreBuildResult(RestoreStatus.Ready, RestorePath, binding, wantPrivate, dataKey, wrap);
        }
        catch (BackupTooNewException)
        {
            return new RestoreBuildResult(RestoreStatus.NewerVersion);
        }
        catch (BackupCorruptException exception)
        {
            _logger.LogWarning(exception, "The snapshot is damaged.");
            return new RestoreBuildResult(RestoreStatus.Corrupt);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SqliteException or InvalidOperationException or System.Text.Json.JsonException)
        {
            _logger.LogWarning(exception, "The restored database could not be built.");
            return new RestoreBuildResult(RestoreStatus.Failed);
        }
        finally
        {
            if (storedKey is not null)
            {
                CryptographicOperations.ZeroMemory(storedKey);
            }

            if (adoptedKey is not null)
            {
                CryptographicOperations.ZeroMemory(adoptedKey);
            }

            PartBuilder.DeleteDatabaseFiles(temporaryPrivate);
            if (!ready)
            {
                SqliteConnection.ClearAllPools();
                PartBuilder.DeleteDatabaseFiles(RestorePath);
            }
        }
    }

    private static void CopyPrivateRows(SqliteConnection restore, string privateDatabase)
    {
        restore.Execute("PRAGMA foreign_keys = OFF");
        restore.Execute("ATTACH DATABASE @path AS priv", ("@path", privateDatabase));
        try
        {
            var inRestore = TableClasses.ListTables(restore).ToHashSet(StringComparer.Ordinal);
            using var transaction = restore.BeginTransaction();
            foreach (var table in TableClasses.TablesOf(restore, TableClass.Private).Where(inRestore.Contains))
            {
                CopyRows(restore, "priv", table, "INSERT OR IGNORE");
            }

            if (inRestore.Contains("network_track"))
            {
                // The ♥ and the «Никогда» of what is outside the collection stand in feedback, which the open part gives without them.
                restore.Execute(
                    """
                    INSERT OR IGNORE INTO feedback (target_type, target_id, kind, created_at_utc, surface)
                    SELECT 'recording', -num, 'like', liked_at, 'unknown' FROM network_track WHERE liked_at IS NOT NULL AND owned_track_id IS NULL
                    UNION ALL SELECT 'recording', -num, 'never', found_at, 'unknown' FROM network_track WHERE refused = 1 AND owned_track_id IS NULL
                    UNION ALL SELECT 'artist', -num, 'never', never_at, 'unknown' FROM network_artist WHERE never_at IS NOT NULL
                    """);
            }

            transaction.Commit();
        }
        finally
        {
            restore.Execute("DETACH DATABASE priv");
        }
    }

    /// <summary>
    /// Copies the phone's own state from the database that is being replaced into the restored one: internal state, backup
    /// status, outbound journal, source accounts and unfinished publications. Called by the switcher once the publication queue is
    /// paused and the old database is quiet, so no job that ended a moment ago is lost.
    /// </summary>
    /// <param name="restoreDatabase">
    /// The restored database.
    /// </param>
    /// <param name="currentDatabase">
    /// The database that is replaced; nothing writes to it.
    /// </param>
    internal static void CarryOverPhoneState(string restoreDatabase, string currentDatabase)
    {
        using var restore = PartBuilder.Open(restoreDatabase, create: false);
        restore.Execute("PRAGMA foreign_keys = OFF");
        restore.Execute("ATTACH DATABASE @path AS cur", ("@path", currentDatabase));
        try
        {
            var inCurrent = restore.Query("SELECT name FROM cur.sqlite_master WHERE type = 'table'", r => r.GetString(0)).ToHashSet(StringComparer.Ordinal);
            using var transaction = restore.BeginTransaction();
            if (inCurrent.Contains("app_state"))
            {
                CopyRows(restore, "cur", "app_state", "INSERT OR REPLACE");

                // Without the history the months since then would come back as months without music.
                restore.Execute("DELETE FROM main.app_state WHERE key = @key", ("@key", Recommendations.Recaps.RecapStore.SinceKey));
            }

            if (inCurrent.Contains("backup_status"))
            {
                CopyRows(restore, "cur", "backup_status", "INSERT OR REPLACE");
            }

            if (HasCoverSchema(restore) && inCurrent.Contains("operation_grant"))
            {
                CopyRows(restore, "cur", "operation_grant", "INSERT OR REPLACE");
                restore.Execute("UPDATE operation_grant SET grant_epoch=grant_epoch+1");
            }

            // «Интернет-радио» is asked again after any restore, also of a copy of this phone: the favourite stations come back, the consent
            // does not. The next number keeps a stream or a search of the old consent from going on.
            if (restore.Scalar<long>("SELECT count(*) FROM main.sqlite_master WHERE type='table' AND name='operation_grant'") != 0)
            {
                restore.Execute(
                    """
                    INSERT INTO operation_grant (operation, grant_epoch, enabled) VALUES (@op, 1, 0)
                    ON CONFLICT (operation) DO UPDATE SET enabled = 0, grant_epoch = operation_grant.grant_epoch + 1
                    """, ("@op", Metadata.Outbound.ExternalServices.InternetRadioGrant));
                restore.Execute("UPDATE operation_grant SET enabled=0 WHERE operation IN ('Podcasts','PodcastNightRefresh','PodcastSearch')");
            }

            // The journal belongs to this phone. A snapshot never supplies journal rows.
            restore.Execute("DELETE FROM main.outbound_log");
            if (inCurrent.Contains("outbound_log"))
            {
                CopyRows(restore, "cur", "outbound_log", "INSERT OR REPLACE");
            }

            // Only the current database may supply references to this phone's credentials.
            restore.Execute("UPDATE main.source_account SET secret_ref = 'needs-login' WHERE secret_ref IS NOT NULL");
            if (inCurrent.Contains("source_account"))
            {
                CopyRows(restore, "cur", "source_account", "INSERT OR REPLACE");
            }

            if (inCurrent.Contains("publish_job"))
            {
                restore.Execute("DELETE FROM main.publish_job");
                CopyRows(restore, "cur", "publish_job", "INSERT OR IGNORE", "state IN ('copying', 'copied', 'renamed', 'failed') OR (state = 'published' AND cleaned = 0)");

                // The file rows of the old database are not in the restored one.
                restore.Execute("UPDATE main.publish_job SET file_id = NULL");
            }

            // Files that were received but not yet published: the snapshot knows nothing of them, and without their rows the
            // cleaning of staging would delete the only copy. The track IDs of the old database mean nothing in the new one; the
            // rows have no session, so the next recovery treats them as left by an earlier process.
            if (inCurrent.Contains("import_batch") && inCurrent.Contains("import_item"))
            {
                restore.Execute("DELETE FROM main.import_item");
                restore.Execute("DELETE FROM main.import_batch");
                CopyRows(restore, "cur", "import_batch", "INSERT OR IGNORE");
                CopyRows(restore, "cur", "import_item", "INSERT OR IGNORE");
                restore.Execute("UPDATE main.import_batch SET session = NULL");
                restore.Execute("UPDATE main.import_item SET track_id = NULL");
            }

            SetRestoreDone(restore);
            transaction.Commit();
        }
        finally
        {
            restore.Execute("DETACH DATABASE cur");
        }
    }

    private static void SetRestoreDone(SqliteConnection connection)
    {
        connection.Execute("INSERT INTO app_state (key, value) VALUES (@key, '1') ON CONFLICT (key) DO UPDATE SET value = '1'", ("@key", AppStateStore.RestoreStepDone));
    }

    private void CheckSameSnapshot(PartHeader header, PartHeader openHeader)
    {
        if (header.Id != openHeader.Id || header.UserVersion != openHeader.UserVersion)
        {
            throw new SnapshotMismatchException(RestoreStatus.Corrupt);
        }

        if (header.UserVersion > _migrations.LatestVersion)
        {
            throw new SnapshotMismatchException(RestoreStatus.NewerVersion);
        }
    }

    private sealed class SnapshotMismatchException(RestoreStatus status) : Exception("The private part does not belong to the open part.")
    {
        public RestoreStatus Status { get; } = status;
    }

    private static bool HasCoverSchema(SqliteConnection connection) =>
        connection.Scalar<long>("SELECT count(*) FROM main.sqlite_master WHERE type='table' AND name='cover_origin'") != 0;

    private static void CopyRows(SqliteConnection connection, string schema, string table, string verb, string? where = null)
    {
        var main = Columns(connection, "main", table);
        var other = Columns(connection, schema, table);
        var common = main.Where(other.Contains).Select(c => $"\"{c}\"").ToList();
        if (common.Count == 0)
        {
            return;
        }

        var list = string.Join(", ", common);
        connection.Execute($"{verb} INTO main.\"{table}\" ({list}) SELECT {list} FROM {schema}.\"{table}\"" + (where is null ? "" : " WHERE " + where));
    }

    private static HashSet<string> Columns(SqliteConnection connection, string schema, string table)
    {
        return connection.Query($"PRAGMA {schema}.table_xinfo(\"{table}\")", r => (Name: r.GetString(1), Hidden: r.GetInt32(6)))
            .Where(c => c.Hidden == 0)
            .Select(c => c.Name)
            .ToHashSet(StringComparer.Ordinal);
    }
}
