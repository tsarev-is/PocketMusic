using Android.App.Job;
using Android.Content;
using Android.OS;
using Microsoft.Extensions.Logging;
using PocketMusic.Android.Downloads;
using PocketMusic.Core.Background;
using PocketMusic.Core.NetworkTracks;

namespace PocketMusic.Android.Work;

/// <summary>
/// The jobs that keep to <see cref="BackgroundCalm.MayWork"/>: what they ask the system for, the watch of their runs, and their place in the schedule
/// after «Работать от батареи» has changed. Only the switch decides whether a job asks for the charger. A run that meets a low charge, the battery saver,
/// the open app or music ends, and the system brings it back, each time after a longer wait, also when the process is gone; while the process
/// lives, the job comes back as soon as it may work. The analysis of the collection does the same with a schedule of its own.
/// </summary>
/// <param name="context">
/// The context.
/// </param>
/// <param name="power">
/// The power.
/// </param>
/// <param name="switches">
/// «Работать от батареи».
/// </param>
/// <param name="calm">
/// When a job may work.
/// </param>
/// <param name="time">
/// The clock.
/// </param>
/// <param name="logger">
/// The log.
/// </param>
internal sealed class PowerJobs(Context context, BackgroundPower power, BackgroundSwitches switches, BackgroundCalm calm, TimeProvider time,
    ILogger<PowerJobs> logger)
{
    /// <summary>
    /// The moment before which a job does not run, in its extras: the system does not tell it.
    /// </summary>
    internal const string Moment = "at";

    /// <summary>
    /// Held by whoever reads a job of this class and then schedules or cancels it, together with the look at its consent: a job that was taken away
    /// or armed anew in between is never put back as it was.
    /// </summary>
    internal static readonly Lock Gate = new();

    private static readonly int[] Periodic =
    [
        RecommendationScheduler.GraphJobId, RecommendationScheduler.ProfileJobId, RecommendationScheduler.MetricsJobId, FollowCheckScheduler.JobId, QualityReplacementJobs.JobId,
    ];

    private static readonly int[] Once =
    [
        UpgradeJobs.JobId, WishlistRecheckJobs.JobId, PodcastJobs.JobId, DownloadJobService.AutomaticJobId, NetworkStockScheduler.ChargingJobId, NetworkStockScheduler.IdleJobId,
        .. EditionScheduler.JobIds, .. Enumerable.Range(MaintenanceBatchScheduler.FirstJobId, MaintenanceBatchScheduler.JobIdCount),
    ];

    private readonly PowerJobRefit _jobs = new(new Table(context, power, logger), () => power.NeedsCharger, () => calm.MayWork, time, Gate);

    /// <summary>
    /// Follows the switch and the calm from now on and moves the jobs an earlier version has scheduled.
    /// </summary>
    internal void Start()
    {
        switches.Changed += () => _ = Task.Run(() => Safely(_jobs.Refit));
        calm.FollowChanges(() => _ = Task.Run(() => Safely(_jobs.GoOn)));
        Safely(_jobs.Refit);
    }

    /// <summary>
    /// Asks for the power a job that runs once needs, and for its moment.
    /// </summary>
    /// <param name="builder">
    /// The job. Its extras are replaced.
    /// </param>
    /// <param name="wait">
    /// How long it waits at least.
    /// </param>
    internal void AskOnce(JobInfo.Builder builder, TimeSpan wait)
    {
        using var extras = new PersistableBundle();
        extras.PutLong(Moment, (time.GetUtcNow() + wait).ToUnixTimeMilliseconds());
        builder.SetExtras(extras);
        if (wait > TimeSpan.Zero)
            builder.SetMinimumLatency((long)wait.TotalMilliseconds);
        Ask(builder);
    }

    /// <summary>
    /// Asks for the power a job needs. Without the charger the battery must not be low: the floor of the system, below that of the app.
    /// </summary>
    /// <param name="builder">
    /// The job.
    /// </param>
    internal void Ask(JobInfo.Builder builder) => Ask(builder, power);

    private static void Ask(JobInfo.Builder builder, BackgroundPower power)
    {
        builder.SetRequiresCharging(power.NeedsCharger);
        if (!power.NeedsCharger)
            builder.SetRequiresBatteryNotLow(true);
    }

    /// <summary>
    /// Watches a run of a job.
    /// </summary>
    /// <param name="parameters">
    /// The job.
    /// </param>
    /// <param name="token">
    /// Ends the run for another reason.
    /// </param>
    /// <returns>
    /// The run, or <see langword="null"/> for a job that does not keep to the calm.
    /// </returns>
    internal Run? Begin(JobParameters parameters, CancellationToken token) => parameters.JobId == DownloadJobService.AutomaticJobId ? Enter(parameters)
        : IsJob(parameters.JobId) ? new Run(this, parameters, calm.FollowWork(token), token) : null;

    /// <summary>
    /// Marks a run of a job whose work looks at the calm itself: the executor of the downloads also works for the owner.
    /// </summary>
    /// <param name="parameters">
    /// The job.
    /// </param>
    /// <returns>
    /// The run.
    /// </returns>
    internal Run Enter(JobParameters parameters) => new(this, parameters, null, default);

    private bool MayWork => calm.MayWork;

    private static bool IsJob(int jobId) => Periodic.Contains(jobId) || Once.Contains(jobId);

    private static DateTimeOffset? AtOf(PersistableBundle? extras) =>
        extras?.ContainsKey(Moment) == true ? DateTimeOffset.FromUnixTimeMilliseconds(extras.GetLong(Moment)) : null;

    private void Safely(Action work)
    {
        try
        {
            work();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            logger.LogWarning($"The jobs could not follow the power ({exception.GetType().Name}).");
        }
    }

    private sealed class Table(Context context, BackgroundPower power, ILogger logger) : IPowerJobTable
    {
        private JobScheduler? Scheduler => context.GetSystemService(Context.JobSchedulerService) as JobScheduler;

        public IReadOnlyList<int> Pending => [.. (Scheduler?.AllPendingJobs ?? []).Select(job => job.Id).Where(IsJob)];

        public PowerJob? Find(int jobId)
        {
            using var job = Scheduler?.GetPendingJob(jobId);
            return job is null ? null : new PowerJob(job.IsRequireCharging, job.IsPeriodic, AtOf(job.Extras), TimeSpan.FromMilliseconds(job.MinLatencyMillis));
        }

        public void Schedule(int jobId, TimeSpan wait)
        {
            try
            {
                if (Scheduler is not { } scheduler)
                    return;
                using var pending = scheduler.GetPendingJob(jobId);
                if (pending is null)
                    return;

                using var builder = new JobInfo.Builder(jobId, pending.Service);
                builder.SetExtras(pending.Extras);
                builder.SetRequiredNetwork(pending.RequiredNetwork);
                if (pending.RequiredNetwork is not null)
                    builder.SetEstimatedNetworkBytes(pending.EstimatedNetworkDownloadBytes, pending.EstimatedNetworkUploadBytes);
                builder.SetRequiresDeviceIdle(pending.IsRequireDeviceIdle);
                builder.SetRequiresBatteryNotLow(pending.IsRequireBatteryNotLow);
                builder.SetPersisted(pending.IsPersisted);
                Ask(builder, power);
                if (pending.IsPeriodic)
                    builder.SetPeriodic(pending.IntervalMillis, pending.FlexMillis);
                else if (wait > TimeSpan.Zero)
                    builder.SetMinimumLatency((long)wait.TotalMilliseconds);
                using var job = builder.Build()!;
                if (scheduler.Schedule(job) != JobScheduler.ResultSuccess)
                    logger.LogWarning($"The job {jobId} could not follow the power.");
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                logger.LogWarning($"The job {jobId} could not follow the power ({exception.GetType().Name}).");
            }
        }
    }

    /// <summary>
    /// A run of a job that keeps to the calm.
    /// </summary>
    internal sealed class Run : IDisposable
    {
        private readonly PowerJobs _jobs;
        private readonly int _jobId;
        private readonly DateTimeOffset? _at;
        private readonly CancellationToken _system;
        private readonly ConditionWatch? _watch;
        private readonly IDisposable? _scheduled;

        internal Run(PowerJobs jobs, JobParameters parameters, ConditionWatch? watch, CancellationToken token)
        {
            (_jobs, _jobId, _at, _system, _watch) = (jobs, parameters.JobId, AtOf(parameters.Extras), token, watch);
            jobs._jobs.Begin(_jobId);
            Token = watch?.Token ?? token;
            _scheduled = watch is null ? null : ScheduledRun.Begin(() => watch.Holds);
        }

        /// <summary>
        /// Cancelled when the run must end: the system stopped it, the power is gone, or the owner needs the phone.
        /// </summary>
        internal CancellationToken Token { get; }

        /// <summary>
        /// Whether the run had to end without the system asking for it.
        /// </summary>
        internal bool HadToEnd => Token.IsCancellationRequested && !_system.IsCancellationRequested;

        /// <summary>
        /// Whether the work goes on in another run, which the system was asked for.
        /// </summary>
        internal bool GoesOn { get; set; }

        /// <summary>
        /// Whether the work has left a rest the system was asked to bring back, see <see cref="Postpone"/>.
        /// </summary>
        internal bool IsPostponed { get; private set; }

        /// <summary>
        /// Leaves the rest of the work to another run. Where the power and the owner are not in its way something else is, such as the network: then only
        /// the system brings the job back, each time later.
        /// </summary>
        internal void Postpone() => (IsPostponed, GoesOn) = (true, !_jobs.MayWork);

        /// <inheritdoc />
        public void Dispose()
        {
            _scheduled?.Dispose();
            _watch?.Dispose();
            _jobs.Safely(() => _jobs._jobs.End(_jobId, _at, GoesOn));
        }
    }
}
