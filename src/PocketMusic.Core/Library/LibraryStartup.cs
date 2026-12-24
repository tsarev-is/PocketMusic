using Microsoft.Extensions.Logging;
using PocketMusic.Core.DataSafety.Migrations;
using PocketMusic.Core.DataSafety.Restore;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Scanning;
using PocketMusic.Core.Library.State;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Library;

/// <summary>
/// Whether the collection can be shown.
/// </summary>
public enum CollectionStatus
{
    /// <summary>
    /// The database is being prepared.
    /// </summary>
    Starting,

    /// <summary>
    /// No "All files access" or the storage is not mounted: «Дайте доступ» is shown, the database is untouched.
    /// </summary>
    WaitingForAccess,

    /// <summary>
    /// The collection folders could not be created: «Не удалось создать папку...» with «Повторить».
    /// </summary>
    FolderError,

    /// <summary>
    /// The collection is available.
    /// </summary>
    Ready,

    /// <summary>
    /// The database could not be updated and was put back: «Не удалось обновить базу» with «Повторить».
    /// </summary>
    MigrationFailed,

    /// <summary>
    /// There is not enough free space to update the database safely: how much to free, «Повторить».
    /// </summary>
    MigrationNoSpace,

    /// <summary>
    /// The database was made by a newer version of the app and is left as it is.
    /// </summary>
    NewerSchema,

    /// <summary>
    /// First start with a snapshot on the phone: «Восстановить?». Nothing is scanned until the owner decides.
    /// </summary>
    RestoreOffered,
}

/// <summary>
/// State of the collection for the interface.
/// </summary>
public interface ICollectionStatus
{
    /// <summary>
    /// The current status.
    /// </summary>
    CollectionStatus Status { get; }

    /// <summary>
    /// Raised (on any thread) when <see cref="Status"/> changes.
    /// </summary>
    event EventHandler? StatusChanged;

    /// <summary>
    /// «Повторить» after <see cref="CollectionStatus.FolderError"/>, or a new attempt after access was granted.
    /// </summary>
    /// <returns>
    /// A task that completes when the attempt is over.
    /// </returns>
    Task RetryAsync();
}

/// <summary>
/// Why the database could not be opened, for the screen that explains it.
/// </summary>
public interface IDatabaseProblemSource
{
    /// <summary>
    /// The result of the last migration when it did not end in <see cref="MigrationStatus.Ready"/>; otherwise <see langword="null"/>.
    /// </summary>
    MigrationResult? Problem { get; }
}

/// <summary>
/// The first-start offer to restore the newest snapshot.
/// </summary>
public interface IRestoreOffers
{
    /// <summary>
    /// The snapshot on offer while the status is <see cref="CollectionStatus.RestoreOffered"/>.
    /// </summary>
    RestoreOffer? Offer { get; }

    /// <summary>
    /// «Начать заново»: the offer is not made again and the start goes on with an empty library.
    /// </summary>
    /// <returns>
    /// A task that completes when the start has gone on.
    /// </returns>
    Task DeclineAsync();

    /// <summary>
    /// The restore has put the snapshot's library in place: the start goes on with it.
    /// </summary>
    /// <returns>
    /// A task that completes when the start has gone on.
    /// </returns>
    Task RestoredAsync();
}

/// <summary>
/// The library's start sequence: migrations -> reconciliation of publications -> first-run steps -> scan -> trash purge, and
/// the same tail again whenever access comes back.
/// </summary>
public sealed class LibraryStartup : ICollectionStatus, IDatabaseProblemSource, IRestoreOffers, IDisposable
{
    private readonly LibraryDbWriter _writer;
    private readonly IMigrationRunner _migrations;
    private readonly TelegramLeftovers? _leftovers;
    private readonly IStartupReconciliation _reconciliation;
    private readonly IStorageAccess _storage;
    private readonly AppStateStore _appState;
    private readonly CollectionFolders _folders;
    private readonly ILibraryScanner _scanner;
    private readonly ITrashPurger _purger;
    private readonly ILogger<LibraryStartup> _logger;
    private readonly OutboundJournal? _outboundJournal;
    private readonly PocketMusic.Core.Sources.Imports.HistoryImportService? _historyImports;
    private readonly SafeMigrator? _safeMigrator;
    private readonly CollectionPathRepair? _pathRepair;
    private readonly FormerFolderFiles? _formerFolder;
    private readonly RestoreSwitcher? _restoreSwitcher;
    private readonly IBackupProbe? _backupProbe;
    private readonly SemaphoreSlim _continueLock = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private Task? _periodicPurge;
    private bool _started;
    private int _reconcileAgain;
    private volatile string? _passRoot;
    private volatile CancellationTokenSource? _scan;
    private bool _subscribed;
    private bool _disposed;
    private bool _restoreDecided;
    private MigrationResult? _problem;
    private RestoreOffer? _offer;
    private CollectionStatus _status = CollectionStatus.Starting;

    public LibraryStartup(
        LibraryDbWriter writer,
        IMigrationRunner migrations,
        IStartupReconciliation reconciliation,
        IStorageAccess storage,
        AppStateStore appState,
        CollectionFolders folders,
        ILibraryScanner scanner,
        ITrashPurger purger,
        ILogger<LibraryStartup> logger,
        SafeMigrator? safeMigrator = null,
        RestoreSwitcher? restoreSwitcher = null,
        IBackupProbe? backupProbe = null,
        OutboundJournal? outboundJournal = null,
        PocketMusic.Core.Sources.Imports.HistoryImportService? historyImports = null, CollectionPathRepair? pathRepair = null,
        TelegramLeftovers? leftovers = null, FormerFolderFiles? formerFolder = null)
    {
        _historyImports = historyImports;
        _pathRepair = pathRepair;
        _formerFolder = formerFolder;
        _leftovers = leftovers;
        _outboundJournal = outboundJournal;
        _safeMigrator = safeMigrator;
        _restoreSwitcher = restoreSwitcher;
        _backupProbe = backupProbe;
        _writer = writer;
        _migrations = migrations;
        _reconciliation = reconciliation;
        _storage = storage;
        _appState = appState;
        _folders = folders;
        _scanner = scanner;
        _purger = purger;
        _logger = logger;
    }

    /// <inheritdoc />
    public event EventHandler? StatusChanged;

    /// <inheritdoc />
    public CollectionStatus Status => _status;

    /// <inheritdoc />
    public MigrationResult? Problem => _problem;

    /// <inheritdoc />
    public RestoreOffer? Offer => _offer;

    /// <summary>
    /// Runs the start sequence once per process.
    /// </summary>
    /// <param name="cancellationToken">
    /// Stops the sequence.
    /// </param>
    /// <returns>
    /// A task that completes when the first pass is over (the scan included).
    /// </returns>
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_started)
        {
            return;
        }

        _started = true;

        // Database recovery and migration do file and SQLite work before their first await: never on the caller's thread,
        // which on Android may be the main looper.
        await Task.Run(() => PrepareAndContinueAsync(cancellationToken), CancellationToken.None).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task RetryAsync()
    {
        return _status is CollectionStatus.MigrationFailed or CollectionStatus.MigrationNoSpace
            ? Task.Run(() => PrepareAndContinueAsync(_lifetime.Token), CancellationToken.None)
            : ContinueAsync(_lifetime.Token);
    }

    /// <inheritdoc />
    public async Task DeclineAsync()
    {
        _restoreDecided = true;
        _offer = null;
        await _appState.SetAsync(AppStateStore.RestoreStepDone, "1").ConfigureAwait(false);
        await ContinueAsync(_lifetime.Token).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task RestoredAsync()
    {
        _restoreDecided = true;
        _offer = null;

        // The restored database carries the unfinished publications of this phone: they are brought to an end again.
        Volatile.Write(ref _reconcileAgain, 1);
        return ContinueAsync(_lifetime.Token);
    }

    private async Task PrepareAndContinueAsync(CancellationToken cancellationToken)
    {
        if (_storage.AwaitingUpgradeGrant)
        {
            var granted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void Check(object? sender, EventArgs args)
            {
                if (_storage.HasCollectionAccess) granted.TrySetResult();
            }
            _storage.Changed += Check;
            try
            {
                SetStatus(CollectionStatus.WaitingForAccess);
                Check(null, EventArgs.Empty);
                await granted.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            finally { _storage.Changed -= Check; }
        }
        if (_restoreSwitcher?.RecoverAtStartup() == RecoveryOutcome.RollbackUnfinished && RestoreSwitcher.HasLibrary(_writer.Database.Path) != true)
        {
            // The library still lies under its other name: opening the database now would make an empty one in its place.
            _problem = new MigrationResult(MigrationStatus.Failed, 0, _migrations.LatestVersion, Error: "The library of an interrupted restore could not be put back.");
            SetStatus(CollectionStatus.MigrationFailed);
            return;
        }

        if (_safeMigrator is not null)
        {
            var result = await _safeMigrator.MigrateAsync(cancellationToken).ConfigureAwait(false);
            if (result.Status != MigrationStatus.Ready)
            {
                _problem = result;
                SetStatus(result.Status switch
                {
                    MigrationStatus.NewerSchema => CollectionStatus.NewerSchema,
                    MigrationStatus.NoSpace => CollectionStatus.MigrationNoSpace,
                    _ => CollectionStatus.MigrationFailed,
                });
                return;
            }

            _problem = null;
        }

        await _writer.MigrateAsync(_migrations, cancellationToken, _leftovers is null ? null : _leftovers.Run).ConfigureAwait(false);
        if (_historyImports is not null)
        {
            try
            {
                await _historyImports.RecoverInterruptedAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _logger.LogWarning("Could not recover an interrupted history import ({ErrorType}).", exception.GetType().Name);
            }
        }

        if (_outboundJournal is not null)
        {
            try
            {
                await _outboundJournal.PurgeAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                _logger.LogWarning("Could not purge the outbound journal ({ErrorType}).", exception.GetType().Name);
            }
        }

        if (!_subscribed)
        {
            _subscribed = true;
            _storage.Changed += OnStorageChanged;
        }

        await ContinueAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        // The container disposes an instance once for every registration that returns it.
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _storage.Changed -= OnStorageChanged;
        _lifetime.Cancel();
        _lifetime.Dispose();
    }

    private void OnStorageChanged(object? sender, EventArgs e)
    {
        // A ready process still needs to replay the journal when a collection grant or mount comes back, and to scan another folder.
        var readable = _storage.HasCollectionAccess && _storage.IsMounted;
        if (!readable) Volatile.Write(ref _reconcileAgain, 1);
        if (_status == CollectionStatus.Ready && _reconciliation.IsComplete && readable && Volatile.Read(ref _reconcileAgain) == 0
            && _passRoot == _storage.LibraryRoot)
        {
            return;
        }

        if (_status is CollectionStatus.MigrationFailed or CollectionStatus.MigrationNoSpace or CollectionStatus.NewerSchema or CollectionStatus.RestoreOffered)
        {
            return;
        }

        // The scan of the folder that is no longer used does not hold up the one of the new folder.
        if (readable && _scan is { } scan && _passRoot != _storage.LibraryRoot)
        {
            try
            {
                scan.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // It has just ended.
            }
        }

        _ = ContinueSafelyAsync();
    }

    private async Task ContinueSafelyAsync()
    {
        try
        {
            await ContinueAsync(_lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Library start failed.");
        }
    }

    private async Task ContinueAsync(CancellationToken cancellationToken)
    {
        await _continueLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_storage.HasCollectionAccess || !_storage.IsMounted)
            {
                Volatile.Write(ref _reconcileAgain, 1);
                SetStatus(CollectionStatus.WaitingForAccess);
                return;
            }

            _passRoot = _storage.LibraryRoot;

            // Nothing is written to the database before both folders exist.
            if (!_folders.TryEnsure())
            {
                SetStatus(CollectionStatus.FolderError);
                return;
            }

            if (await ShouldOfferRestoreAsync().ConfigureAwait(false))
            {
                SetStatus(CollectionStatus.RestoreOffered);
                return;
            }

            // The access step is the only first-run step of this change: access granted and folders in place pass it.
            if (!await _appState.IsSetAsync(AppStateStore.AccessStepDone).ConfigureAwait(false))
            {
                await _appState.SetAsync(AppStateStore.AccessStepDone, "1").ConfigureAwait(false);
            }

            if (_pathRepair is not null)
            {
                try { await _pathRepair.RunAsync(cancellationToken).ConfigureAwait(false); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning(exception, "Could not repair collection paths.");
                }
            }

            // The collection is readable now; only the scan and new publications wait for the journal to be brought in line with
            // the disk. It starts here, with access in hand, so a grant that comes after the first start is not missed.
            SetStatus(CollectionStatus.Ready);
            if (Interlocked.Exchange(ref _reconcileAgain, 0) != 0 || !_reconciliation.IsComplete)
            {
                await _reconciliation.ReconcileAsync(cancellationToken).ConfigureAwait(false);
            }

            if (_formerFolder is not null)
            {
                await _formerFolder.RunAsync(cancellationToken).ConfigureAwait(false);
            }

            using var scan = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            try
            {
                _scan = scan;
                await _scanner.ScanAsync(ScanScope.Full, scan.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (scan.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                // Another folder was chosen: its own pass waits for this one to end.
                return;
            }
            finally
            {
                _scan = null;
            }

            await _purger.PurgeExpiredAsync(cancellationToken).ConfigureAwait(false);
            if (_periodicPurge is null && _purger is TrashPurger purger)
            {
                _periodicPurge = purger.RunPeriodicAsync(_lifetime.Token);
            }
        }
        finally
        {
            _continueLock.Release();
        }
    }

    private async Task<bool> ShouldOfferRestoreAsync()
    {
        if (_backupProbe is null || _restoreDecided || await _appState.IsSetAsync(AppStateStore.RestoreStepDone).ConfigureAwait(false))
        {
            return false;
        }

        var empty = await _writer.Database.ReadAsync(connection => connection.Scalar<long>("SELECT COUNT(*) FROM track") == 0).ConfigureAwait(false);
        if (!empty)
        {
            return false;
        }

        var offer = await Task.Run(_backupProbe.Latest).ConfigureAwait(false);
        if (offer is null)
        {
            return false;
        }

        _offer = offer;
        return true;
    }

    private void SetStatus(CollectionStatus status)
    {
        if (_status == status)
        {
            return;
        }

        _status = status;
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }
}
