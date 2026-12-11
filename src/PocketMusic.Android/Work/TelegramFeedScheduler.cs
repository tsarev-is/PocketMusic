using Android.App.Job;
using Android.Content;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Sources.Telegram;

namespace PocketMusic.Android.Work;

/// <summary>
/// The background refresh of the Telegram feed: a periodic job of <see cref="MaintenanceJobService"/> every 6 hours, with a network and
/// a battery that is not low. The job asks the selected channels for new messages only; it never downloads files.
/// </summary>
internal static class TelegramFeedScheduler
{
    internal const int JobId = 7004;

    /// <summary>
    /// Schedules the job while the owner wants the background refresh, and cancels it otherwise.
    /// </summary>
    /// <param name="context">
    /// The context.
    /// </param>
    /// <param name="feed">
    /// The feed, with the switches of the owner.
    /// </param>
    internal static void Sync(Context context, TelegramFeed feed)
    {
        if (context.GetSystemService(Context.JobSchedulerService) is not JobScheduler scheduler)
            return;
        var session = feed.Session;
        var wanted = session.SignedIn && session.Preferences.BackgroundRefresh && session.FeedAllowed && session.Preferences.Channels.Count > 0;
        if (!wanted)
        {
            scheduler.Cancel(JobId);
            return;
        }
        if (scheduler.GetPendingJob(JobId) is not null)
            return;

        using var component = new ComponentName(context, Java.Lang.Class.FromType(typeof(MaintenanceJobService)));
        using var builder = new JobInfo.Builder(JobId, component);
        builder.SetRequiredNetworkType(NetworkType.Any);
        builder.SetRequiresBatteryNotLow(true);
        builder.SetPeriodic((long)TelegramFeed.Interval.TotalMilliseconds, (long)TimeSpan.FromHours(1).TotalMilliseconds);
        builder.SetPersisted(true);
        using var job = builder.Build()!;
        if (scheduler.Schedule(job) != JobScheduler.ResultSuccess)
            MainApplication.Services.GetRequiredService<ILogger<MaintenanceJobService>>()
                .LogWarning("The background refresh of the Telegram feed could not be scheduled.");
    }

    /// <summary>
    /// Runs the refresh when it is due.
    /// </summary>
    /// <param name="services">
    /// The services.
    /// </param>
    /// <param name="token">
    /// Stops the run.
    /// </param>
    /// <returns>
    /// Whether the job asks to run again before its next period: never, the next period retries.
    /// </returns>
    internal static async Task<bool> RunAsync(IServiceProvider services, CancellationToken token)
    {
        if (!services.GetRequiredService<INetworkStatus>().IsConnected)
            return false;
        // A stopped run (a wait, no answer) tries again at the next period; the period is the floor of 6 hours anyway.
        await services.GetRequiredService<TelegramFeed>().RefreshInBackgroundAsync(token).ConfigureAwait(false);
        return false;
    }
}
