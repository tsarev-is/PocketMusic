using Android.App.Job;
using Android.Content;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Background;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.Core.Recommendations.Evaluation;
using PocketMusic.Core.Recommendations.Graph;
using PocketMusic.Core.Recommendations.Taste;

namespace PocketMusic.Android.Work;

/// <summary>
/// The periodic jobs of the recommendations in <see cref="MaintenanceJobService"/>: the daily update of the graph of artists and of the feed of new releases on an
/// unmetered network, the daily calculation of the taste from the journal with the orders the weekly comparison needs, and the weekly measures. The first and the last wait for the power.
/// </summary>
internal static class RecommendationScheduler
{
    internal const int GraphJobId = 7007;
    internal const int ProfileJobId = 7008;
    internal const int MetricsJobId = 7009;

    /// <summary>
    /// Whether a job belongs to the recommendations.
    /// </summary>
    /// <param name="jobId">
    /// The job.
    /// </param>
    /// <returns>
    /// <see langword="true"/> for the three jobs of this class.
    /// </returns>
    internal static bool IsJob(int jobId) => jobId is GraphJobId or ProfileJobId or MetricsJobId;

    /// <summary>
    /// Schedules the jobs. The one that asks the network exists only while the owner allows «Похожесть и новые релизы».
    /// </summary>
    /// <param name="context">
    /// The context.
    /// </param>
    /// <param name="services">
    /// The services.
    /// </param>
    internal static void Start(Context context, IServiceProvider services)
    {
        var external = services.GetRequiredService<ExternalServices>();
        var power = services.GetRequiredService<PowerJobs>();
        void Sync(object? sender, EventArgs args)
        {
            try
            {
                lock (PowerJobs.Gate)
                {
                    if (external.IsOperationEnabled(OutboundOperation.ArtistSimilarity))
                        Schedule(context, GraphJobId, TimeSpan.FromDays(1), builder => power.Ask(builder.SetRequiredNetworkType(NetworkType.Unmetered)!));
                    else
                        (context.GetSystemService(Context.JobSchedulerService) as JobScheduler)?.Cancel(GraphJobId);
                }
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                services.GetRequiredService<ILogger<MaintenanceJobService>>().LogWarning("The update of similar artists could not be scheduled ({ErrorType}).",
                    exception.GetType().Name);
            }
        }

        external.OperationToggled += Sync;
        Sync(null, EventArgs.Empty);
        Schedule(context, ProfileJobId, TimeSpan.FromDays(1), power.Ask);
        Schedule(context, MetricsJobId, TimeSpan.FromDays(7), power.Ask);
    }

    /// <summary>
    /// Runs a job.
    /// </summary>
    /// <param name="jobId">
    /// The job.
    /// </param>
    /// <param name="services">
    /// The services.
    /// </param>
    /// <param name="token">
    /// Stops the run.
    /// </param>
    /// <returns>
    /// Whether the job runs again before its next period: the update of the graph that waited for Wi-Fi or for the end of the music.
    /// </returns>
    internal static async Task<bool> RunAsync(int jobId, IServiceProvider services, CancellationToken token)
    {
        switch (jobId)
        {
            case GraphJobId:
                // The common feed is one request; it goes first, so that a long list of artists does not keep the radar waiting.
                var feed = await services.GetRequiredService<FreshReleases>().RunAsync(token).ConfigureAwait(false);
                await services.GetRequiredService<EditionService>().RefreshProvisionalAsync(token).ConfigureAwait(false);
                return await services.GetRequiredService<ArtistGraphRefresh>().RunAsync(token).ConfigureAwait(false) == GraphRefreshOutcome.Deferred ||
                    feed == GraphRefreshOutcome.Deferred;
            case ProfileJobId:
                await services.GetRequiredService<AffinityStore>().RebuildAsync(token).ConfigureAwait(false);
                ScheduledRun.Check(token);
                await services.GetRequiredService<ArtistGraphStore>().RebuildLocalAsync(token).ConfigureAwait(false);
                ScheduledRun.Check(token);
                await services.GetRequiredService<RecommendationMetrics>().GuessAsync(token).ConfigureAwait(false);
                return false;
            default:
                await services.GetRequiredService<RecommendationMetrics>().RunAsync(token).ConfigureAwait(false);
                return false;
        }
    }

    private static void Schedule(Context context, int jobId, TimeSpan period, Action<JobInfo.Builder> conditions)
    {
        lock (PowerJobs.Gate)
        {
            if (context.GetSystemService(Context.JobSchedulerService) is not JobScheduler scheduler || scheduler.GetPendingJob(jobId) is not null)
                return;

            using var component = new ComponentName(context, Java.Lang.Class.FromType(typeof(MaintenanceJobService)));
            using var builder = new JobInfo.Builder(jobId, component);
            conditions(builder);
            builder.SetPeriodic((long)period.TotalMilliseconds);
            builder.SetPersisted(true);
            using var job = builder.Build()!;
            if (scheduler.Schedule(job) != JobScheduler.ResultSuccess)
                MainApplication.Services.GetRequiredService<ILogger<MaintenanceJobService>>().LogWarning("The recommendation job {JobId} could not be scheduled.", jobId);
        }
    }
}
