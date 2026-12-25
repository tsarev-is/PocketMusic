using Android.App.Job;
using Android.Content;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Sync;

namespace PocketMusic.Android.Work;

/// <summary>
/// Visits the paired computer while the app is closed: once after the owner has left it, and every hour, so that music added on the
/// computer comes by itself. Without a paired computer nothing is scheduled.
/// </summary>
internal static class DeviceLinkJobs
{
    internal const int OnceJobId = 7053;
    internal const int PeriodicJobId = 7054;

    private static readonly TimeSpan Period = TimeSpan.FromHours(1);

    // The app itself makes the visit right after it is left; the job is for what the system cut short.
    private static readonly TimeSpan Delay = TimeSpan.FromSeconds(45);

    internal static bool IsJob(int jobId) => jobId is OnceJobId or PeriodicJobId;

    /// <summary>
    /// Schedules the visits, or cancels them when no computer is paired any more.
    /// </summary>
    /// <param name="context">
    /// The context.
    /// </param>
    /// <param name="services">
    /// The services.
    /// </param>
    /// <param name="once">
    /// Whether the app was just left.
    /// </param>
    internal static void Schedule(Context context, IServiceProvider services, bool once)
    {
        if (context.GetSystemService(Context.JobSchedulerService) is not JobScheduler scheduler)
            return;
        if (!services.GetRequiredService<DeviceSync>().HasComputer)
        {
            scheduler.Cancel(OnceJobId);
            scheduler.Cancel(PeriodicJobId);
            return;
        }

        using var component = new ComponentName(context, Java.Lang.Class.FromType(typeof(MaintenanceJobService)));
        if (once)
        {
            using var builder = new JobInfo.Builder(OnceJobId, component);
            builder.SetRequiredNetworkType(NetworkType.Unmetered);
            builder.SetMinimumLatency((long)Delay.TotalMilliseconds);
            Schedule(scheduler, builder, services);
        }

        // A job of an earlier version may still have another period.
        if (scheduler.GetPendingJob(PeriodicJobId) is not { } pending || pending.IntervalMillis != (long)Period.TotalMilliseconds)
        {
            using var builder = new JobInfo.Builder(PeriodicJobId, component);
            builder.SetRequiredNetworkType(NetworkType.Unmetered);
            builder.SetRequiresBatteryNotLow(true);
            builder.SetPeriodic((long)Period.TotalMilliseconds);
            builder.SetPersisted(true);
            Schedule(scheduler, builder, services);
        }
    }

    private static void Schedule(JobScheduler scheduler, JobInfo.Builder builder, IServiceProvider services)
    {
        using var job = builder.Build()!;
        if (scheduler.Schedule(job) != JobScheduler.ResultSuccess)
            services.GetRequiredService<ILogger<MaintenanceJobService>>().LogWarning("The visit of the computer could not be scheduled.");
    }

    /// <summary>
    /// Makes one visit.
    /// </summary>
    /// <param name="services">
    /// The services.
    /// </param>
    /// <param name="token">
    /// Stops it: what has arrived stays.
    /// </param>
    /// <returns>
    /// A task that ends with the visit; a computer that is off is asked again the next time.
    /// </returns>
    internal static async Task RunAsync(IServiceProvider services, CancellationToken token)
    {
        if (await EditionScheduler.IsReadyAsync(services, token).ConfigureAwait(false))
            await services.GetRequiredService<DeviceLink>().VisitAsync(token).ConfigureAwait(false);
    }
}
