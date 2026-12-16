using Android.App.Job;
using Android.Content;
using Android.Net;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Background;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Podcasts;

namespace PocketMusic.Android.Work;

internal sealed class PodcastJobs(Context context, ExternalServices services, PodcastRefresh refresh, PodcastDownloads downloads,
    INetworkStatus network, BackgroundCalm calm, PowerJobs power, IPlayingTracks playback, TimeProvider time, ILogger<PodcastJobs> logger)
{
    // 7001..7024 include retired 7004 and discovery 7019..7024. Batches use 7100..7199 and analysis uses 7200..7203.
    internal const int JobId = 7025;

    public async Task StartAsync()
    {
        await Task.WhenAll(services.Podcasts.Ready, services.PodcastNightRefresh.Ready).ConfigureAwait(false);
        services.Podcasts.Changed += Changed;
        services.PodcastNightRefresh.Changed += Changed;
        Schedule();
        try
        {
            await downloads.ClearAsync(revoked: true).ConfigureAwait(false);
            await downloads.ClearAsync(expired: true).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            logger.LogWarning("Cannot clean up podcast downloads ({Type}).", ex.GetType().Name);
        }
    }

    private void Changed(object? sender, EventArgs args) => Schedule();

    internal void Schedule(bool completed = false)
    {
        if (context.GetSystemService(Context.JobSchedulerService) is not JobScheduler scheduler)
            return;
        lock (PowerJobs.Gate)
        {
            if (!services.Podcasts.Enabled || !services.PodcastNightRefresh.Enabled)
            {
                scheduler.Cancel(JobId);
                return;
            }
            if (!completed && scheduler.GetPendingJob(JobId) is not null)
                return;
            using var component = new ComponentName(context, Java.Lang.Class.FromType(typeof(MaintenanceJobService)));
            using var networkBuilder = new NetworkRequest.Builder();
            networkBuilder.AddTransportType(TransportType.Wifi);
            networkBuilder.AddCapability(NetCapability.Internet);
            networkBuilder.AddCapability(NetCapability.NotMetered);
            using var request = networkBuilder.Build();
            using var builder = new JobInfo.Builder(JobId, component);
            builder.SetRequiredNetwork(request);
            builder.SetPersisted(true);
            power.AskOnce(builder, PodcastRefresh.UntilNight(time.GetLocalNow().DateTime, completed));
            using var job = builder.Build()!;
            if (scheduler.Schedule(job) != JobScheduler.ResultSuccess)
                logger.LogWarning("Android declined podcast refresh.");
        }
    }

    /// <summary>
    /// Runs the pass of the night.
    /// </summary>
    /// <param name="token">
    /// Stops the pass.
    /// </param>
    /// <returns>
    /// Whether the rest of the pass waits for its conditions this night.
    /// </returns>
    internal async Task<bool> RunAsync(CancellationToken token)
    {
        await Task.WhenAll(services.Podcasts.Ready, services.PodcastNightRefresh.Ready).WaitAsync(token).ConfigureAwait(false);
        var asked = OwnerRun.IsAsked;
        // The token is also cancelled on loss of the power or of the requested network.
        return await refresh.NightAsync(playback, () => (asked || calm.MayWork) && network.IsUnmetered && network.IsTariffFree, token).ConfigureAwait(false);
    }
}
