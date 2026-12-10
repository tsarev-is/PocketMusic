using Android.App;
using Android.App.Job;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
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
    /// <c>JobParameters.STOP_REASON_CONSTRAINT_CONNECTIVITY</c>: the network the job needs is gone.
    /// </summary>
    internal const int ConnectivityStopReason = 7;

    private readonly object _gate = new();
    private DownloadRun? _run;

    /// <inheritdoc />
    public override bool OnStartJob(JobParameters? parameters)
    {
        if (parameters is null || parameters.JobId != JobId)
        {
            return false;
        }

        var services = MainApplication.Services;
        var notifications = services.GetRequiredService<DownloadNotifications>();
        notifications.BeginRun();

        // A user-initiated job must show its notification right away, before any work.
        SetNotification(parameters, DownloadNotifications.NotificationId, notifications.Build(this, []), JobEndNotificationPolicy.Remove);
        var run = new DownloadRun(parameters);
        lock (_gate)
        {
            _run = run;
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
        // The cause first: the processes are stopped by it and the jobs get its stop kind (a lost network waits for the network).
        services.GetRequiredService<DownloadRunner>().RequestStop(reason == ConnectivityStopReason ? StopCause.Network : StopCause.System);
        lock (_gate)
        {
            _run?.Stop();
        }

        return true;
    }

    private async Task RunAsync(DownloadRun run, IServiceProvider services)
    {
        var logger = services.GetRequiredService<ILogger<DownloadJobService>>();
        var store = services.GetRequiredService<DownloadJobStore>();
        var notifications = services.GetRequiredService<DownloadNotifications>();
        void Update() => notifications.Update(this, run.Parameters);
        store.Changed += Update;
        try
        {
            // Android can start a retained transfer before the activity has finished opening.
            await services.GetRequiredService<DownloadCoordinator>().ReconcileAtStartAsync().WaitAsync(run.Token).ConfigureAwait(false);
            Update();
            await services.GetRequiredService<DownloadRunner>().RunAsync(run.Token).ConfigureAwait(false);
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
            store.Changed -= Update;
            lock (_gate)
            {
                if (_run == run)
                {
                    _run = null;
                    if (!run.Token.IsCancellationRequested)
                    {
                        // Nothing is left to download: the job ends and its notification goes with it.
                        JobFinished(run.Parameters, false);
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
