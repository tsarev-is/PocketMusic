using Android.App.Job;
using Android.Content;
using Android.OS;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition;

namespace PocketMusic.Android.Work;

/// <summary>
/// Schedules automatic work done in portions (enrichment after import and similar) as ordinary jobs of
/// <see cref="MaintenanceJobService"/>, one job per kind of work with that work's conditions: battery not low, plus the network
/// and the idle state it asks for. A job is scheduled at start for work left from before, and again
/// whenever new items are committed, so work that arrives after a job has drained its queue is not left without one.
/// </summary>
internal sealed class MaintenanceBatchScheduler(Context context, IServiceProvider services, ILogger<MaintenanceBatchScheduler> logger)
    : IMaintenanceScheduler
{
    /// <summary>
    /// The ID of the job of the first kind of work; the others follow.
    /// </summary>
    internal const int FirstJobId = 7100;

    /// <summary>
    /// The number of job IDs kept for kinds of work.
    /// </summary>
    internal const int JobIdCount = 100;

    private const string WorkExtra = "work";
    private readonly object _gate = new();
    private readonly HashSet<string> _skipped = [];

    /// <summary>
    /// Tells whether a job ID belongs to automatic work.
    /// </summary>
    /// <param name="jobId">
    /// The job ID.
    /// </param>
    /// <returns>
    /// <see langword="true"/> for a job of this scheduler.
    /// </returns>
    internal static bool IsBatchJob(int jobId) => jobId is >= FirstJobId and < FirstJobId + JobIdCount;

    /// <summary>
    /// Schedules a job for every kind of work (at start: work left from before the process died).
    /// </summary>
    public void EnsureScheduled()
    {
        foreach (var work in Works())
        {
            Schedule(work);
        }
    }

    /// <inheritdoc />
    public void Schedule(IMaintenanceWork work)
    {
        var jobId = JobIdOf(work.Name);
        if (jobId is null || context.GetSystemService(Context.JobSchedulerService) is not JobScheduler scheduler)
        {
            return;
        }

        lock (PowerJobs.Gate)
        {
            if (scheduler.GetPendingJob(jobId.Value) is not null)
            {
                // The job waits or runs. A running job counts as pending too: its end checks this note and asks to run again.
                lock (_gate)
                {
                    _skipped.Add(work.Name);
                }

                return;
            }

            using var component = new ComponentName(context, Java.Lang.Class.FromType(typeof(MaintenanceJobService)));
            using var extras = new PersistableBundle();
            extras.PutString(WorkExtra, work.Name);
            using var builder = new JobInfo.Builder(jobId.Value, component);
            builder.SetExtras(extras);
            services.GetRequiredService<PowerJobs>().Ask(builder);
            builder.SetRequiresDeviceIdle(work.Constraints.RequiresIdle);
            builder.SetRequiredNetworkType(work.Constraints.Network switch
            {
                MaintenanceNetwork.Any => NetworkType.Any,
                MaintenanceNetwork.Unmetered => NetworkType.Unmetered,
                _ => NetworkType.None,
            });
            builder.SetPersisted(true);
            using var job = builder.Build()!;
            if (scheduler.Schedule(job) != JobScheduler.ResultSuccess)
            {
                logger.LogWarning("The maintenance work {Work} could not be scheduled.", work.Name);
            }
        }
    }

    /// <summary>
    /// Runs the work of a job in portions.
    /// </summary>
    /// <param name="parameters">
    /// The job.
    /// </param>
    /// <param name="cancellationToken">
    /// Stops the work (the system stopped the job).
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the work was deferred (a warm phone) and the job must run again later.
    /// </returns>
    public async Task<bool> RunAsync(JobParameters parameters, CancellationToken cancellationToken)
    {
        var name = parameters.Extras?.GetString(WorkExtra);
        if (Works().FirstOrDefault(w => w.Name == name) is not { } work)
        {
            return false;
        }

        lock (_gate)
        {
            _skipped.Remove(work.Name);
        }

        var storage = services.GetRequiredService<PocketMusic.Core.Platform.IStorageAccess>();
        var recovery = services.GetRequiredService<PocketMusic.Core.DataSafety.Reconciliation.Reconciler>().Completion;
        var outcome = await services.GetRequiredService<MaintenanceBatches>().RunAfterRecoveryAsync(work, storage, recovery, cancellationToken).ConfigureAwait(false);
        if (!storage.HasCollectionAccess) return false;
        lock (_gate)
        {
            return outcome == MaintenanceOutcome.Deferred || _skipped.Remove(work.Name);
        }
    }

    private List<IMaintenanceWork> Works() => [.. services.GetServices<IMaintenanceWork>().OrderBy(w => w.Name, StringComparer.Ordinal)];

    private int? JobIdOf(string name)
    {
        var index = Works().FindIndex(w => w.Name == name);
        return index is >= 0 and < JobIdCount ? FirstJobId + index : null;
    }
}
