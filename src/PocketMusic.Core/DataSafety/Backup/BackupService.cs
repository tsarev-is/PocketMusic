using Microsoft.Extensions.Logging;
using PocketMusic.Core.DataSafety.Crypto;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.DataSafety.Backup;

/// <summary>
/// What the settings screen and the background job use of the backups.
/// </summary>
public interface IBackupService
{
    /// <summary>
    /// Whether a snapshot is being written.
    /// </summary>
    bool IsRunning { get; }

    /// <summary>
    /// Raised when a snapshot starts or finishes, or private backup settings change.
    /// </summary>
    event Action? StatusChanged;

    /// <summary>
    /// The state of the key of the private part on this phone.
    /// </summary>
    BackupKeyState KeyState { get; }

    /// <summary>
    /// Whether the private part is written into snapshots.
    /// </summary>
    bool PrivateEnabled { get; }

    /// <summary>
    /// Writes a snapshot now. A snapshot that is already being written is joined, not started twice.
    /// </summary>
    /// <param name="progress">
    /// Receives the stage and the share of the work done.
    /// </param>
    /// <param name="cancellationToken">
    /// Stops the snapshot between steps; nothing with a final name is left half written.
    /// </param>
    /// <returns>
    /// What happened to each part.
    /// </returns>
    Task<SnapshotResult> RunNowAsync(IProgress<BackupProgress>? progress = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// The status of both parts.
    /// </summary>
    /// <returns>
    /// Open part first, then the private part.
    /// </returns>
    Task<IReadOnlyList<BackupPartStatus>> GetStatusAsync();

    /// <summary>
    /// Reads the backup statuses and the current private-key and switch state together.
    /// </summary>
    Task<BackupSettingsState> GetSettingsStateAsync();

    /// <summary>
    /// Sets or changes the password of the private part and switches the part on.
    /// </summary>
    /// <param name="password">
    /// The password.
    /// </param>
    /// <param name="confirmation">
    /// The password typed the second time.
    /// </param>
    /// <returns>
    /// The result of the check; the password is set only on <see cref="PasswordResult.Accepted"/>.
    /// </returns>
    PasswordResult SetPassword(string password, string confirmation);

    /// <summary>
    /// Switches the private part on or off without a password.
    /// </summary>
    /// <param name="enabled">
    /// Whether the private part is written.
    /// </param>
    /// <returns>
    /// <see langword="false"/> when it cannot be switched on because no password was set.
    /// </returns>
    bool SetPrivateEnabled(bool enabled);

    /// <summary>
    /// Gives the key back to a phone that lost it: the password unwraps the data key and a new phone key is made.
    /// </summary>
    /// <param name="password">
    /// The password of the private part.
    /// </param>
    /// <returns>
    /// <see langword="false"/> when the password is wrong.
    /// </returns>
    bool UnlockWithPassword(string password);
}

/// <summary>
/// The backup status and private-copy settings displayed together.
/// </summary>
public sealed record BackupSettingsState(IReadOnlyList<BackupPartStatus> Parts, BackupKeyState KeyState, bool PrivateEnabled);

/// <summary>
/// Writes the two-part snapshot, keeps the last 7 good pairs and the M3U8 files, and records the status of each part.
/// </summary>
public sealed class BackupService : IBackupService
{
    /// <summary>
    /// A snapshot is overdue when the last good open part is older than this.
    /// </summary>
    public static readonly TimeSpan CatchUpAfter = TimeSpan.FromHours(36);

    private const string BeforeRestoreName = "library.before-restore.db";
    private const long SpaceReserve = 16L * 1024 * 1024;
    private const int SettleTries = 30;

    /// <summary>
    /// The pause between the looks whether the files have settled.
    /// </summary>
    internal TimeSpan SettlePause { get; set; } = TimeSpan.FromSeconds(2);


    private readonly LibraryDatabase _database;
    private readonly BackupKeys _keys;
    private readonly BackupPasswordService _passwords;
    private readonly BackupStatusStore _statuses;
    private readonly M3u8Exporter _playlists;
    private readonly SnapshotCatalog _catalog;
    private readonly IPublishFileSystem _files;
    private readonly IStorageAccess _storage;
    private readonly IAppDirectories _directories;
    private readonly ICrashPoint _crash;
    private readonly TimeProvider _time;
    private readonly ILogger<BackupService> _logger;
    private readonly Lock _lock = new();
    private Task<SnapshotResult>? _running;

    /// <summary>
    /// Creates the service.
    /// </summary>
    /// <param name="database">
    /// The library database.
    /// </param>
    /// <param name="keys">
    /// Keys of the private part.
    /// </param>
    /// <param name="passwords">
    /// Password rules.
    /// </param>
    /// <param name="statuses">
    /// Status of each part.
    /// </param>
    /// <param name="playlists">
    /// M3U8 exporter.
    /// </param>
    /// <param name="catalog">
    /// Reader of the backup folder.
    /// </param>
    /// <param name="files">
    /// File system.
    /// </param>
    /// <param name="storage">
    /// Access to the collection folder.
    /// </param>
    /// <param name="directories">
    /// App folders.
    /// </param>
    /// <param name="crash">
    /// Crash points of the tests.
    /// </param>
    /// <param name="time">
    /// The clock.
    /// </param>
    /// <param name="logger">
    /// Logger.
    /// </param>
    public BackupService(
        LibraryDatabase database,
        BackupKeys keys,
        BackupPasswordService passwords,
        BackupStatusStore statuses,
        M3u8Exporter playlists,
        SnapshotCatalog catalog,
        IPublishFileSystem files,
        IStorageAccess storage,
        IAppDirectories directories,
        ICrashPoint crash,
        TimeProvider time,
        ILogger<BackupService> logger)
    {
        _database = database;
        _keys = keys;
        _passwords = passwords;
        _statuses = statuses;
        _playlists = playlists;
        _catalog = catalog;
        _files = CollectionFileSystem.Of(files, storage);
        _storage = storage;
        _directories = directories;
        _crash = crash;
        _time = time;
        _logger = logger;
    }

    /// <inheritdoc />
    public bool IsRunning
    {
        get
        {
            lock (_lock)
            {
                return _running is { IsCompleted: false };
            }
        }
    }

    /// <inheritdoc />
    public event Action? StatusChanged;

    /// <inheritdoc />
    public BackupKeyState KeyState => _keys.State;

    /// <inheritdoc />
    public bool PrivateEnabled => _keys.PrivateEnabled;

    /// <inheritdoc />
    public async Task<SnapshotResult> RunNowAsync(IProgress<BackupProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        while (true)
        {
            Task<SnapshotResult> running;
            bool joined;
            lock (_lock)
            {
                joined = _running is { IsCompleted: false };
                if (!joined)
                {
                    _running = Task.Run(() => RunAsync(progress, cancellationToken), CancellationToken.None);
                    _ = _running.ContinueWith(_ => NotifyStatusChanged(), CancellationToken.None,
                        TaskContinuationOptions.None, TaskScheduler.Default);
                }

                running = _running!;
            }

            if (!joined)
            {
                NotifyStatusChanged();
                return await running.ConfigureAwait(false);
            }

            try
            {
                return await running.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (running.IsCanceled && !cancellationToken.IsCancellationRequested)
            {
                // The system stopped the job whose snapshot this call had joined: this caller still wants one.
            }
        }
    }

    /// <summary>
    /// Whether the nightly job has been missed: the last good open part is older than 36 hours or there has been none.
    /// </summary>
    /// <returns>
    /// <see langword="true"/> when a catch-up snapshot is due; always <see langword="false"/> without access to the files.
    /// </returns>
    public async Task<bool> NeedsCatchUpAsync()
    {
        if (!_storage.HasCollectionAccess || !_storage.IsMounted)
        {
            return false;
        }

        var last = await _statuses.LastOpenSuccessAsync().ConfigureAwait(false);
        return last is null || _time.GetUtcNow() - last > CatchUpAfter;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<BackupPartStatus>> GetStatusAsync() =>
        (await GetSettingsStateAsync().ConfigureAwait(false)).Parts;

    /// <inheritdoc />
    public async Task<BackupSettingsState> GetSettingsStateAsync()
    {
        var stored = await _statuses.GetAsync().ConfigureAwait(false);
        var keyState = _keys.State;
        var enabled = _keys.PrivateEnabled;
        if (stored.Count < 2)
        {
            return new(stored, keyState, enabled);
        }

        // The private part's line follows what the owner has set now; the history (last success, last attempt) stays.
        var current = stored[1];
        string? code;
        if (!enabled)
        {
            code = BackupCodes.Disabled;
        }
        else if (keyState == BackupKeyState.NeedPassword)
        {
            code = BackupCodes.NeedPassword;
        }
        else
        {
            code = current.ErrorCode is BackupCodes.Disabled or BackupCodes.NeedPassword ? null : current.ErrorCode;
        }

        return new([stored[0], current with { ErrorCode = code }], keyState, enabled);
    }

    /// <inheritdoc />
    public PasswordResult SetPassword(string password, string confirmation)
    {
        var result = _passwords.TrySet(password, confirmation);
        if (result == PasswordResult.Accepted) NotifyStatusChanged();
        return result;
    }

    /// <inheritdoc />
    public bool SetPrivateEnabled(bool enabled)
    {
        var changed = _keys.SetPrivateEnabled(enabled);
        if (changed) NotifyStatusChanged();
        return changed;
    }

    /// <inheritdoc />
    public bool UnlockWithPassword(string password)
    {
        try
        {
            _keys.UnlockWithPassword(password);
            NotifyStatusChanged();
            return true;
        }
        catch (WrongPasswordException)
        {
            return false;
        }
    }

    private void NotifyStatusChanged()
    {
        if (StatusChanged is not { } changed) return;
        foreach (Action listener in changed.GetInvocationList())
        {
            try { listener(); }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _logger.LogWarning(exception, "A backup status subscriber failed.");
            }
        }
    }

    private async Task<SnapshotResult> RunAsync(IProgress<BackupProgress>? progress, CancellationToken cancellationToken)
    {
        var createdAt = new DateTimeOffset(_time.GetUtcNow().UtcDateTime.Ticks / TimeSpan.TicksPerMillisecond * TimeSpan.TicksPerMillisecond, TimeSpan.Zero);
        var id = Guid.CreateVersion7(createdAt).ToString("D");
        var privateOn = _keys.PrivateEnabled;
        var library = _statuses.Library;
        progress?.Report(new BackupProgress(BackupStage.Preparing, 0));

        PartOutcome open;
        PartOutcome priv = privateOn ? new PartOutcome(false) : new PartOutcome(false, BackupCodes.Disabled);
        if (!_storage.HasCollectionAccess || !_storage.IsMounted)
        {
            open = new PartOutcome(false, BackupCodes.NoAccess);
            priv = privateOn ? new PartOutcome(false, BackupCodes.NoAccess) : priv;
        }
        else if (Restore.RestoreSwitcher.IsUnfinished(_directories))
        {
            // Which library is the owner's is not settled, and a good pair would let go of the one an earlier restore replaced.
            _logger.LogWarning("No snapshot is written: an interrupted restore is still not undone.");
            open = new PartOutcome(false, BackupCodes.IoError);
            priv = privateOn ? open : priv;
        }
        else
        {
            (open, priv) = await Task.Run(() => WriteParts(id, createdAt, privateOn, progress, cancellationToken), CancellationToken.None).ConfigureAwait(false);
        }

        var result = new SnapshotResult(id, open, priv);
        if (await RecordAsync(result, library).ConfigureAwait(false) && open.Written)
        {
            progress?.Report(new BackupProgress(BackupStage.Finishing, 0.9));
            await ExportPlaylistsAsync().ConfigureAwait(false);
        }

        progress?.Report(new BackupProgress(BackupStage.Finishing, 1));
        return result;
    }

    // A good pair lets go of the library an earlier restore replaced, but only a pair of the library that is in place now.
    private async Task<bool> RecordAsync(SnapshotResult result, long library)
    {
        try
        {
            var recorded = await _statuses.RecordAsync(result, library, () =>
            {
                if (result.IsGoodPair && !Restore.RestoreSwitcher.IsUnfinished(_directories))
                {
                    PartBuilder.DeleteDatabaseFiles(Path.Combine(_directories.DatabaseDirectory, BeforeRestoreName));
                }
            }).ConfigureAwait(false);
            if (!recorded)
            {
                _logger.LogInformation($"Snapshot {result.SnapshotId} is one of the library before a restore and is not recorded.");
            }

            return recorded;
        }
        catch (Microsoft.Data.Sqlite.SqliteException exception) when (Restore.RestoreSwitcher.IsUnfinished(_directories))
        {
            _logger.LogWarning(exception, "The outcome of the snapshot is not recorded: the library is still under its other name.");
            return false;
        }
    }

    private async Task ExportPlaylistsAsync()
    {
        try
        {
            await _playlists.ExportAsync(_storage.CollectionRoot).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "The playlist files could not be written.");
        }
    }

    private (PartOutcome Open, PartOutcome Private) WriteParts(string id, DateTimeOffset createdAt, bool privateOn, IProgress<BackupProgress>? progress, CancellationToken cancellationToken)
    {
        var backupDirectory = SnapshotCatalog.BackupDirectory(_storage.CollectionRoot);
        var work = _directories.WorkDirectory;
        var snapshotDb = Path.Combine(work, "backup-snapshot.db");
        var openDb = Path.Combine(work, "backup-open.db");
        var privateDb = Path.Combine(work, "backup-private.db");
        string? openTemp = null;
        string? privateTemp = null;
        byte[]? key = null;
        var disabled = new PartOutcome(false, BackupCodes.Disabled);
        PartOutcome privateOutcome = privateOn ? new PartOutcome(false) : disabled;
        try
        {
            _files.CreateDirectory(backupDirectory);
            _files.CreateDirectory(work);
            DeleteStaleTemporaryFiles(backupDirectory);

            // The key and the password wrap are taken together: the part is sealed with one and carries the other.
            PasswordWrapBlock? wrap = null;
            if (privateOn)
            {
                if (_keys.TryGetKeys(out var unavailable) is { } keys)
                {
                    key = keys.Key;
                    wrap = keys.Block;
                }
                else
                {
                    privateOutcome = new PartOutcome(false, unavailable ? BackupCodes.IoError : BackupCodes.NeedPassword);
                }
            }

            // The databases are built in the app's own folder: check that volume before the first byte is written.
            var liveSize = new FileInfo(_database.Path).Length;
            if (_files.GetFreeSpace(work) < liveSize * 2 + SpaceReserve)
            {
                var noSpace = new PartOutcome(false, BackupCodes.NoSpace);
                return (noSpace, privateOn ? noSpace : disabled);
            }

            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(new BackupProgress(BackupStage.OpenPart, 0.1));
            for (var tries = 1; !PartBuilder.TakeSettledSnapshot(_database.Path, snapshotDb); tries++)
            {
                // Files are changing places: the library of this moment is true only together with the journal of this phone, which no backup has.
                _crash.Reach(CrashSteps.BackupUnsettled);
                if (tries == SettleTries)
                {
                    throw new IOException("Files are still changing places; the backup is made later.");
                }

                if (cancellationToken.WaitHandle.WaitOne(SettlePause))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }
            }

            _crash.Reach(CrashSteps.BackupSnapshotTaken);
            var counts = PartBuilder.BuildFromSnapshot(snapshotDb, TableClass.Open, openDb);
            var openSize = new FileInfo(openDb).Length;
            long privateSize = 0;
            PartCounts? privateCounts = null;
            var writePrivate = privateOn && privateOutcome.ErrorCode is null && key is not null;
            if (writePrivate)
            {
                progress?.Report(new BackupProgress(BackupStage.PrivatePart, 0.3));
                privateCounts = PartBuilder.BuildFromSnapshot(snapshotDb, TableClass.Private, privateDb);
                privateSize = new FileInfo(privateDb).Length;
            }

            PartBuilder.DeleteDatabaseFiles(snapshotDb);
            if (_files.GetFreeSpace(backupDirectory) < openSize + privateSize + SpaceReserve)
            {
                var noSpace = new PartOutcome(false, BackupCodes.NoSpace);
                return (noSpace, privateOn ? noSpace : disabled);
            }

            var (openFinal, privateFinal) = FreshNames(backupDirectory, createdAt);
            openTemp = TemporaryName(openFinal);
            privateTemp = TemporaryName(privateFinal);

            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(new BackupProgress(BackupStage.Writing, 0.5));
            string? privateSha256 = null;
            if (writePrivate)
            {
                PartBuilder.WritePrivatePart(privateDb, privateTemp, id, createdAt, privateCounts!, key!, wrap!, _keys.Cipher, _files);
                if (PartFile.Check(privateTemp, out _, _files) != PartStatus.Ok || !PartBuilder.VerifyPrivatePart(privateTemp, key!, _keys.Cipher, _files))
                {
                    throw new IOException("The private part did not pass the check after writing.");
                }

                privateSha256 = _files.ComputeSha256(privateTemp);
            }

            PartBuilder.WriteOpenPart(openDb, openTemp, id, createdAt, counts, privateOn, work, _files, privateSha256);
            _crash.Reach(CrashSteps.BackupTemporary);
            progress?.Report(new BackupProgress(BackupStage.Writing, 0.8));
            if (PartFile.Check(openTemp, out _, _files) != PartStatus.Ok)
            {
                throw new IOException("The open part did not pass the check after writing.");
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (writePrivate)
            {
                // Final names are fresh and never replaced: an earlier pair is untouched whatever happens here.
                _files.Move(privateTemp, privateFinal);
                privateOutcome = new PartOutcome(true, null, privateFinal);
                _crash.Reach(CrashSteps.BackupPrivateRenamed);
            }

            _files.Move(openTemp, openFinal);
            _crash.Reach(CrashSteps.BackupOpenRenamed);
            Retain(backupDirectory);
            return (new PartOutcome(true, null, openFinal), privateOutcome);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            _logger.LogWarning(exception, "The snapshot could not be written.");
            var failed = new PartOutcome(false, IsDiskFull(exception) ? BackupCodes.NoSpace : BackupCodes.IoError);

            // A part that already has its final name stays reported as written: the disk has it.
            return (failed, privateOutcome.Written ? privateOutcome : privateOn ? failed : disabled);
        }
        finally
        {
            if (key is not null)
            {
                System.Security.Cryptography.CryptographicOperations.ZeroMemory(key);
            }

            foreach (var path in new[] { openTemp, privateTemp }.OfType<string>())
            {
                try
                {
                    _files.Delete(path);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning(exception, "{Path} could not be deleted.", path);
                }
            }

            PartBuilder.DeleteDatabaseFiles(snapshotDb);
            PartBuilder.DeleteDatabaseFiles(openDb);
            PartBuilder.DeleteDatabaseFiles(privateDb);
        }
    }

    /// <summary>
    /// The first pair of names nothing uses yet: the date, then the date with the time, then the time with a counter.
    /// </summary>
    private (string Open, string Private) FreshNames(string backupDirectory, DateTimeOffset createdAt)
    {
        for (var attempt = 0; attempt < 10_000; attempt++)
        {
            var withTime = attempt > 0;
            var sequence = Math.Max(1, attempt);
            var open = Path.Combine(backupDirectory, PartFile.FileName(SnapshotPart.Open, createdAt, withTime, sequence));
            var priv = Path.Combine(backupDirectory, PartFile.FileName(SnapshotPart.Private, createdAt, withTime, sequence));
            if (!Occupied(open) && !Occupied(priv))
            {
                return (open, priv);
            }
        }

        throw new IOException("No free snapshot name was found.");
    }

    private bool Occupied(string final)
    {
        return _files.FileExists(final) || _files.FileExists(TemporaryName(final));
    }

    private static bool IsDiskFull(Exception exception)
    {
        return exception is Microsoft.Data.Sqlite.SqliteException { SqliteErrorCode: 13 }
            || (exception is IOException io
                && ((io.HResult & 0xFFFF) is 112 or 28
                    || io.Message.Contains("No space left", StringComparison.OrdinalIgnoreCase)
                    || io.Message.Contains("not enough space", StringComparison.OrdinalIgnoreCase)
                    || io.Message.Contains("disk is full", StringComparison.OrdinalIgnoreCase)));
    }

    private void Retain(string backupDirectory)
    {
        try
        {
            foreach (var path in BackupRetention.FilesToDelete(_catalog.Scan(backupDirectory)))
            {
                _files.Delete(path);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(exception, "Old snapshots could not be removed.");
        }
    }

    private void DeleteStaleTemporaryFiles(string backupDirectory)
    {
        foreach (var path in _files.EnumerateFiles(backupDirectory))
        {
            var name = Path.GetFileName(path);
            if (name.StartsWith('.') && name.EndsWith(".tmp", StringComparison.Ordinal) && PartFile.PartOfName(name[1..^4]) is not null)
            {
                _files.Delete(path);
            }
        }
    }

    private static string TemporaryName(string final)
    {
        return Path.Combine(Path.GetDirectoryName(final)!, "." + Path.GetFileName(final) + ".tmp");
    }
}
