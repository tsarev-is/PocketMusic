using Android.App.Job;
using Android.Content;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition.Follow;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Metadata.Outbound;

namespace PocketMusic.Android.Work;

/// <summary>
/// The daily checks: the new releases of the subscriptions, then the quality of a few downloaded albums. A periodic job of
/// <see cref="MaintenanceJobService"/> once a day, on an unmetered network and a battery that is not low, scheduled while «Похожесть и новые
/// релизы» or «Искать альбомы в лучшем качестве» is on.
/// </summary>
internal static class FollowCheckScheduler
{
    internal const int JobId = 7005;

    private static readonly TimeSpan Period = TimeSpan.FromDays(1);

    /// <summary>
    /// Schedules the job while one of its checks is on, and cancels it otherwise.
    /// </summary>
    /// <param name="context">
    /// The context.
    /// </param>
    /// <param name="services">
    /// The switches of «Внешние сервисы».
    /// </param>
    /// <param name="power">
    /// What the job asks for.
    /// </param>
    internal static void Sync(Context context, ExternalServices services, PowerJobs power)
    {
        if (context.GetSystemService(Context.JobSchedulerService) is not JobScheduler scheduler)
            return;
        lock (PowerJobs.Gate)
        {
            // Until the consent to the check of the albums is read nothing is known about it: a job that waits stays.
            if (!services.IsOperationEnabled(OutboundOperation.NewReleases) && !services.AlbumQuality.Enabled)
            {
                if (!services.AlbumQuality.Ready.IsCompleted)
                    return;

                scheduler.Cancel(JobId);
                return;
            }
            if (scheduler.GetPendingJob(JobId) is not null)
                return;

            using var component = new ComponentName(context, Java.Lang.Class.FromType(typeof(MaintenanceJobService)));
            using var builder = new JobInfo.Builder(JobId, component);
            builder.SetRequiredNetworkType(NetworkType.Unmetered);
            builder.SetRequiresBatteryNotLow(true);
            power.Ask(builder);
            builder.SetPeriodic((long)Period.TotalMilliseconds, (long)TimeSpan.FromHours(6).TotalMilliseconds);
            builder.SetPersisted(true);
            using var job = builder.Build()!;
            if (scheduler.Schedule(job) != JobScheduler.ResultSuccess)
                MainApplication.Services.GetRequiredService<ILogger<MaintenanceJobService>>()
                    .LogWarning("The daily checks could not be scheduled.");
        }
    }

    /// <summary>
    /// Runs the checks and shows one notification of the new releases.
    /// </summary>
    /// <param name="context">
    /// The job service.
    /// </param>
    /// <param name="services">
    /// The services.
    /// </param>
    /// <param name="token">
    /// Stops the run; the artists and the albums not checked wait for the next one.
    /// </param>
    /// <returns>
    /// Whether the job asks to run again before its next period: the library was still starting, or a check was deferred.
    /// </returns>
    internal static async Task<bool> RunAsync(Context context, IServiceProvider services, CancellationToken token)
    {
        var again = await CheckReleasesAsync(context, services, token).ConfigureAwait(false);
        return await EditionScheduler.IsReadyAsync(services, token).ConfigureAwait(false)
            && await services.GetRequiredService<AlbumQualityCheck>().RunAsync(token).ConfigureAwait(false) == AlbumQualityOutcome.Deferred || again;
    }

    /// <summary>
    /// Checks the new releases alone.
    /// </summary>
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
    /// Whether something is left for later.
    /// </returns>
    internal static async Task<bool> CheckReleasesAsync(Context context, IServiceProvider services, CancellationToken token)
    {
        var reconciler = services.GetRequiredService<PocketMusic.Core.DataSafety.Reconciliation.Reconciler>();
        var notifications = services.GetRequiredService<FollowNotifications>();
        return await FollowCheckJob.RunAsync(services.GetRequiredService<ICollectionStatus>(), t => reconciler.Completion.WaitAsync(t),
            services.GetRequiredService<FollowCheck>(), services.GetRequiredService<ArtistFollows>(), found => notifications.Show(context, found), token)
            .ConfigureAwait(false);
    }
}
