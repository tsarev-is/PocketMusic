using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Background;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library.Import;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Metadata.CoverArt;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.Soulseek;

namespace PocketMusic.Core.Acquisition;

/// <summary>
/// Why the executor stopped its processes.
/// </summary>
public enum StopCause
{
    /// <summary>
    /// The system stopped the job because its network condition is gone (stop reason 7).
    /// </summary>
    Network,

    /// <summary>
    /// The system stopped the job for another reason and will run it again.
    /// </summary>
    System,
}

/// <summary>
/// Tuning of the executor.
/// </summary>
/// <param name="ProgressInterval">
/// How often the progress of a track is written.
/// </param>
/// <param name="SpaceCheckInterval">
/// How often the free space is checked during a download.
/// </param>
/// <param name="RetryDelay">
/// The pause before a transient error is retried (multiplied by the attempt).
/// </param>
/// <param name="MaxAttempts">
/// How many processes a track gets for transient errors and expired links.
/// </param>
/// <param name="StartupWait">
/// How long the executor waits for the start of the library (the reconciliation of publications) before it publishes.
/// </param>
public sealed record DownloadTuning(TimeSpan ProgressInterval, TimeSpan SpaceCheckInterval, TimeSpan RetryDelay, int MaxAttempts, TimeSpan StartupWait)
{
    /// <summary>
    /// Gets the values of the app.
    /// </summary>
    public static DownloadTuning Default { get; } = new(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), 3, TimeSpan.FromMinutes(2));
}

/// <summary>
/// The executor of the downloads: takes queued tracks from the database by processes (an album is one process), checks the
/// space, downloads into staging, checks the file, publishes it through the data safety protocol and imports it. Its state is
/// the database: the process may be killed at any moment and the next executor continues from the confirmed step.
/// </summary>
public sealed partial class DownloadRunner
{
    private readonly IDownloadEnrichment? _enrichment;
    private readonly Sources.YouTube.YouTubeMusicSearch? _trackSearch;
    private readonly DiscographyCovers? _covers;
    private readonly NetworkTracks.NetworkTrackFiles? _cached;
    // The jobs whose file could not be taken from the cache of the streams: they are downloaded, and wait for the network as any other.
    private readonly ConcurrentDictionary<long, bool> _untaken = new();
    private readonly DownloadCoverService? _downloadCovers;
    private readonly TagWriter? _tags;
    private readonly DownloadFileReplacement? _replacement;
    private readonly DownloadJobStore _store;
    private readonly IDownloadEngine _engine;
    private readonly IMediaVerifier _verifier;
    private readonly IPublishRequests _publish;
    private readonly IStorageAccess _storage;
    private readonly INetworkStatus _network;
    private readonly IDownloadFiles _files;
    private readonly IAppDirectories _directories;
    private readonly DownloadTuning _tuning;
    private readonly ILogger<DownloadRunner> _logger;
    private readonly Func<CancellationToken, Task>? _startupGate;
    // By reference: the permission and the progress of a transfer change inside its unit, and its hash with them.
    private readonly ConcurrentDictionary<DownloadUnit, UnitRun> _running = new(ReferenceEqualityComparer.Instance);
    private readonly Lock _lock = new();
    // One at a time copies a stream out of the cache: the press that queued the job, or the executor that runs it.
    private readonly SemaphoreSlim _taking = new(1, 1);
    private readonly SemaphoreSlim _recovery = new(1, 1);
    // Publication of a recording known by its source ID: one job at a time checks the collection and publishes (see PublishAsync).
    private readonly SemaphoreSlim _claim = new(1, 1);
    private ExecutorRun? _current;
    private StopCause? _lastStop;
    private readonly NetworkTracks.BackgroundCalm? _calm;
    private volatile bool _holds;
    private TaskCompletionSource _wake = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _planning;
    private volatile bool _idle;

    /// <summary>
    /// Creates the executor.
    /// </summary>
    /// <param name="store">
    /// The jobs.
    /// </param>
    /// <param name="engine">
    /// The extractor processes.
    /// </param>
    /// <param name="verifier">
    /// The decoder check.
    /// </param>
    /// <param name="publish">
    /// The publication protocol.
    /// </param>
    /// <param name="storage">
    /// The access to the collection.
    /// </param>
    /// <param name="network">
    /// The network now.
    /// </param>
    /// <param name="files">
    /// Staging operations.
    /// </param>
    /// <param name="directories">
    /// Private folders of the app.
    /// </param>
    /// <param name="logger">
    /// Log.
    /// </param>
    /// <param name="tuning">
    /// Tuning, or the values of the app.
    /// </param>
    /// <param name="startupGate">
    /// Waits for the start of the library (the reconciliation of the publication journal) before staged files are published.
    /// </param>
    /// <param name="downloadCovers">
    /// Prepares the album artwork that is committed with the audio.
    /// </param>
    /// <param name="trackSearch">
    /// The recording lookup used by single-track edition downloads.
    /// </param>
    /// <param name="cached">
    /// The whole files of network tracks the radio and the mixes have played.
    /// </param>
    /// <param name="calm">
    /// When the downloads of subscriptions may work; without it always.
    /// </param>
    public DownloadRunner(DownloadJobStore store, IDownloadEngine engine, IMediaVerifier verifier, IPublishRequests publish,
        IStorageAccess storage, INetworkStatus network, IDownloadFiles files, IAppDirectories directories, ILogger<DownloadRunner> logger,
        DownloadTuning? tuning = null, Func<CancellationToken, Task>? startupGate = null, IDownloadEnrichment? enrichment = null,
        DiscographyCovers? covers = null, TagWriter? tags = null, DownloadFileReplacement? replacement = null,
        DownloadCoverService? downloadCovers = null, Sources.YouTube.YouTubeMusicSearch? trackSearch = null,
        NetworkTracks.NetworkTrackFiles? cached = null, NetworkTracks.BackgroundCalm? calm = null)
    {
        _calm = calm;
        _enrichment = enrichment;
        _covers = covers;
        _downloadCovers = downloadCovers;
        _tags = tags;
        _replacement = replacement;
        replacement?.Listen();
        _trackSearch = trackSearch;
        _cached = cached;
        _store = store;
        _engine = engine;
        _verifier = verifier;
        _publish = publish;
        _storage = storage;
        _network = network;
        _files = files;
        _directories = directories;
        _logger = logger;
        _tuning = tuning ?? DownloadTuning.Default;
        _startupGate = startupGate;
        _store.Changed += Wake;
        // A change of the network is looked at by the executor itself: waiting tracks go on, and a track that may not use the
        // new network stops (a Wi-Fi-only track under a job that runs on any network).
        _network.Changed += (_, _) => Wake();
    }

    /// <summary>
    /// Gets whether the executor runs in this process and still takes new jobs; a run that has made its last look at the queue,
    /// or that was stopped, no longer counts, so a new job is scheduled instead of being left to it.
    /// </summary>
    public bool IsRunning
    {
        get
        {
            lock (_lock)
            {
                return _current is { Finishing: false } run && !run.Task.IsCompleted && !run.Stop.IsCancellationRequested;
            }
        }
    }

    /// <summary>
    /// Gets whether the running executor takes every job, not only the downloads of subscriptions or those that need no network.
    /// </summary>
    internal bool RunsAll
    {
        get
        {
            lock (_lock)
            {
                return IsRunning && _current!.Scope.HasFlag(DownloadScope.Owner);
            }
        }
    }

    /// <summary>
    /// Gets the cause of the last stop the system asked for.
    /// </summary>
    public StopCause? LastStop => _lastStop;

    /// <summary>
    /// Gets whether the running executor has nothing to download now and waits (for a network, or for a change of the queue).
    /// </summary>
    internal bool IsIdle => _idle;

    /// <summary>
    /// Runs the executor until nothing is left to download, or returns the running one. A run that is winding down (stopped by
    /// the system, or past its last look at the queue) is not reused: the new run starts as soon as the old one has finished,
    /// so a job started again by the system right after a stop does not end without working.
    /// </summary>
    /// <param name="cancellationToken">
    /// Takes this caller away (the system stopped its job); the executor stops when no caller is left.
    /// </param>
    /// <param name="scope">
    /// Which jobs the caller runs: an executor takes what any of its callers does.
    /// </param>
    /// <returns>
    /// The run.
    /// </returns>
    public Task RunAsync(CancellationToken cancellationToken = default, DownloadScope scope = DownloadScope.All)
    {
        lock (_lock)
        {
            if (_current is { Finishing: false } current && !current.Task.IsCompleted && !current.Stop.IsCancellationRequested)
            {
                Join(current, cancellationToken, scope);
                return current.Task;
            }

            var previous = _current?.Task ?? Task.CompletedTask;
            // The executor has a stop of its own: one caller going away does not stop it for the others.
            var run = new ExecutorRun(new CancellationTokenSource());
            run.Task = Task.Run(async () =>
            {
                try
                {
                    await previous.ContinueWith(static _ => { }, TaskScheduler.Default).ConfigureAwait(false);
                    await LoopAsync(run).ConfigureAwait(false);
                }
                finally
                {
                    ExecutorCaller[] callers;
                    lock (_lock)
                    {
                        callers = [.. run.Callers];
                    }

                    foreach (var caller in callers)
                        caller.Registration.Dispose();
                }
            }, CancellationToken.None);
            _current = run;
            Join(run, cancellationToken, scope);
            return run.Task;
        }
    }

    private void Join(ExecutorRun run, CancellationToken token, DownloadScope scope)
    {
        var caller = new ExecutorCaller(scope);
        var widened = run.Callers.Count > 0 && (run.Scope | scope) != run.Scope;
        run.Callers.Add(caller);
        run.Scope |= scope;
        if (token.CanBeCanceled)
            caller.Registration = token.Register(() => Leave(run, caller));
        if (widened)
            Wake();
    }

    // A caller went away: without callers the executor stops; the processes of the jobs none of the others runs stop, and those jobs wait for
    // their own job of the system.
    private void Leave(ExecutorRun run, ExecutorCaller caller)
    {
        List<UnitRun> narrowed = [];
        lock (_lock)
        {
            if (!run.Callers.Remove(caller))
                return;
            if (run.Callers.Count == 0)
            {
                run.Stop.Cancel();
                return;
            }

            var scope = run.Callers.Aggregate(DownloadScope.None, (all, c) => all | c.Scope);
            if (scope != run.Scope)
            {
                run.Scope = scope;
                narrowed = _running.Where(r => r.Value.Executor == run && !Takes(scope, r.Key)).Select(r => r.Value).ToList();
            }
        }

        foreach (var unit in narrowed)
            unit.Replan();
        Wake();
    }

    private static bool IsSubscription(DownloadJob job) => job.Discography?.Subscription == true;

    private static bool IsSubscription(DownloadUnit unit) => IsSubscription(unit.Owner) && unit.Tracks.All(IsSubscription);

    // Nobody waits for a subscription, also when the executor runs for the owner: it keeps to the conditions of the work in the background.
    private bool Takes(DownloadScope scope, DownloadUnit unit) =>
        (IsSubscription(unit) ? scope.HasFlag(DownloadScope.Subscriptions) && MayRunSubscriptions : scope.HasFlag(DownloadScope.Owner)) ||
        scope.HasFlag(DownloadScope.Local) && unit.Tracks.All(IsLocal) && (!IsSubscription(unit) || MayRunSubscriptions);

    /// <summary>
    /// Gets whether the downloads of subscriptions may work now.
    /// </summary>
    internal bool MayRunSubscriptions => _calm?.MayWork != false;

    /// <summary>
    /// Gets whether the executor has left downloads of subscriptions in the queue because they may not work now: their job has to come back.
    /// </summary>
    public bool HoldsSubscriptions => _holds;

    /// <summary>
    /// Asks the system for the job with a network: a track whose cached copy could not be taken goes the way of any download.
    /// </summary>
    internal Func<Task>? LeftToNetwork { get; set; }

    /// <summary>
    /// Stops the running executor (from <c>onStopJob</c>): the processes end and the jobs get the stop kind of the cause.
    /// </summary>
    /// <param name="cause">
    /// Why the system stopped the job.
    /// </param>
    public void RequestStop(StopCause cause)
    {
        lock (_lock)
        {
            _lastStop = cause;
            if (_current is { } run && !run.Task.IsCompleted)
            {
                run.Cause = cause;
                run.Stop.Cancel();
            }
        }
    }

    /// <summary>
    /// Restarts the processes that hold any of the given jobs (paused, cancelled or changed): each starts again without them.
    /// </summary>
    /// <param name="jobIds">
    /// The jobs that changed.
    /// </param>
    public void Replan(IReadOnlyCollection<long> jobIds)
    {
        foreach (var run in RunsOf(jobIds))
        {
            run.Replan();
        }

        Wake();
    }

    /// <summary>
    /// Restarts the processes that hold any of the given jobs and waits until they have ended: after this nothing writes into
    /// their staging any more, and a check that was under way has finished or stopped.
    /// </summary>
    /// <param name="jobIds">
    /// The jobs that were paused or cancelled.
    /// </param>
    /// <returns>
    /// A task that completes when those processes are gone.
    /// </returns>
    public async Task ReleaseAsync(IReadOnlyCollection<long> jobIds)
    {
        var runs = RunsOf(jobIds);
        foreach (var run in runs)
        {
            run.Replan();
        }

        Wake();
        await Task.WhenAll(runs.Select(r => r.Completion)).ConfigureAwait(false);
    }

    /// <summary>
    /// Lets the running executor look at the queue and the network again.
    /// </summary>
    public void Nudge() => Wake();

    /// <summary>
    /// Updates the replacement candidates that waited for review once the owner decided in «Нужна проверка».
    /// </summary>
    /// <returns>
    /// A task that completes when the rows are updated.
    /// </returns>
    internal Task SettleReviewsAsync() => _replacement?.SettleReviewsAsync() ?? Task.CompletedTask;

    /// <summary>
    /// Puts a job left in a working state by a process that is gone back on its way: a publication the journal confirmed ends
    /// it, a lost file fails it, and everything else continues from the queue with what staging holds.
    /// </summary>
    /// <param name="job">
    /// The job.
    /// </param>
    /// <param name="trigger">
    /// <see cref="DownloadTrigger.Recover"/>, or <see cref="DownloadTrigger.UserStop"/> after the owner's «Стоп».
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels the wait for journal reconciliation.
    /// </param>
    /// <returns>
    /// A task that completes when the job is updated.
    /// </returns>
    public async Task RecoverAsync(DownloadJob job, DownloadTrigger trigger, CancellationToken cancellationToken = default)
    {
        if (job is { IsReplacement: true, State: DownloadState.Publishing } && _startupGate is not null)
        {
            if (!_storage.HasCollectionAccess || !_storage.IsMounted)
            {
                await _store.ApplyAsync(job.Id, DownloadTrigger.WaitForUser, DownloadReason.FileAccessRequired).ConfigureAwait(false);
                return;
            }
            await _startupGate(cancellationToken).ConfigureAwait(false);
            if (await _store.GetAsync(job.Id).ConfigureAwait(false) is not { State: DownloadState.Publishing } current) return;
            job = current;
        }

        job = await CompleteMoveAsync(job).ConfigureAwait(false);
        if (job.IsReplacement && _replacement is not null && await _replacement.HasJournalAsync(job.Id, cancellationToken).ConfigureAwait(false))
        {
            // The journal holds the candidate: it decides, also about a stale target.
            if (job is { State: DownloadState.Publishing, StagedFile: not null })
            {
                await PublishReplacementAsync(job.Id).ConfigureAwait(false);
                return;
            }
        }
        else if (job.IsReplacement && await CancelStaleAsync(job).ConfigureAwait(false))
        {
            return;
        }
        if (job.StagedFile is { } staged && job.State is DownloadState.Verifying or DownloadState.Publishing)
        {
            var publication = await _store.FindPublicationAsync(staged).ConfigureAwait(false);
            // The coordinator can recover a row before the executor starts. Its staged file belongs to
            // the publication journal until reconciliation has finished moving and importing it.
            if (publication is { State: PublishState.Copying or PublishState.Copied or PublishState.Renamed } && _startupGate is not null)
            {
                if (!_storage.HasCollectionAccess || !_storage.IsMounted)
                {
                    await _store.ApplyAsync(job.Id, DownloadTrigger.WaitForUser, DownloadReason.FileAccessRequired).ConfigureAwait(false);
                    return;
                }
                await _startupGate(cancellationToken).ConfigureAwait(false);
                publication = await _store.FindPublicationAsync(staged).ConfigureAwait(false);
            }
            if (publication is { State: PublishState.Published } published)
            {
                await _store.ApplyAsync(job.Id, DownloadTrigger.Published, update: j => j with { TrackId = published.TrackId, PublishJobId = published.Id, StagedFile = null })
                    .ConfigureAwait(false);
                DeleteQuietly(TrackFolderOf(job));
                await NotifyPublishedAsync(job, published.TrackId).ConfigureAwait(false);
                return;
            }

            if (publication is { State: PublishState.Failed, ErrorCode: PublishCodes.Lost } || (publication is null && !_files.FileExists(staged)))
            {
                await _store.ApplyAsync(job.Id, DownloadTrigger.Fail, DownloadReason.Lost, j => j with { ErrorDetail = PublishCodes.Lost, StagedFile = null })
                    .ConfigureAwait(false);
                return;
            }
        }

        if (!job.IsReplacement && job.StagedFile is { } file && !_files.FileExists(file) && job.ProvenanceId is { } provenance
            && await _store.FindImportedTrackAsync(provenance).ConfigureAwait(false) is { } track)
        {
            await _store.ApplyAsync(job.Id, DownloadTrigger.AlreadyImported, update: j => j with { TrackId = track, StagedFile = null }).ConfigureAwait(false);
            return;
        }

        await _store.ApplyAsync(job.Id, trigger, update: j => j.StagedFile is { } s && !_files.FileExists(s) ? j with { StagedFile = null } : j)
            .ConfigureAwait(false);
    }

    // A download whose replacement cannot be read keeps its state; the others go on.
    private async Task RecoverOneAsync(DownloadJob job, DownloadTrigger trigger, CancellationToken token)
    {
        try
        {
            await RecoverAsync(job, trigger, token).ConfigureAwait(false);
        }
        catch (Exception exception) when (job.IsReplacement && FileSwapService.IsBadRow(exception))
        {
            _logger.LogError(exception, $"Download {job.Id} could not be recovered.");
        }
    }

    /// <summary>
    /// Recovers jobs left in a working state when no executor plans in this process (the reconciliation at start); while one
    /// plans, the jobs are its own and nothing is changed.
    /// </summary>
    /// <param name="jobs">
    /// The jobs in a working state.
    /// </param>
    /// <param name="trigger">
    /// How they continue.
    /// </param>
    /// <returns>
    /// <see langword="false"/> when an executor plans and the jobs were left alone.
    /// </returns>
    public async Task<bool> RecoverIfIdleAsync(IReadOnlyList<DownloadJob> jobs, DownloadTrigger trigger)
    {
        await _recovery.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_planning)
            {
                return false;
            }

            foreach (var job in jobs)
            {
                if (await _store.GetAsync(job.Id).ConfigureAwait(false) is { } current && DownloadStateMachine.IsActive(current.State))
                {
                    await RecoverOneAsync(current, trigger, CancellationToken.None).ConfigureAwait(false);
                }
            }

            return true;
        }
        finally
        {
            _recovery.Release();
        }
    }

    private List<UnitRun> RunsOf(IReadOnlyCollection<long> jobIds)
    {
        return _running.Where(r => r.Key.Tracks.Any(t => jobIds.Contains(t.Id)) || jobIds.Contains(r.Key.Owner.Id)).Select(r => r.Value).ToList();
    }

    private async Task LoopAsync(ExecutorRun executor)
    {
        var token = executor.Stop.Token;
        var tasks = new Dictionary<Task, DownloadUnit>();
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = token.Register(() => cancelled.TrySetResult());
        using var changes = _calm?.FollowChanges(Wake);
        _holds = false;
        // The failed albums without another copy to try, until something is done with them: each look is a transaction.
        var exhausted = new HashSet<long>();
        try
        {
            if (_startupGate is not null)
            {
                try
                {
                    await _startupGate(token).WaitAsync(_tuning.StartupWait, token).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    _logger.LogWarning("The library start did not finish in time; downloads go on.");
                }
            }

            // This executor is the only one in the process: a job left in a working state belongs to a process that is gone. The
            // reconciliation at start does the same under the same lock, so a job is never recovered while a process runs it.
            await _recovery.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var jobs = await _store.GetQueueAsync(token: token).ConfigureAwait(false);
                foreach (var orphan in jobs.Where(j => j is { IsWorkItem: true, RunsAtNight: false } && DownloadStateMachine.IsActive(j.State)))
                {
                    await RecoverOneAsync(orphan, DownloadTrigger.Recover, token).ConfigureAwait(false);
                }

                _planning = true;
            }
            finally
            {
                _recovery.Release();
            }

            while (!token.IsCancellationRequested)
            {
                var wake = Volatile.Read(ref _wake);
                var busy = _running.Keys.SelectMany(u => u.Tracks).Select(t => t.Id).ToHashSet();
                var jobs = await _store.GetQueueAsync(busy, token).ConfigureAwait(false);
                if (!_untaken.IsEmpty)
                {
                    foreach (var ended in _untaken.Keys.Except(jobs.Where(j => !j.IsFinished).Select(j => j.Id)))
                        _untaken.TryRemove(ended, out _);
                }

                if (await FollowNetworkAsync(jobs).ConfigureAwait(false))
                {
                    continue;
                }

                var subscriptions = MayRunSubscriptions;
                _holds = !subscriptions && jobs.Any(j => j is { IsWorkItem: true, RunsAtNight: false, State: not (DownloadState.Paused or DownloadState.WaitingForUser) } && !j.IsFinished && IsSubscription(j));
                if (!subscriptions)
                {
                    foreach (var held in _running.Where(r => IsSubscription(r.Key) && !r.Value.IsReplan).Select(r => r.Value).ToList())
                        held.Replan();
                }

                var advanced = false;
                var failed = jobs.Where(j => j is { Kind: DownloadKind.Album, State: DownloadState.Failed, RunsAtNight: false,
                    Discography: { Handled: false, Candidates.Count: > 1 } }).ToList();
                exhausted.IntersectWith(failed.Select(j => j.Id));
                foreach (var album in failed.Where(j => !exhausted.Contains(j.Id) && !jobs.Any(t => t.ParentId == j.Id && busy.Contains(t.Id))))
                {
                    if (await _store.AdvanceDiscographyCandidateAsync(album.Id).ConfigureAwait(false))
                        advanced = true;
                    else
                        exhausted.Add(album.Id);
                }

                if (advanced)
                    continue;

                foreach (var unit in DownloadPlanner.Plan(jobs, busy).Where(u => Takes(executor.Scope, u)))
                {
                    // Soulseek has a separate limit on active peers.
                    var lane = LaneOf(unit.Owner.Source);
                    var count = tasks.Values.Count(running => LaneOf(running.Owner.Source) == lane);
                    if (count >= lane switch
                    {
                        SourceIds.Soulseek => SoulseekDownload.MaxPeers,
                        _ => DownloadPlanner.MaxProcesses,
                    })
                        continue;

                    var run = new UnitRun(executor);
                    _running[unit] = run;
                    tasks[RunUnitAsync(unit, run)] = unit;
                }

                if (tasks.Count == 0 && !jobs.Any(j => KeepsExecutor(j) && (IsSubscription(j) ? subscriptions && executor.Scope.HasFlag(DownloadScope.Subscriptions) : executor.Scope.HasFlag(DownloadScope.Owner))))
                {
                    // The last look at the queue. A job added after it was read has woken the executor, which then looks again;
                    // otherwise the run ends here, and from now on a new job is scheduled rather than left to this run.
                    lock (_lock)
                    {
                        if (!wake.Task.IsCompleted)
                        {
                            executor.Finishing = true;
                            break;
                        }
                    }

                    Interlocked.CompareExchange(ref _wake, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), wake);
                    continue;
                }

                // Keep the system job until the network returns. It cannot be requested again from the background.
                _idle = tasks.Count == 0;
                var finished = await Task.WhenAny([.. tasks.Keys, wake.Task, cancelled.Task]).ConfigureAwait(false);
                _idle = false;
                if (tasks.TryGetValue(finished, out var done))
                {
                    tasks.Remove(finished);
                    _running.TryRemove(done, out var ended);
                    ended?.Dispose();
                }
                else if (finished == wake.Task)
                {
                    Interlocked.CompareExchange(ref _wake, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), wake);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            _logger.LogInformation("The download executor stopped ({Cause}).", executor.Cause);
        }
        finally
        {
            // Every process that was started has ended (and written its stop) before the run is over, also when the stop came
            // while the queue was being read.
            _idle = false;
            try
            {
                await Task.WhenAll(tasks.Keys).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _logger.LogWarning(exception, "A download process ended with an error while the executor stopped.");
            }

            foreach (var unit in tasks.Values)
            {
                if (_running.TryRemove(unit, out var run))
                {
                    run.Dispose();
                }
            }

            _planning = false;
        }
    }

    private async Task<bool> FollowNetworkAsync(IReadOnlyList<DownloadJob> jobs)
    {
        var tracks = jobs.Where(j => j is { IsWorkItem: true, RunsAtNight: false }).ToList();
        var back = tracks.Where(j => j.State == DownloadState.WaitingForNetwork && BlockerOf(j) == DownloadReason.None)
            .Select(j => j.Id).ToList();
        var changed = (await _store.ApplyManyAsync(back, DownloadTrigger.NetworkBack).ConfigureAwait(false)).Count > 0;

        // A transfer that may not use the network now (Wi-Fi only on mobile data, or no network) stops and waits; its partial
        // file stays for the continuation.
        foreach (var lost in tracks
            .Where(j => j.State is DownloadState.Resolving or DownloadState.Downloading && j.StagedFile is null)
            .Select(j => (Job: j, Blocker: BlockerOf(j)))
            .Where(x => x.Blocker != DownloadReason.None)
            .GroupBy(x => x.Blocker))
        {
            var stopped = await _store.ApplyManyAsync(lost.Select(x => x.Job.Id), DownloadTrigger.WaitForNetwork, lost.Key).ConfigureAwait(false);
            if (stopped.Count > 0)
            {
                _logger.LogInformation("{Count} downloads wait for the network ({Reason}).", stopped.Count, lost.Key);
                changed = true;
                foreach (var run in RunsOf(stopped.Select(j => j.Id).ToList()))
                {
                    run.Replan();
                }
            }
        }

        return changed;
    }

    // A job the running executor waits for instead of ending the system job.
    private static bool KeepsExecutor(DownloadJob job) => job is { IsWorkItem: true, RunsAtNight: false } &&
        job.State == DownloadState.WaitingForNetwork;

    private void Wake()
    {
        Volatile.Read(ref _wake).TrySetResult();
    }

    private async Task RunUnitAsync(DownloadUnit plan, UnitRun run)
    {
        await Task.Yield();
        using var scheduled = _calm is { } calm && IsSubscription(plan) ? ScheduledRun.Begin(() => calm.MayWork) : null;
        try
        {
            var unit = await PrepareAsync(plan).ConfigureAwait(false);
            if (unit is null)
            {
                return;
            }

            run.Token.ThrowIfCancellationRequested();
            if (unit.Owner is { ParentId: null, Kind: DownloadKind.Track, SourceId: null, StagedFile: null,
                Discography: { Edition: { } edition, Track: { } target } } pending)
            {
                if (_trackSearch is null || !_trackSearch.IsEnabled)
                {
                    await _store.ApplyAsync(pending.Id, DownloadTrigger.WaitForUser, DownloadReason.SourceDisabled).ConfigureAwait(false);
                    return;
                }
                DownloadRequest? request;
                try
                {
                    request = await EditionTrackCopies.FindAsync(_trackSearch, edition, target, run.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (DiscographyDownloads.IsSourceFailure(ex) ||
                    ex is TimeoutException || ex is OperationCanceledException && !run.Token.IsCancellationRequested)
                {
                    run.Token.ThrowIfCancellationRequested();
                    _logger.LogInformation("The selected recording lookup failed ({Error}).", ex.GetType().Name);
                    if (NetworkPolicy.Blocker(pending, _network) is var blocker and not DownloadReason.None)
                        await _store.ApplyAsync(pending.Id, DownloadTrigger.WaitForNetwork, blocker).ConfigureAwait(false);
                    else if (ex is SourceSearchException { Failure: SourceFailure.Disabled } or Metadata.Outbound.OutboundServiceDisabledException)
                        await _store.ApplyAsync(pending.Id, DownloadTrigger.WaitForUser, DownloadReason.SourceDisabled).ConfigureAwait(false);
                    else
                    {
                        var reason = ex is SourceSearchException { Failure: SourceFailure.Broken }
                            ? DownloadReason.ResponseBroken : DownloadReason.Blocked;
                        await _store.ApplyAsync(pending.Id, DownloadTrigger.Fail, reason).ConfigureAwait(false);
                    }
                    return;
                }
                run.Token.ThrowIfCancellationRequested();
                if (request is null)
                    await _store.ApplyAsync(pending.Id, DownloadTrigger.Fail, DownloadReason.NoMatchingCopy).ConfigureAwait(false);
                else if (request.Candidates is { Count: > 0 } choices)
                    await _store.ApplyAsync(pending.Id, DownloadTrigger.NeedsChoice,
                        update: j => j with { CandidatesJson = DownloadCandidates.Write(choices) }).ConfigureAwait(false);
                else
                    await _store.ApplyAsync(pending.Id, DownloadTrigger.Recover,
                        update: j => j with { Source = request.Item.Source, SourceId = request.Item.SourceId, Url = request.Item.Url,
                            Link = (j.Link ?? new(LinkType.Track)) with { Officiality = request.Item.Link?.Officiality, Matched = true } }).ConfigureAwait(false);
                return;
            }

            var staged = unit.Tracks.Where(t => t.StagedFile is not null).ToList();
            foreach (var track in staged)
            {
                await FinishAsync(track.Id, unit.Intent, run.Token).ConfigureAwait(false);
            }

            var toDownload = unit.Tracks.Where(t => t.StagedFile is null).ToList();
            var left = false;
            foreach (var track in toDownload.Where(IsCached).ToList())
            {
                if (await TakeCachedAsync(unit, track, run.Token).ConfigureAwait(false))
                {
                    toDownload.Remove(track);
                }
                else if (BlockerOf(track) is var blocker && (blocker != DownloadReason.None || !Takes(run.Executor.Scope & ~DownloadScope.Local, unit)))
                {
                    // It was let through as a file that is here. Its download waits for the network, or for an executor that may use it; none
                    // of its attempts is spent.
                    await _store.ApplyAsync(track.Id, blocker == DownloadReason.None ? DownloadTrigger.Recover : DownloadTrigger.WaitForNetwork, blocker,
                        j => j with { Attempt = Math.Max(0, j.Attempt - 1) }).ConfigureAwait(false);
                    toDownload.Remove(track);
                    left = true;
                }
            }

            if (toDownload.Count > 0)
            {
                await DownloadAsync(unit with { Tracks = toDownload }, run).ConfigureAwait(false);
            }

            if (left && LeftToNetwork is { } schedule)
                await schedule().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is OperationCanceledException or Metadata.PlaybackDeferredException
            && !run.Token.IsCancellationRequested && (IsSubscription(plan) || !ScheduledRun.MayGoOn))
        {
            // The calm ended between two steps, before the executor has heard of it: the rest goes back to the queue.
            run.Replan();
            await StoppedAsync(plan, run).ConfigureAwait(false);
            await SaveSoulseekOffsetsAsync(plan).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Wherever the stop came (pinning the version, the pause before a retry, the check of a staged file, the transfer),
            // the tracks of this process get their stop kind here, so none is left in a working state without an executor.
            await StoppedAsync(plan, run).ConfigureAwait(false);
            await SaveSoulseekOffsetsAsync(plan).ConfigureAwait(false);
        }
        catch (Metadata.PlaybackDeferredException)
        {
            // Music started between two requests of work without a press: the tracks go on from what staging holds once it is quiet.
            await StoppedAsync(plan, run).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogError(exception, "A download process failed unexpectedly.");
            foreach (var track in plan.Tracks)
            {
                if (await _store.GetAsync(track.Id).ConfigureAwait(false) is { } now && DownloadStateMachine.IsActive(now.State))
                {
                    await _store.ApplyAsync(track.Id, DownloadTrigger.Fail, DownloadReason.Other, j => j with { ErrorDetail = exception.GetType().Name })
                        .ConfigureAwait(false);
                }
            }
        }
        finally
        {
            run.Complete();
        }
    }

    private async Task SaveSoulseekOffsetsAsync(DownloadUnit unit)
    {
        foreach (var track in unit.Tracks.Where(track => track.Source == SourceIds.Soulseek))
        {
            if (await _store.GetAsync(track.Id).ConfigureAwait(false) is not { StagedFile: null } job ||
                DownloadStateMachine.IsTerminal(job.State) || SoulseekDownload.PartialPath(job) is not { } path || !_files.FileExists(path))
                continue;
            try
            {
                var bytes = _files.FileSize(path);
                await _store.UpdateAsync(job.Id, current => current.Url == job.Url && !DownloadStateMachine.IsTerminal(current.State)
                    ? current with { BytesDone = bytes } : current).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogDebug("The Soulseek partial size could not be read ({ErrorType}).", ex.GetType().Name);
            }
        }
    }

    private async Task<bool> SkipUnneededTrackAsync(DownloadJob job)
    {
        var (existing, hiddenMissing) = job.Discography is not null
            ? await _store.FindEditionTrackAsync(job).ConfigureAwait(false)
            : (job.ProvenanceId is { } provenance ? await _store.FindImportedTrackAsync(provenance).ConfigureAwait(false) : null, false);
        if (!hiddenMissing && existing is null)
            return false;

        var changed = hiddenMissing
            ? await _store.SkipHiddenPositionAsync(job).ConfigureAwait(false)
            : await _store.ApplyAsync(job.Id, DownloadTrigger.AlreadyImported,
                update: j => j with { TrackId = existing, StagedFile = null }).ConfigureAwait(false) is { Accepted: true };
        if (changed)
            DeleteQuietly(TrackFolderOf(job));
        return true;
    }

    private async Task<DownloadUnit?> PrepareAsync(DownloadUnit plan)
    {
        var ready = new List<DownloadJob>();
        foreach (var planned in plan.Tracks)
        {
            if (await _store.GetAsync(planned.Id).ConfigureAwait(false) is not { State: DownloadState.Queued } track)
            {
                continue;
            }

            // A replacement candidate whose track changed or left the library stops here, before any request to the source.
            if (track.IsReplacement && await CancelStaleAsync(track).ConfigureAwait(false))
            {
                continue;
            }

            if (!track.IsReplacement && (track.StagedFile is null || track.Discography is not null)
                && await SkipUnneededTrackAsync(track).ConfigureAwait(false))
                continue;

            if (track.StagedFile is null && track.CandidateRef is null && Candidates(track).Count > 0 &&
                (track.Source != SourceIds.Soulseek || track.Url is null))
            {
                await _store.ApplyAsync(track.Id, DownloadTrigger.NeedsChoice).ConfigureAwait(false);
                continue;
            }

            if (track.StagedFile is null && BlockerOf(track) is var blocker and not DownloadReason.None)
            {
                await _store.ApplyAsync(track.Id, DownloadTrigger.WaitForNetwork, blocker).ConfigureAwait(false);
                continue;
            }

            ready.Add(track);
        }

        if (ready.Count == 0)
        {
            return null;
        }

        var owner = await _store.GetAsync(plan.Owner.Id).ConfigureAwait(false) ?? plan.Owner;
        var unit = new DownloadUnit(owner, ready) { Upgrade = plan.Upgrade };
        var root = StagingOf(unit);
        var downloading = ready.Where(t => t.StagedFile is null).ToList();
        if (downloading.Count > 0)
        {
            var expected = downloading.Sum(SpacePolicy.ExpectedSize);
            var partial = downloading.Sum(t => _files.SizeOf(YtDlpProtocol.TrackFolder(unit, root, t)));
            if (!SpacePolicy.IsEnough(expected, partial, _files.FreeSpace(root), _files.FreeSpace(_storage.CollectionRoot)))
            {
                _logger.LogInformation("Not enough space for {Count} tracks: they wait.", downloading.Count);
                await _store.ApplyManyAsync(downloading.Select(t => t.Id), DownloadTrigger.WaitForUser, DownloadReason.LowSpace).ConfigureAwait(false);
                ready = ready.Except(downloading).ToList();
                if (ready.Count == 0)
                {
                    return null;
                }
            }
        }

        var started = await _store.ApplyManyAsync(ready.Select(t => t.Id), DownloadTrigger.Start,
            update: j => j with { StagingPath = YtDlpProtocol.TrackFolder(unit, root, j) }).ConfigureAwait(false);
        return started.Count == 0 ? null : unit with { Tracks = started.OrderBy(t => t.ItemIndex ?? 0).ToList() };
    }

    // A track of the radio or of a mix that was heard to the end is here already: the same bytes the download would bring.
    internal bool IsCached(DownloadJob track) => _cached is not null && track is { IsReplacement: false, Discography: null, RunsAtNight: false }
        && track.ProvenanceId is { } id && !_untaken.ContainsKey(track.Id) && _cached.Has(id);

    // The rest of a job whose file came from the cache of the streams needs no network: not now, and not after a restart.
    internal bool IsLocal(DownloadJob track) => NetworkTracks.NetworkTrackFiles.IsFromCache(track.StagedFile) || track.StagedFile is null && IsCached(track);

    /// <summary>
    /// Copies the whole stream of a job that has just been queued into staging: by the time the system runs the job the cache may have let it go.
    /// </summary>
    internal async Task StageCachedAsync(long id, CancellationToken token = default)
    {
        await _taking.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (await _store.GetAsync(id).ConfigureAwait(false) is not { ParentId: null, StagedFile: null, State: DownloadState.Queued or DownloadState.WaitingForNetwork } job || !IsCached(job))
                return;
            var unit = new DownloadUnit(job, [job]);
            var (root, expected) = (StagingOf(unit), SpacePolicy.ExpectedSize(job));
            if (!SpacePolicy.IsEnough(expected, 0, _files.FreeSpace(root), _files.FreeSpace(_storage.CollectionRoot)))
                return;
            var folder = YtDlpProtocol.TrackFolder(unit, root, job);
            _files.EnsureFolder(folder);
            if (await _cached!.TakeAsync(job.ProvenanceId!, folder, token).ConfigureAwait(false) is not { } file)
            {
                // Known while the app is still on the screen: the system takes the job for the network only then.
                _untaken[id] = true;
                return;
            }

            var size = _files.FileSize(file);
            await _store.UpdateAsync(id, j => j.StagedFile is null && j.State is DownloadState.Queued or DownloadState.WaitingForNetwork
                ? j with { StagedFile = file, StagingPath = folder, BytesDone = size, BytesTotal = size } : j).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The executor takes the file itself, or downloads the track.
            _logger.LogInformation("A cached stream could not be staged at once ({ErrorType}).", exception.GetType().Name);
        }
        finally
        {
            _taking.Release();
        }
    }

    // What keeps a job from the network it needs; a file that is here already needs none.
    internal DownloadReason BlockerOf(DownloadJob track) => NetworkPolicy.Blocker(track, _network) is var blocker and not DownloadReason.None && !IsCached(track) ? blocker : DownloadReason.None;

    private async Task<bool> TakeCachedAsync(DownloadUnit unit, DownloadJob track, CancellationToken token)
    {
        var folder = YtDlpProtocol.TrackFolder(unit, StagingOf(unit), track);
        string? file;
        await _taking.WaitAsync(token).ConfigureAwait(false);
        try
        {
            _files.EnsureFolder(folder);
            file = await _store.GetAsync(track.Id).ConfigureAwait(false) is { StagedFile: { } staged } ? staged
                : await _cached!.TakeAsync(track.ProvenanceId!, folder, token).ConfigureAwait(false);
        }
        finally
        {
            _taking.Release();
        }

        if (file is null)
        {
            _untaken[track.Id] = true;
            return false;
        }

        var size = _files.FileSize(file);
        await _store.ApplyAsync(track.Id, DownloadTrigger.Downloaded, update: j => j with { StagedFile = file, BytesDone = size, BytesTotal = size, Speed = null }).ConfigureAwait(false);
        await FinishAsync(track.Id, unit.Intent, token).ConfigureAwait(false);
        return true;
    }

    private async Task DownloadAsync(DownloadUnit unit, UnitRun run)
    {
        ScheduledRun.Check(run.Token);
        var root = StagingOf(unit);
        _files.EnsureFolder(root);
        var version = await VersionOfAsync(unit, run.Token).ConfigureAwait(false);

        var results = new Dictionary<long, (EngineError Error, string Code)?>();
        var lastWrite = new Dictionary<long, DateTimeOffset>();
        var lastSpaceCheck = _store.Time.GetUtcNow();
        var postProcessing = new List<Task>();
        var moved = new HashSet<long>();
        var peerQueued = new HashSet<long>();
        EngineFailedException? processError = null;
        ScheduledRun.Check(run.Token);
        try
        {
            await foreach (var item in _engine.RunAsync(unit, root, version, run.Token).ConfigureAwait(false))
            {
                if (unit.MismatchAt(item.Index, item.SourceId) is { } lostPlace)
                {
                    // The list changed since it was read: what stands at this position now is another recording. Nothing of it
                    // goes to this track; the track is resolved again by its own address.
                    if (moved.Add(lostPlace.Id))
                    {
                        _logger.LogInformation("Track {Job} is no longer at position {Index} of its list; it is resolved again.", lostPlace.Id, item.Index);
                        results[lostPlace.Id] = lostPlace.Discography is not null || lostPlace.Url is null ? (EngineError.Unavailable, "playlist_changed") : (EngineError.ExpiredLink, "playlist_changed");
                        if (lostPlace.Discography is null && lostPlace.Url is { } own)
                        {
                            await _store.UpdateAsync(lostPlace.Id, j => j with { CandidateRef = own }, notify: false).ConfigureAwait(false);
                        }
                    }

                    continue;
                }

                var track = unit.Match(item.Index, item.SourceId);
                if (track is not null && moved.Contains(track.Id))
                {
                    continue;
                }

                switch (item)
                {
                    case PlaylistDiscovered:
                        await _store.ApplyAsync(unit.Owner.Id, DownloadTrigger.Recover,
                            update: j => j with { Link = new(LinkType.Playlist) }).ConfigureAwait(false);
                        results[unit.Owner.Id] = null;
                        break;

                    case LinkCollection collection:
                        if (collection.Tracks.Count == 0)
                            await _store.ApplyAsync(unit.Owner.Id, DownloadTrigger.Fail, DownloadReason.EmptyPlaylist).ConfigureAwait(false);
                        else
                            await _store.ExpandAsync(unit.Owner.Id, DownloadKind.Album, collection.Parent, collection.Tracks).ConfigureAwait(false);
                        results[unit.Owner.Id] = null;
                        break;

                    case ItemStarted started when track is not null:
                        var switched = track.FormatId is { } previous && previous != started.FormatId;
                        if (switched)
                        {
                            // Another format: the partial file of the old one cannot be continued, and its progress is not this file's.
                            _files.DeleteOthers(YtDlpProtocol.TrackFolder(unit, root, track), (track.SourceId ?? "") + ".f" + started.FormatId);
                        }

                        var resolved = await _store.ApplyAsync(track.Id, DownloadTrigger.Resolved, update: j => j with
                        {
                            Kind = DownloadKind.Track,
                            SourceId = started.SourceId ?? j.SourceId,
                            // A discography job and a copy that the app matched keep their known title, artist and album:
                            // the title of the video («... (Official Video) [4K Remaster]») never reaches the tags or the file name.
                            // A replacement candidate keeps the names of the track it is for («Копия лучше для: ...»).
                            Title = j.Discography is not null || j.IsReplacement || j.Link is { Matched: true } ? j.Title : started.Title ?? j.Title,
                            Artist = j.Discography is not null || j.IsReplacement ? j.Artist
                                : j.Link is { Matched: true } ? j.Artist ?? started.Artist : started.Artist ?? j.Artist,
                            Album = j.IsReplacement ? j.Album
                                : j.Link is { Matched: true } ? j.Album ?? started.Album
                                : j.Link?.AlbumArtist is not null ? j.Album ?? started.Album : started.Album ?? j.Album,
                            Url = j.Source == SourceIds.Bandcamp ? started.Url ?? j.Url : j.Url ?? started.Url,
                            Link = j.Link is not null && started.Metadata is { } metadata ? metadata with
                            {
                                AlbumArtist = j.Link?.AlbumArtist ?? metadata.AlbumArtist,
                                Year = j.Link?.Year ?? metadata.Year,
                                TrackNumber = j.Link?.TrackNumber ?? metadata.TrackNumber,
                                EditionMismatch = j.Link?.EditionMismatch ?? false,
                                Matched = j.Link?.Matched ?? false,
                                Isrc = j.Link?.Isrc,
                                SourcePage = j.Link?.SourcePage ?? metadata.SourcePage,
                            } : j.Link,
                            FormatId = started.FormatId,
                            Quality = started.Quality ?? j.Quality,
                            BytesTotal = switched ? started.Size : started.Size ?? j.BytesTotal,
                            BytesDone = switched ? 0 : j.BytesDone,
                            Artwork = DownloadArtwork.Combine(j.Artwork, started.Artwork),
                            ExpectedSize = started.Size ?? (long?)(started.Metadata?.Bitrate * started.DurationMs / 8) ?? j.ExpectedSize,
                            // What the matcher compared stays the measure of a nightly find: the address may have led to another recording since.
                            ExpectedDurationMs = j.Discography is not null || j is { FromRecheck: true, ExpectedDurationMs: not null } ? j.ExpectedDurationMs
                                : started.DurationMs ?? j.ExpectedDurationMs,
                        }).ConfigureAwait(false);
                        if (unit.Upgrade is { } upgrade && started.Size > upgrade.LargestFile)
                            run.StopForBudget();
                        if (resolved is { Accepted: true, Job.Link: not null } &&
                            !SpacePolicy.IsEnough(SpacePolicy.ExpectedSize(resolved.Job), resolved.Job.BytesDone, _files.FreeSpace(root), _files.FreeSpace(_storage.CollectionRoot)))
                            run.StopForSpace();
                        break;

                    case ItemPeerQueued queued when track is not null:
                        var position = queued.Position > 0 ? queued.Position.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
                        peerQueued.Add(track.Id);
                        await _store.ApplyAsync(track.Id, DownloadTrigger.TransferCondition, DownloadReason.PeerQueued,
                            j => j with { ErrorDetail = position, Speed = null }).ConfigureAwait(false);
                        break;

                    case ItemProgress progress when track is not null:
                        if (peerQueued.Remove(track.Id))
                            await _store.ApplyAsync(track.Id, DownloadTrigger.TransferCondition, update: j => j with { ErrorDetail = null })
                                .ConfigureAwait(false);
                        if (unit.Upgrade is { } metered && (progress.BytesDone > 0 && !await HasBegunAsync(metered).ConfigureAwait(false)
                            || await IsOverBudgetAsync(metered, progress).ConfigureAwait(false)))
                            run.StopForBudget();
                        var now = _store.Time.GetUtcNow();
                        if (!lastWrite.TryGetValue(track.Id, out var written) || now - written >= _tuning.ProgressInterval
                            || progress.BytesTotal is { } total && progress.BytesDone >= total)
                        {
                            lastWrite[track.Id] = now;
                            await _store.UpdateAsync(track.Id, j => j with
                            {
                                BytesDone = progress.BytesDone,
                                BytesTotal = progress.BytesTotal ?? j.BytesTotal,
                                Speed = progress.Speed,
                            }).ConfigureAwait(false);
                        }

                        if (now - lastSpaceCheck >= _tuning.SpaceCheckInterval)
                        {
                            lastSpaceCheck = now;
                            if (SpacePolicy.MustStop(SpacePolicy.ExpectedSize(track), _files.FreeSpace(root), _files.FreeSpace(_storage.CollectionRoot)))
                            {
                                _logger.LogInformation("The free space fell below the reserve: the download stops.");
                                run.StopForSpace();
                            }
                        }

                        break;

                    case ItemFinished finished when track is not null:
                        if (!Path.IsPathFullyQualified(finished.FilePath) || Path.GetDirectoryName(Path.GetFullPath(finished.FilePath))
                            != Path.GetFullPath(YtDlpProtocol.TrackFolder(unit, root, track)))
                        {
                            results[track.Id] = (EngineError.Unavailable, "invalid_staging_path");
                            break;
                        }
                        results[track.Id] = null;
                        if (unit.Upgrade is { } whole)
                            await HasBegunAsync(whole).ConfigureAwait(false);
                        await _store.ApplyAsync(track.Id, DownloadTrigger.Downloaded, update: j => j with
                        {
                            StagedFile = finished.FilePath,
                            BytesDone = Math.Max(j.BytesDone, j.BytesTotal ?? 0),
                            Speed = null,
                        }).ConfigureAwait(false);
                        postProcessing.Add(FinishAsync(track.Id, unit.Intent, run.Token));
                        break;

                    case ItemFailed failed:
                        var target = track ?? (unit.Tracks.Count == 1 ? unit.Tracks[0] : null);
                        if (target is not null)
                        {
                            results[target.Id] = (failed.Error, failed.Code);
                            // A source that read the item before it refused it names it: the job of a link shows the track, not the address.
                            if (failed.Title is { Length: > 0 } title && target.Discography is null && !target.IsReplacement)
                            {
                                await _store.UpdateAsync(target.Id, j => j with
                                {
                                    Title = title,
                                    Artist = failed.Artist ?? j.Artist,
                                    Url = j.Url ?? failed.Url,
                                    SourceId = j.Kind == DownloadKind.Link ? failed.SourceId ?? j.SourceId : j.SourceId,
                                    Link = j.Kind == DownloadKind.Link && j.Link is { } link ? link with { TitleResolved = true } : j.Link,
                                }, notify: false).ConfigureAwait(false);
                            }
                        }

                        break;
                }
            }
        }
        catch (EngineFailedException exception)
        {
            processError = exception;
        }
        catch (Exception exception)
        {
            // The files that have come are checked and published while the process runs. However it ended, that work ends first: what this
            // process leaves behind is judged by the state of its tracks.
            if (exception is not OperationCanceledException && postProcessing.Any(work => !work.IsCompleted))
                _logger.LogWarning(exception, "A download process broke; the files it brought are finished first.");
            try
            {
                await Task.WhenAll(postProcessing).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // A check that was stopped is done again from the staged file.
            }
            catch (Exception other) when (exception is not OperationCanceledException && other is not OutOfMemoryException)
            {
                _logger.LogError(other, "A downloaded file could not be finished.");
            }

            throw;
        }

        await Task.WhenAll(postProcessing).ConfigureAwait(false);
        if (unit.Upgrade is { } limited)
            limited.RetryAfter = processError?.RetryAfter;
        var failures = new List<(DownloadJob Track, EngineError Error, string Code)>();
        foreach (var track in unit.Tracks)
        {
            if (results.TryGetValue(track.Id, out var result) && result is null)
            {
                continue;
            }

            if (unit.Upgrade is not null && result is null && (processError is null || processError.Code == "no_output")
                && await _store.GetAsync(track.Id).ConfigureAwait(false) is { State: DownloadState.Downloading })
            {
                // yt-dlp resolved the file and ended without downloading it: the server declared more than the budget covers.
                run.StopForBudget();
                throw new OperationCanceledException(run.Token);
            }

            var error = result ?? (processError is not null ? (processError.Error, processError.Code) : (EngineError.Other, "no_output"));
            failures.Add((track, error.Error, error.Code));
        }

        if (failures.Count > 0)
            await HandleFailuresAsync(failures, run.Token).ConfigureAwait(false);
    }

    private static string LaneOf(string? source) => source is SourceIds.Soulseek ? source : "";

    private async Task<string> VersionOfAsync(DownloadUnit unit, CancellationToken token)
    {
        if (unit.Owner.Source == SourceIds.Bandcamp)
            return "bandcamp-http";
        if (unit.Owner.Source == SourceIds.Soulseek)
            return "soulseek-10.0.2";

        // A job keeps the version of the extractor it started with, also after a pause or a new process (the extractor runtime:
        // a version activated later applies to jobs started after it). The planner puts only tracks of one version together.
        if (unit.Tracks.Select(t => t.EngineVersion).Distinct().ToList() is [{ } held])
        {
            return held;
        }

        return await _engine.PinVersionAsync(async (id, cancellationToken) =>
        {
            foreach (var track in unit.Tracks.Where(t => t.EngineVersion is null))
            {
                await _store.UpdateAsync(track.Id, j => j with { EngineVersion = id }, notify: false).ConfigureAwait(false);
            }
        }, token).ConfigureAwait(false);
    }

    private async Task StoppedAsync(DownloadUnit unit, UnitRun run)
    {
        foreach (var planned in unit.Tracks)
        {
            if (await _store.GetAsync(planned.Id).ConfigureAwait(false) is not { } track || !DownloadStateMachine.IsActive(track.State))
            {
                continue;
            }

            var cause = run.Executor.Cause;
            if (run.BudgetStop)
            {
                await RecoverAsync(track, DownloadTrigger.Recover).ConfigureAwait(false);
            }
            else if (run.SpaceStop)
            {
                await _store.ApplyAsync(track.Id, DownloadTrigger.WaitForUser, DownloadReason.LowSpace).ConfigureAwait(false);
            }
            else if (cause == StopCause.Network && track.StagedFile is null)
            {
                var reason = track.WifiOnly && _network.IsConnected ? DownloadReason.WifiRequired : DownloadReason.NoNetwork;
                await _store.ApplyAsync(track.Id, DownloadTrigger.WaitForNetwork, reason).ConfigureAwait(false);
            }
            // A job of subscriptions comes back by itself: what it leaves waits for no press of the owner.
            else if ((cause is not null || !run.IsReplan) && !(IsSubscription(track) && !run.Executor.Scope.HasFlag(DownloadScope.Owner)))
            {
                await _store.ApplyAsync(track.Id, DownloadTrigger.SystemStop).ConfigureAwait(false);
            }
            else
            {
                await RecoverAsync(track, DownloadTrigger.Recover).ConfigureAwait(false);
            }
        }
    }

    // What a track does after its failure, how long it waits before that and what its row says meanwhile.
    private readonly record struct FailureStep(DownloadTrigger Trigger, DownloadReason Reason = DownloadReason.None, TimeSpan Delay = default,
        DownloadReason Meanwhile = DownloadReason.None);

    // The failures of one process are read and written together: a process that died may leave a thousand tracks. The pauses before a retry
    // run at the same time, one album does not hold its slot for the sum of them.
    private async Task HandleFailuresAsync(IReadOnlyList<(DownloadJob Track, EngineError Error, string Code)> failures, CancellationToken token)
    {
        var current = await _store.GetByIdsAsync(failures.Select(f => f.Track.Id).ToList()).ConfigureAwait(false);
        var peers = failures.Where(f => f.Error == EngineError.PeerUnavailable).Select(f => f.Track.Id).ToList();
        var ofAlbums = peers.Count > 0 ? await _store.OfAlbumReplacementsAsync(peers).ConfigureAwait(false) : new HashSet<long>();
        var updates = new Dictionary<long, Func<DownloadJob, DownloadJob>>();
        var steps = new List<(DownloadJob Track, FailureStep Step)>();
        foreach (var (planned, error, code) in failures)
        {
            if (current.GetValueOrDefault(planned.Id) is not { } track || !DownloadStateMachine.IsActive(track.State))
                continue;

            _logger.LogInformation("Track {Job} failed: {Error} ({Code}).", track.Id, error, code.Split('\n')[0]);
            Func<DownloadJob, DownloadJob> update = j => j with { ErrorDetail = code, Speed = null };
            FailureStep step;
            if (error == EngineError.PeerUnavailable)
                (step, update) = NextSoulseekCopy(track, DownloadReason.PeerUnavailable, code, ofAlbums.Contains(track.Id));
            else if (error == EngineError.SoulseekConnectionLost)
                step = StepAfterLostConnection(track);
            else if (error == EngineError.Blocked && code == "outbound_blocked")
            {
                // A retry must fetch fresh bytes after the extractor reported an unapproved host.
                DeleteQuietly(TrackFolderOf(track));
                step = new(DownloadTrigger.Fail, DownloadReason.Blocked);
                update = j => j with { ErrorDetail = code, Speed = null, StagedFile = null, BytesDone = 0 };
            }
            else
                step = StepAfter(track, error, code);

            steps.Add((track, step));
            updates[track.Id] = update;
        }

        await Task.WhenAll(steps.GroupBy(s => s.Step, s => s.Track).Select(group => ApplyStepAsync(group.Key, group.ToList(), updates, token)))
            .ConfigureAwait(false);
    }

    private async Task ApplyStepAsync(FailureStep step, IReadOnlyList<DownloadJob> tracks, IReadOnlyDictionary<long, Func<DownloadJob, DownloadJob>> updates,
        CancellationToken token)
    {
        if (step.Meanwhile != DownloadReason.None)
        {
            await _store.ApplyManyAsync(tracks.Select(t => t.Id), DownloadTrigger.TransferCondition, step.Meanwhile, j => updates[j.Id](j))
                .ConfigureAwait(false);
        }

        if (step.Delay > TimeSpan.Zero)
            await Task.Delay(step.Delay, _store.Time, token).ConfigureAwait(false);
        await _store.ApplyManyAsync(tracks.Select(t => t.Id), step.Trigger, step.Reason, j => updates[j.Id](j)).ConfigureAwait(false);
        if (step.Reason == DownloadReason.Protected)
        {
            foreach (var track in tracks)
                DeleteQuietly(TrackFolderOf(track));
        }
    }

    private FailureStep StepAfterLostConnection(DownloadJob track) =>
        NetworkPolicy.Blocker(track, _network) is var blocker and not DownloadReason.None ? new(DownloadTrigger.WaitForNetwork, blocker)
        : track.Attempt < _tuning.MaxAttempts
            ? new(DownloadTrigger.Recover, Delay: _tuning.RetryDelay * track.Attempt, Meanwhile: DownloadReason.ConnectionLost)
        : new(DownloadTrigger.Fail, DownloadReason.ConnectionLost);

    private FailureStep StepAfter(DownloadJob track, EngineError error, string code)
    {
        if ((track.IsUpgrade || track.RunsAtNight) && error == EngineError.Transient && NetworkPolicy.Blocker(track, _network) == DownloadReason.None)
        {
            // The upgrades and the nightly recheck wait hours between their attempts, and stop asking at once when the source limits the rate; a condition of the
            // network that came back meanwhile is no attempt.
            return code == "wifi_required" ? new(DownloadTrigger.Recover)
                : new(DownloadTrigger.Fail, YtDlpProtocol.IsRateLimit(code) ? DownloadReason.Blocked : DownloadReason.Other);
        }

        switch (error)
        {
            case EngineError.Transient or EngineError.ExpiredLink or EngineError.Other:
                if (error == EngineError.Transient && NetworkPolicy.Blocker(track, _network) is var blocker and not DownloadReason.None)
                    return new(DownloadTrigger.WaitForNetwork, blocker);
                // A new process resolves the item again and gets a fresh link; the partial file continues when the format is the same.
                if (track.Attempt < _tuning.MaxAttempts)
                    return new(DownloadTrigger.Recover, Delay: error == EngineError.ExpiredLink ? default : _tuning.RetryDelay * track.Attempt);
                if (error == EngineError.Transient && !_network.IsConnected)
                    return new(DownloadTrigger.WaitForNetwork, DownloadReason.NoNetwork);
                return new(DownloadTrigger.Fail, code == "connection" && track.Link is not null && track.Source is "YouTube" or "YouTubeMusic"
                    ? DownloadReason.Blocked : DownloadReason.Other);
            case EngineError.SourceDisabled:
                return new(DownloadTrigger.WaitForUser, DownloadReason.SourceDisabled);
            case EngineError.InsufficientStorage:
                return new(DownloadTrigger.WaitForUser, DownloadReason.LowSpace);
            case EngineError.SignInRequired:
                return new(DownloadTrigger.WaitForUser, DownloadReason.SignInRequired);
            default:
                return new(DownloadTrigger.Fail, error switch
                {
                    EngineError.Blocked => DownloadReason.Blocked,
                    EngineError.Unavailable => track.Link is not null && code == "unavailable" ? DownloadReason.Private : DownloadReason.Unavailable,
                    EngineError.AgeRestricted => DownloadReason.AgeRestricted,
                    EngineError.Unsupported => DownloadReason.Unsupported,
                    EngineError.NoAudio => DownloadReason.NoAudio,
                    EngineError.MuxedOnly => DownloadReason.MuxedOnly,
                    EngineError.DrcOnly => DownloadReason.DrcOnly,
                    EngineError.Live => DownloadReason.Live,
                    EngineError.FormatUnsupported => DownloadReason.FormatUnsupported,
                    EngineError.Protected => DownloadReason.Protected,
                    EngineError.SubscriptionOnly => DownloadReason.SubscriptionOnly,
                    EngineError.RegionRestricted => DownloadReason.RegionRestricted,
                    EngineError.PurchaseRequired => DownloadReason.PurchaseRequired,
                    EngineError.ResponseBroken => DownloadReason.ResponseBroken,
                    _ => DownloadReason.ExtractorBroken,
                });
        }
    }

    private (FailureStep Step, Func<DownloadJob, DownloadJob> Update) NextSoulseekCopy(DownloadJob track, DownloadReason reason, string? code, bool ofAlbum)
    {
        var options = Candidates(track);
        var next = options.SkipWhile(candidate => candidate.Url != track.Url).Skip(1).FirstOrDefault();
        ofAlbum &= next is null;
        if (ofAlbum && reason == DownloadReason.PeerUnavailable && code != SoulseekDownload.QueueTooLong && track.Attempt < _tuning.MaxAttempts)
        {
            // The peer who has the whole album may be back in a moment.
            return (new(DownloadTrigger.Recover, Delay: _tuning.RetryDelay * track.Attempt, Meanwhile: reason), j => j with { ErrorDetail = code, Speed = null });
        }

        DeleteQuietly(TrackFolderOf(track));
        DownloadJob Reset(DownloadJob job) =>
            job with { ErrorDetail = code, StagedFile = null, FormatId = null, BytesDone = 0, BytesTotal = null, Speed = null };
        if (next is { Url: { } url })
        {
            return (new(DownloadTrigger.Recover), j => Reset(j) with
            {
                Url = url, CandidateRef = url, SourceId = DownloadCandidates.SourceIdOf(next), Attempt = 0,
            });
        }

        // The owner chose the copy of the album, not of each track: the track keeps its file and nothing is asked about it.
        if (ofAlbum)
            return (new(DownloadTrigger.Cancel, reason), Reset);
        return (track.Discography is null ? new(DownloadTrigger.WaitForUser, DownloadReason.ChoiceRequired) : new(DownloadTrigger.Fail, reason), Reset);
    }

    private async Task<DownloadJob> CompleteMoveAsync(DownloadJob job)
    {
        if (job.StagedFrom is not { } from || job.StagedFile is not { } to)
        {
            return job;
        }

        // The process died while the checked file was being moved to its readable name: the move is finished now.
        if (!_files.FileExists(to) && _files.FileExists(from))
        {
            _files.EnsureFolder(Path.GetDirectoryName(to)!);
            _files.Move(from, to);
        }

        return await _store.UpdateAsync(job.Id, j => j with { StagedFrom = null }, notify: false).ConfigureAwait(false) ?? job;
    }

    private async Task FinishAsync(long id, OutboundIntent intent, CancellationToken token)
    {
        if (await _store.GetAsync(id).ConfigureAwait(false) is not { StagedFile: not null } found)
        {
            return;
        }

        var job = await CompleteMoveAsync(found).ConfigureAwait(false);
        if (job.StagedFile is not { } staged)
        {
            return;
        }

        if (job.State == DownloadState.Resolving)
        {
            await _store.ApplyAsync(id, DownloadTrigger.Downloaded).ConfigureAwait(false);
        }

        if (job.IsReplacement && _replacement is not null
            && await _replacement.HasJournalAsync(id, token).ConfigureAwait(false))
        {
            if (job.State == DownloadState.Publishing ||
                await _store.ApplyAsync(id, DownloadTrigger.Verified).ConfigureAwait(false) is { Accepted: true })
                await PublishReplacementAsync(id).ConfigureAwait(false);
            return;
        }

        if (!_files.FileExists(staged))
        {
            // Nothing to check: the download starts again, without an error for the owner.
            await _store.ApplyAsync(id, DownloadTrigger.Recover, update: j => j with { StagedFile = null, BytesDone = 0 }).ConfigureAwait(false);
            return;
        }

        // The check of a file is work of its own: one of a subscription waits in staging for the calm.
        ScheduledRun.Check(token);

        // An older build may have corrupted a verified file while preparing it for publication.
        if (!CheckStagedContainer(staged, job.RepairFileId is not null, token))
        {
            _logger.LogInformation("Track {Job} did not pass the seek index check.", id);
            DeleteQuietly(TrackFolderOf(job));
            await _store.DiscardInvalidIndexAsync(id, staged).ConfigureAwait(false);
            return;
        }

        if (!job.Verified)
        {
            var probe = await _verifier.ProbeAsync(staged, token).ConfigureAwait(false);
            if (probe.Code == Analysis.GuardedMediaVerifier.InterruptedCode)
            {
                // The previous process died while it checked this file: it stays in staging and is checked only on «Повторить».
                _logger.LogWarning("Track {Job} is held back: the app closed while its file was checked.", id);
                await _store.ApplyAsync(id, DownloadTrigger.Fail, DownloadReason.CheckInterrupted,
                    j => j with { ErrorDetail = probe.Code, Speed = null }).ConfigureAwait(false);
                return;
            }
            var verdict = FileVerification.Judge(probe, job.ExpectedDurationMs);
            // A nightly find that came as something else is not an error of the file: for a replacement the copy check tells it, for a new
            // track the owner does.
            if (job.FromRecheck && verdict.Code == "duration" && !FileVerification.IsSnippet(probe, job.ExpectedDurationMs))
            {
                if (!job.IsReplacement)
                {
                    _logger.LogInformation("Track {Job} of the nightly recheck is another recording than its source told: it waits for the owner.", id);
                    await _store.HoldMismatchAsync(id, verdict.Code).ConfigureAwait(false);
                    return;
                }

                verdict = new VerificationResult(true, null);
            }

            if (!verdict.Passed)
            {
                // A SoundCloud stream of about 30 s for a track of minutes is the snippet of a subscription, not a broken file: it is never
                // published and its reason sends the owner to another source.
                var snippet = job.Source == "SoundCloud" && FileVerification.IsSnippet(probe, job.ExpectedDurationMs);
                _logger.LogInformation("Track {Job} did not pass the check ({Code}).", id, snippet ? "snippet" : verdict.Code);
                if (job.Source == SourceIds.Soulseek)
                {
                    var (step, update) = NextSoulseekCopy(job, DownloadReason.VerificationFailed, verdict.Code,
                        (await _store.OfAlbumReplacementsAsync([id]).ConfigureAwait(false)).Contains(id));
                    await _store.ApplyAsync(id, step.Trigger, step.Reason, update).ConfigureAwait(false);
                    return;
                }
                DeleteQuietly(TrackFolderOf(job));
                await _store.ApplyAsync(id, DownloadTrigger.Fail, snippet ? DownloadReason.SubscriptionOnly : DownloadReason.VerificationFailed,
                    j => j with { ErrorDetail = snippet ? "snippet" : verdict.Code, StagedFile = null, BytesDone = 0, FormatId = null }).ConfigureAwait(false);
                return;
            }
        }

        var format = await _store.CheckAlbumFormatAsync(job).ConfigureAwait(false);
        if (format != AlbumFormatDecision.Accept)
        {
            DeleteQuietly(TrackFolderOf(job));
            var choice = format == AlbumFormatDecision.ChoiceRequired;
            await _store.ApplyAsync(id, choice ? DownloadTrigger.WaitForUser : DownloadTrigger.Fail,
                choice ? DownloadReason.ChoiceRequired : DownloadReason.FormatUnsupported,
                j => j with { ErrorDetail = "album_format_mismatch", StagedFile = null, BytesDone = 0, FormatId = null }).ConfigureAwait(false);
            return;
        }

        // A replacement candidate is checked against its track once more before it is handed on: a stale one leaves staging.
        if (job.IsReplacement && await CancelStaleAsync(job).ConfigureAwait(false))
        {
            return;
        }

        // The commit point: once publishing, the file goes into the collection; a pause or a cancel that came first wins here.
        if (await _store.ApplyAsync(id, DownloadTrigger.Verified).ConfigureAwait(false) is not { Accepted: true })
        {
            return;
        }

        await PublishAsync(id, intent, token).ConfigureAwait(false);
    }

    // The check of a replacement target before any request to the source and before the candidate is handed on. It reads the
    // index only; when the scanner cleared the digest of a manual candidate's file, the bytes are read once to restore it. A stale
    // candidate is cancelled with the reason the owner sees and its staging is deleted. Returns true when the job must not go on.
    private async Task<bool> CancelStaleAsync(DownloadJob job, bool journalRejected = false)
    {
        var state = await _store.GetTargetStateAsync(job).ConfigureAwait(false);
        var confirmed = journalRejected;
        if (state == ReplacementTargetState.Unverified && _replacement is not null)
        {
            if (!_storage.HasCollectionAccess || !_storage.IsMounted)
            {
                await _store.ApplyAsync(job.Id, DownloadTrigger.WaitForUser, DownloadReason.FileAccessRequired).ConfigureAwait(false);
                return true;
            }

            // Hashing records the digest only while the same file and stamp apply; otherwise the file changed.
            if (await _replacement.ReadVersionAsync(job.Replacement!.TrackId).ConfigureAwait(false) is null)
            {
                // The file no longer has the indexed stamp: the index cannot show the change yet, the read did.
                state = ReplacementTargetState.Changed;
                confirmed = true;
            }
            else
            {
                state = await _store.GetTargetStateAsync(job).ConfigureAwait(false);
            }
        }

        if (state == ReplacementTargetState.Current && !journalRejected)
        {
            return false;
        }

        // The journal compares the bytes in its own transaction: when it refused a stale version the index may not show it yet.
        var reason = state == ReplacementTargetState.Removed ? DownloadReason.TargetRemoved : DownloadReason.TargetChanged;
        if (await _store.CancelReplacementAsync(job.Id, reason, check: !confirmed).ConfigureAwait(false) is not { } cancelled)
        {
            return false;
        }

        _logger.LogInformation("Replacement candidate {Job} stopped: its track {State}.", job.Id, state);
        DeleteQuietly(TrackFolderOf(cancelled));
        return true;
    }

    private bool CheckStagedContainer(string staged, bool repair, CancellationToken token)
    {
        using var stream = _files.OpenRead(staged);
        return MatroskaIndex.HasHeader(stream) ? MatroskaIndex.IsIntact(stream, token) : !repair;
    }

    private async Task PublishAsync(long id, OutboundIntent intent, CancellationToken token)
    {
        if (await _store.GetAsync(id).ConfigureAwait(false) is not { StagedFile: { } staged } job)
        {
            return;
        }

        if (!_storage.HasCollectionAccess)
        {
            await _store.ApplyAsync(id, DownloadTrigger.WaitForUser, DownloadReason.FileAccessRequired).ConfigureAwait(false);
            return;
        }

        if (job.IsReplacement)
        {
            await PublishReplacementAsync(id).ConfigureAwait(false);
            return;
        }

        if (job.Discography is not null && await SkipUnneededTrackAsync(job).ConfigureAwait(false))
            return;

        var folder = TrackFolderOf(job);
        if (job.Discography is not null || job.ProvenanceId is null)
        {
            await PublishClaimedAsync(id, job, staged, folder, intent, token).ConfigureAwait(false);
            return;
        }

        // The ID of the recording is known only now for a shared address (the source gave it when it resolved the address): two
        // addresses of one recording, or two jobs of it at once, publish one file. The ID is claimed, and the collection is asked
        // again under the claim.
        await _claim.WaitAsync().ConfigureAwait(false);
        try
        {
            if (await _store.FindImportedTrackAsync(job.ProvenanceId).ConfigureAwait(false) is { } imported)
            {
                _logger.LogInformation("Track {Job} is a recording the collection already has; nothing is published.", id);
                await _store.ApplyAsync(id, DownloadTrigger.AlreadyImported, update: j => j with { TrackId = imported, StagedFile = null }).ConfigureAwait(false);
                DeleteQuietly(folder);
                return;
            }

            await PublishClaimedAsync(id, job, staged, folder, intent, token).ConfigureAwait(false);
        }
        finally
        {
            _claim.Release();
        }
    }

    private async Task PublishReplacementAsync(long id)
    {
        if (await _store.GetAsync(id).ConfigureAwait(false) is not { IsReplacement: true, StagedFile: { } staged } job)
            return;

        if (!_storage.HasCollectionAccess)
        {
            await _store.ApplyAsync(id, DownloadTrigger.WaitForUser, DownloadReason.FileAccessRequired).ConfigureAwait(false);
            return;
        }

        var folder = TrackFolderOf(job);
        var replacement = _replacement ?? throw new InvalidOperationException("Download replacement is unavailable.");
        var repair = await replacement.PublishAsync(job, staged).ConfigureAwait(false);
        if (await replacement.SettleAsync(job, repair).ConfigureAwait(false))
        {
            // «Ждёт проверки» or «Другая запись, замены нет»: the copy check decided, and neither is an error.
        }
        else if (repair.Outcome == PublishOutcome.Duplicate)
        {
            // The candidate is the track's file already: nothing to replace, «Уже эта копия».
            await _store.ApplyAsync(id, DownloadTrigger.AlreadyImported, DownloadReason.AlreadyThisCopy,
                j => j with { StagedFile = null, Speed = null }).ConfigureAwait(false);
            DeleteQuietly(folder);
        }
        else if (repair.IsSuccess)
        {
            await _store.ApplyAsync(id, DownloadTrigger.Published,
                update: j => j with { TrackId = repair.TrackId, StagedFile = null, Speed = null }).ConfigureAwait(false);
            DeleteQuietly(folder);
        }
        else if (repair.ErrorCode == FileSwapService.Access)
        {
            await _store.ApplyAsync(id, DownloadTrigger.WaitForUser, DownloadReason.FileAccessRequired).ConfigureAwait(false);
        }
        else if (repair.ErrorCode == PublishCodes.SourceChanged && await CancelStaleAsync(job, journalRejected: true).ConfigureAwait(false))
        {
            // The track changed before the journal took the candidate or the journal refused the stale version: «Файл трека изменился».
        }
        else if (repair.ErrorCode == FileSwapService.JobCancelled)
        {
            // The owner cancelled or withdrew the candidate before the journal took it; the job already says so.
            DeleteQuietly(folder);
        }
        else if (repair.ErrorCode == FileSwapService.Revoked)
        {
            // The consent of «Улучшение копий» was withdrawn while the candidate waited for its switch: nothing is replaced.
            await _store.CancelReplacementAsync(id, DownloadReason.TargetRevoked, check: false).ConfigureAwait(false);
            DeleteQuietly(folder);
        }
        else if (repair.ErrorCode == FileSwapService.Deferred)
        {
            // A copy of «Заменять автоматически» is taken only by the work that downloaded it, which stopped (or this is not it): the copy stays
            // staged. One the journal holds waits there, publishing; any other goes back to the queue of the work with its file.
            if (!await replacement.HasLiveJournalAsync(id).ConfigureAwait(false))
                await _store.ApplyAsync(id, DownloadTrigger.Recover).ConfigureAwait(false);
            _logger.LogInformation("Replacement candidate {Job} waits for the next run of its work.", id);
        }
        else if (repair.ErrorCode == FileSwapService.PreviousFull)
        {
            // The previous copies cannot take the file: nothing is replaced, and the offer stays for the owner.
            await _store.CancelReplacementAsync(id, DownloadReason.TargetRevoked, check: false).ConfigureAwait(false);
            DeleteQuietly(folder);
        }
        else if (repair.ErrorCode is PublishCodes.IoError && _replacement is not null
            && await _replacement.HasLiveJournalAsync(id).ConfigureAwait(false))
        {
            // The journal still holds the candidate and finishes it: the job stays publishing, and the next start of the
            // executor (or the startup reconciliation) records what the journal did. A failure here could later be contradicted.
            _logger.LogWarning("Replacement candidate {Job} waits for its journal after an I/O error.", id);
        }
        else if (repair.ErrorCode == PublishCodes.Interrupted)
        {
            // The app closed while the staged copy was decoded: the copy stays, and only «Повторить» decodes it again.
            _logger.LogWarning("Replacement candidate {Job} is held back: the app closed while it was decoded.", id);
            await _store.ApplyAsync(id, DownloadTrigger.Fail, DownloadReason.CheckInterrupted,
                j => j with { ErrorDetail = repair.ErrorCode }).ConfigureAwait(false);
        }
        else if (repair.ErrorCode == PublishCodes.NoSpace)
        {
            await _store.ApplyAsync(id, DownloadTrigger.WaitForUser, DownloadReason.LowSpace).ConfigureAwait(false);
        }
        else
        {
            await _store.ApplyAsync(id, DownloadTrigger.Fail,
                repair.ErrorCode == PublishCodes.Unsupported ? DownloadReason.VerificationFailed : DownloadReason.Other,
                j => j with { ErrorDetail = repair.ErrorCode }).ConfigureAwait(false);
        }
    }

    private async Task PublishClaimedAsync(long id, DownloadJob job, string staged, string folder, OutboundIntent intent, CancellationToken token)
    {
        var edition = job.Discography is null ? null : await _store.AlbumEditionAsync(job).ConfigureAwait(false);
        if (edition is { CachedCover: null } && _covers?.Cached(edition) is { } path)
            edition = edition with { CachedCover = path };
        var edit = DiscographyDownloads.Tags(job, edition);
        var source = staged;
        if (!DownloadStaging.IsReady(staged))
        {
            // The bytes as they came are compared first: a recording the collection already has (also without tags there) is
            // that file, whatever tags this copy would get.
            if (!(await _store.FindPublishedFilesAsync(_files.Sha256(staged)).ConfigureAwait(false)).Any(_files.CollectionFileExists))
            {
                // The file gets the tags of the source and a readable name before the layout reads them. The new path is written
                // before the move, so a crash in between finishes the move instead of losing the file.
                var ready = DownloadStaging.ReadyPath(folder, job, staged, Guid.NewGuid().ToString("N"));
                _files.EnsureFolder(Path.GetDirectoryName(ready)!);
                await _store.UpdateAsync(id, j => j with { StagedFile = ready, StagedFrom = staged }, notify: false).ConfigureAwait(false);
                _files.Move(staged, ready);
                await _store.UpdateAsync(id, j => j with { StagedFrom = null }, notify: false).ConfigureAwait(false);
                if (edit is not null && _tags is not null)
                {
                    try { _tags.Write(ready, edit); }
                    catch (Exception ex) when (ex is IOException or TagsNotWritableException or UnauthorizedAccessException)
                    { _logger.LogInformation(ex, "Edition tags will be applied by publication."); }
                }
                else if (!_files.WriteSourceTags(ready, job))
                {
                    _logger.LogInformation("Track {Job} keeps its file untagged; the publication takes the tags of the source.", id);
                }

                source = ready;
            }
        }

        DownloadArtwork? artwork = job.Artwork;
        if (job.ParentId is { } parent && await _store.GetAsync(parent).ConfigureAwait(false) is { } owner)
            artwork = DownloadArtwork.Combine(owner.Artwork, artwork);
        // Jobs queued by an earlier build may only have a saved page and its cached picture.
        var verifyAlbum = false;
        if (artwork?.ReleaseKey is null && edition is { Source: "YouTube" or "YouTubeMusic" } &&
            (edition.BrowseId ?? edition.Id) is { } browseId && YouTubeCoverSource.IsAlbumId(browseId))
        {
            artwork = DownloadArtwork.Combine(new("YouTubeMusic", browseId, edition.SearchCoverUrl), artwork);
            verifyAlbum = true;
        }

        var single = DownloadArtwork.IsSingle(artwork, job.Link, job.ParentId);
        var album = job.Album ?? edition?.Title ?? (_downloadCovers is not null && single ? job.Title : null);
        var releaseKey = artwork?.ReleaseKey ??
            (job.Album is null && edition is null && album is not null && job.ProvenanceId is { } track ? "track:" + track : null);
        CoverSource? cover = null;
        if (_downloadCovers is not null && album is not null)
        {
            var releaseMbid = edit?.ReleaseMbid;
            var alreadyCovered = false;
            try
            {
                alreadyCovered = await _store.HasDownloadCoverAsync(releaseKey, releaseMbid, token).ConfigureAwait(false);
                if (!alreadyCovered && !token.IsCancellationRequested)
                {
                    var pinned = artwork?.AlbumId is { } albumId
                        ? await _store.PinnedCoverAsync(job.ParentId ?? job.Id, albumId, token).ConfigureAwait(false) : null;
                    cover = await _downloadCovers.PrepareAsync(artwork, releaseMbid, job.Source, job.SourceId, single,
                        job.WifiOnly && !intent.WifiOnly ? OutboundIntent.SelectedDownload(true) : intent, token, pinned, edition, verifyAlbum)
                        .ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // Publication is already committed to finish. A cover already in staging can still be used.
            }
            catch (Metadata.PlaybackDeferredException)
            {
                // Music plays: the album gets its cover later, from the refresh of missing covers.
            }

            if (cover is null && !alreadyCovered && job.Source == SourceIds.Soulseek &&
                (releaseMbid ?? artwork?.ReleaseKey ?? job.ProvenanceId) is { } reference &&
                SoulseekDownload.StagedCoverPath(folder) is { } peerCover)
                cover = _downloadCovers.PrepareStagedRelease(peerCover, reference);
        }

        // The artists the source named separately, unless the job got another artist since.
        var artist = job.Link?.Artists is { Count: > 1 } artists && TagHints.JoinArtists(artists) == job.Artist ? string.Join(TagHints.ArtistSeparator, artists) : job.Artist;
        var hints = new TagHints(job.Title, artist, album, job.Link?.TrackNumber ?? (job.Link is null ? job.ItemIndex : null),
            job.Link?.Year, job.Link?.AlbumArtist ?? (releaseKey is not null ? job.Artist : null))
        {
            Edition = edit,
            Cover = cover,
            ReleaseSourceKey = releaseKey,
        };
        var result = await _publish.PublishAsync(new PublishRequest(PublishKind.Download, source, Staging: true,
            ProvenanceSourceId: job.ProvenanceId, ProvenanceUrl: job.Url, Hints: hints), CancellationToken.None).ConfigureAwait(false);
        switch (result.Outcome)
        {
            case PublishOutcome.Published or PublishOutcome.Duplicate:
                await _store.ApplyAsync(id, DownloadTrigger.Published, update: j => j with
                {
                    TrackId = result.TrackId,
                    PublishJobId = result.JobId == 0 ? null : result.JobId,
                    StagedFile = null,
                    Speed = null,
                }).ConfigureAwait(false);
                DeleteQuietly(folder);
                await NotifyPublishedAsync(job, result.TrackId).ConfigureAwait(false);
                break;
            case PublishOutcome.Failed when result.ErrorCode == PublishCodes.NoSpace:
                await _store.ApplyAsync(id, DownloadTrigger.WaitForUser, DownloadReason.LowSpace,
                    j => j with { ErrorDetail = result.ErrorCode, PublishJobId = result.JobId == 0 ? null : result.JobId }).ConfigureAwait(false);
                break;
            case PublishOutcome.Failed when result.ErrorCode == PublishCodes.Lost:
                await _store.ApplyAsync(id, DownloadTrigger.Fail, DownloadReason.Lost,
                    j => j with { ErrorDetail = result.ErrorCode, StagedFile = null }).ConfigureAwait(false);
                break;
            case PublishOutcome.Failed when result.ErrorCode is PublishCodes.Unsupported or PublishCodes.Unreadable:
                // The file decoded and passed the check, which is the only condition of the import: a container the collection
                // does not take is not «Файл не прошёл проверку», it is an error of the download (the format order avoids it).
                _logger.LogWarning("Track {Job} passed the check, but the collection does not take its container ({Code}).", id, result.ErrorCode);
                DeleteQuietly(folder);
                await _store.ApplyAsync(id, DownloadTrigger.Fail, DownloadReason.Other,
                    j => j with { ErrorDetail = "container_" + result.ErrorCode, StagedFile = null, BytesDone = 0, FormatId = null }).ConfigureAwait(false);
                break;
            default:
                await _store.ApplyAsync(id, DownloadTrigger.Fail, DownloadReason.Other,
                    j => j with { ErrorDetail = result.ErrorCode ?? result.Outcome.ToString() }).ConfigureAwait(false);
                break;
        }
    }

    private async Task NotifyPublishedAsync(DownloadJob job, long? trackId)
    {
        if (_downloadCovers is not null && job.ParentId is { } parent &&
            await _store.GetAsync(job.Id).ConfigureAwait(false) is { CoverMissing: false, TrackId: not null })
            await _store.ReleasePinnedCoverAsync(parent).ConfigureAwait(false);
        if (job.Discography is not null)
        {
            var known = (await _store.AlbumEditionAsync(job).ConfigureAwait(false))?.IsMusicBrainz == true;
            if (_covers is not null)
            {
                try { await _covers.PublishedAsync(trackId, job.WifiOnly, known, artworkHandled: _downloadCovers is not null).ConfigureAwait(false); }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    _logger.LogWarning(ex, "The album cover could not be processed for download {JobId}.", job.Id);
                }
            }
            if (known)
                return;
        }
        if (_enrichment is null || trackId is not { } id) return;
        try { await _enrichment.AfterPublicationAsync(id, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Could not notify enrichment of published track {TrackId}.", id);
        }
    }

    private static List<DownloadCandidate> Candidates(DownloadJob job)
    {
        return DownloadCandidates.Read(job.CandidatesJson);
    }

    private string StagingOf(DownloadUnit unit) => DownloadStaging.Of(_directories.StagingDirectory, unit.Owner.Id);

    private string TrackFolderOf(DownloadJob job)
    {
        return job.StagingPath ?? DownloadStaging.Of(_directories.StagingDirectory, job.Id);
    }

    private void DeleteQuietly(string folder)
    {
        try
        {
            _files.DeleteTree(folder);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Staging {Folder} could not be deleted ({Error}).", folder, exception.GetType().Name);
        }
    }

    private sealed class ExecutorRun(CancellationTokenSource stop)
    {
        public CancellationTokenSource Stop { get; } = stop;

        public Task Task { get; set; } = Task.CompletedTask;

        public StopCause? Cause { get; set; }

        public bool Finishing { get; set; }

        /// <summary>
        /// The jobs of the system the executor runs for; changed under the lock of the runner.
        /// </summary>
        public List<ExecutorCaller> Callers { get; } = [];

        public DownloadScope Scope { get; set; }
    }

    private sealed class ExecutorCaller(DownloadScope scope)
    {
        public DownloadScope Scope { get; } = scope;

        public CancellationTokenRegistration Registration { get; set; }
    }

    private sealed class UnitRun : IDisposable
    {
        private readonly CancellationTokenSource _source;
        private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public UnitRun(ExecutorRun executor)
        {
            Executor = executor;
            _source = CancellationTokenSource.CreateLinkedTokenSource(executor.Stop.Token);
        }

        public ExecutorRun Executor { get; }

        public CancellationToken Token => _source.Token;

        public Task Completion => _completion.Task;

        public bool IsReplan { get; private set; }

        public bool SpaceStop { get; private set; }

        /// <summary>
        /// The budget of the upgrades does not cover the rest of the file: the bytes stay for the next day.
        /// </summary>
        public bool BudgetStop { get; private set; }

        /// <summary>
        /// A download of the owner took the place of this upgrade.
        /// </summary>
        public bool Preempted { get; private set; }

        /// <summary>
        /// Stops the process for a download of the owner; the upgrade goes back to its queue with its bytes.
        /// </summary>
        public void Preempt()
        {
            Preempted = true;
            Replan();
        }

        /// <summary>
        /// Stops the process at the limit of the upgrades.
        /// </summary>
        public void StopForBudget()
        {
            BudgetStop = true;
            Cancel();
        }

        public void Replan()
        {
            IsReplan = true;
            Cancel();
        }

        public void StopForSpace()
        {
            SpaceStop = true;
            Cancel();
        }

        public void Complete() => _completion.TrySetResult();

        public void Dispose() => _source.Dispose();

        private void Cancel()
        {
            try
            {
                _source.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }
}
