using Microsoft.Extensions.Logging;

namespace PocketMusic.Core.Sync;

/// <summary>
/// A sync and the job of the system around it.
/// </summary>
/// <param name="number">
/// Tells its job from the one of another sync: both have the same ID.
/// </param>
internal sealed class SyncRun(int number) : IDisposable
{
    /// <summary>
    /// The number its job was scheduled with.
    /// </summary>
    public int Number => number;

    /// <summary>
    /// Set when the job runs.
    /// </summary>
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Set when the sync is over.
    /// </summary>
    public TaskCompletionSource Over { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Cancelled when the system or the owner ends the job.
    /// </summary>
    public CancellationTokenSource Stop { get; } = new();

    /// <inheritdoc />
    public void Dispose() => Stop.Dispose();
}

/// <summary>
/// Keeps a job of the system around the sync that runs. All of them have one job ID, and a sync may begin before the one before it is quite over:
/// the job always belongs to the last one, and only that one takes it away.
/// </summary>
/// <param name="schedule">
/// Asks the system for the job of a run, in place of any other.
/// </param>
/// <param name="cancel">
/// Takes the job back.
/// </param>
/// <param name="logger">
/// The log.
/// </param>
internal sealed class SyncJobs(Func<int, bool> schedule, Action cancel, ILogger logger)
{
    // The system starts the job of a visible app at once; without it the sync still works while the app is open.
    private static readonly TimeSpan StartLimit = TimeSpan.FromSeconds(3);

    // Held over the calls to the system: what they do to the job must not come apart from whose it is.
    private readonly Lock _gate = new();
    private SyncRun? _run;
    private int _last;

    /// <summary>
    /// Finds the sync a job is there for.
    /// </summary>
    /// <param name="number">
    /// The number the job was scheduled with.
    /// </param>
    /// <returns>
    /// The sync, or <see langword="null"/> when it is over or its process has ended since.
    /// </returns>
    public SyncRun? Find(int number)
    {
        lock (_gate)
            return _run?.Number == number ? _run : null;
    }

    /// <summary>
    /// The system stops a job: only the sync that job was asked for ends, not the one that has taken its place since.
    /// </summary>
    /// <param name="number">
    /// The number the job carries.
    /// </param>
    public void Stop(int number)
    {
        try
        {
            Find(number)?.Stop.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // It has just ended by itself.
        }
    }

    /// <summary>
    /// Runs a sync with a job around it.
    /// </summary>
    /// <param name="work">
    /// The sync; its token is cancelled with the job.
    /// </param>
    /// <returns>
    /// A task that ends with the sync.
    /// </returns>
    public async Task RunAsync(Func<CancellationToken, Task> work)
    {
        using var run = new SyncRun(Interlocked.Increment(ref _last));
        try
        {
            bool isScheduled;
            lock (_gate)
            {
                _run = run;
                isScheduled = schedule(run.Number);
            }

            if (isScheduled)
                await Task.WhenAny(run.Started.Task, Task.Delay(StartLimit)).ConfigureAwait(false);
            if (!run.Started.Task.IsCompleted)
                logger.LogWarning("The sync runs without a job of the system.");
            await work(run.Stop.Token).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                if (_run == run)
                {
                    _run = null;
                    // A job that has not started yet has nothing to do any more; a running one ends itself.
                    if (!run.Started.Task.IsCompleted)
                        cancel();
                }
            }

            run.Over.TrySetResult();
        }
    }
}
