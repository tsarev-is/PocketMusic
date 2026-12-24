using PocketMusic.Android.Analysis;
using PocketMusic.Android.Downloads;
using PocketMusic.Android.Updates;
using PocketMusic.Core.Acquisition;
using Android.App;
using Android.App.Job;
using Android.Net;
using Android.Net.Wifi;
using PocketMusic.Core.Extractor;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.DataSafety.Backup;
using PocketMusic.Core.Library;

namespace PocketMusic.Android.Work;

/// <summary>
/// Runs periodic backup, extractor maintenance and automatic work in portions. Only the system may bind to the service.
/// </summary>
[Service(Name = "com.pocketmusic.MaintenanceJobService", Permission = "android.permission.BIND_JOB_SERVICE")]
public class MaintenanceJobService : JobService
{
    private static readonly TimeSpan StartTimeout = TimeSpan.FromMinutes(5);
    private readonly Dictionary<int, MaintenanceRun> _jobs = [];

    /// <inheritdoc />
    public override bool OnStartJob(JobParameters? parameters)
    {
        if (parameters is null || (parameters.JobId is not (BackupScheduler.BackupJobId or ExtractorUpdateScheduler.JobId or AppUpdateScheduler.JobId
                or PodcastJobs.JobId or UpgradeJobs.JobId or WishlistRecheckJobs.JobId or FollowCheckScheduler.JobId or RecapScheduler.JobId or DownloadJobService.AutomaticJobId
                or QualityReplacementJobs.JobId)
            && !RecommendationScheduler.IsJob(parameters.JobId) && !EditionScheduler.IsJob(parameters.JobId) && !MaintenanceBatchScheduler.IsBatchJob(parameters.JobId)
            && !AnalysisJobs.IsJob(parameters.JobId) && !NetworkStockScheduler.IsJob(parameters.JobId) && !OwnerJobs.IsJob(parameters.JobId)
            && !DeviceLinkJobs.IsJob(parameters.JobId)))
            return false;

        var run = new MaintenanceRun();
        var before = Task.CompletedTask;
        lock (_jobs)
        {
            // A job scheduled again while the system was still starting it comes twice: the new run takes over, and the stop of the old one
            // arrives after it.
            if (_jobs.TryGetValue(parameters.JobId, out var earlier))
            {
                earlier.Stopping = Task.WhenAll(earlier.Cancellation.CancelAsync(), earlier.ActiveFile.CancelAsync());
                run.StopsOwed = earlier.StopsOwed + 1;
                before = earlier.Worker;
            }

            _jobs[parameters.JobId] = run;

            // Two runs of one job never work side by side: they share the saved cursor and the marks of the work.
            run.Worker = Task.Run(async () =>
            {
                await before.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                await RunAsync(parameters, run).ConfigureAwait(false);
            });
        }

        return true;
    }

    /// <inheritdoc />
    public override bool OnStopJob(JobParameters? parameters)
    {
        lock (_jobs)
        {
            if (parameters is not null && _jobs.TryGetValue(parameters.JobId, out var current) && current.StopsOwed > 0
                && (StopReason)parameters.StopReason == StopReason.CancelledByApp)
            {
                current.StopsOwed--;
                return false;
            }

            if (parameters is not null && _jobs.Remove(parameters.JobId, out var run))
            {
                bool finishFile = parameters.JobId is AnalysisJobs.Imports or AnalysisJobs.Collection or AnalysisJobs.Sound &&
                    (StopReason)parameters.StopReason is StopReason.ConstraintCharging or StopReason.ConstraintBatteryNotLow;
                run.Stopping = finishFile ? run.Cancellation.CancelAsync() :
                    Task.WhenAll(run.Cancellation.CancelAsync(), run.ActiveFile.CancelAsync());

                // What the owner has started by hand goes on by its own schedule.
                return !OwnerJobs.IsJob(parameters.JobId);
            }
        }

        return false;
    }

    private async Task RunAsync(JobParameters parameters, MaintenanceRun run)
    {
        using var cancellation = run.Cancellation;
        using var activeFile = run.ActiveFile;
        var services = MainApplication.Services;
        var logger = services.GetRequiredService<ILogger<MaintenanceJobService>>();
        var reschedule = false;
        TimeSpan? analysisDelay = null;
        TimeSpan? upgradeDelay = null;
        TimeSpan? recheckDelay = null;
        TimeSpan? stockDelay = null;
        var editionsMade = false;
        IDisposable? turn = null;
        // The jobs that need the power end at the next step when it is gone; the other jobs only when the system stops them.
        using var power = services.GetRequiredService<PowerJobs>().Begin(parameters, cancellation.Token);
        var token = power?.Token ?? cancellation.Token;
        try
        {
            token.ThrowIfCancellationRequested();

            // One automatic load of the network at a time: the traffic of an upgrade is counted for the whole app. The upgrades, the recheck
            // of the wishlist and the automatic replacement take the turn for each of their steps, the batches and the AcoustID lookups for their own requests; the backup,
            // the decoding, the taste of the recommendations, the generated lists and the recaps need none.
            if (parameters.JobId is not (UpgradeJobs.JobId or WishlistRecheckJobs.JobId or BackupScheduler.BackupJobId or RecapScheduler.JobId or DownloadJobService.AutomaticJobId
                    or RecommendationScheduler.ProfileJobId or RecommendationScheduler.MetricsJobId or QualityReplacementJobs.JobId)
                && !AnalysisJobs.IsJob(parameters.JobId)
                && !OwnerJobs.IsJob(parameters.JobId)
                && !DeviceLinkJobs.IsJob(parameters.JobId)
                && !MaintenanceBatchScheduler.IsBatchJob(parameters.JobId)
                && (!EditionScheduler.IsJob(parameters.JobId) || EditionScheduler.UsesNetwork(parameters.JobId)))
                turn = await services.GetRequiredService<PocketMusic.Core.Platform.BackgroundNetwork>().EnterAsync(token).ConfigureAwait(false);
            if (OwnerJobs.IsJob(parameters.JobId))
                await OwnerJobs.RunAsync(parameters.JobId, this, services, token).ConfigureAwait(false);
            else if (DeviceLinkJobs.IsJob(parameters.JobId))
                await DeviceLinkJobs.RunAsync(services, token).ConfigureAwait(false);
            else if (parameters.JobId == DownloadJobService.AutomaticJobId)
            {
                await services.GetRequiredService<DownloadCoordinator>().ReconcileAtStartAsync().WaitAsync(token).ConfigureAwait(false);
                var runner = services.GetRequiredService<DownloadRunner>();
                await runner.RunAsync(token, DownloadScope.Subscriptions).WaitAsync(token).ConfigureAwait(false);
                power!.GoesOn = runner.HoldsSubscriptions;
            }
            else if (parameters.JobId == PodcastJobs.JobId)
            {
                // A pass that met the end of its conditions goes on the same night, also when it ended in the ordinary way.
                if (await services.GetRequiredService<PodcastJobs>().RunAsync(token).ConfigureAwait(false))
                    power!.Postpone();
            }
            else if (parameters.JobId == UpgradeJobs.JobId)
            {
                // Until the work tells otherwise the job comes back: a failure must not stop the pilot until the next start of the app.
                upgradeDelay = PocketMusic.Core.Upgrades.UpgradePilotWork.ConditionsRetry;
                upgradeDelay = await services.GetRequiredService<UpgradeJobs>().RunAsync(token).ConfigureAwait(false);
            }
            else if (parameters.JobId == WishlistRecheckJobs.JobId)
            {
                // The system may stop the job at any item: the rest of the night belongs to it all the same.
                recheckDelay = services.GetRequiredService<PocketMusic.Core.Acquisition.WishlistRecheck.RecheckNight>().UntilRetry;
                recheckDelay = await services.GetRequiredService<WishlistRecheckJobs>().RunAsync(token).ConfigureAwait(false);
            }
            else if (RecommendationScheduler.IsJob(parameters.JobId))
            {
                reschedule = await RecommendationScheduler.RunAsync(parameters.JobId, services, token).ConfigureAwait(false);
            }
            else if (NetworkStockScheduler.IsJob(parameters.JobId))
            {
                // Until the work tells otherwise it goes on soon: the system may stop it at any track.
                stockDelay = PocketMusic.Core.NetworkTracks.NetworkStock.Busy;
                stockDelay = await NetworkStockScheduler.RunAsync(services, token).ConfigureAwait(false);
            }
            else if (EditionScheduler.IsJob(parameters.JobId))
            {
                editionsMade = await EditionScheduler.RunAsync(parameters.JobId, this, services, token).ConfigureAwait(false);
            }
            else if (parameters.JobId == RecapScheduler.JobId)
            {
                // Whatever goes wrong, the system runs it again, each time after a longer wait: the next issue may be a month away.
                reschedule = true;
                reschedule = await RecapScheduler.RunAsync(services, token).ConfigureAwait(false);
            }
            else if (parameters.JobId == FollowCheckScheduler.JobId)
            {
                reschedule = await FollowCheckScheduler.RunAsync(this, services, token).ConfigureAwait(false);
            }
            else if (parameters.JobId == QualityReplacementJobs.JobId)
            {
                // The replacement takes the turn of the network for each of its steps, as the upgrades do.
                reschedule = await QualityReplacementJobs.RunAsync(services, token).ConfigureAwait(false);
            }
            else if (parameters.JobId == ExtractorUpdateScheduler.JobId)
            {
                if (services.GetRequiredService<PocketMusic.Core.Acquisition.MaintenanceBatches>().IsTooWarm)
                {
                    // Automatic work waits while the phone is warm; the check runs again later.
                    logger.LogInformation("Extractor update check deferred: the phone is warm.");
                    reschedule = true;
                }
                else if (IsUnmeteredWifi())
                {
                    await services.GetRequiredService<ExtractorRuntime>().CheckAutomaticallyAsync(token).ConfigureAwait(false);
                }
                else
                {
                    logger.LogInformation("Extractor update check skipped because unmetered Wi-Fi is unavailable.");
                    reschedule = true;
                }
            }
            else if (parameters.JobId == AppUpdateScheduler.JobId)
            {
                var updater = services.GetRequiredService<PocketMusic.Core.Updates.AppUpdater>();
                if (await updater.RunAutomaticallyAsync(token).ConfigureAwait(false) && updater.Version is { } version)
                    services.GetRequiredService<AppUpdateNotifications>().Show(this, version);
            }
            else if (AnalysisJobs.IsJob(parameters.JobId))
            {
                reschedule = true;
                analysisDelay = await services.GetRequiredService<AnalysisJobs>().RunAsync(parameters.JobId, token, activeFile.Token).ConfigureAwait(false);
                reschedule = false;
            }
            else if (MaintenanceBatchScheduler.IsBatchJob(parameters.JobId))
            {
                // Portions with a saved cursor; a warm phone defers the rest to a later run of the job.
                reschedule = await services.GetRequiredService<MaintenanceBatchScheduler>().RunAsync(parameters, token).ConfigureAwait(false);
            }
            else
            {
                reschedule = await RunBackupAsync(services, logger, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            logger.LogInformation("Maintenance job {JobId} was stopped.", parameters.JobId);
        }
        catch (Exception exception) when (exception is OperationCanceledException or PocketMusic.Core.Metadata.PlaybackDeferredException && power is { HadToEnd: true })
        {
            // The system brings the job back, see below.
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Maintenance job {JobId} failed.", parameters.JobId);
        }
        finally
        {
            turn?.Dispose();
            var waits = power is { HadToEnd: true } or { GoesOn: true } or { IsPostponed: true };
            if (waits)
            {
                logger.LogInformation($"Maintenance job {parameters.JobId} goes on once its conditions are back.");
                reschedule = true;
                power!.GoesOn |= power.HadToEnd;
            }

            lock (_jobs)
            {
                if (_jobs.GetValueOrDefault(parameters.JobId) == run)
                {
                    _jobs.Remove(parameters.JobId);
                    JobFinished(parameters, reschedule);

                    // A job the system brings back keeps its number and its place: nothing is armed instead of it.
                    if (waits)
                        (stockDelay, upgradeDelay, recheckDelay) = (null, null, null);
                    else if (parameters.JobId == PodcastJobs.JobId)
                        services.GetRequiredService<PodcastJobs>().Schedule(completed: true);
                    else if (EditionScheduler.IsJob(parameters.JobId))
                        EditionScheduler.Ended(this, services, parameters.JobId, editionsMade);
                    if (stockDelay is { } stock) NetworkStockScheduler.Ended(this, services, parameters.JobId, stock);
                    if (parameters.JobId == RecapScheduler.JobId && !reschedule) RecapScheduler.Ended(this, services);
                    if (analysisDelay is { } delay) services.GetRequiredService<AnalysisJobs>().Refresh(parameters.JobId, delay);
                    if (upgradeDelay is { } next) services.GetRequiredService<UpgradeJobs>().Schedule(next);
                    if (recheckDelay is { } night)
                        services.GetRequiredService<PocketMusic.Core.Acquisition.WishlistRecheck.WishlistRecheckService>().ScheduleNext(night);
                }
            }

            try
            {
                await run.Stopping.ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Stopping maintenance job {JobId} failed.", parameters.JobId);
            }
        }
    }

    private sealed class MaintenanceRun
    {
        public CancellationTokenSource Cancellation { get; } = new();
        public CancellationTokenSource ActiveFile { get; } = new();
        public Task Stopping { get; set; } = Task.CompletedTask;
        public Task Worker { get; set; } = Task.CompletedTask;

        // Stops of the runs this one replaced that the system has not sent yet.
        public int StopsOwed { get; set; }
    }

    private bool IsUnmeteredWifi()
    {
        var manager = (ConnectivityManager?)GetSystemService(ConnectivityService);
        using var network = manager?.ActiveNetwork;
        using var capabilities = manager?.GetNetworkCapabilities(network);
        // Connectivity can still report the last Wi-Fi network while the radio is being disabled.
        var wifi = (WifiManager?)GetSystemService(WifiService);
        return capabilities?.HasTransport(TransportType.Wifi) == true
            && capabilities.HasCapability(NetCapability.NotMetered)
            && wifi?.IsWifiEnabled == true;
    }

    private static async Task<bool> RunBackupAsync(IServiceProvider services, ILogger logger, CancellationToken cancellationToken)
    {
        try
        {
            // The job may start the process: wait for the start sequence to reach an outcome (not just for the database to open).
            var collection = services.GetRequiredService<ICollectionStatus>();
            var status = await BackupJobPolicy.WaitForOutcomeAsync(collection, StartTimeout, cancellationToken).ConfigureAwait(false);
            if (BackupJobPolicy.ShouldRun(status))
            {
                if (services.GetRequiredService<PocketMusic.Core.Platform.IStorageAccess>().AwaitingUpgradeGrant) return true;
                if (status == CollectionStatus.Ready)
                    await services.GetRequiredService<PocketMusic.Core.DataSafety.Reconciliation.Reconciler>().Completion.WaitAsync(cancellationToken).ConfigureAwait(false);
                // Without access the service itself records «no access» for both parts instead of the job exiting silently.
                var result = await services.GetRequiredService<BackupService>().RunNowAsync(null, cancellationToken).ConfigureAwait(false);
                return !result.Open.Written && result.Open.ErrorCode is BackupCodes.IoError or BackupCodes.NoSpace;
            }
            else
            {
                // A restore offer waits for the owner's answer (a snapshot of the empty library must not hide the copy), and a
                // database that cannot be opened has nothing to save.
                logger.LogInformation("The nightly snapshot is skipped: the collection is {Status}.", status);
                return false;
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or TimeoutException)
        {
            logger.LogInformation("The nightly snapshot was stopped before it started or finished.");
            return true;
        }
    }
}
