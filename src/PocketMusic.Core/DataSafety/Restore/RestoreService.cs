using Microsoft.Data.Sqlite;
using PocketMusic.Core.DataSafety.Backup;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.DataSafety.Restore;

/// <summary>
/// The newest snapshot found on the phone, offered at the first start («Восстановить?»).
/// </summary>
/// <param name="Snapshot">
/// The snapshot.
/// </param>
/// <param name="CreatedAt">
/// Date of the snapshot.
/// </param>
/// <param name="Tracks">
/// Tracks in it.
/// </param>
public sealed record RestoreOffer(SnapshotEntry Snapshot, DateTimeOffset CreatedAt, int Tracks);

/// <summary>
/// Finds a snapshot to offer without reading its contents.
/// </summary>
public interface IBackupProbe
{
    /// <summary>
    /// The snapshot to offer: the newest good pair, or when there is none the newest whole open part. A snapshot
    /// without tracks is not offered; «Настройки» still list it.
    /// </summary>
    /// <returns>
    /// The offer, or <see langword="null"/> when no snapshot is worth a restore or the files are not reachable.
    /// </returns>
    RestoreOffer? Latest();
}

/// <summary>
/// Looks for snapshots in <c>.backup/</c> of the collection folder.
/// </summary>
public sealed class BackupProbe : IBackupProbe
{
    private readonly SnapshotCatalog _catalog;
    private readonly IStorageAccess _storage;

    /// <summary>
    /// Creates the probe.
    /// </summary>
    /// <param name="catalog">
    /// Reader of the backup folder.
    /// </param>
    /// <param name="storage">
    /// Access to the collection folder.
    /// </param>
    public BackupProbe(SnapshotCatalog catalog, IStorageAccess storage)
    {
        _catalog = catalog;
        _storage = storage;
    }

    /// <inheritdoc />
    public RestoreOffer? Latest()
    {
        if (!_storage.HasCollectionAccess || !_storage.IsMounted)
        {
            return null;
        }

        var entries = _catalog.Scan(SnapshotCatalog.BackupDirectory(_storage.CollectionRoot));
        var preferred = SnapshotCatalog.Preferred([.. entries.Where(entry => entry.HasTracks)]);
        return preferred?.Open?.Header is { } header ? new RestoreOffer(preferred, header.CreatedAt, header.Tracks) : null;
    }
}

/// <summary>
/// The restore as the screens use it: list snapshots, preview one, restore it.
/// </summary>
public sealed class RestoreService
{
    private readonly SnapshotCatalog _catalog;
    private readonly RestoreBuilder _builder;
    private readonly RestoreSwitcher _switcher;
    private readonly IStorageAccess _storage;
    private readonly IAppDirectories _directories;
    private readonly IPublishFileSystem _files;
    private readonly LibraryDatabase _database;

    /// <summary>
    /// Creates the service.
    /// </summary>
    /// <param name="catalog">
    /// Reader of the backup folder.
    /// </param>
    /// <param name="builder">
    /// Builds the restored database.
    /// </param>
    /// <param name="switcher">
    /// Replaces the library.
    /// </param>
    /// <param name="storage">
    /// Access to the collection folder.
    /// </param>
    /// <param name="directories">
    /// App folders.
    /// </param>
    /// <param name="files">
    /// File system.
    /// </param>
    /// <param name="database">
    /// The library database in use.
    /// </param>
    public RestoreService(
        SnapshotCatalog catalog,
        RestoreBuilder builder,
        RestoreSwitcher switcher,
        IStorageAccess storage,
        IAppDirectories directories,
        IPublishFileSystem files,
        LibraryDatabase database)
    {
        _catalog = catalog;
        _builder = builder;
        _switcher = switcher;
        _storage = storage;
        _directories = directories;
        _files = files;
        _database = database;
    }

    /// <summary>
    /// The snapshots on the phone, newest first.
    /// </summary>
    /// <returns>
    /// The snapshots with their state (good pair, damaged, newer version).
    /// </returns>
    public Task<IReadOnlyList<SnapshotEntry>> FindSnapshotsAsync()
    {
        return Task.Run(() => _catalog.Scan(SnapshotCatalog.BackupDirectory(_storage.CollectionRoot)));
    }

    /// <summary>
    /// The numbers of the preview: counts from the header, files that are on the phone by their stored paths (no hashing),
    /// and whether this phone's library is not empty.
    /// </summary>
    /// <param name="snapshot">
    /// The snapshot.
    /// </param>
    /// <returns>
    /// The preview.
    /// </returns>
    /// <exception cref="BackupCorruptException">
    /// The open part is damaged.
    /// </exception>
    public Task<RestorePreview> PreviewAsync(SnapshotEntry snapshot)
    {
        return Task.Run(() =>
        {
            RequireCollection();
            var open = snapshot.Open is { IsOk: true } part ? part : throw new BackupCorruptException("The open part cannot be restored.");
            var header = open.Header!;
            var work = _directories.WorkDirectory;
            Directory.CreateDirectory(work);
            var temporary = Path.Combine(work, "preview-" + Guid.NewGuid().ToString("N") + ".db");
            int found;
            try
            {
                PartBuilder.ReadOpenPart(open.Path, temporary, _files);
                using var connection = PartBuilder.Open(temporary, create: false);
                var libraryRoot = CollectionPaths.Library(_storage.CollectionRoot);
                found = connection.Query("SELECT path FROM file", r => r.GetString(0))
                    .Count(path => IsThere(path) || (FileBinder.Rebase(path, libraryRoot) is { } rebased && IsThere(rebased)));
                RequireCollection();
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                PartBuilder.DeleteDatabaseFiles(temporary);
            }

            var hasPrivate = snapshot.Private is { IsOk: true };
            var replaces = File.Exists(_database.Path) && _database.Read(c => c.Scalar<long>("SELECT COUNT(*) FROM track WHERE state <> 'deleted'")) > 0;
            return new RestorePreview(snapshot, header.CreatedAt, header.Tracks, header.Playlists, header.Files, found, hasPrivate, !hasPrivate, replaces);
        });
    }

    /// <summary>
    /// Builds the database of the snapshot and switches to it.
    /// </summary>
    /// <param name="snapshot">
    /// The snapshot.
    /// </param>
    /// <param name="password">
    /// The password of the private part, or <see langword="null"/> to use this phone's key.
    /// </param>
    /// <param name="includeHistory">
    /// <see langword="false"/> for «Восстановить без истории».
    /// </param>
    /// <param name="progress">
    /// Receives the stage.
    /// </param>
    /// <param name="cancellationToken">
    /// Stops the build; after the switch has started it is not stopped.
    /// </param>
    /// <returns>
    /// <see cref="RestoreStatus.Ready"/> when the restored library is in place, otherwise why not; on a failure the current
    /// library is unchanged.
    /// </returns>
    public async Task<RestoreStatus> RestoreAsync(SnapshotEntry snapshot, string? password, bool includeHistory, IProgress<RestoreProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        if (!await _switcher.FinishRollbackAsync().ConfigureAwait(false))
        {
            return RestoreStatus.Failed;
        }

        var build = await _builder.BuildAsync(snapshot, password, includeHistory, progress, cancellationToken).ConfigureAwait(false);
        if (build.Status != RestoreStatus.Ready)
        {
            return build.Status;
        }

        try
        {
            progress?.Report(new RestoreProgress(RestoreStage.Switching, 0));
            return await _switcher.SwitchAsync(build).ConfigureAwait(false) ? RestoreStatus.Ready : RestoreStatus.Failed;
        }
        finally
        {
            if (build.DataKey is { } key)
            {
                System.Security.Cryptography.CryptographicOperations.ZeroMemory(key);
            }
        }
    }

    // Without the collection every file would look missing: that says nothing about the backup.
    private void RequireCollection()
    {
        if (!_storage.HasCollectionAccess || !_storage.IsMounted)
        {
            throw new IOException("The collection is not reachable.");
        }
    }

    // One file the storage does not answer for counts as not found, as the restore itself takes it.
    private bool IsThere(string path)
    {
        try
        {
            return _files.FileExists(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
