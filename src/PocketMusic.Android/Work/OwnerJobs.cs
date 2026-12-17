using Android.App.Job;
using Android.Content;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PocketMusic.Android.Analysis;
using PocketMusic.Android.Updates;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Background;
using PocketMusic.Core.Extractor;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.Core.Recommendations.Graph;
using PocketMusic.Core.Updates;

namespace PocketMusic.Android.Work;

/// <summary>
/// The processes the owner starts by hand from «Фоновые процессы». Each is a job of <see cref="MaintenanceJobService"/> without conditions, so that it
/// goes on when the app leaves the screen; the jobs of the schedule stay as they are.
/// </summary>
/// <param name="context">
/// The context.
/// </param>
/// <param name="logger">
/// The log.
/// </param>
internal sealed class OwnerJobs(Context context, ILogger<OwnerJobs> logger) : IBackgroundRunner
{
    // One number for each process, up to 7049.
    private const int FirstJobId = 7030;
    private const int Count = 20;

    /// <summary>
    /// Whether a job was started by hand.
    /// </summary>
    /// <param name="jobId">
    /// The job.
    /// </param>
    /// <returns>
    /// <see langword="true"/> for the jobs of this class.
    /// </returns>
    internal static bool IsJob(int jobId) => jobId is >= FirstJobId and < FirstJobId + Count;

    /// <inheritdoc />
    public bool Run(BackgroundProcess process)
    {
        try
        {
            if (context.GetSystemService(Context.JobSchedulerService) is not JobScheduler scheduler)
                return false;

            using var component = new ComponentName(context, Java.Lang.Class.FromType(typeof(MaintenanceJobService)));
            using var builder = new JobInfo.Builder(FirstJobId + (int)process, component);
            using var job = builder.SetMinimumLatency(0)!.Build()!;
            return scheduler.Schedule(job) == JobScheduler.ResultSuccess;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            logger.LogWarning("The process {Process} could not be started ({ErrorType}).", process, exception.GetType().Name);
            return false;
        }
    }

    /// <summary>
    /// Runs a process and tells how it ended.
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
    /// A task that completes with the run.
    /// </returns>
    internal static async Task RunAsync(int jobId, Context context, IServiceProvider services, CancellationToken token)
    {
        var process = (BackgroundProcess)(jobId - FirstJobId);
        var result = BackgroundResult.Failed;
        var logger = services.GetRequiredService<ILogger<OwnerJobs>>();
        logger.LogInformation("The owner starts {Process}.", process);
        using var asked = OwnerRun.Begin();
        try
        {
            result = await EditionScheduler.IsReadyAsync(services, token).ConfigureAwait(false)
                ? await RunAsync(process, context, services, token).ConfigureAwait(false) : BackgroundResult.Later;
        }
        catch (OperationCanceledException)
        {
            result = BackgroundResult.Later;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            logger.LogError(exception, "{Process} failed.", process);
        }
        finally
        {
            logger.LogInformation("{Process} ended: {Result}.", process, result);
            services.GetRequiredService<BackgroundProcesses>().End(process, result);
        }
    }

    private static async Task<BackgroundResult> RunAsync(BackgroundProcess process, Context context, IServiceProvider services, CancellationToken token)
    {
        switch (process)
        {
            case BackgroundProcess.Editions:
                await services.GetRequiredService<EditionService>().RemakeAsync(token).ConfigureAwait(false);
                return BackgroundResult.Done;
            case BackgroundProcess.Analysis:
                var analysis = services.GetRequiredService<AnalysisJobs>();
                var waits = await analysis.RunAsync(AnalysisJobs.Collection, token, token).ConfigureAwait(false) > TimeSpan.Zero
                    || await analysis.RunAsync(AnalysisJobs.Sound, token, token).ConfigureAwait(false) > TimeSpan.Zero;
                analysis.Refresh();
                return Result(waits || await analysis.HasMoreAsync().ConfigureAwait(false));
            case BackgroundProcess.Wishlist:
                // The pass takes the turn at the network for each of its steps.
                await services.GetRequiredService<WishlistRecheckJobs>().RunAsync(token).ConfigureAwait(false);
                return BackgroundResult.Done;
            case BackgroundProcess.Tidy:
                // The pass takes the turn at the network for each file, and begins anew from the first.
                var batches = services.GetRequiredService<MaintenanceBatches>();
                var tidy = services.GetRequiredService<TidyWork>();
                batches.ResetCursor(tidy.Name);
                return Result(await batches.RunAsync(tidy, token).ConfigureAwait(false) == MaintenanceOutcome.Deferred
                    || await batches.RunAsync(services.GetRequiredService<AlbumRegroupWork>(), token).ConfigureAwait(false) == MaintenanceOutcome.Deferred);
        }

        using var turn = await services.GetRequiredService<BackgroundNetwork>().EnterAsync(token).ConfigureAwait(false);
        switch (process)
        {
            case BackgroundProcess.NewMusic:
                // The shelf of the week goes first: the rest of the search works with what it has found.
                var shelf = await services.GetRequiredService<DiscoveryShelf>().RunAsync(token).ConfigureAwait(false);
                var wait = await NetworkStockScheduler.RunAsync(services, token).ConfigureAwait(false);
                return Result(shelf == GraphRefreshOutcome.Deferred || wait != NetworkStock.Full);
            case BackgroundProcess.Releases:
                var graph = await RecommendationScheduler.RunAsync(RecommendationScheduler.GraphJobId, services, token).ConfigureAwait(false);
                return Result(await FollowCheckScheduler.CheckReleasesAsync(context, services, token).ConfigureAwait(false) || graph);
            case BackgroundProcess.AlbumQuality:
                return Result(await services.GetRequiredService<AlbumQualityCheck>().RunAsync(token).ConfigureAwait(false) == AlbumQualityOutcome.Deferred);
            case BackgroundProcess.Podcasts:
                await services.GetRequiredService<PodcastJobs>().RunAsync(token).ConfigureAwait(false);
                return BackgroundResult.Done;
            case BackgroundProcess.AppUpdate:
                var updater = services.GetRequiredService<AppUpdater>();
                if (await updater.RunAutomaticallyAsync(token).ConfigureAwait(false) && updater.Version is { } version)
                    services.GetRequiredService<AppUpdateNotifications>().Show(context, version);
                return updater.State is AppUpdateState.Failed or AppUpdateState.NoNetwork or AppUpdateState.NotFound ? BackgroundResult.Failed : BackgroundResult.Done;
            case BackgroundProcess.Extractor:
                await services.GetRequiredService<ExtractorRuntime>().CheckAutomaticallyAsync(token).ConfigureAwait(false);
                return BackgroundResult.Done;
            default:
                return BackgroundResult.Failed;
        }
    }

    private static BackgroundResult Result(bool later) => later ? BackgroundResult.Later : BackgroundResult.Done;
}
