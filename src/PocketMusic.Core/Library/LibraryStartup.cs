using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Scanning;
using PocketMusic.Core.Library.State;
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
    /// The collection folders could not be created: «Не удалось создать папку…» with «Повторить».
    /// </summary>
    FolderError,

    /// <summary>
    /// The collection is available.
    /// </summary>
    Ready,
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
/// The library's start sequence: migrations → reconciliation of publications → first-run steps → scan → trash purge, and
/// the same tail again whenever access comes back.
/// </summary>
public sealed class LibraryStartup : ICollectionStatus, IDisposable
{
    private readonly LibraryDbWriter _writer;
    private readonly IMigrationRunner _migrations;
    private readonly IStartupReconciliation _reconciliation;
    private readonly IStorageAccess _storage;
    private readonly AppStateStore _appState;
    private readonly CollectionFolders _folders;
    private readonly ILibraryScanner _scanner;
    private readonly ITrashPurger _purger;
    private readonly ILogger<LibraryStartup> _logger;
    private readonly SemaphoreSlim _continueLock = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private Task? _periodicPurge;
    private bool _started;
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
        ILogger<LibraryStartup> logger)
    {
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
        await _writer.MigrateAsync(_migrations, cancellationToken).ConfigureAwait(false);
        await _reconciliation.ReconcileAsync(cancellationToken).ConfigureAwait(false);
        _storage.Changed += OnStorageChanged;
        await ContinueAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task RetryAsync()
    {
        return ContinueAsync(_lifetime.Token);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _storage.Changed -= OnStorageChanged;
        _lifetime.Cancel();
        _lifetime.Dispose();
    }

    private void OnStorageChanged(object? sender, EventArgs e)
    {
        // Raised on every return to the app; with the collection already available there is nothing to continue.
        if (_status == CollectionStatus.Ready && _storage.HasAllFilesAccess && _storage.IsMounted)
        {
            return;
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
            if (!_storage.HasAllFilesAccess || !_storage.IsMounted)
            {
                SetStatus(CollectionStatus.WaitingForAccess);
                return;
            }

            // Nothing is written to the database before both folders exist.
            if (!_folders.TryEnsure())
            {
                SetStatus(CollectionStatus.FolderError);
                return;
            }

            // The access step is the only first-run step of this change: access granted and folders in place pass it.
            if (!await _appState.IsSetAsync(AppStateStore.AccessStepDone).ConfigureAwait(false))
            {
                await _appState.SetAsync(AppStateStore.AccessStepDone, "1").ConfigureAwait(false);
            }

            SetStatus(CollectionStatus.Ready);
            await _scanner.ScanAsync(ScanScope.Full, cancellationToken).ConfigureAwait(false);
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
