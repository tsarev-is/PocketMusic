using Android.App;
using Android.App.Job;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PocketMusic.Android.Work;
using PocketMusic.Core.Acquisition;

namespace PocketMusic.Android.Downloads;

/// <summary>
/// The one executor of downloads: a user-initiated data transfer job (UIDT). It shows its notification at once, works while there is
/// something to download, and on a system stop only signals the executor and returns.
/// </summary>
[Service(Name = "com.pocketmusic.DownloadJobService", Permission = "android.permission.BIND_JOB_SERVICE")]
public sealed class DownloadJobService : JobService
{
    /// <summary>
    /// The ID of the job; 7001 and 7002 belong to the maintenance jobs.
    /// </summary>
    internal const int JobId = 7003;

    /// <summary>
    /// The ID of the ordinary background job that runs the automatic downloads of subscriptions while the app is not visible.
    /// </summary>
    internal const int AutomaticJobId = 7006;

    /// <summary>
    /// The ID of the ordinary job that finishes the downloads whose files are on the phone already; it needs no network.
    /// </summary>
    internal const int LocalJobId = 7026;

    /// <summary>
    /// <c>JobParameters.STOP_REASON_CONSTRAINT_CONNECTIVITY</c>: the network the job needs is gone.
    /// </summary>
    internal const int ConnectivityStopReason = 7;

    private readonly object _gate = new();
    private readonly Dictionary<int, DownloadRun> _runs = [];

    /// <inheritdoc />
    public override bool OnStartJob(JobParameters? parameters)
    {
        if (parameters is null || parameters.JobId is not (JobId or AutomaticJobId or LocalJobId))
        {
            return false;
        }

        var services = MainApplication.Services;
        var notifications = services.GetRequiredService<DownloadNotifications>();
        notifications.BeginRun();

        // A user-initiated job must show its notification right away, before any work; the other jobs have none.
        if (parameters.IsUserInitiatedJob)
            SetNotification(parameters, DownloadNotifications.NotificationId, notifications.Build(this, []), JobEndNotificationPolicy.Remove);
        var run = new DownloadRun(parameters);
        lock (_gate)
        {
            _runs[parameters.JobId] = run;
        }

        _ = Task.Run(() => RunAsync(run, services));
        return true;
    }

    /// <inheritdoc />
    public override bool OnStopJob(JobParameters? parameters)
    {
        // The main thread: only a signal, nothing is awaited here (waiting for the executor or for Python gives an ANR).
        var reason = parameters?.StopReason ?? 0;
        var services = MainApplication.Services;
        services.GetRequiredService<ILogger<DownloadJobService>>().LogInformation("The download job was stopped, reason {Reason}.", reason);
        lock (_gate)
        {
            // The executor is shared: the other job, if it runs, keeps it going.
            var stopped = parameters is not null && _runs.Remove(parameters.JobId, out var run) ? run : null;
            if (_runs.Count == 0)
                // The cause first: the processes are stopped by it and the jobs get its stop kind (a lost network waits for the network).
                services.GetRequiredService<DownloadRunner>().RequestStop(reason == ConnectivityStopReason ? StopCause.Network : StopCause.System);
            stopped?.Stop();
        }

        return true;
    }

    private async Task RunAsync(DownloadRun run, IServiceProvider services)
    {
        var logger = services.GetRequiredService<ILogger<DownloadJobService>>();
        var store = services.GetRequiredService<DownloadJobStore>();
        var notifications = services.GetRequiredService<DownloadNotifications>();
        void Update()
        {
            // Only a user-initiated job shows the notification of the downloads.
            if (run.Parameters.IsUserInitiatedJob)
                notifications.Update(this, run.Parameters);
        }

        // A new interface language rebuilds the notification of this job under the same ID.
        void Relabel(object? sender, EventArgs args)
        {
            if (run.Parameters.IsUserInitiatedJob)
                notifications.Update(this, run.Parameters, always: true);
        }

        var retry = false;
        var runner = services.GetRequiredService<DownloadRunner>();
        using var automatic = run.Parameters.JobId == AutomaticJobId ? services.GetRequiredService<PowerJobs>().Enter(run.Parameters) : null;
        var podcasts = services.GetRequiredService<Core.Podcasts.PodcastDownloads>();
        podcasts.TransferChanged += Update;
        store.Changed += Update;
        Shell.AndroidLanguage.Changed += Relabel;
        try
        {
            // Android can start a retained transfer before the activity has finished opening.
            await services.GetRequiredService<DownloadCoordinator>().ReconcileAtStartAsync().WaitAsync(run.Token).ConfigureAwait(false);
            Update();
            // The podcast kind shares the owner's UIDT and notification. Its private queue has no music publication step.
            async Task<bool> EpisodesAsync()
            {
                try { return await podcasts.RunAsync(run.Token).ConfigureAwait(false); }
                catch (Exception ex) when (ex is OperationCanceledException or Core.Metadata.Outbound.OutboundServiceDisabledException)
                {
                    run.Token.ThrowIfCancellationRequested();
                    return false;
                }
            }
            var music = runner.RunAsync(run.Token,
                run.Parameters.JobId switch { AutomaticJobId => DownloadScope.Subscriptions, LocalJobId => DownloadScope.Local, _ => DownloadScope.All });
            if (run.Parameters.IsUserInitiatedJob)
                retry = await EpisodesAsync().ConfigureAwait(false);
            await music.WaitAsync(run.Token).ConfigureAwait(false);
            // Another press may have joined the same UIDT while the music queue was running.
            if (run.Parameters.IsUserInitiatedJob && !retry)
                retry = await EpisodesAsync().ConfigureAwait(false);
            // The downloads of subscriptions that may not work now wait in a job of their own.
            if (runner.HoldsSubscriptions)
            {
                if (automatic is not null)
                    automatic.GoesOn = retry = true;
                else
                    services.GetRequiredService<PocketMusic.Core.Platform.IBackgroundWork>().ScheduleAutomaticDownloads(0);
            }
        }
        catch (OperationCanceledException) when (run.Token.IsCancellationRequested)
        {
            logger.LogInformation("The download executor stopped.");
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "The download executor failed.");
        }
        finally
        {
            podcasts.TransferChanged -= Update;
            store.Changed -= Update;
            Shell.AndroidLanguage.Changed -= Relabel;
            lock (_gate)
            {
                if (_runs.GetValueOrDefault(run.Parameters.JobId) == run)
                {
                    _runs.Remove(run.Parameters.JobId);
                    if (!run.Token.IsCancellationRequested)
                    {
                        // Nothing is left to download: the job ends and its notification goes with it.
                        JobFinished(run.Parameters, retry);
                    }
                }
            }

            run.Dispose();
        }
    }

    private sealed class DownloadRun(JobParameters parameters) : IDisposable
    {
        private readonly CancellationTokenSource _cancellation = new();

        public JobParameters Parameters { get; } = parameters;

        public CancellationToken Token => _cancellation.Token;

        public void Stop() => _cancellation.Cancel();

        public void Dispose() => _cancellation.Dispose();
    }
}
