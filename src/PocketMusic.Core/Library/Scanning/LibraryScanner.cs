using System.Security.Cryptography;
using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Analysis;
using PocketMusic.Core.Library.Artwork;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Import;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Text;

namespace PocketMusic.Core.Library.Scanning;

/// <summary>
/// Finds new, changed and vanished files in <c>Library/</c> and keeps the database in step. Never writes to the files.
/// </summary>
public interface ILibraryScanner
{
    /// <summary>
    /// Whether a scan is running.
    /// </summary>
    bool IsRunning { get; }

    /// <summary>
    /// The running scan, or <see langword="null"/>.
    /// </summary>
    Task<ScanResult>? ActiveRun { get; }

    /// <summary>
    /// What the running scan covers, or <see langword="null"/> when none runs.
    /// </summary>
    ScanScope? ActiveScope { get; }

    /// <summary>
    /// Folders seen by the last scans (for the folder observer).
    /// </summary>
    IReadOnlyCollection<string> KnownFolders { get; }

    /// <summary>
    /// Runs a scan now, after the running one if there is one.
    /// </summary>
    /// <param name="scope">
    /// What to scan.
    /// </param>
    /// <param name="cancellationToken">
    /// Stops the scan between batches; every committed batch stays.
    /// </param>
    /// <returns>
    /// The outcome.
    /// </returns>
    Task<ScanResult> ScanAsync(ScanScope scope, CancellationToken cancellationToken = default);

    /// <summary>
    /// Asks for a scan; requests made while a scan runs are merged into one scan after it.
    /// </summary>
    /// <param name="scope">
    /// What to scan.
    /// </param>
    /// <returns>
    /// The outcome of the scan that covers the request.
    /// </returns>
    Task<ScanResult> RequestScanAsync(ScanScope scope);

    /// <summary>
    /// Computes the hashes an interrupted scan left out for the files of a few tracks: without one a file in the trash cannot be told from another
    /// that takes its place. The files of a large selection wait for the next scan.
    /// </summary>
    /// <param name="trackIds">
    /// The tracks.
    /// </param>
    /// <returns>
    /// A task that completes when the files were read.
    /// </returns>
    Task NameFilesAsync(IReadOnlyList<long> trackIds) => Task.CompletedTask;

    /// <summary>
    /// Asks for a scan of the folder of <paramref name="path"/>.
    /// </summary>
    /// <param name="path">
    /// A file or folder in <c>Library/</c>.
    /// </param>
    void Enqueue(string path);

    /// <summary>
    /// Holds scanning at the next safe point (between batches); new scans wait too.
    /// </summary>
    /// <returns>
    /// A task that completes when no batch is being written.
    /// </returns>
    Task PauseAsync();

    /// <summary>
    /// Lets scanning continue after <see cref="PauseAsync"/>.
    /// </summary>
    void Resume();
}

/// <summary>
/// Tuning of <see cref="LibraryScanner"/>.
/// </summary>
public sealed record ScannerOptions
{
    /// <summary>
    /// Files written per transaction.
    /// </summary>
    public int BatchSize { get; init; } = 100;

    /// <summary>
    /// Files whose tags are read at the same time.
    /// </summary>
    public int TagReadParallelism { get; init; } = 2;
}

/// <inheritdoc cref="ILibraryScanner" />
public sealed class LibraryScanner : ILibraryScanner, IDisposable
{
    // The files of this many songs are read when the owner sends them to the trash at once; more would hold up the screen.
    private const int MostNamedAtOnce = 50;

    // Each portion is one transaction: what the user does meanwhile must not wait long for it.
    private const int CreditsPortion = 50;
    private const long MaxCoverBytes = 20 * 1024 * 1024;

    // Raised when the scan takes files it left out before.
    private const string RejectionRules = "1";

    private readonly IPublishFileSystem _files;
    private readonly LibraryDbWriter _writer;
    private readonly TagReader _tags;
    private readonly IStorageAccess _storage;
    private readonly IPathReservations _reservations;
    private readonly IStartupReconciliation _reconciliation;
    private readonly AppStateStore _appState;
    private readonly LibraryEvents _events;
    private readonly ScanProgressReporter _progress;
    private readonly IThumbnailQueue _thumbnails;
    private readonly TimeProvider _time;
    private readonly ILogger<LibraryScanner> _logger;
    private readonly ScannerOptions _options;
    private readonly AlbumCoverPublisher? _covers;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CollectionScanGate _collectionScanGate;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Lock _lock = new();
    private TaskCompletionSource<ScanResult>? _active;
    private ScanScope? _activeScope;
    private TaskCompletionSource<ScanResult>? _pending;
    private ScanScope? _pendingScope;
    private TaskCompletionSource? _resume;
    private TaskCompletionSource? _parked;
    private HashSet<string> _knownFolders = new(StringComparer.Ordinal);

    public LibraryScanner(
        LibraryDbWriter writer,
        TagReader tags,
        IStorageAccess storage,
        IPathReservations reservations,
        IStartupReconciliation reconciliation,
        AppStateStore appState,
        LibraryEvents events,
        ScanProgressReporter progress,
        IThumbnailQueue thumbnails,
        TimeProvider time,
        ILogger<LibraryScanner> logger,
        IPublishFileSystem files, ScannerOptions? options = null, CollectionScanGate? collectionScanGate = null, AlbumCoverPublisher? covers = null)
    {
        _files = files;
        _collectionScanGate = collectionScanGate ?? new();
        _writer = writer;
        _tags = tags;
        _storage = storage;
        _reservations = reservations;
        _reconciliation = reconciliation;
        _appState = appState;
        _events = events;
        _progress = progress;
        _thumbnails = thumbnails;
        _time = time;
        _logger = logger;
        _options = options ?? new ScannerOptions();
        _covers = covers;
    }

    /// <inheritdoc />
    public bool IsRunning
    {
        get
        {
            lock (_lock)
            {
                return _active is not null;
            }
        }
    }

    /// <inheritdoc />
    public Task<ScanResult>? ActiveRun
    {
        get
        {
            lock (_lock)
            {
                return _active?.Task;
            }
        }
    }

    /// <inheritdoc />
    public ScanScope? ActiveScope
    {
        get
        {
            lock (_lock)
            {
                return _active is null ? null : _activeScope;
            }
        }
    }

    /// <inheritdoc />
    public IReadOnlyCollection<string> KnownFolders
    {
        get
        {
            lock (_lock)
            {
                return _knownFolders.ToList();
            }
        }
    }

    /// <inheritdoc />
    public async Task<ScanResult> ScanAsync(ScanScope scope, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await RunExclusiveAsync(scope, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public Task<ScanResult> RequestScanAsync(ScanScope scope)
    {
        lock (_lock)
        {
            if (_pending is not null)
            {
                _pendingScope = _pendingScope!.Merge(scope);
                return _pending.Task;
            }

            _pending = new TaskCompletionSource<ScanResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pendingScope = scope;
            var task = _pending.Task;
            _ = PumpAsync();
            return task;
        }
    }

    /// <inheritdoc />
    public void Enqueue(string path)
    {
        var folder = _files.DirectoryExists(path) ? path : Path.GetDirectoryName(path);
        if (folder is not null)
        {
            _ = RequestScanAsync(ScanScope.ForFolders([folder]));
        }
    }

    /// <inheritdoc />
    public Task PauseAsync()
    {
        lock (_lock)
        {
            _resume ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (_active is null)
            {
                return Task.CompletedTask;
            }

            _parked ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return _parked.Task;
        }
    }

    /// <inheritdoc />
    public void Resume()
    {
        TaskCompletionSource? resume;
        lock (_lock)
        {
            resume = _resume;
            _resume = null;
            _parked = null;
        }

        resume?.TrySetResult();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _lifetime.Cancel();
        _lifetime.Dispose();
    }

    private async Task PumpAsync()
    {
        try
        {
            await _gate.WaitAsync(_lifetime.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException)
        {
            TaskCompletionSource<ScanResult>? abandoned;
            lock (_lock)
            {
                abandoned = _pending;
                _pending = null;
                _pendingScope = null;
            }

            abandoned?.TrySetCanceled();
            return;
        }

        ScanScope scope;
        TaskCompletionSource<ScanResult> completion;
        lock (_lock)
        {
            scope = _pendingScope!;
            completion = _pending!;
            _pending = null;
            _pendingScope = null;
        }

        try
        {
            completion.TrySetResult(await RunExclusiveAsync(scope, _lifetime.Token).ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            completion.TrySetCanceled();
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Library scan failed.");
            completion.TrySetException(exception);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<ScanResult> RunExclusiveAsync(ScanScope scope, CancellationToken cancellationToken)
    {
        var completion = new TaskCompletionSource<ScanResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = completion.Task.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        lock (_lock)
        {
            _active = completion;
            _activeScope = scope;
        }

        try
        {
            var result = await Task.Run(() => _collectionScanGate.RunAsync(() => RunOnceAsync(scope, cancellationToken), cancellationToken), CancellationToken.None).ConfigureAwait(false);
            completion.TrySetResult(result);
            return result;
        }
        catch (OperationCanceledException)
        {
            // Every run that started ends with Completed, so listeners (the strip, its announcements) reset.
            _progress.Complete(new ScanResult(ScanSkipReason.Interrupted));
            completion.TrySetCanceled();
            throw;
        }
        catch (Exception exception)
        {
            _progress.Complete(new ScanResult(ScanSkipReason.Interrupted));
            completion.TrySetException(exception);
            throw;
        }
        finally
        {
            TaskCompletionSource? parked;
            lock (_lock)
            {
                _active = null;
                parked = _parked;
            }

            parked?.TrySetResult();
            if (_progress.Current.Phase != ScanPhase.Idle)
            {
                _progress.Report(ScanProgressState.Idle);
            }
        }
    }

    private async Task WaitIfPausedAsync(CancellationToken cancellationToken)
    {
        Task wait;
        lock (_lock)
        {
            if (_resume is null)
            {
                return;
            }

            _parked?.TrySetResult();
            wait = _resume.Task;
        }

        await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<ScanSkipReason> CheckPreconditionsAsync()
    {
        if (!_storage.HasCollectionAccess)
        {
            return ScanSkipReason.NoAccess;
        }

        if (!_storage.IsMounted)
        {
            return ScanSkipReason.NotMounted;
        }

        if (!_reconciliation.IsComplete)
        {
            return ScanSkipReason.ReconciliationPending;
        }

        if (!await _appState.IsSetAsync(AppStateStore.AccessStepDone).ConfigureAwait(false))
        {
            return ScanSkipReason.FirstRunPending;
        }

        return ScanSkipReason.None;
    }

    private bool StorageStillAvailable(string libraryRoot)
    {
        return _storage.HasCollectionAccess && _storage.IsMounted && _files.DirectoryExists(libraryRoot);
    }

    private async Task<ScanResult> RunOnceAsync(ScanScope scope, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        using var pass = _files.BeginReadPass();
        await WaitIfPausedAsync(cancellationToken).ConfigureAwait(false);
        var skip = await CheckPreconditionsAsync().ConfigureAwait(false);
        if (skip != ScanSkipReason.None)
        {
            _logger.LogInformation("Library scan skipped: {Reason}.", skip);
            return new ScanResult(skip);
        }

        var libraryRoot = Path.GetFullPath(CollectionPaths.Library(_storage.CollectionRoot)).TrimEnd(Path.DirectorySeparatorChar);
        if (!_files.DirectoryExists(libraryRoot))
        {
            return new ScanResult(ScanSkipReason.LibraryUnavailable);
        }

        var roots = scope.Roots(libraryRoot);
        if (_covers is not null)
            await _covers.ReconcileFolderCoversAsync(roots, cancellationToken).ConfigureAwait(false);
        var database = _writer.Database;
        await ForgetEarlierRejectionsAsync().ConfigureAwait(false);
        var unsupportedBefore = await database.ReadAsync(UnsupportedStamp, cancellationToken).ConfigureAwait(false);
        var (snapshot, skips, missing, totalFiles, excluded) = await database.ReadAsync(c => LoadSnapshot(c, roots), cancellationToken).ConfigureAwait(false);
        var isFirstScan = scope.IsFull && totalFiles == 0;
        _progress.Report(new ScanProgressState(ScanPhase.Checking, 0, 0, isFirstScan));

        Dictionary<string, DiskEntry> disk;
        HashSet<string> folders;
        IReadOnlyList<string> unlisted;
        try
        {
            (disk, folders, unlisted) = Walk(roots, excluded);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(exception, "Library folder cannot be listed; scan skipped.");
            var unavailable = new ScanResult(ScanSkipReason.LibraryUnavailable);
            _progress.Complete(unavailable);
            return unavailable;
        }

        lock (_lock)
        {
            if (scope.IsFull)
            {
                _knownFolders = folders;
            }
            else
            {
                _knownFolders.UnionWith(folders);
            }
        }

        var toRead = new List<string>();
        var recheck = new List<FileSnapshot>();
        var returned = new List<long>();
        foreach (var (path, entry) in disk)
        {
            if (snapshot.TryGetValue(path, out var known))
            {
                if (known.Size == entry.Size && known.Mtime == entry.Mtime)
                {
                    if (known.TechRecheck) recheck.Add(known);
                    if (known.State == "missing" || known.WaitingForAnalysis)
                    {
                        returned.Add(known.Id);
                    }

                    continue;
                }

                // The path now holds bytes already rejected: no need to read them again.
                if (skips.TryGetValue(path, out var rejectedHere) && rejectedHere == entry)
                {
                    continue;
                }

                toRead.Add(path);
            }
            else if (!(skips.TryGetValue(path, out var skipped) && skipped == entry))
            {
                toRead.Add(path);
            }
        }

        toRead.Sort(NaturalComparer.Instance);
        var disappeared = snapshot.Values
            .Where(f => f.State == "published" && !disk.ContainsKey(f.Path) && !unlisted.Any(u => CollectionPaths.IsInside(f.Path, u)))
            .ToList();
        var vanished = disappeared.Select(f => f.Id).ToHashSet();
        var candidates = disappeared.Concat(missing.Where(m => !snapshot.ContainsKey(m.Path) || snapshot[m.Path].State == "missing"))
            .DistinctBy(f => f.Id)
            .GroupBy(f => f.Size)
            .ToDictionary(g => g.Key, g => g.ToList());

        // Changed files of tracks in the trash: only their bytes tell the file that was sent there from another one.
        var trashed = toRead.Exists(snapshot.ContainsKey)
            ? (await database.ReadAsync(c => c.Query(
                "SELECT tf.file_id FROM track t JOIN track_file tf ON tf.track_id = t.id WHERE t.state = 'trashed'", r => r.GetInt64(0)), cancellationToken).ConfigureAwait(false)).ToHashSet()
            : [];

        try
        {
            return await ApplyAsync().ConfigureAwait(false);
        }
        catch (StorageLostException)
        {
            _logger.LogWarning("Storage went away during the scan; the rest of the pass is dropped.");
            var interrupted = new ScanResult(ScanSkipReason.Interrupted);
            _progress.Complete(interrupted);
            return interrupted;
        }

        async Task<ScanResult> ApplyAsync()
        {
            if (returned.Count > 0)
            {
                var back = await _writer.ExecuteAsync(c => { EnsureAvailable(libraryRoot); return MarkPublished(c, returned); }, cancellationToken).ConfigureAwait(false);
                _events.Raise(new LibraryChange(back, LibraryChangeKind.Added));
            }

            var added = 0;
            var updated = await RecheckAsync(recheck, cancellationToken).ConfigureAwait(false);
            var rejected = 0;
            var processed = 0;
            var claimed = new HashSet<long>();
            var folderCovers = new ConcurrentDictionary<string, FolderArtwork?>(StringComparer.Ordinal);
            if (toRead.Count > 0)
            {
                _progress.Report(new ScanProgressState(ScanPhase.Reading, 0, toRead.Count, isFirstScan));
            }

            foreach (var batch in toRead.Chunk(_options.BatchSize))
            {
                cancellationToken.ThrowIfCancellationRequested();
                await WaitIfPausedAsync(cancellationToken).ConfigureAwait(false);
                var items = new ReadItem?[batch.Length];
                await Parallel.ForEachAsync(
                    Enumerable.Range(0, batch.Length),
                    new ParallelOptions { MaxDegreeOfParallelism = _options.TagReadParallelism, CancellationToken = cancellationToken },
                    (i, _) =>
                    {
                        items[i] = ReadOne(batch[i], disk[batch[i]], folderCovers);
                        return ValueTask.CompletedTask;
                    }).ConfigureAwait(false);

                var requests = new List<IndexRequest>();
                var skipRows = new List<(string Path, DiskEntry Entry, string Code, string Format)>();
                var retired = new List<long>();
                var covers = new HashSet<string>(StringComparer.Ordinal);
                foreach (var item in items)
                {
                    if (item is null)
                    {
                        continue;
                    }

                    if (item.Sniff.Status != SniffStatus.Supported)
                    {
                        var code = item.Sniff.Status switch
                        {
                            SniffStatus.Unsupported => LibraryCodes.Unsupported,
                            SniffStatus.NotAudio => "not-audio",
                            _ => LibraryCodes.Unreadable,
                        };
                        if (item.Sniff.Status != SniffStatus.NotAudio)
                        {
                            _logger.LogInformation("{Code} {Reason}: {Path}", code, item.Sniff.Reason, item.Path);
                            rejected++;
                        }

                        // A read error says nothing about the bytes: the row keeps the file in the report of broken files, and its stamp
                        // never matches, so the next scan reads the file again.
                        skipRows.Add((item.Path, item.Sniff.IoError ? item.Entry with { Mtime = -1 } : item.Entry, code, item.Sniff.Codec));
                        if (!item.Sniff.IoError && snapshot.TryGetValue(item.Path, out var replaced) && replaced.State == "published")
                        {
                            // The indexed audio was replaced in place by a file the library does not accept: that copy is gone.
                            retired.Add(replaced.Id);
                        }

                        continue;
                    }

                    long? replaces = null;
                    string? sha = null;
                    var atPath = snapshot.GetValueOrDefault(item.Path);
                    if ((atPath is null || atPath.State == "missing") && candidates.TryGetValue(item.Entry.Size, out var sameSize))
                    {
                        var open = sameSize.Where(c => !claimed.Contains(c.Id)).ToList();
                        FileSnapshot? match = null;
                        if (open.Any(c => c.Sha256 is not null))
                        {
                            sha ??= TryHash(item.Path);
                            match = open.FirstOrDefault(c => c.Sha256 is not null && c.Sha256 == sha);
                        }

                        string[] digests = [item.Tags!.Digest(), item.Tags.EarlierDigest()];
                        match ??= open.FirstOrDefault(c => c.Sha256 is null && c.Mtime == item.Entry.Mtime && digests.Contains(c.TagDigest));
                        if (match is not null)
                        {
                            claimed.Add(match.Id);
                            vanished.Remove(match.Id);
                            replaces = match.Id;
                        }
                    }

                    if (sha is null && atPath is { Sha256: { } before } && atPath.Size == item.Entry.Size && trashed.Contains(atPath.Id) && TryHash(item.Path) == before)
                    {
                        sha = before;
                    }

                    if (item.Tags!.Artwork is { } artwork)
                    {
                        covers.Add(artwork.Sha256);
                    }

                    if (item.FolderArtwork is { } folderCover)
                    {
                        covers.Add(folderCover.Artwork.Sha256);
                    }

                    requests.Add(new IndexRequest(
                        new FileFacts(item.Path, item.Entry.Size, item.Entry.Mtime, item.Sniff, item.FolderArtwork),
                        item.Tags!,
                        sha,
                        Provenance.LocalScan,
                        replaces,
                        vanished));
                }

                var outcomes = await WriteBatchAsync(libraryRoot, requests, skipRows, retired, cancellationToken).ConfigureAwait(false);
                added += outcomes.Count(o => o.Kind == IndexOutcomeKind.NewTrack);
                updated += requests.Count(r => snapshot.ContainsKey(r.Facts.Path));
                processed += batch.Length;
                _thumbnails.Enqueue(covers);
                _progress.Report(new ScanProgressState(ScanPhase.Reading, processed, toRead.Count, isFirstScan));
            }

            cancellationToken.ThrowIfCancellationRequested();
            await AttachNewFolderCoversAsync(libraryRoot, toRead, folderCovers, cancellationToken).ConfigureAwait(false);
            if (!StorageStillAvailable(libraryRoot))
            {
                _logger.LogWarning("Storage went away during the scan; nothing is marked missing.");
                var interrupted = new ScanResult(ScanSkipReason.Interrupted, added, updated, 0, rejected, toRead.Count > 0);
                _progress.Complete(interrupted);
                return interrupted;
            }

            var unclaimed = disappeared.Where(f => !claimed.Contains(f.Id)).ToList();
            // A path that differs from a listed one only by case was renamed: shared storage ignores case, so the old path still opens.
            var listedAnyCase = disk.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var lost = unclaimed.Where(f => listedAnyCase.Contains(f.Path) || !StillResolves(f.Path)).ToList();
            if (lost.Count < unclaimed.Count)
            {
                _logger.LogWarning("The folder listing left out {Count} files that still open by their path; they stay in the library.", unclaimed.Count - lost.Count);
            }

            var goneSkips = skips.Keys.Where(p => !disk.ContainsKey(p) && !unlisted.Any(u => CollectionPaths.IsInside(p, u))).ToList();
            if (lost.Count > 0 || goneSkips.Count > 0)
            {
                var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
                var missingTracks = await _writer.ExecuteAsync(c =>
                {
                    EnsureAvailable(libraryRoot);
                    // A publication can replace a document between this pass's directory listing and its commit.
                    var lostIds = lost.Select(file => file.Id).ToList();
                    if (lostIds.Count > 0)
                    {
                        var (list, parameters) = Sql.InList(lostIds);
                        var current = c.Query($"SELECT id,path,size,mtime,sha256 FROM file WHERE id IN {list}",
                            r => (Id: r.GetInt64(0), Path: r.GetString(1), Size: r.GetInt64(2), Mtime: r.GetInt64(3), Sha: r.GetStringOrNull(4)),
                            parameters).ToHashSet();
                        lostIds = lost.Where(file => current.Contains((file.Id, file.Path, file.Size, file.Mtime, file.Sha256)))
                            .Select(file => file.Id).ToList();
                    }
                    return MarkMissing(c, lostIds, goneSkips, now);
                }, cancellationToken).ConfigureAwait(false);
                _events.Raise(new LibraryChange(missingTracks, LibraryChangeKind.Missing));
            }

            if (scope.IsFull)
            {
                await SyncInboxUnsupportedAsync(cancellationToken).ConfigureAwait(false);
            }

            // The rule «Сборник без признака» over the whole library: a query of the facts kept in the database, no file is opened.
            await AssembleAsync(null, cancellationToken).ConfigureAwait(false);
            await CreditsPassAsync(cancellationToken).ConfigureAwait(false);

            // «Неподдерживаемые форматы» changes without any track: the open report learns it from its own event.
            if (await database.ReadAsync(UnsupportedStamp, cancellationToken).ConfigureAwait(false) != unsupportedBefore)
            {
                _events.RaiseUnsupported();
            }

            var result = new ScanResult(ScanSkipReason.None, added, updated, lost.Count, rejected, toRead.Count > 0);
            await HashPassAsync(roots, isFirstScan, cancellationToken).ConfigureAwait(false);
            await FactsPassAsync(cancellationToken).ConfigureAwait(false);
            _logger.LogInformation(
                "Library scan done: {Added} new tracks, {Updated} changed files, {Missing} missing, {Rejected} rejected in {ElapsedMs} ms.",
                added, updated, lost.Count, rejected, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            _progress.Complete(result);
            return result;
        }
    }

    // Files left out by the rules of an earlier version are read once more. The rows stay until then: they name the files in the reports.
    private async Task ForgetEarlierRejectionsAsync()
    {
        if (await _appState.GetAsync(AppStateStore.RejectionRules).ConfigureAwait(false) == RejectionRules)
        {
            return;
        }

        await _writer.ExecuteAsync(c =>
        {
            c.Execute("UPDATE scan_skip SET mtime = -1");
            c.Execute("INSERT OR REPLACE INTO app_state (key, value) VALUES (@k, @v)", ("@k", AppStateStore.RejectionRules), ("@v", RejectionRules));
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Asks storage for one file by its path. The Android document provider can list every folder empty while each file still opens, so a file
    /// missing from the listing is lost only when this lookup does not find it either; a failed lookup proves nothing and keeps the file.
    /// </summary>
    /// <param name="path">
    /// Absolute path of a file the listing did not return.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the file is still there or the lookup failed.
    /// </returns>
    private bool StillResolves(string path)
    {
        try
        {
            return _files.FileExists(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(exception, "File lookup failed, the file is kept: {Path}", path);
            return true;
        }
    }

    private void EnsureAvailable(string libraryRoot)
    {
        if (!StorageStillAvailable(libraryRoot))
        {
            throw new StorageLostException();
        }
    }

    private async Task<IReadOnlyList<IndexOutcome>> WriteBatchAsync(
        string libraryRoot,
        IReadOnlyList<IndexRequest> requests,
        IReadOnlyList<(string Path, DiskEntry Entry, string Code, string Format)> skipRows,
        IReadOnlyList<long> retired,
        CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
        List<long> missingTracks = [];
        IReadOnlyList<long> assembled = [];
        var outcomes = await _writer.ExecuteAsync(c =>
        {
            EnsureAvailable(libraryRoot);
            missingTracks = [];
            var albums = CompilationAssembly.AlbumsOf(c, requests);
            var result = new List<IndexOutcome>(requests.Count);
            foreach (var request in requests)
            {
                if (_reservations.IsReserved(request.Facts.Path) || c.Scalar<long>(
                    $"SELECT EXISTS(SELECT 1 FROM ({ExcludedPaths}) WHERE path=@path)", ("@path", request.Facts.Path)) != 0)
                {
                    // Reserved by the publisher since the listing: the publisher indexes it itself.
                    continue;
                }

                result.Add(LibraryIndexer.Index(c, request, now));
                c.Execute("DELETE FROM scan_skip WHERE path = @p", ("@p", request.Facts.Path));
                c.Execute("DELETE FROM unsupported_file WHERE path = @p", ("@p", request.Facts.Path));
            }

            foreach (var (path, entry, code, format) in skipRows)
            {
                c.Execute(
                    "INSERT INTO scan_skip (path, size, mtime, code) VALUES (@p, @s, @m, @c) ON CONFLICT (path) DO UPDATE SET size = excluded.size, mtime = excluded.mtime, code = excluded.code",
                    ("@p", path), ("@s", entry.Size), ("@m", entry.Mtime), ("@c", code));
                RecordUnsupported(c, path, code == LibraryCodes.Unsupported ? format : null, entry, now);
            }

            if (retired.Count > 0)
            {
                missingTracks = MarkMissing(c, retired, [], now);
            }

            assembled = CompilationAssembly.Assemble(c, albums, now);
            return result;
        }, cancellationToken).ConfigureAwait(false);
        LibraryIndexer.RaiseEvents(_events, outcomes);
        LibraryIndexer.RaiseAssembled(_events, assembled);
        if (missingTracks.Count > 0)
        {
            _events.Raise(new LibraryChange(missingTracks, LibraryChangeKind.Missing));
        }

        return outcomes;
    }

    private async Task<int> RecheckAsync(List<FileSnapshot> files, CancellationToken token)
    {
        var count = 0;
        foreach (var batch in files.Chunk(_options.BatchSize))
        {
            await WaitIfPausedAsync(token).ConfigureAwait(false);
            var results = new List<(FileSnapshot File, int? Bitrate, long? Duration)>();
            foreach (var file in batch)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    using var stream = _files.OpenRead(file.Path);
                    var measured = Mp3Header.Measure(stream, token);
                    results.Add((file, measured.Bitrate, measured.DurationMs));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning("MP3 recheck deferred ({ErrorType}).", ex.GetType().Name);
                }
            }

            var tracks = await _writer.ExecuteAsync(c =>
            {
                var changed = new List<long>();
                foreach (var (file, bitrate, duration) in results)
                {
                    if (c.Execute("""
                        UPDATE file SET bitrate=@rate, duration_ms=coalesce(@duration,duration_ms), tech_recheck=0
                        WHERE id=@id AND path=@path AND size=@size AND mtime=@mtime AND tech_recheck=1
                        """, ("@rate", bitrate), ("@duration", duration), ("@id", file.Id), ("@path", file.Path),
                        ("@size", file.Size), ("@mtime", file.Mtime)) > 0)
                    {
                        changed.Add(file.Id);
                        if (duration != null)
                            c.Execute("""
                                UPDATE recording SET duration_ms=@duration WHERE id IN (
                                    SELECT t.recording_id FROM track t JOIN track_file tf ON tf.track_id=t.id
                                    WHERE tf.file_id=@id AND tf.is_primary=1)
                                """, ("@duration", duration), ("@id", file.Id));
                    }
                }
                count += changed.Count;
                if (changed.Count == 0) return new List<long>();
                var (list, parameters) = Sql.InList(changed);
                return c.Query($"SELECT DISTINCT track_id FROM track_file WHERE file_id IN {list}", r => r.GetInt64(0), parameters);
            }, token).ConfigureAwait(false);
            if (tracks.Count > 0) _events.Raise(new LibraryChange(tracks, LibraryChangeKind.Updated));
        }
        return count;
    }

    /// <inheritdoc />
    public async Task NameFilesAsync(IReadOnlyList<long> trackIds)
    {
        if (trackIds.Count is 0 or > MostNamedAtOnce)
        {
            return;
        }

        var (list, parameters) = Sql.InList(trackIds);
        var files = await _writer.Database.ReadAsync(c => c.Query(
            $"""
            SELECT DISTINCT f.id, f.path, f.size, f.mtime FROM track_file tf JOIN file f ON f.id = tf.file_id
            WHERE tf.track_id IN {list} AND f.sha256 IS NULL AND f.publish_state = 'published'
            """, r => (Id: r.GetInt64(0), Path: r.GetString(1), Stamp: new FileStamp(r.GetInt64(2), r.GetInt64(3))), parameters)).ConfigureAwait(false);
        foreach (var file in files)
        {
            try
            {
                await ScannedBytes.NameAsync(_writer, _events, _files, _tags, _time, file.Id, file.Path, file.Stamp, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _logger.LogDebug(exception, $"Hashing failed, the hash stays empty: {file.Path}");
            }
        }
    }

    private async Task HashPassAsync(IReadOnlyList<string> roots, bool isFirstScan, CancellationToken cancellationToken)
    {
        var pending = await _writer.Database.ReadAsync(
            c => LoadFiles(c, roots, "sha256 IS NULL AND publish_state = 'published'"),
            cancellationToken).ConfigureAwait(false);
        if (pending.Count == 0)
        {
            return;
        }

        _progress.Report(new ScanProgressState(ScanPhase.Hashing, 0, pending.Count, isFirstScan));
        var done = 0;
        foreach (var file in pending)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await WaitIfPausedAsync(cancellationToken).ConfigureAwait(false);
            lock (_lock)
            {
                if (_pending is not null)
                {
                    // Another scan is waiting: hashing resumes in it, the remaining files keep sha256 = NULL.
                    return;
                }
            }

            try
            {
                await ScannedBytes.NameAsync(_writer, _events, _files, _tags, _time, file.Id, file.Path, new FileStamp(file.Size, file.Mtime), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _logger.LogDebug(exception, "Hashing failed, the hash stays empty: {Path}", file.Path);
            }

            _progress.Report(new ScanProgressState(ScanPhase.Hashing, ++done, pending.Count, isFirstScan));
        }
    }

    private async Task AssembleAsync(IReadOnlyCollection<string>? albums, CancellationToken cancellationToken)
    {
        var moved = await _writer.ExecuteAsync(
            c => CompilationAssembly.Assemble(c, albums, _time.GetUtcNow().ToUnixTimeMilliseconds()),
            cancellationToken).ConfigureAwait(false);
        if (moved.Count > 0)
        {
            _logger.LogInformation("Compilations without a flag: {Tracks} tracks changed their album.", moved.Count);
        }

        LibraryIndexer.RaiseAssembled(_events, moved);
    }

    /// <summary>
    /// Reads, once, the tag facts of the files indexed before the library kept them. What is read
    /// is saved batch by batch, so a pass cut off by a kill goes on where it stopped; a file that cannot be read now is tried again by
    /// the next pass, and the album it is in waits for it.
    /// </summary>
    private async Task FactsPassAsync(CancellationToken cancellationToken)
    {
        var tried = new HashSet<long>();
        while (true)
        {
            var pending = await _writer.Database.ReadAsync(
                c => c.Query(
                    "SELECT id, path, size, mtime FROM file WHERE facts_read_at IS NULL AND publish_state = 'published' ORDER BY id LIMIT @n",
                    r => new FileSnapshot(r.GetInt64(0), r.GetString(1), r.GetInt64(2), r.GetInt64(3), null, null, "published"),
                    ("@n", _options.BatchSize + tried.Count)),
                cancellationToken).ConfigureAwait(false);
            var batch = pending.Where(f => !tried.Contains(f.Id)).Take(_options.BatchSize).ToList();
            if (batch.Count == 0)
            {
                return;
            }

            cancellationToken.ThrowIfCancellationRequested();
            await WaitIfPausedAsync(cancellationToken).ConfigureAwait(false);
            lock (_lock)
            {
                if (_pending is not null)
                {
                    // Another scan is waiting: the facts pass goes on after it.
                    return;
                }
            }

            var read = new TagFacts?[batch.Count];
            await Parallel.ForEachAsync(
                Enumerable.Range(0, batch.Count),
                new ParallelOptions { MaxDegreeOfParallelism = _options.TagReadParallelism, CancellationToken = cancellationToken },
                (i, _) =>
                {
                    read[i] = TagFacts.TryRead(_tags, batch[i].Path);
                    return ValueTask.CompletedTask;
                }).ConfigureAwait(false);
            tried.UnionWith(batch.Select(f => f.Id));

            var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
            var moved = await _writer.ExecuteAsync(
                c =>
                {
                    var albums = new HashSet<string>(StringComparer.Ordinal);
                    for (var i = 0; i < batch.Count; i++)
                    {
                        if (read[i] is not { } facts)
                        {
                            continue;
                        }

                        // A file that changed since it was listed is read again by the scan that indexes it.
                        albums.UnionWith(CompilationAssembly.WriteFacts(c, batch[i].Id, batch[i].Size, batch[i].Mtime, facts, now));
                    }

                    albums.Remove("");
                    return CompilationAssembly.Assemble(c, albums, now);
                },
                cancellationToken).ConfigureAwait(false);
            LibraryIndexer.RaiseAssembled(_events, moved);
        }
    }

    /// <summary>
    /// Finds, once, the artists of the joint credits indexed before the library told them apart. Each portion is saved with its decisions,
    /// so a pass cut off by a kill goes on where it stopped. Only the tags of credits that may be joint ones are read; no file is written.
    /// A credit whose files are gone or cannot be read waits for the pass after they are back.
    /// </summary>
    private async Task CreditsPassAsync(CancellationToken cancellationToken)
    {
        var after = 0L;
        while (await _writer.Database.ReadAsync(c => JointCredits.Pending(c, after, CreditsPortion), cancellationToken).ConfigureAwait(false) is { Count: > 0 } portion)
        {
            after = portion[^1].Id;
            cancellationToken.ThrowIfCancellationRequested();
            await WaitIfPausedAsync(cancellationToken).ConfigureAwait(false);
            var named = new ConcurrentBag<ArtistRef>();
            var unread = new ConcurrentBag<long>(portion.Where(artist => artist.Away).Select(artist => artist.Id));
            await Parallel.ForEachAsync(
                portion.Where(artist => artist.Path is not null),
                new ParallelOptions { MaxDegreeOfParallelism = _options.TagReadParallelism, CancellationToken = cancellationToken },
                (artist, _) =>
                {
                    if (!TryReadCredit(artist.Path!, artist.Name, out var credit))
                    {
                        unread.Add(artist.Id);
                    }
                    else if (credit is not null)
                    {
                        named.Add(credit);
                    }

                    return ValueTask.CompletedTask;
                }).ConfigureAwait(false);
            await _writer.ExecuteAsync(c => JointCredits.Take(c, portion.Select(artist => artist.Id), named.OrderBy(credit => credit.Name, StringComparer.Ordinal), unread.ToHashSet()),
                cancellationToken).ConfigureAwait(false);
        }
    }

    // The artists a file names behind the credit, for its track or for its album; false when the file cannot be read now.
    private bool TryReadCredit(string path, string name, out ArtistRef? credit)
    {
        credit = null;
        try
        {
            var sniff = _tags.Sniff(path);
            if (sniff.Status != SniffStatus.Supported)
            {
                return !sniff.IoError;
            }

            var tags = _tags.Read(path, sniff, withArtwork: false);
            var credits = TrackDescriptor.From(path, tags);
            credit = credits.Artists.Append(credits.AlbumArtist).FirstOrDefault(credit => credit.Parts.Count > 1 && credit.NameNorm == NameNormalizer.Normalize(name));
            return !tags.ReadInterrupted;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private string? TryHash(string path)
    {
        try
        {
            return _files.ComputeSha256(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(exception, "File could not be hashed: {Path}", path);
            return null;
        }
    }

    private ReadItem? ReadOne(string path, DiskEntry entry, ConcurrentDictionary<string, FolderArtwork?> folderCovers)
    {
        try
        {
            var sniff = _tags.Sniff(path);
            if (sniff.Status != SniffStatus.Supported)
            {
                // Gone since the listing: nothing to record.
                return sniff.IoError && !StillResolves(path) ? null : new ReadItem(path, entry, sniff, null, null);
            }

            var tags = _tags.Read(path, sniff);
            if (tags.ReadInterrupted)
            {
                // The tags are only a part of what is written there: the names and marks of the track are not taken from them.
                return StillResolves(path) ? new ReadItem(path, entry, SniffResult.Damaged("The tags could not be read.") with { IoError = true }, null, null) : null;
            }

            var folder = Path.GetDirectoryName(path)!;
            var cover = folderCovers.GetOrAdd(folder, FindFolderArtwork);
            return new ReadItem(path, entry, sniff, tags, cover);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new ReadItem(path, entry, SniffResult.Damaged(exception.Message) with { IoError = true }, null, null);
        }
    }

    /// <summary>
    /// Gives the tracks of a folder the cover image that was added or replaced there. The audio files did not change, so they are not
    /// read again; without this an album would keep its placeholder until one of its files changed.
    /// </summary>
    /// <param name="libraryRoot">
    /// The library folder.
    /// </param>
    /// <param name="toRead">
    /// The new and changed paths of this pass; an image among them is new or changed.
    /// </param>
    /// <param name="folderCovers">
    /// The folder covers found by this pass.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels the work.
    /// </param>
    /// <returns>
    /// A task that completes when the tracks carry their folder cover.
    /// </returns>
    private async Task AttachNewFolderCoversAsync(string libraryRoot, IReadOnlyList<string> toRead,
        ConcurrentDictionary<string, FolderArtwork?> folderCovers, CancellationToken cancellationToken)
    {
        var folders = toRead.Where(FolderCoverFile.IsCover).Select(Path.GetDirectoryName).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        foreach (var folder in folders)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (folderCovers.GetOrAdd(folder, FindFolderArtwork) is not { } cover)
            {
                continue;
            }

            var tracks = await _writer.ExecuteAsync(c =>
            {
                EnsureAvailable(libraryRoot);
                return LibraryIndexer.AttachFolderArtwork(c, folder, cover);
            }, cancellationToken).ConfigureAwait(false);
            if (tracks.Count == 0)
            {
                continue;
            }

            _logger.LogInformation("Folder cover {Path} given to {Tracks} tracks.", cover.Path, tracks.Count);
            _thumbnails.Enqueue([cover.Artwork.Sha256]);
            _events.Raise(new LibraryChange(tracks, LibraryChangeKind.Updated));
        }
    }

    private FolderArtwork? FindFolderArtwork(string folder)
    {
        try
        {
            var files = _files.List(folder).Where(e => !e.IsDirectory && FolderCoverFile.IsCover(e.Path))
                .OrderBy(e => FolderCoverFile.Rank(e.Path))
                .ThenBy(e => e.Path, StringComparer.Ordinal)
                .ToList();
            foreach (var file in files)
            {
                if (_files.GetStamp(file.Path)?.Size > MaxCoverBytes)
                {
                    continue;
                }

                var bytes = _files.ReadBytes(file.Path);
                var image = ImageProbe.TryRead(bytes);
                if (image is null)
                {
                    _logger.LogWarning("{Code} Folder cover does not decode: {Path}", LibraryCodes.ArtworkBad, file.Path);
                    continue;
                }

                return new FolderArtwork(file.Path, new ArtworkFacts(Convert.ToHexStringLower(SHA256.HashData(bytes)), image.Mime, image.Width, image.Height));
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(exception, "Folder cover lookup failed in {Path}", folder);
        }

        return null;
    }

    private WalkResult Walk(IReadOnlyList<string> roots, IReadOnlySet<string> excluded)
    {
        var files = new Dictionary<string, DiskEntry>(StringComparer.Ordinal);
        var folders = new HashSet<string>(StringComparer.Ordinal);
        var unlisted = new List<string>();
        var stack = new Stack<string>();
        foreach (var root in roots)
        {
            if (_files.DirectoryExists(root))
            {
                stack.Push(root);
            }
        }

        var first = true;
        while (stack.Count > 0)
        {
            var folder = stack.Pop();
            folders.Add(folder);
            IReadOnlyList<StorageEntry> entries;
            try
            {
                entries = _files.List(folder);
            }
            catch (Exception exception) when (!first && exception is IOException or UnauthorizedAccessException)
            {
                // Not listed is not empty: nothing under this folder may be marked missing in this pass.
                _logger.LogWarning("Folder cannot be listed, its files are left as they are: {Path}", folder);
                unlisted.Add(folder);
                continue;
            }

            first = false;
            foreach (var entry in entries)
            {
                var name = Path.GetFileName(entry.Path);
                if (name.StartsWith('.') || (name.StartsWith("~syncthing~", StringComparison.Ordinal) && name.EndsWith(".tmp", StringComparison.Ordinal)))
                    continue;
                if (entry.IsDirectory)
                    stack.Push(entry.Path);
                else if (!excluded.Contains(entry.Path) && !_reservations.IsReserved(entry.Path))
                    files[entry.Path] = new DiskEntry(entry.Stamp.Size, entry.Stamp.MtimeMs);
            }
        }

        return new WalkResult(files, folders, unlisted);
    }

    // The files of unfinished swaps, whichever service swaps them: the service that does puts the library in order.
    private const string ExcludedPaths = "SELECT path FROM v_file_swap_scan_exclusion UNION " + Metadata.Enrichment.EnrichmentStore.UnfinishedSwapPaths;

    private static (Dictionary<string, FileSnapshot> Snapshot, Dictionary<string, DiskEntry> Skips, List<FileSnapshot> Missing, long Total, HashSet<string> Excluded) LoadSnapshot(
        SqliteConnection c, IReadOnlyList<string> roots)
    {
        var excluded = c.Query(ExcludedPaths, row => row.GetString(0)).ToHashSet(StringComparer.Ordinal);
        var snapshot = LoadFiles(c, roots, "1 = 1").Where(f => !excluded.Contains(f.Path)).ToDictionary(f => f.Path, StringComparer.Ordinal);
        var skips = new Dictionary<string, DiskEntry>(StringComparer.Ordinal);
        foreach (var root in roots)
        {
            foreach (var (path, entry) in c.Query(
                "SELECT path, size, mtime FROM scan_skip WHERE path = @root OR substr(path, 1, length(@prefix)) = @prefix",
                r => (r.GetString(0), new DiskEntry(r.GetInt64(1), r.GetInt64(2))),
                ("@root", root), ("@prefix", root + Path.DirectorySeparatorChar)))
            {
                skips[path] = entry;
            }
        }

        var missing = c.Query(
            "SELECT id, path, size, mtime, sha256, tag_digest, publish_state, 0, tech_recheck FROM file WHERE publish_state = 'missing'",
            ReadFile);
        var total = c.Scalar<long>("SELECT count(*) FROM file");
        return (snapshot, skips, missing, total, excluded);
    }

    private static List<FileSnapshot> LoadFiles(SqliteConnection c, IReadOnlyList<string> roots, string condition)
    {
        var result = new List<FileSnapshot>();
        foreach (var root in roots)
        {
            result.AddRange(c.Query(
                $"""
                SELECT id,path,size,mtime,sha256,tag_digest,publish_state,
                    EXISTS(SELECT 1 FROM file_analysis WHERE file_id=file.id AND waiting_file=1), tech_recheck
                FROM file WHERE ({condition}) AND substr(path, 1, length(@prefix)) = @prefix
                """,
                ReadFile,
                ("@prefix", root + Path.DirectorySeparatorChar)));
        }

        return result;
    }

    private static FileSnapshot ReadFile(SqliteDataReader r)
    {
        return new FileSnapshot(r.GetInt64(0), r.GetString(1), r.GetInt64(2), r.GetInt64(3), r.GetStringOrNull(4), r.GetStringOrNull(5), r.GetString(6), r.GetBoolean(7), r.GetBoolean(8));
    }

    private static List<long> MarkPublished(SqliteConnection c, IReadOnlyList<long> fileIds)
    {
        var (list, parameters) = Sql.InList(fileIds);
        c.Execute($"UPDATE file SET publish_state = 'published', missing_since = NULL WHERE id IN {list}", parameters);
        return c.Query($"SELECT DISTINCT track_id FROM track_file WHERE file_id IN {list}", r => r.GetInt64(0), parameters);
    }

    private static List<long> MarkMissing(SqliteConnection c, IReadOnlyList<long> fileIds, IReadOnlyList<string> goneSkips, long now)
    {
        foreach (var path in goneSkips)
        {
            c.Execute("DELETE FROM scan_skip WHERE path = @p", ("@p", path));
            c.Execute("DELETE FROM unsupported_file WHERE path = @p", ("@p", path));
        }

        if (fileIds.Count == 0)
        {
            return [];
        }

        var (list, parameters) = Sql.InList(fileIds);
        c.Execute(
            $"UPDATE file SET publish_state = 'missing', missing_since = @now WHERE id IN {list} AND publish_state = 'published'",
            [.. parameters, ("@now", now)]);
        return c.Query(
            $"""
            SELECT DISTINCT tf.track_id FROM track_file tf
            WHERE tf.file_id IN {list} AND NOT EXISTS (
                SELECT 1 FROM track_file other JOIN file f ON f.id = other.file_id
                WHERE other.track_id = tf.track_id AND f.publish_state = 'published')
            """,
            r => r.GetInt64(0),
            parameters);
    }

    /// <summary>
    /// Keeps the row of «Неподдерживаемые форматы» for a file of the collection: written for a container the library does not take,
    /// removed for anything else at that path.
    /// </summary>
    private static void RecordUnsupported(SqliteConnection c, string path, string? format, DiskEntry entry, long now)
    {
        if (format is null)
        {
            c.Execute("DELETE FROM unsupported_file WHERE path = @p", ("@p", path));
            return;
        }

        c.Execute(
            """
            INSERT INTO unsupported_file (path, container, size, mtime, seen_at) VALUES (@p, @c, @s, @m, @now)
            ON CONFLICT (path) DO UPDATE SET container = excluded.container, size = excluded.size, mtime = excluded.mtime
            """,
            ("@p", path), ("@c", format), ("@s", entry.Size), ("@m", entry.Mtime), ("@now", now));
    }

    /// <summary>
    /// Looks at <c>Inbox/</c> for files the import leaves there because their container is not taken: they are listed in
    /// «Неподдерживаемые форматы» with their path in <c>Inbox/</c>, and drop out once they are gone. Nothing is moved or published.
    /// </summary>
    private async Task SyncInboxUnsupportedAsync(CancellationToken cancellationToken)
    {
        var inbox = Path.GetFullPath(CollectionPaths.Inbox(_storage.CollectionRoot)).TrimEnd(Path.DirectorySeparatorChar);
        if (!_files.DirectoryExists(inbox))
        {
            // The whole Inbox was deleted: its rows go only when the volume is there and readable, never on a storage that went away.
            if (_storage.HasCollectionAccess && _files.DirectoryExists(Path.GetFullPath(CollectionPaths.Library(_storage.CollectionRoot))))
            {
                var inboxPrefix = inbox + Path.DirectorySeparatorChar;
                await _writer.ExecuteAsync(c => c.Execute(
                    "DELETE FROM unsupported_file WHERE substr(path, 1, length(@prefix)) = @prefix", ("@prefix", inboxPrefix)), cancellationToken)
                    .ConfigureAwait(false);
            }

            return;
        }

        Dictionary<string, DiskEntry> disk;
        IReadOnlyList<string> unlisted;
        try
        {
            (disk, _, unlisted) = Walk([inbox], new HashSet<string>(StringComparer.Ordinal));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(exception, "Inbox cannot be listed; its unsupported files are left as they are.");
            return;
        }

        var prefix = inbox + Path.DirectorySeparatorChar;
        var known = await _writer.Database.ReadAsync(c => c.Query(
            "SELECT path, size, mtime FROM unsupported_file WHERE substr(path, 1, length(@prefix)) = @prefix",
            r => (Path: r.GetString(0), Entry: new DiskEntry(r.GetInt64(1), r.GetInt64(2))), ("@prefix", prefix))
            .ToDictionary(row => row.Path, row => row.Entry, StringComparer.Ordinal), cancellationToken).ConfigureAwait(false);
        var found = new List<(string Path, DiskEntry Entry, string? Format)>();
        foreach (var (path, entry) in disk)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (known.TryGetValue(path, out var seen) && seen == entry)
            {
                continue;
            }

            var sniff = _tags.Sniff(path);
            if (sniff.IoError)
            {
                continue;
            }

            if (sniff.Status == SniffStatus.Unsupported || known.ContainsKey(path))
            {
                found.Add((path, entry, sniff.Status == SniffStatus.Unsupported ? sniff.Codec : null));
            }
        }

        var gone = known.Keys.Where(p => !disk.ContainsKey(p) && !unlisted.Any(u => CollectionPaths.IsInside(p, u))).ToList();
        if (found.Count == 0 && gone.Count == 0)
        {
            return;
        }

        var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
        await _writer.ExecuteAsync(c =>
        {
            foreach (var (path, entry, format) in found)
            {
                RecordUnsupported(c, path, format, entry, now);
            }

            foreach (var path in gone)
            {
                c.Execute("DELETE FROM unsupported_file WHERE path = @p", ("@p", path));
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The content of «Неподдерживаемые форматы» as one value, to tell whether a scan changed it (the table is small).
    /// </summary>
    private static string UnsupportedStamp(SqliteConnection c) => c.Scalar<string>(
        """
        SELECT coalesce(group_concat(path || '|' || container || '|' || size || '|' || mtime, char(10)), '')
        FROM (SELECT path, container, size, mtime FROM unsupported_file ORDER BY path)
        """) ?? "";

    private readonly record struct DiskEntry(long Size, long Mtime);

    private sealed record WalkResult(Dictionary<string, DiskEntry> Files, HashSet<string> Folders, IReadOnlyList<string> Unlisted);

    /// <summary>
    /// Access or the storage went away between the listing and a write; the write is rolled back.
    /// </summary>
    private sealed class StorageLostException : Exception
    {
    }

    private sealed record FileSnapshot(long Id, string Path, long Size, long Mtime, string? Sha256, string? TagDigest, string State, bool WaitingForAnalysis = false, bool TechRecheck = false);

    private sealed record ReadItem(string Path, DiskEntry Entry, SniffResult Sniff, TagSnapshot? Tags, FolderArtwork? FolderArtwork);
}
