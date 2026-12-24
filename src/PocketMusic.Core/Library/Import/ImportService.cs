using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Globalization;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Library.Import;

/// <summary>
/// The publication protocol as the import uses it.
/// </summary>
public interface IImportPublishing
{
    /// <summary>
    /// Publishes a file; completes when the publication has ended.
    /// </summary>
    /// <param name="request">
    /// The file.
    /// </param>
    /// <param name="cancellationToken">
    /// Stops the wait.
    /// </param>
    /// <returns>
    /// How it ended.
    /// </returns>
    Task<PublishResult> PublishAsync(PublishRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// Publishes a failed job again.
    /// </summary>
    /// <param name="jobId">
    /// The failed job.
    /// </param>
    /// <param name="cancellationToken">
    /// Stops the wait.
    /// </param>
    /// <returns>
    /// How it ended.
    /// </returns>
    Task<PublishResult> RetryAsync(long jobId, CancellationToken cancellationToken);
}

/// <summary>
/// <see cref="IImportPublishing"/> over the publication queue of data safety.
/// </summary>
public sealed class QueueImportPublishing : IImportPublishing
{
    private readonly PublishQueue _queue;

    /// <summary>
    /// Creates the adapter.
    /// </summary>
    /// <param name="queue">
    /// The queue.
    /// </param>
    public QueueImportPublishing(PublishQueue queue)
    {
        _queue = queue;
    }

    /// <inheritdoc />
    public Task<PublishResult> PublishAsync(PublishRequest request, CancellationToken cancellationToken)
    {
        return _queue.PublishAsync(request, cancellationToken);
    }

    /// <inheritdoc />
    public Task<PublishResult> RetryAsync(long jobId, CancellationToken cancellationToken)
    {
        return _queue.RetryAsync(jobId, cancellationToken);
    }
}

/// <summary>
/// How a batch ended.
/// </summary>
/// <param name="BatchId">
/// The batch.
/// </param>
/// <param name="Origin">
/// Where the files came from.
/// </param>
/// <param name="Added">
/// New tracks.
/// </param>
/// <param name="AlreadyInLibrary">
/// Files whose bytes were in the collection already.
/// </param>
/// <param name="Failed">
/// Files that failed.
/// </param>
/// <param name="Skipped">
/// Files left out on purpose (not audio, a format the library does not take).
/// </param>
/// <param name="TrackIds">
/// The new tracks.
/// </param>
/// <param name="ReleaseIds">
/// The editions of the new tracks, without repeats.
/// </param>
/// <param name="OriginalsKept">
/// A move left one or more original files in place.
/// </param>
public sealed record ImportSummary(
    long BatchId,
    ImportOrigin Origin,
    int Added,
    int AlreadyInLibrary,
    int Failed,
    int Skipped,
    IReadOnlyList<long> TrackIds,
    IReadOnlyList<long> ReleaseIds,
    bool OriginalsKept = false)
{
    /// <summary>
    /// The files that are better copies of tracks of the library and wait for the owner («Найдены копии лучше для 10 треков»).
    /// </summary>
    public int Held { get; init; }
}

/// <summary>
/// The import queue: takes files from «Поделиться», «Добавить файлы» and the folders of the first-run step, recognises them, unpacks
/// archives, and hands every audio file to the publication protocol one after another. Without «Доступ ко всем файлам» the files wait
/// in staging; when the access comes back the queue goes on from the first file that was not published.
/// </summary>
public sealed class ImportService : IDisposable
{
    private const int SourceChangedAttempts = 3;

    private static readonly string[] AudioExtensions = [".mp3", ".m4a", ".aac", ".flac", ".ogg", ".oga", ".opus", ".webm", ".mp4"];

    private readonly ImportStore _store;
    private readonly IImportCandidates? _candidates;
    private readonly ImportIntake _intake;
    private readonly ImportTypeDetector _detector;
    private readonly ZipExtractor _zip;
    private readonly IImportPublishing _publishing;
    private readonly AlbumCoverPublisher _covers;
    private readonly IStorageAccess _storage;
    private readonly IStartupReconciliation _reconciliation;
    private readonly DeferredShares? _deferredShares;
    private readonly IPhoneMusic? _phone;
    private readonly IPublishFileSystem _files;
    private readonly IAppDirectories _directories;
    private readonly ILogger<ImportService> _logger;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Lock _gate = new();
    private readonly Dictionary<long, int> _attempts = [];

    // Tag facts of the audio of each batch that is not published yet, read once per pass of the queue (only the queue loop uses it).
    private readonly Dictionary<long, BatchPeers> _peers = [];

    // Items of unknown kind whose first bytes were looked at in this pass of the queue.
    private readonly HashSet<long> _archiveChecked = [];

    // Items whose step failed unexpectedly in this pass of the queue; the next pass tries them again.
    private readonly HashSet<long> _stuck = [];

    // The files of the library this run has read whole, with what they were then.
    private readonly ConcurrentDictionary<string, (FileStamp? Stamp, string Sha256)> _verified = new(StringComparer.Ordinal);

    // Batches with an archive that could not be told from a file: the rest of the batch may be one compilation with its tracks, so it
    // waits for the next pass as well.
    private readonly HashSet<long> _waitingBatches = [];
    private Task? _loop;
    private bool _running;
    private bool _kicked;
    private bool _needsResolve;
    private bool _disposed;
    private TaskCompletionSource? _paused;
    private int _receives;
    private TaskCompletionSource? _receivesIdle;

    /// <summary>
    /// Creates the service and starts listening to the storage access.
    /// </summary>
    /// <param name="store">
    /// The import tables.
    /// </param>
    /// <param name="intake">
    /// Copies streams into staging.
    /// </param>
    /// <param name="detector">
    /// Recognises files.
    /// </param>
    /// <param name="zip">
    /// Unpacks archives.
    /// </param>
    /// <param name="publishing">
    /// The publication protocol.
    /// </param>
    /// <param name="covers">
    /// Puts the cover of an archive next to its tracks.
    /// </param>
    /// <param name="storage">
    /// «Доступ ко всем файлам».
    /// </param>
    /// <param name="reconciliation">
    /// The reconciliation of the journal, which must be done before a file is published.
    /// </param>
    /// <param name="files">
    /// File operations.
    /// </param>
    /// <param name="directories">
    /// The app's private folders.
    /// </param>
    /// <param name="logger">
    /// Log.
    /// </param>
    public ImportService(
        ImportStore store,
        ImportIntake intake,
        ImportTypeDetector detector,
        ZipExtractor zip,
        IImportPublishing publishing,
        AlbumCoverPublisher covers,
        IStorageAccess storage,
        IStartupReconciliation reconciliation,
        IPublishFileSystem files,
        IAppDirectories directories,
        ILogger<ImportService> logger, IPhoneMusic? phone = null, DeferredShares? deferredShares = null, IImportCandidates? candidates = null)
    {
        _candidates = candidates;
        _phone = phone;
        _deferredShares = deferredShares;
        _store = store;
        _intake = intake;
        _detector = detector;
        _zip = zip;
        _publishing = publishing;
        _covers = covers;
        _storage = storage;
        _reconciliation = reconciliation;
        _files = CollectionFileSystem.Of(files, storage);
        _directories = directories;
        _logger = logger;
        _storage.Changed += OnStorageChanged;
    }

    /// <summary>
    /// Raised (on any thread) once when a batch has ended; the summary snackbar follows from it.
    /// </summary>
    public event EventHandler<ImportSummary>? BatchFinished;

    internal async Task ReceiveInboxAsync(IReadOnlyList<(string Path, FileStamp Stamp)> entries)
    {
        await EnterReceiveAsync().ConfigureAwait(false);
        try
        {
            var sources = new List<ImportSource>();
            var known = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (path, stamp) in entries)
            {
                if (await _store.AlreadyReceivedInboxAsync(path, stamp).ConfigureAwait(false))
                {
                    known.Add(path);
                    continue;
                }
                var type = _detector.Detect(path);
                if (!type.IsUsable) continue;
                sources.Add(new ImportSource(path, Path.GetFileName(path), stamp.Size) { InboxModified = stamp.MtimeMs });
            }
            if (sources.Count > 0)
            {
                await _intake.ReceiveAsync(ImportOrigin.Picker, sources).ConfigureAwait(false);
                Kick();
            }

            if (known.Count > 0) await CleanKeptOriginalsAsync(known).ConfigureAwait(false);
        }
        finally { LeaveReceive(); }
    }

    /// <summary>
    /// Takes files from the system «Поделиться» or the picker: copies them into staging at once, then queues them.
    /// </summary>
    /// <param name="origin">
    /// <see cref="ImportOrigin.Share"/> or <see cref="ImportOrigin.Picker"/>.
    /// </param>
    /// <param name="sources">
    /// The files.
    /// </param>
    /// <param name="cancellationToken">
    /// Stops the copying.
    /// </param>
    /// <param name="settled">
    /// Told the address of a file as soon as the app has its copy, or has recorded that it could not be read.
    /// </param>
    /// <returns>
    /// The batch ID; 0 when there was nothing to take.
    /// </returns>
    public async Task<long> ReceiveAsync(ImportOrigin origin, IReadOnlyList<ImportSource> sources, CancellationToken cancellationToken = default, Action<string>? settled = null)
    {
        await EnterReceiveAsync().ConfigureAwait(false);
        try
        {
            if (origin == ImportOrigin.Share && _storage.AwaitingUpgradeGrant && _deferredShares is not null)
            {
                await _deferredShares.SaveAsync(sources, cancellationToken, settled).ConfigureAwait(false);
                if (!_storage.AwaitingUpgradeGrant) Kick();
                return 0;
            }
            var result = await _intake.ReceiveAsync(origin, sources, cancellationToken, settled).ConfigureAwait(false);
            if (result.BatchId != 0)
            {
                Kick();
            }

            return result.BatchId;
        }
        finally
        {
            LeaveReceive();
        }
    }

    /// <summary>
    /// Stops the queue and waits until nothing is being received or published: the database is about to be replaced by a restore.
    /// A file offered meanwhile waits until <see cref="ContinueAsync"/>.
    /// </summary>
    /// <returns>
    /// A task that completes when the import is quiet.
    /// </returns>
    public async Task PauseAsync()
    {
        Task idle;
        lock (_gate)
        {
            _paused ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (_receives > 0)
            {
                _receivesIdle ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                idle = _receivesIdle.Task;
            }
            else
            {
                idle = Task.CompletedTask;
            }
        }

        await idle.ConfigureAwait(false);
        await WaitIdleAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Lets the import go on after a restore. When the database was replaced, the new tables are recovered like after a start: the
    /// batches the old database held are carried over, and what they left is settled against the journal.
    /// </summary>
    /// <param name="replaced">
    /// Whether the restored database is now the live one.
    /// </param>
    /// <returns>
    /// A task that completes when the tables are in order.
    /// </returns>
    public async Task ContinueAsync(bool replaced)
    {
        TaskCompletionSource? paused;
        lock (_gate)
        {
            paused = _paused;
            _paused = null;
        }

        paused?.TrySetResult();
        if (replaced)
        {
            await ResumeAsync().ConfigureAwait(false);
        }
        else
        {
            Kick();
        }
    }

    private async Task EnterReceiveAsync()
    {
        while (true)
        {
            Task? wait;
            lock (_gate)
            {
                wait = _paused?.Task;
                if (wait is null)
                {
                    _receives++;
                    return;
                }
            }

            await wait.ConfigureAwait(false);
        }
    }

    private void LeaveReceive()
    {
        lock (_gate)
        {
            if (--_receives == 0 && _receivesIdle is not null)
            {
                _receivesIdle.TrySetResult();
                _receivesIdle = null;
            }
        }
    }

    /// <summary>
    /// Confirms the folders of the first-run step: all their files go into the tables in one transaction per action and are queued;
    /// the publication takes the original files themselves, and a move deletes an original only after its copy is published.
    /// </summary>
    /// <param name="choices">
    /// The folders with the owner's choice; folders with <see cref="FolderAction.None"/> are left out.
    /// </param>
    /// <returns>
    /// The IDs of the batches that were created (a move batch and a copy batch).
    /// </returns>
    public async Task<IReadOnlyList<long>> ImportFoldersAsync(IReadOnlyList<FolderChoice> choices)
    {
        var groups = new List<(ImportOrigin, IReadOnlyList<NewImportItem>)>();
        foreach (var (action, origin) in new[] { (FolderAction.Move, ImportOrigin.FirstRunMove), (FolderAction.Copy, ImportOrigin.FirstRunCopy) })
        {
            var items = choices
                .Where(c => c.Action == action)
                .SelectMany(c => c.Folder.Files)
                .Select(f => new NewImportItem(Path.GetFileName(f.Path), f.Path, f.Size, ImportItemState.Staged))
                .ToList();
            if (items.Count > 0)
            {
                groups.Add((origin, items));
            }
        }

        if (groups.Count == 0)
        {
            return [];
        }

        // The move and the copy are one choice of the owner: both are written together, or none.
        var created = await _store.CreateBatchesAsync(groups).ConfigureAwait(false);
        Kick();
        return created.Select(c => c.BatchId).ToList();
    }

    /// <summary>
    /// After a start: files whose copying was cut off fail, partial files and leftovers of staging are deleted, and the work
    /// that was left goes on (with access) or waits for it.
    /// </summary>
    /// <returns>
    /// A task that completes when the tables and staging are in order; the queue runs on in the background.
    /// </returns>
    public async Task ResumeAsync()
    {
        var (cutOff, _) = await _store.RecoverAsync().ConfigureAwait(false);
        foreach (var item in cutOff)
        {
            await SettleCutOffReceiveAsync(item).ConfigureAwait(false);
        }

        await SweepStagingAsync().ConfigureAwait(false);
        lock (_gate)
        {
            _needsResolve = true;
        }

        Kick();
    }

    /// <summary>
    /// Wakes the queue: a new batch, access that came back, a retry.
    /// </summary>
    public void Kick()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _kicked = true;
            if (_running)
            {
                return;
            }

            _running = true;
            _loop = Task.Run(RunAsync);
        }
    }

    /// <summary>
    /// Waits until the queue has nothing left to do (it is empty, or it waits for access).
    /// </summary>
    /// <returns>
    /// A task that completes when the queue is idle.
    /// </returns>
    public async Task WaitIdleAsync()
    {
        while (true)
        {
            Task? loop;
            lock (_gate)
            {
                if (!_running)
                {
                    return;
                }

                loop = _loop;
            }

            if (loop is null)
            {
                return;
            }

            await loop.ConfigureAwait(false);
        }
    }

    /// <summary>
    /// «Повторить»: a file that failed for lack of space goes back to the queue.
    /// </summary>
    /// <param name="itemId">
    /// The failed item.
    /// </param>
    /// <returns>
    /// A task that completes when the item is queued.
    /// </returns>
    public async Task RetryAsync(long itemId)
    {
        var item = await _store.GetItemAsync(itemId).ConfigureAwait(false);
        if (item is not { State: ImportItemState.Failed, StagingPath: not null } || item.Reason != ImportReasons.NoSpace)
        {
            return;
        }

        lock (_gate)
        {
            _attempts.Remove(itemId);
        }

        await _store.ReopenAsync(itemId).ConfigureAwait(false);
        Kick();
    }

    /// <summary>
    /// «Очистить»: the rows of finished files disappear from the sheet.
    /// </summary>
    /// <returns>
    /// A task that completes after the commit.
    /// </returns>
    public Task ClearAsync()
    {
        return _store.ClearFinishedAsync();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        _storage.Changed -= OnStorageChanged;
        _lifetime.Cancel();
        _lifetime.Dispose();
    }

    private void OnStorageChanged(object? sender, EventArgs e)
    {
        if (_storage.HasCollectionAccess && _storage.IsMounted)
        {
            Kick();
        }
    }

    private async Task RunAsync()
    {
        while (true)
        {
            lock (_gate)
            {
                if (!_kicked || _disposed)
                {
                    _running = false;
                    return;
                }

                _kicked = false;
            }

            try
            {
                await DrainAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                lock (_gate)
                {
                    _running = false;
                }

                return;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _logger.LogError(exception, "The import queue failed.");
            }
        }
    }

    private bool IsPaused()
    {
        lock (_gate)
        {
            return _paused is not null;
        }
    }

    private bool LostAccess()
    {
        return !_storage.HasCollectionAccess || !_storage.IsMounted;
    }

    private async Task DrainAsync()
    {
        var token = _lifetime.Token;
        if (IsPaused())
        {
            return;
        }

        if (!await IsReadyAsync(token).ConfigureAwait(false))
        {
            await _store.MarkWaitingAccessAsync().ConfigureAwait(false);
            return;
        }

        if (_deferredShares is not null)
            await _deferredShares.DrainAsync(_intake, _store).ConfigureAwait(false);

        bool resolve;
        lock (_gate)
        {
            resolve = _needsResolve;
            _needsResolve = false;
        }

        if (resolve)
        {
            await ResolveInWorkAsync().ConfigureAwait(false);
        }

        _stuck.Clear();
        _waitingBatches.Clear();
        while (!token.IsCancellationRequested && !IsPaused())
        {
            if (!_storage.HasCollectionAccess || !_storage.IsMounted)
            {
                // Revoked in the middle of the queue: what was published stays, the rest waits; nothing else is touched.
                await _store.MarkWaitingAccessAsync().ConfigureAwait(false);
                break;
            }

            var next = await NextItemAsync().ConfigureAwait(false);
            if (next is null)
            {
                break;
            }

            await ProcessAsync(next, token).ConfigureAwait(false);
        }

        _peers.Clear();
        _archiveChecked.Clear();
        await FinishBatchesAsync().ConfigureAwait(false);
        _verified.Clear();
    }

    private async Task<bool> IsReadyAsync(CancellationToken cancellationToken)
    {
        if (!_storage.HasCollectionAccess || !_storage.IsMounted)
        {
            return false;
        }

        if (!_reconciliation.IsComplete)
        {
            await _reconciliation.ReconcileAsync(cancellationToken).ConfigureAwait(false);
        }

        return _reconciliation.IsComplete;
    }

    private async Task<ImportItem?> NextItemAsync()
    {
        var queued = (await _store.GetQueuedAsync().ConfigureAwait(false)).Where(item => !_stuck.Contains(item.Id)).ToList();
        for (var i = 0; i < queued.Count; i++)
        {
            var item = queued[i];
            if (item.Kind == ImportKind.Other && _archiveChecked.Add(item.Id) && ImportTypeDetector.IsArchive(item.SourcePath))
            {
                try
                {
                    await _store.SetKindAsync(item.Id, ImportKind.Zip).ConfigureAwait(false);
                }
                catch (Microsoft.Data.Sqlite.SqliteException exception)
                {
                    // The other batches go on without it.
                    _logger.LogError(exception, $"Import item {item.Id} could not be written.");
                    _waitingBatches.Add(item.BatchId);
                    continue;
                }

                queued[i] = item with { Kind = ImportKind.Zip };
            }
        }

        queued.RemoveAll(item => _waitingBatches.Contains(item.BatchId));

        // Archives are opened first: their tracks are part of the batch the rule «Сборник без признака» judges before any file of it
        // gets its folder.
        foreach (var item in queued.Where(i => i.Kind == ImportKind.Zip).Concat(queued.Where(i => i.Kind != ImportKind.Zip)))
        {
            if (item.Kind != ImportKind.Image)
            {
                return item;
            }

            // The cover of an archive is placed after its tracks are published.
            var siblings = await _store.GetItemsAsync(item.BatchId).ConfigureAwait(false);
            if (!siblings.Any(s => s.ParentId == item.ParentId && s.Kind != ImportKind.Image && !s.IsTerminal))
            {
                if (item.ParentId is null && InInbox(item.SourceRef)
                    && await _store.InboxHasPendingTracksAsync(Path.GetDirectoryName(item.SourceRef)!).ConfigureAwait(false))
                    continue;
                return item;
            }
        }

        return null;
    }

    private async Task ProcessAsync(ImportItem item, CancellationToken cancellationToken)
    {
        var batch = await _store.GetBatchAsync(item.BatchId).ConfigureAwait(false);
        if (batch is null)
        {
            return;
        }

        if (_peers.TryGetValue(item.BatchId, out var peers))
        {
            // Whatever becomes of it, the item is no longer one of the files still to come.
            peers.Done.Add(item.Id);
            peers.Facts.Remove(item.Id);
        }

        try
        {
            if (item.StagingPath is not null && _files.GetStamp(item.StagingPath) is null)
            {
                // A kill between the renaming of the copy and the saving of its new path: the copy is in the folder of the item.
                item = await AdoptStagingAsync(item).ConfigureAwait(false);
            }

            if (_files.GetStamp(item.SourcePath) is null)
            {
                if (LostAccess())
                {
                    // Not «missing»: the original cannot be looked at without the access. It waits.
                    await _store.SetStateAsync(item.Id, ImportItemState.WaitingAccess).ConfigureAwait(false);
                    return;
                }

                await _store.SetStateAsync(item.Id, ImportItemState.Failed, IsFolderStep(batch.Origin) ? ImportReasons.SourceMissing : ImportReasons.Lost, clearStaging: true)
                    .ConfigureAwait(false);
                return;
            }

            if (item.Kind == ImportKind.Image)
            {
                await ProcessCoverAsync(item, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (item.Kind == ImportKind.Other)
            {
                var type = _detector.Detect(item.SourcePath);
                if (type.Kind == ImportKind.Image && batch.Origin == ImportOrigin.Picker && InInbox(item.SourceRef))
                {
                    await _store.SetKindAsync(item.Id, ImportKind.Image).ConfigureAwait(false);
                    return;
                }
                if (type.Kind is not (ImportKind.Audio or ImportKind.Zip))
                {
                    var reason = type.Reason ?? ImportReasons.UnsupportedFormat;
                    if (reason == ImportReasons.Unreadable && LostAccess() && item.StagingPath is null)
                    {
                        await _store.SetStateAsync(item.Id, ImportItemState.WaitingAccess).ConfigureAwait(false);
                        return;
                    }

                    await _store.SetStateAsync(
                        item.Id,
                        reason == ImportReasons.Unreadable ? ImportItemState.Failed : ImportItemState.Skipped,
                        reason,
                        clearStaging: item.StagingPath is not null).ConfigureAwait(false);
                    DeleteStaging(item);
                    return;
                }

                await _store.SetKindAsync(item.Id, type.Kind).ConfigureAwait(false);
                item = item with { Kind = type.Kind };
            }

            if (item.Kind == ImportKind.Zip)
            {
                await ProcessZipAsync(item, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await ProcessAudioAsync(item, batch, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The item stays where it was (usually «publishing»): the next start looks into the journal and finishes it. One that is still
            // queued would come back at once, so this run of the queue leaves it alone.
            _stuck.Add(item.Id);
            _logger.LogError(exception, "Import of {Name} failed unexpectedly.", item.DisplayName);
        }
    }

    private async Task ProcessAudioAsync(ImportItem item, ImportBatch batch, CancellationToken cancellationToken)
    {
        item = await EnsureAudioExtensionAsync(item).ConfigureAwait(false);
        JournalFact? known = item.PublishJobId is { } knownJobId ? await _store.GetJournalFactAsync(knownJobId).ConfigureAwait(false) : null;
        if (known is { IsPublished: true })
        {
            // The publication of an earlier attempt finished: its result is the item's, a second publication would be a second job.
            await _store.SetStateAsync(
                item.Id,
                known.IsDuplicate ? ImportItemState.AlreadyInLibrary : ImportItemState.Done,
                known.IsDuplicate ? ImportReasons.AlreadyInLibrary : null,
                trackId: known.TrackId,
                publishJobId: known.JobId,
                clearStaging: item.StagingPath is not null).ConfigureAwait(false);
            DeleteStaging(item);
            return;
        }

        if (known is { IsFailed: false })
        {
            // The journal row is still in the middle of its steps: the reconciliation of the next start settles it.
            await _store.SetStateAsync(item.Id, ImportItemState.Publishing, publishJobId: known.JobId).ConfigureAwait(false);
            return;
        }

        if (known is null && _candidates is not null && item.StagingPath is not null && batch.Origin is ImportOrigin.Share or ImportOrigin.Picker
            && await _candidates.HoldAsync(item, cancellationToken).ConfigureAwait(false))
        {
            // A better copy of a track of the library: it waits for the owner's choice in its own staging and is not published.
            await _store.SetStateAsync(item.Id, ImportItemState.Done, ImportReasons.HeldForReplacement, clearStaging: true).ConfigureAwait(false);
            return;
        }

        await _store.SetPublishingAsync(item.Id).ConfigureAwait(false);
        PublishResult result;
        if (known is { IsFailed: true })
        {
            result = await _publishing.RetryAsync(known.JobId, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            string? archiveName = null;
            Uri? bandcampPage = null;
            if (batch.Origin == ImportOrigin.Share && item.ParentId is { } parent &&
                await _store.GetItemAsync(parent).ConfigureAwait(false) is { Kind: ImportKind.Zip } archive)
            {
                archiveName = archive.DisplayName;
                bandcampPage = _detector.BandcampPageOf(item.SourcePath);
            }

            result = await _publishing.PublishAsync(
                new PublishRequest(
                    batch.Origin == ImportOrigin.Picker && InInbox(item.SourceRef) ? PublishKind.Inbox : KindOf(batch.Origin),
                    item.SourcePath,
                    Staging: item.StagingPath is not null,
                    RemoveSourceAfterPublish: _phone is null && batch.Origin == ImportOrigin.FirstRunMove,
                    ProvenanceSourceId: bandcampPage is not null ? "BandcampArchive:" + archiveName :
                        InInbox(item.SourceRef) ? Path.GetDirectoryName(item.SourceRef) : null,
                    ProvenanceUrl: bandcampPage?.AbsoluteUri,
                    BatchPeers: await PeersAsync(item, batch, cancellationToken).ConfigureAwait(false)),
                cancellationToken).ConfigureAwait(false);
        }

        await ApplyResultAsync(item, batch, result).ConfigureAwait(false);
    }

    /// <summary>
    /// The tag facts of the other audio of the batch that is still to be published: the rule «Сборник без признака» chooses the
    /// folder of a file over the whole batch. Each file is read once per pass of the queue; the
    /// list is read again when the batch grows (the tracks of an archive).
    /// </summary>
    private async Task<IReadOnlyList<TagFacts>> PeersAsync(ImportItem item, ImportBatch batch, CancellationToken cancellationToken)
    {
        if (!_peers.TryGetValue(batch.Id, out var peers))
        {
            peers = new BatchPeers();
            _peers[batch.Id] = peers;
        }

        peers.Done.Add(item.Id);
        peers.Facts.Remove(item.Id);
        if (peers.Total != batch.Total)
        {
            foreach (var sibling in await _store.GetItemsAsync(batch.Id).ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (sibling.IsTerminal || sibling.Kind is ImportKind.Zip or ImportKind.Image || peers.Done.Contains(sibling.Id) || peers.Facts.ContainsKey(sibling.Id))
                {
                    continue;
                }

                peers.Facts[sibling.Id] = _files.GetStamp(sibling.SourcePath) is null ? null : _detector.ReadFacts(sibling.SourcePath);
            }

            // Read in full only when the list is complete: a pass cut off here lists the batch again.
            peers.Total = batch.Total;
        }

        return peers.Facts.Values.OfType<TagFacts>().ToList();
    }

    private async Task ApplyResultAsync(ImportItem item, ImportBatch batch, PublishResult result)
    {
        if (result is { Verified: { } verified, TargetPath: { } target })
        {
            _verified[target] = verified;
        }

        var jobId = result.JobId == 0 ? (long?)null : result.JobId;
        switch (result.Outcome)
        {
            case PublishOutcome.Published:
                await _store.SetStateAsync(
                    item.Id,
                    ImportItemState.Done,
                    result.Warning == PublishCodes.SourceNotRemoved ? ImportReasons.SourceNotRemoved : null,
                    result.Warning == PublishCodes.SourceNotRemoved ? item.SourcePath : null,
                    result.TrackId,
                    jobId,
                    clearStaging: item.StagingPath is not null).ConfigureAwait(false);
                return;

            case PublishOutcome.Duplicate:
                await _store.SetStateAsync(
                    item.Id,
                    ImportItemState.AlreadyInLibrary,
                    result.Warning == PublishCodes.SourceNotRemoved ? ImportReasons.SourceNotRemoved : ImportReasons.AlreadyInLibrary,
                    result.Warning == PublishCodes.SourceNotRemoved ? item.SourcePath : null,
                    result.TrackId,
                    jobId,
                    clearStaging: item.StagingPath is not null).ConfigureAwait(false);
                return;

            case PublishOutcome.SourceChanged:
                int attempts;
                lock (_gate)
                {
                    attempts = _attempts[item.Id] = _attempts.GetValueOrDefault(item.Id) + 1;
                }

                if (attempts < SourceChangedAttempts)
                {
                    await _store.SetStateAsync(item.Id, ImportItemState.Staged).ConfigureAwait(false);
                }
                else
                {
                    await _store.SetStateAsync(item.Id, ImportItemState.Failed, ImportReasons.Unreadable, clearStaging: item.StagingPath is not null).ConfigureAwait(false);
                    DeleteStaging(item);
                }

                return;
        }

        if (result.ErrorCode is PublishCodes.IoError or PublishCodes.Lost or PublishCodes.Unreadable && LostAccess())
        {
            // The access went away under the publication: the item waits with its journal row and is published again when it is back.
            await _store.SetStateAsync(item.Id, ImportItemState.WaitingAccess, publishJobId: jobId).ConfigureAwait(false);
            return;
        }

        var reason = result.ErrorCode switch
        {
            PublishCodes.NoSpace => ImportReasons.NoSpace,
            PublishCodes.Lost => IsFolderStep(batch.Origin) && !_files.FileExists(item.SourcePath) ? ImportReasons.SourceMissing : ImportReasons.Lost,
            PublishCodes.Unsupported => ImportReasons.UnsupportedFormat,
            _ => ImportReasons.Unreadable,
        };
        // After an error of the storage nobody knows of another whole copy: this one stays, and the next start looks at it again.
        var keepStaging = result.ErrorCode is PublishCodes.NoSpace or PublishCodes.IoError;
        await _store.SetStateAsync(
            item.Id,
            reason == ImportReasons.UnsupportedFormat ? ImportItemState.Skipped : ImportItemState.Failed,
            reason,
            publishJobId: jobId,
            clearStaging: !keepStaging && item.StagingPath is not null).ConfigureAwait(false);
        if (!keepStaging)
        {
            DeleteStaging(item);
        }
    }

    private async Task ProcessZipAsync(ImportItem item, CancellationToken cancellationToken)
    {
        var target = Path.Combine(_intake.BatchFolder(item.BatchId), "zip-" + item.Id.ToString(CultureInfo.InvariantCulture));
        await _store.SetStateAsync(item.Id, ImportItemState.Extracting).ConfigureAwait(false);
        _zip.DeleteTree(target);
        var result = await Task.Run(() => _zip.Extract(item.SourcePath, target, cancellationToken), cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            // A refusal for lack of space keeps the archive: «Повторить» unpacks it again.
            var keep = result.FailureReason == ImportReasons.NoSpace;
            await _store.SetStateAsync(item.Id, ImportItemState.Failed, result.FailureReason, result.FailureDetail, clearStaging: !keep).ConfigureAwait(false);
            if (!keep)
            {
                DeleteStaging(item);
            }

            return;
        }

        var children = result.Entries
            .Select(e => new NewImportItem(e.Name, item.SourceRef, e.Size, e.State, item.Id, e.Path, e.Kind, e.Reason)
            {
                Sha256 = e is { Kind: ImportKind.Image, Path: { } picture } ? _files.ComputeSha256(picture) : null,
            })
            .ToList();
        if (children.Count > 0)
        {
            await _store.AddItemsAsync(item.BatchId, children).ConfigureAwait(false);
        }

        // The unpacked files are in the tables: the archive itself is no longer needed.
        await _store.SetStateAsync(item.Id, ImportItemState.Done, clearStaging: true).ConfigureAwait(false);
        DeleteStaging(item);
    }

    private async Task ProcessCoverAsync(ImportItem item, CancellationToken cancellationToken)
    {
        var siblings = (await _store.GetItemsAsync(item.BatchId).ConfigureAwait(false)).Where(s => s.ParentId == item.ParentId).ToList();
        var images = siblings.Where(s => s.Kind == ImportKind.Image && s.State is ImportItemState.Staged or ImportItemState.WaitingAccess && s.StagingPath is not null).ToList();
        var tracks = siblings
            .Where(s => s.Kind != ImportKind.Image && s.State is ImportItemState.Done or ImportItemState.AlreadyInLibrary && s.TrackId is not null)
            .Select(s => s.TrackId!.Value)
            .Distinct()
            .ToList();
        try
        {
            var inbox = item.ParentId is null && InInbox(item.SourceRef);
            if (inbox)
            {
                images = [item];
                var sourceFolder = Path.GetDirectoryName(item.SourceRef)!;
                var relative = Path.GetRelativePath(CollectionPaths.Inbox(_storage.CollectionRoot), sourceFolder);
                var collectionFolder = Path.GetFullPath(Path.Combine(CollectionPaths.Library(_storage.CollectionRoot), relative));
                tracks = await _store.InboxTracksAsync(sourceFolder, collectionFolder).ConfigureAwait(false);
            }
            var candidates = images.Select(i => new CoverCandidate(i.DisplayName, i.StagingPath!, i.Size ?? 0)).ToList();
            var bandcamp = item.ParentId is { } parent && await _store.IsBandcampArchiveAsync(parent, cancellationToken).ConfigureAwait(false);
            var published = await (bandcamp ? _covers.PublishBandcampAsync(candidates, tracks, cancellationToken)
                : _covers.PublishAsync(candidates, tracks, cancellationToken)).ConfigureAwait(false);
            if (inbox && published == 0)
            {
                await _store.SetStateAsync(item.Id, ImportItemState.Skipped, ImportReasons.UnsupportedFormat, clearStaging: true).ConfigureAwait(false);
                DeleteStaging(item);
                return;
            }
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            // The tracks are in the library either way. The images are not thrown away: without the access they wait for it, for
            // lack of space they can be tried again, and only another failure ends them.
            _logger.LogWarning(exception, "The cover of an archive could not be published: {Reason}", exception.Message);
            foreach (var image in images)
            {
                if (LostAccess())
                {
                    await _store.SetStateAsync(image.Id, ImportItemState.WaitingAccess).ConfigureAwait(false);
                }
                else if (exception is IOException)
                {
                    await _store.SetStateAsync(image.Id, ImportItemState.Failed, ImportReasons.NoSpace).ConfigureAwait(false);
                }
                else
                {
                    await _store.SetStateAsync(image.Id, ImportItemState.Failed, ImportReasons.Unreadable, clearStaging: true).ConfigureAwait(false);
                    DeleteStaging(image);
                }
            }

            return;
        }

        foreach (var image in images)
        {
            await _store.SetStateAsync(image.Id, ImportItemState.Done, clearStaging: true).ConfigureAwait(false);
            DeleteStaging(image);
        }
    }

    /// <summary>
    /// A staging copy with an extension that says nothing about audio (<c>.bin</c> from a messenger) gets the extension of its
    /// container, so that the library file has a name the scanner and other players know.
    /// </summary>
    private async Task<ImportItem> EnsureAudioExtensionAsync(ImportItem item)
    {
        if (item.StagingPath is not { } path || AudioExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase))
        {
            return item;
        }

        var sniff = ContainerSniffer.Sniff(path);
        var extension = sniff.Container switch
        {
            ContainerKind.Mp3 => ".mp3",
            ContainerKind.Mp4 => ".m4a",
            ContainerKind.Flac => ".flac",
            ContainerKind.Ogg => sniff.Codec == "opus" ? ".opus" : ".ogg",
            ContainerKind.WebM => ".webm",
            _ => null,
        };
        if (extension is null)
        {
            return item;
        }

        var renamed = Path.Combine(Path.GetDirectoryName(path)!, Path.GetFileNameWithoutExtension(path) + extension);
        try
        {
            _files.Move(path, renamed);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(exception, "{Path} could not be renamed.", path);
            return item;
        }

        await _store.SetStagingPathAsync(item.Id, renamed).ConfigureAwait(false);
        return item with { StagingPath = renamed };
    }

    /// <summary>
    /// Settles the items a crash left in work against the journal of publications (after its reconciliation).
    /// </summary>
    private async Task ResolveInWorkAsync()
    {
        var all = await _store.GetAllItemsAsync().ConfigureAwait(false);

        // A file that failed with its copy still here met an error of the storage: its publication may have ended since, or it is tried again.
        var kept = all.Where(i => i is { State: ImportItemState.Failed, Reason: ImportReasons.Unreadable, StagingPath: not null }).ToList();
        foreach (var item in kept)
        {
            await _store.ReopenAsync(item.Id).ConfigureAwait(false);
        }

        var items = all.Where(i => i.State is ImportItemState.Publishing or ImportItemState.WaitingAccess).Concat(kept).ToList();
        foreach (var item in items)
        {
            var fact = item.PublishJobId is { } id
                ? await _store.GetJournalFactAsync(id).ConfigureAwait(false)
                : await _store.FindJournalFactAsync(item.SourcePath, item.Id).ConfigureAwait(false);
            if (fact is null)
            {
                // Nothing was started with this file: it goes through the queue from the beginning.
                await _store.SetStateAsync(item.Id, ImportItemState.Staged).ConfigureAwait(false);
            }
            else if (fact.IsPublished)
            {
                await _store.SetStateAsync(
                    item.Id,
                    fact.IsDuplicate ? ImportItemState.AlreadyInLibrary : ImportItemState.Done,
                    fact.IsDuplicate ? ImportReasons.AlreadyInLibrary : null,
                    trackId: fact.TrackId,
                    publishJobId: fact.JobId,
                    clearStaging: item.StagingPath is not null).ConfigureAwait(false);
            }
            else if (fact.IsFailed && fact.ErrorCode is PublishCodes.IoError or PublishCodes.SourceChanged or null)
            {
                // Tried again from the journal row when the queue reaches it.
                await _store.SetStateAsync(item.Id, ImportItemState.Staged, publishJobId: fact.JobId).ConfigureAwait(false);
            }
            else if (fact.IsFailed)
            {
                var reason = fact.ErrorCode switch
                {
                    PublishCodes.NoSpace => ImportReasons.NoSpace,
                    PublishCodes.Lost => ImportReasons.Lost,
                    PublishCodes.Unsupported => ImportReasons.UnsupportedFormat,
                    _ => ImportReasons.Unreadable,
                };
                await _store.SetStateAsync(item.Id, ImportItemState.Failed, reason, publishJobId: fact.JobId).ConfigureAwait(false);
            }
        }
    }

    private bool InInbox(string reference) => Path.IsPathFullyQualified(reference) &&
        CollectionPaths.IsInside(Path.GetFullPath(reference), CollectionPaths.Inbox(_storage.CollectionRoot));

    private async Task CleanInboxAsync(long batchId, IReadOnlyList<ImportItem> items)
    {
        var kept = new List<ImportItem>();
        var removed = new List<ImportItem>();
        var published = await _store.PublishedHashesAsync(batchId).ConfigureAwait(false);
        foreach (var item in items.Where(i => i.ParentId is null && InInbox(i.SourceRef) &&
                     i.State is ImportItemState.Done or ImportItemState.AlreadyInLibrary))
        {
            IReadOnlyList<ImportItem> taken = [item];
            if (item.Kind == ImportKind.Zip)
            {
                taken = items.Where(child => child.ParentId == item.Id).ToList();
                if (!taken.Any(child => child.TrackId.HasValue) ||
                    taken.Any(child => child.State is not (ImportItemState.Done or ImportItemState.AlreadyInLibrary))) continue;
            }
            try
            {
                if (item.Sha256 is null || _files.GetStamp(item.SourceRef) is not { } stamp || _files.ComputeSha256(item.SourceRef) != item.Sha256)
                    continue;
                if (!await AreKeptAsync(taken, published).ConfigureAwait(false))
                {
                    _logger.LogWarning($"The library does not hold everything of the original; it stays in Inbox: {item.SourceRef}");
                    kept.Add(item);
                }
                else if (_files.GetStamp(item.SourceRef) == stamp)
                {
                    // Looked at once more: while the library was read, another file may have taken its name. That one is received as a new file.
                    _files.Delete(item.SourceRef);
                    removed.Add(item);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // The music is in the library; an original left behind must not hold back the result of the import, which names it.
                _logger.LogWarning(exception, $"The imported original stays in Inbox: {item.SourceRef}");
                kept.Add(item);
            }
        }

        if (removed.Count > 0) await _store.ForgetInboxAsync(removed).ConfigureAwait(false);
        if (kept.Count > 0) await _store.MarkOriginalsKeptAsync(kept).ConfigureAwait(false);
    }

    /// <summary>
    /// Whether the original of these items is not needed any more: the library holds the very bytes of each song outside the trash, on the disk now.
    /// Files that wait for the owner's choice are in the private folders of the app. Of several pictures an album takes one as its cover: an archive
    /// with others, such as scans, holds their only copy.
    /// </summary>
    private async Task<bool> AreKeptAsync(IReadOnlyList<ImportItem> items, Dictionary<long, string> published)
    {
        if (items.Where(item => item.Kind == ImportKind.Image).DistinctBy(item => (item.Size, item.Sha256)).Skip(1).Any())
        {
            return false;
        }

        var music = items.Where(item => item.Kind != ImportKind.Image && item.Reason != ImportReasons.HeldForReplacement).ToList();
        return music.Count == 0 || await AreInLibraryAsync(music, published).ConfigureAwait(false);
    }

    private bool IsWhole(string path, string sha256)
    {
        try
        {
            // What this very import read after it was written is not read again while it looks the same.
            return CollectionPaths.IsInside(path, _storage.LibraryRoot) && !CollectionFileSystem.IsBehindLink(path, _storage.LibraryRoot)
                && _files.GetStamp(path) is { } stamp
                && (_verified.TryGetValue(path, out var read) && read == (stamp, sha256) || _files.ComputeSha256(path) == sha256);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Deletes originals an earlier import had to leave in Inbox. Much may have happened to the library since: an original goes only
    /// while the library holds the same bytes, for an archive those of everything taken out of it; else it stays.
    /// </summary>
    private async Task CleanKeptOriginalsAsync(HashSet<string> paths)
    {
        var removed = new List<ImportItem>();
        var originals = (await _store.KeptOriginalsAsync().ConfigureAwait(false)).Where(item => paths.Contains(item.SourceRef) && InInbox(item.SourceRef));
        foreach (var batch in originals.GroupBy(item => item.BatchId))
        {
            var published = await _store.PublishedHashesAsync(batch.Key).ConfigureAwait(false);
            var children = batch.Any(item => item.Kind == ImportKind.Zip)
                ? (await _store.GetItemsAsync(batch.Key).ConfigureAwait(false)).ToLookup(item => item.ParentId) : null;
            foreach (var item in batch)
            {
                IReadOnlyList<ImportItem> taken = item.Kind == ImportKind.Zip ? children![item.Id].ToList() : [item];
                try
                {
                    if (item.Sha256 is not null && await AreInLibraryAsync(taken, published).ConfigureAwait(false)
                        && _files.GetStamp(item.SourceRef) is { } stamp && _files.ComputeSha256(item.SourceRef) == item.Sha256
                        && _files.GetStamp(item.SourceRef) == stamp)
                    {
                        _files.Delete(item.SourceRef);
                        removed.Add(item);
                    }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning(exception, $"The imported original still stays in Inbox: {item.SourceRef}");
                }
            }
        }

        if (removed.Count > 0)
        {
            await _store.MarkOriginalsRemovedAsync(removed).ConfigureAwait(false);
            await _store.ForgetInboxAsync(removed).ConfigureAwait(false);
        }
    }

    private async Task<bool> AreInLibraryAsync(IReadOnlyList<ImportItem> items, Dictionary<long, string> published)
    {
        foreach (var item in items)
        {
            if (!published.TryGetValue(item.Id, out var hash) || !(await _store.LibraryCopiesAsync(hash).ConfigureAwait(false))
                .Any(path => IsWhole(path, hash)))
            {
                return false;
            }
        }

        return items.Count > 0;
    }

    private async Task<bool> FinishMoveAsync(long batchId, IReadOnlyList<ImportItem> items)
    {
        var completed = items.Where(i => i.ParentId is null && i.State is ImportItemState.Done or ImportItemState.AlreadyInLibrary).ToList();
        var unpublished = items.Where(i => i.ParentId is null && i.State is ImportItemState.Failed or ImportItemState.Skipped).ToList();
        if (unpublished.Count > 0) await _store.MarkOriginalsKeptAsync(unpublished).ConfigureAwait(false);
        if (completed.Count == 0) return true;

        var hashes = await _store.PublishedHashesAsync(batchId).ConfigureAwait(false);
        var originals = new List<(ImportItem Item, FileStamp Stamp)>();
        var kept = new List<ImportItem>();
        foreach (var item in completed.Where(i => i.Reason != ImportReasons.SourceNotRemoved))
        {
            try
            {
                if (_files.GetStamp(item.SourceRef) is not { } stamp) continue;
                if (hashes.TryGetValue(item.Id, out var hash) && _files.ComputeSha256(item.SourceRef) == hash && await AreKeptAsync([item], hashes).ConfigureAwait(false))
                    originals.Add((item, stamp));
                else
                    kept.Add(item);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                kept.Add(item);
            }
        }

        // All of them were read by now, and the system asks the owner next: the last look is here.
        var same = originals.Where(original => IsUnchanged(original.Item.SourceRef, original.Stamp)).Select(original => original.Item).ToList();
        kept.AddRange(originals.Select(original => original.Item).Except(same));
        if (kept.Count > 0) await _store.MarkOriginalsKeptAsync(kept).ConfigureAwait(false);
        if (same.Count == 0) return true;
        var answer = await _phone!.DeleteAsync(same.Select(i => i.SourceRef).ToList()).ConfigureAwait(false);
        if (answer is null) return false;
        if (answer.Count > 0) await _store.MarkOriginalsKeptAsync(same.Where(i => answer.Contains(i.SourceRef))).ConfigureAwait(false);
        return true;
    }

    private bool IsUnchanged(string path, FileStamp stamp)
    {
        try
        {
            return _files.GetStamp(path) == stamp;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private async Task FinishBatchesAsync()
    {
        foreach (var batch in await _store.GetBatchesAsync().ConfigureAwait(false))
        {
            if (batch.Summarized || await _store.HasOpenItemsAsync(batch.Id).ConfigureAwait(false))
            {
                continue;
            }

            if (_candidates is not null)
            {
                // The held files go to the journal; one that is another recording is published as a new track before the summary. The
                // release has already put it back in the queue; the requeue here is idempotent and tells the screens.
                var released = await _candidates.SubmitAsync(batch.Id, _lifetime.Token).ConfigureAwait(false);
                if (released.Count > 0)
                {
                    foreach (var (itemId, path) in released)
                    {
                        await _store.RequeueHeldAsync(itemId, path).ConfigureAwait(false);
                    }

                    Kick();
                    continue;
                }
            }

            var items = await _store.GetItemsAsync(batch.Id).ConfigureAwait(false);
            if (batch.Origin == ImportOrigin.Picker)
            {
                await CleanInboxAsync(batch.Id, items).ConfigureAwait(false);
                // An original that stays is written with its file.
                items = await _store.GetItemsAsync(batch.Id).ConfigureAwait(false);
            }

            if (_phone is not null && batch.Origin == ImportOrigin.FirstRunMove)
            {
                if (!await FinishMoveAsync(batch.Id, items).ConfigureAwait(false)) continue;
                // The system decision updates the per-file reasons after publication.
                items = await _store.GetItemsAsync(batch.Id).ConfigureAwait(false);
            }
            var tracks = await _store.GetBatchTracksAsync(batch.Id).ConfigureAwait(false);
            var counted = items.Where(i => i.Kind != ImportKind.Image && i.Kind != ImportKind.Zip).ToList();
            var added = counted.Where(i => i.State == ImportItemState.Done).Select(i => i.TrackId).Where(t => t is not null).Distinct().Count();
            var summary = new ImportSummary(
                batch.Id,
                batch.Origin,
                added,
                counted.Count(i => i.State == ImportItemState.AlreadyInLibrary),
                items.Count(i => i.State == ImportItemState.Failed),
                items.Count(i => i.State == ImportItemState.Skipped),
                counted.Where(i => i.State == ImportItemState.Done && i.TrackId is not null).Select(i => i.TrackId!.Value).Distinct().ToList(),
                tracks.Where(t => counted.Any(i => i.State == ImportItemState.Done && i.TrackId == t.TrackId)).Select(t => t.ReleaseId).OfType<long>().Distinct().ToList(),
                items.Any(i => i.Reason == ImportReasons.SourceNotRemoved || i.Detail == ImportReasons.SourceNotRemoved))
            {
                Held = _candidates is null ? 0 : await _candidates.WaitingAsync(batch.Id).ConfigureAwait(false),
            };
            await _store.MarkSummarizedAsync(batch.Id).ConfigureAwait(false);
            TrimEmptyFolders(_intake.BatchFolder(batch.Id));
            if (summary.OriginalsKept || summary.Added + summary.AlreadyInLibrary + summary.Failed + summary.Skipped + summary.Held > 0)
            {
                BatchFinished?.Invoke(this, summary);
            }
        }
    }

    /// <summary>
    /// Deletes the staging files that no item refers to: what a crash left behind, and the leftovers of finished imports.
    /// </summary>
    private async Task SweepStagingAsync()
    {
        // A file is kept when the folder it lies in belongs to an item: the folder is the record of the item's copy, so a copy
        // that was renamed a moment before a kill is still safe. The folders of archives that are being unpacked belong to them.
        var items = await _store.GetAllItemsAsync().ConfigureAwait(false);
        var referenced = items
            .Select(i => i.StagingPath)
            .OfType<string>()
            .Select(Path.GetDirectoryName)
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
        foreach (var item in items.Where(i => i.State == ImportItemState.Extracting))
        {
            referenced.Add(Path.Combine(_intake.BatchFolder(item.BatchId), "zip-" + item.Id.ToString(CultureInfo.InvariantCulture)));
        }

        var root = Path.Combine(_directories.StagingDirectory, "import");
        try
        {
            foreach (var file in _files.EnumerateFiles(root).ToList())
            {
                if (Path.GetDirectoryName(file) is { } folder && !referenced.Contains(folder))
                {
                    _logger.LogInformation("A leftover of staging is deleted: {Path}", file);
                    _files.Delete(file);
                }
            }

            TrimEmptyFolders(root, keepRoot: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(exception, "Staging could not be swept.");
        }
    }

    /// <summary>
    /// The copy of an item that another process was receiving when it was killed. A copy that got its real name was complete (it was
    /// flushed first), so it is taken on; one that is still a part file is not, and the sender has to send it again.
    /// </summary>
    private async Task SettleCutOffReceiveAsync(ImportItem item)
    {
        var finished = FindFinishedCopy(item);
        if (finished is not null)
        {
            try
            {
                string sha256;
                long size;
                using (var stream = _files.OpenRead(finished))
                {
                    sha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream).ConfigureAwait(false));
                    size = stream.Length;
                }

                if (await _store.StageOrDuplicateAsync(item.Id, finished, sha256, size).ConfigureAwait(false))
                {
                    DeleteStaging(item with { StagingPath = finished });
                }

                return;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(exception, "The copy {Path} could not be read back.", finished);
            }
        }

        DeleteStaging(item);
        if (item.StagingPath is { } path && Path.GetDirectoryName(path) is { } folder)
        {
            foreach (var leftover in _files.EnumerateFiles(folder).ToList())
            {
                _files.Delete(leftover);
            }

            _files.DeleteDirectoryIfEmpty(folder);
        }

        await _store.SetStateAsync(item.Id, ImportItemState.Failed, ImportReasons.ReceiveFailed, clearStaging: true).ConfigureAwait(false);
    }

    /// <summary>
    /// The finished copy in the folder of an item: its only file that is not a part file.
    /// </summary>
    private string? FindFinishedCopy(ImportItem item)
    {
        if (item.StagingPath is not { } path || Path.GetDirectoryName(path) is not { } folder)
        {
            return null;
        }

        var files = _files.EnumerateFiles(folder)
            .Where(f => !f.EndsWith(ImportIntake.PartSuffix, StringComparison.Ordinal))
            .ToList();
        return files.Count == 1 ? files[0] : null;
    }

    /// <summary>
    /// Takes up the copy of an item whose file was renamed before its new path was saved.
    /// </summary>
    private async Task<ImportItem> AdoptStagingAsync(ImportItem item)
    {
        if (FindFinishedCopy(item) is { } found && !string.Equals(found, item.StagingPath, StringComparison.Ordinal))
        {
            await _store.SetStagingPathAsync(item.Id, found).ConfigureAwait(false);
            return item with { StagingPath = found };
        }

        return item;
    }

    private void TrimEmptyFolders(string folder, bool keepRoot = false)
    {
        try
        {
            if (!Directory.Exists(folder))
            {
                return;
            }

            foreach (var directory in Directory.EnumerateDirectories(folder, "*", SearchOption.AllDirectories).OrderByDescending(d => d.Length))
            {
                _files.DeleteDirectoryIfEmpty(directory);
            }

            if (!keepRoot)
            {
                _files.DeleteDirectoryIfEmpty(folder);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(exception, "{Path} could not be trimmed.", folder);
        }
    }

    private void DeleteStaging(ImportItem item)
    {
        if (item.StagingPath is not { } path)
        {
            return;
        }

        try
        {
            _files.Delete(path);
            if (Path.GetDirectoryName(path) is { } folder && CollectionPaths.IsInside(folder, _directories.StagingDirectory)
                && !string.Equals(folder, _directories.StagingDirectory, StringComparison.Ordinal))
            {
                _files.DeleteDirectoryIfEmpty(folder);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(exception, "{Path} could not be deleted.", path);
        }
    }

    private static bool IsFolderStep(ImportOrigin origin)
    {
        return origin is ImportOrigin.FirstRunMove or ImportOrigin.FirstRunCopy;
    }

    private static PublishKind KindOf(ImportOrigin origin) => origin switch
    {
        ImportOrigin.Share => PublishKind.Share,
        ImportOrigin.Picker => PublishKind.Picker,
        ImportOrigin.FirstRunMove => PublishKind.Move,
        _ => PublishKind.Copy,
    };

    /// <summary>
    /// What the queue knows of the files of one batch still to come.
    /// </summary>
    private sealed class BatchPeers
    {
        /// <summary>
        /// <see cref="ImportBatch.Total"/> when the items were listed; -1 before.
        /// </summary>
        public int Total { get; set; } = -1;

        /// <summary>
        /// Facts by item; <see langword="null"/> for an item that is not audio the library reads.
        /// </summary>
        public Dictionary<long, TagFacts?> Facts { get; } = [];

        /// <summary>
        /// Items the queue has taken.
        /// </summary>
        public HashSet<long> Done { get; } = [];
    }
}
