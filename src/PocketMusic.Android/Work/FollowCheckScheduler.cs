using Android.App.Job;
using Android.Content;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition.Follow;
using PocketMusic.Core.Library;
using PocketMusic.Core.Metadata.Outbound;

namespace PocketMusic.Android.Work;

/// <summary>
/// The daily check of new releases of the subscriptions: a periodic job of <see cref="MaintenanceJobService"/> once a day, on an
/// unmetered network and a battery that is not low, scheduled while «Похожесть и новые релизы» is on.
/// </summary>
internal static class FollowCheckScheduler
{
    internal const int JobId = 7005;

    private static readonly TimeSpan Period = TimeSpan.FromDays(1);

    /// <summary>
    /// Schedules the job while the operation is on, and cancels it otherwise.
    /// </summary>
    /// <param name="context">
    /// The context.
    /// </param>
    /// <param name="services">
    /// The switches of «Внешние сервисы».
    /// </param>
    internal static void Sync(Context context, ExternalServices services)
    {
        if (context.GetSystemService(Context.JobSchedulerService) is not JobScheduler scheduler)
            return;
        if (!services.IsOperationEnabled(OutboundOperation.NewReleases))
        {
            scheduler.Cancel(JobId);
            return;
        }
        if (scheduler.GetPendingJob(JobId) is not null)
            return;

        using var component = new ComponentName(context, Java.Lang.Class.FromType(typeof(MaintenanceJobService)));
        using var builder = new JobInfo.Builder(JobId, component);
        builder.SetRequiredNetworkType(NetworkType.Unmetered);
        builder.SetRequiresBatteryNotLow(true);
        builder.SetPeriodic((long)Period.TotalMilliseconds, (long)TimeSpan.FromHours(6).TotalMilliseconds);
        builder.SetPersisted(true);
        using var job = builder.Build()!;
        if (scheduler.Schedule(job) != JobScheduler.ResultSuccess)
            MainApplication.Services.GetRequiredService<ILogger<MaintenanceJobService>>()
                .LogWarning("The check of new releases could not be scheduled.");
    }

    /// <summary>
    /// Runs the check and shows one notification of what it found.
    /// </summary>
    /// <param name="context">
    /// The job service.
    /// </param>
    /// <param name="services">
    /// The services.
    /// </param>
    /// <param name="token">
    /// Stops the run; the artists not checked wait for the next one.
    /// </param>
    /// <returns>
    /// Whether the job asks to run again before its next period: the library was still starting, or the check was deferred.
    /// </returns>
    internal static Task<bool> RunAsync(Context context, IServiceProvider services, CancellationToken token)
    {
        var reconciler = services.GetRequiredService<PocketMusic.Core.DataSafety.Reconciliation.Reconciler>();
        var notifications = services.GetRequiredService<FollowNotifications>();
        return FollowCheckJob.RunAsync(services.GetRequiredService<ICollectionStatus>(), t => reconciler.Completion.WaitAsync(t),
            services.GetRequiredService<FollowCheck>(), services.GetRequiredService<ArtistFollows>(), found => notifications.Show(context, found), token);
    }
}
