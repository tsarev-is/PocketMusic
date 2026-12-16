using Android.App;
using Android.App.Job;
using Android.Content;
using Android.OS;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Background;
using PocketMusic.Core.DataSafety.Backup;
using PocketMusic.Core.Library;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.Core.Recommendations.Fragments;
using PocketMusic.Core.Recommendations.Graph;

namespace PocketMusic.Android.Work;

/// <summary>
/// The night jobs of the generated lists in <see cref="MaintenanceJobService"/>. The editions are made as soon as the phone has the
/// power or while it is idle, whichever comes first after three in the morning: two jobs, and the one that runs takes the other away. When it
/// has made new editions, the same run receives their tracks from the network into the stock. The feed of new releases and, without a sound
/// model, the shelf «Можно скачать» have a job of their own on an unmetered network. With a model the shelf works from midnight on in two jobs
/// of its own, in the same way. «Сейчас подходит» has a job before each of its hours. Each job runs once and is armed
/// again under its second number (<see cref="EditionJobs"/>). What a night has missed is made by one more job, once the owner has left the app.
/// </summary>
internal static class EditionScheduler
{
    internal const int ChargingJobId = 7011;
    internal const int ChargingNextJobId = 7012;
    internal const int IdleJobId = 7013;
    internal const int IdleNextJobId = 7014;
    internal const int NetworkJobId = 7015;
    internal const int NetworkNextJobId = 7016;

    // 7017 belongs to the recheck of the wishlist, 7018 to the recaps.
    internal const int ShelfChargingJobId = 7019;
    internal const int ShelfChargingNextJobId = 7020;
    internal const int ShelfIdleJobId = 7021;
    internal const int ShelfIdleNextJobId = 7022;
    internal const int SlotsJobId = 7023;
    internal const int SlotsNextJobId = 7024;
    internal const int CatchUpJobId = 7051;

    private static readonly TimeSpan StartTimeout = TimeSpan.FromMinutes(2);

    // The first seconds after the app comes to the front belong to its screens.
    internal static readonly TimeSpan CatchUpDelay = TimeSpan.FromSeconds(3);

    private static readonly Dictionary<EditionJobKind, (int First, int Second)> Ids = new()
    {
        [EditionJobKind.Charging] = (ChargingJobId, ChargingNextJobId),
        [EditionJobKind.Idle] = (IdleJobId, IdleNextJobId),
        [EditionJobKind.Network] = (NetworkJobId, NetworkNextJobId),
        [EditionJobKind.ShelfCharging] = (ShelfChargingJobId, ShelfChargingNextJobId),
        [EditionJobKind.ShelfIdle] = (ShelfIdleJobId, ShelfIdleNextJobId),
        [EditionJobKind.Slots] = (SlotsJobId, SlotsNextJobId),
    };

    /// <summary>
    /// The numbers of all jobs of this class.
    /// </summary>
    internal static IEnumerable<int> JobIds => Ids.Values.SelectMany(pair => new[] { pair.First, pair.Second }).Append(CatchUpJobId);

    /// <summary>
    /// Whether a job belongs to the generated lists.
    /// </summary>
    /// <param name="jobId">
    /// The job.
    /// </param>
    /// <returns>
    /// <see langword="true"/> for the jobs of this class.
    /// </returns>
    internal static bool IsJob(int jobId) => jobId is >= ChargingJobId and <= NetworkNextJobId or >= ShelfChargingJobId and <= SlotsNextJobId or CatchUpJobId;

    /// <summary>
    /// Whether a job of this class loads the network, so that it takes its turn with the other automatic work.
    /// </summary>
    /// <param name="jobId">
    /// The job.
    /// </param>
    /// <returns>
    /// <see langword="true"/> for the jobs of the feed and of the shelf.
    /// </returns>
    internal static bool UsesNetwork(int jobId) => jobId is NetworkJobId or NetworkNextJobId || IsShelf(jobId);

    private static bool IsShelf(int jobId) => jobId is >= ShelfChargingJobId and <= ShelfIdleNextJobId;

    /// <summary>
    /// Schedules the jobs. The one that asks the network exists only while the owner allows «Похожесть и новые релизы» or
    /// «Кандидаты "Открытий"».
    /// </summary>
    /// <param name="context">
    /// The context.
    /// </param>
    /// <param name="services">
    /// The services.
    /// </param>
    internal static void Start(Context context, IServiceProvider services)
    {
        services.GetRequiredService<ExternalServices>().OperationToggled += (_, _) => EnsureScheduled(context, services);
        services.GetRequiredService<BackgroundSwitches>().Changed += () => EnsureScheduled(context, services);
        EnsureScheduled(context, services);

        // A process that was killed in the middle of a search left its fragments in the cache.
        services.GetRequiredService<ICandidateSound>().Clear();
    }

    /// <summary>
    /// Arms the missing jobs for the next night and moves those armed by another time zone.
    /// </summary>
    /// <param name="context">
    /// The context.
    /// </param>
    /// <param name="services">
    /// The services.
    /// </param>
    internal static void EnsureScheduled(Context context, IServiceProvider services) => WithJobs(context, services, jobs => jobs.Arm(NetworkAllowed(services), ShelfAllowed(services), EditionsAllowed(services)));

    /// <summary>
    /// Arms the next night after a job has ended.
    /// </summary>
    /// <param name="context">
    /// The context.
    /// </param>
    /// <param name="services">
    /// The services.
    /// </param>
    /// <param name="jobId">
    /// The job that ends; the system still counts it as pending.
    /// </param>
    /// <param name="made">
    /// Whether it did its work.
    /// </param>
    internal static void Ended(Context context, IServiceProvider services, int jobId, bool made) =>
        WithJobs(context, services, jobs => jobs.Ended(jobId, made, NetworkAllowed(services), ShelfAllowed(services), EditionsAllowed(services)));

    /// <summary>
    /// Runs a job.
    /// </summary>
    /// <param name="jobId">
    /// The job.
    /// </param>
    /// <param name="context">
    /// The job service.
    /// </param>
    /// <param name="services">
    /// The services.
    /// </param>
    /// <param name="token">
    /// Stops the run.
    /// </param>
    /// <returns>
    /// Whether the work of the night is done; the jobs are armed again by the caller.
    /// </returns>
    internal static async Task<bool> RunAsync(int jobId, Context context, IServiceProvider services, CancellationToken token)
    {
        var clock = services.GetRequiredService<TimeProvider>();
        var started = clock.GetTimestamp();
        if (!await IsReadyAsync(services, token).ConfigureAwait(false))
            return false;

        var editions = services.GetRequiredService<EditionService>();
        var discovery = services.GetRequiredService<DiscoveryShelf>();
        if (IsShelf(jobId))
        {
            // Without a model the shelf of the graph is searched with the feed, at three.
            if (!await discovery.HearsAsync(token).ConfigureAwait(false))
                return true;

            var heard = await discovery.RunAsync(token).ConfigureAwait(false);
            if (heard == GraphRefreshOutcome.Deferred)
                services.GetRequiredService<ILogger<MaintenanceJobService>>().LogInformation("The search for candidates goes on later.");
            return heard != GraphRefreshOutcome.Deferred;
        }

        if (jobId is SlotsJobId or SlotsNextJobId)
        {
            await editions.RunSlotAsync(token).ConfigureAwait(false);
            return true;
        }

        if (jobId == CatchUpJobId)
        {
            await editions.RunDueAsync(ahead: false, token).ConfigureAwait(false);
            return true;
        }

        if (!UsesNetwork(jobId))
        {
            // This job runs every night, whatever the owner allows: the pool gets old also when nothing fills it.
            await services.GetRequiredService<NetworkPoolJob>().ExpireAsync(token).ConfigureAwait(false);
            var published = new List<long>();
            if (await editions.RunDueAsync(ahead: true, published, token).ConfigureAwait(false) > 0 && published.Count > 0)
                await FollowWithStockAsync(jobId, context, services, started, published, token).ConfigureAwait(false);
            return true;
        }

        // The feed goes first: «Радар релизов» of the morning waits for it.
        await services.GetRequiredService<FreshReleases>().RunAsync(token).ConfigureAwait(false);
        await editions.RefreshProvisionalAsync(token).ConfigureAwait(false);
        if (await discovery.HearsAsync(token).ConfigureAwait(false))
            return await PoolAsync(services, token).ConfigureAwait(false);

        var shelf = await discovery.RunAsync(token).ConfigureAwait(false);
        if (shelf == GraphRefreshOutcome.Deferred)
            services.GetRequiredService<ILogger<MaintenanceJobService>>().LogInformation("The search for candidates goes on the next night.");
        return shelf != GraphRefreshOutcome.Deferred && await PoolAsync(services, token).ConfigureAwait(false);
    }

    // The new mixes are worth little in the morning when their tracks from the network still have to be found: the stock receives them now,
    // while the phone may still be on the charger and awake. The editions are made whatever becomes of that.
    private static async Task FollowWithStockAsync(int jobId, Context context, IServiceProvider services, long started, IReadOnlyCollection<long> published,
        CancellationToken token)
    {
        try
        {
            await NetworkStockScheduler.FollowEditionsAsync(context, services, jobId, started, published, token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException && !token.IsCancellationRequested)
        {
            services.GetRequiredService<ILogger<MaintenanceJobService>>().LogWarning("The tracks of the new editions were not received ({ErrorType}).", exception.GetType().Name);
        }
    }

    // The tracks outside the collection for the radio and the mixes. What does not fit into this night goes on the next one.
    private static async Task<bool> PoolAsync(IServiceProvider services, CancellationToken token) =>
        await services.GetRequiredService<NetworkPoolJob>().RunAsync(token).ConfigureAwait(false) != GraphRefreshOutcome.Deferred;

    /// <summary>
    /// Arms the job of the editions that should be out already and are not: called when the app comes to the front. They are made as all work in the
    /// background is, once the app has left the screen and no music plays. Those of the coming morning are left to the night.
    /// </summary>
    /// <param name="context">
    /// The context.
    /// </param>
    /// <param name="services">
    /// The services.
    /// </param>
    /// <returns>
    /// A task that completes when the job is armed, or nothing is missing.
    /// </returns>
    internal static async Task CatchUpAsync(Context context, IServiceProvider services)
    {
        try
        {
            await Task.Delay(CatchUpDelay).ConfigureAwait(false);
            if (!await IsReadyAsync(services, default).ConfigureAwait(false))
                return;

            EnsureScheduled(context, services);
            if (await services.GetRequiredService<EditionService>().IsDueAsync().ConfigureAwait(false))
                ArmCatchUp(context, services);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            services.GetRequiredService<ILogger<MaintenanceJobService>>().LogWarning(exception, "The delayed lists could not be scheduled.");
        }
    }

    // A run that meets the open app ends at once, and the job comes back when the owner has left.
    private static void ArmCatchUp(Context context, IServiceProvider services)
    {
        if (context.GetSystemService(Context.JobSchedulerService) is not JobScheduler scheduler)
            return;
        lock (PowerJobs.Gate)
        {
            if (scheduler.GetPendingJob(CatchUpJobId) is not null)
                return;
            using var component = new ComponentName(context, Java.Lang.Class.FromType(typeof(MaintenanceJobService)));
            using var builder = new JobInfo.Builder(CatchUpJobId, component);
            builder.SetPersisted(true);
            services.GetRequiredService<PowerJobs>().AskOnce(builder, TimeSpan.Zero);
            using var job = builder.Build()!;
            if (scheduler.Schedule(job) != JobScheduler.ResultSuccess)
                services.GetRequiredService<ILogger<MaintenanceJobService>>().LogWarning("The delayed lists could not be scheduled.");
        }
    }

    /// <summary>
    /// Moves the jobs and the editions that are not out yet to the clock of another time zone.
    /// </summary>
    /// <param name="context">
    /// The context.
    /// </param>
    /// <param name="services">
    /// The services.
    /// </param>
    /// <returns>
    /// A task that completes when the schedule follows the phone.
    /// </returns>
    internal static async Task FollowZoneAsync(Context context, IServiceProvider services)
    {
        try
        {
            TimeZoneInfo.ClearCachedData();
            EnsureScheduled(context, services);
            if (await IsReadyAsync(services, default).ConfigureAwait(false))
                await services.GetRequiredService<EditionStore>().FollowZoneAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            services.GetRequiredService<ILogger<MaintenanceJobService>>().LogWarning(exception, "The generated lists could not follow the time zone.");
        }
    }

    private static bool EditionsAllowed(IServiceProvider services) => services.GetRequiredService<BackgroundSwitches>().Editions;

    private static bool ShelfAllowed(IServiceProvider services) =>
        services.GetRequiredService<ExternalServices>().IsOperationEnabled(OutboundOperation.DiscoveryCandidates);

    private static bool NetworkAllowed(IServiceProvider services)
    {
        var external = services.GetRequiredService<ExternalServices>();
        return external.IsOperationEnabled(OutboundOperation.DiscoveryCandidates) || external.IsOperationEnabled(OutboundOperation.NewReleases);
    }

    /// <summary>
    /// Waits for the library to open and reads the time zone of the phone anew.
    /// </summary>
    /// <param name="services">
    /// The services.
    /// </param>
    /// <param name="token">
    /// Stops the waiting.
    /// </param>
    /// <returns>
    /// Whether the collection can be read.
    /// </returns>
    internal static async Task<bool> IsReadyAsync(IServiceProvider services, CancellationToken token)
    {
        // The runtime remembers the time zone of its start: after a flight the schedule follows the phone.
        TimeZoneInfo.ClearCachedData();
        try
        {
            return await BackupJobPolicy.WaitForOutcomeAsync(services.GetRequiredService<ICollectionStatus>(), StartTimeout, token).ConfigureAwait(false) == CollectionStatus.Ready;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    private static void WithJobs(Context context, IServiceProvider services, Action<EditionJobs> work)
    {
        var logger = services.GetRequiredService<ILogger<MaintenanceJobService>>();
        try
        {
            if (context.GetSystemService(Context.JobSchedulerService) is not JobScheduler scheduler)
                return;

            var clock = services.GetRequiredService<TimeProvider>();
            lock (PowerJobs.Gate)
                work(new EditionJobs(new Table(context, scheduler, clock, services.GetRequiredService<PowerJobs>(), logger), Ids, clock));
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            logger.LogWarning("The generated lists could not be scheduled ({ErrorType}).", exception.GetType().Name);
        }
    }

    private sealed class Table(Context context, JobScheduler scheduler, TimeProvider clock, PowerJobs power, ILogger logger) : IEditionJobTable
    {
        public DateTimeOffset? PendingFor(int jobId)
        {
            using var job = scheduler.GetPendingJob(jobId);
            return job is null ? null : DateTimeOffset.FromUnixTimeMilliseconds(job.Extras.GetLong(PowerJobs.Moment));
        }

        public void Schedule(int jobId, EditionJobKind kind, DateTimeOffset at)
        {
            using var component = new ComponentName(context, Java.Lang.Class.FromType(typeof(MaintenanceJobService)));
            using var builder = new JobInfo.Builder(jobId, component);
            using var extras = new PersistableBundle();
            extras.PutLong(PowerJobs.Moment, at.ToUnixTimeMilliseconds());
            _ = kind switch
            {
                EditionJobKind.Charging => builder,
                EditionJobKind.Idle => builder.SetRequiresDeviceIdle(true),
                EditionJobKind.ShelfCharging => builder.SetRequiredNetworkType(NetworkType.Unmetered),
                EditionJobKind.ShelfIdle => builder.SetRequiredNetworkType(NetworkType.Unmetered)!.SetRequiresDeviceIdle(true)!.SetRequiresBatteryNotLow(true),
                EditionJobKind.Slots => builder.SetRequiresBatteryNotLow(true),
                _ => builder.SetRequiredNetworkType(NetworkType.Unmetered)!.SetRequiresBatteryNotLow(true),
            };
            power.Ask(builder);
            builder.SetExtras(extras);
            builder.SetMinimumLatency(Math.Max(0, (long)(at - clock.GetUtcNow()).TotalMilliseconds));
            builder.SetPersisted(true);
            using var job = builder.Build()!;
            if (scheduler.Schedule(job) != JobScheduler.ResultSuccess)
                logger.LogWarning("The job {JobId} of the generated lists could not be scheduled.", jobId);
        }

        public void Cancel(int jobId) => scheduler.Cancel(jobId);
    }
}

/// <summary>
/// Hears that the phone came into another time zone, also while the app is not running.
/// </summary>
[BroadcastReceiver(Name = "com.pocketmusic.TimeZoneReceiver", Exported = false)]
[IntentFilter([Intent.ActionTimezoneChanged])]
public sealed class TimeZoneReceiver : BroadcastReceiver
{
    /// <inheritdoc />
    public override void OnReceive(Context? context, Intent? intent)
    {
        if (context?.ApplicationContext is not { } application || intent?.Action != Intent.ActionTimezoneChanged)
            return;

        var pending = GoAsync();
        _ = Task.Run(async () =>
        {
            try
            {
                // An hour the flight has skipped runs the job of the recaps at once. It needs no library, so it does not wait for one.
                TimeZoneInfo.ClearCachedData();
                RecapScheduler.EnsureScheduled(application, MainApplication.Services);
                await EditionScheduler.FollowZoneAsync(application, MainApplication.Services).ConfigureAwait(false);
            }
            finally
            {
                pending?.Finish();
            }
        });
    }
}
