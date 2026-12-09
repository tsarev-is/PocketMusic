using Android.App;
using Android.App.Job;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.DataSafety.Backup;
using PocketMusic.Core.Library;

namespace PocketMusic.Android.Work;

/// <summary>
/// Runs the nightly snapshot (<c>backup.daily</c>) in the app process. Only the system may bind to it
/// (<c>BIND_JOB_SERVICE</c>). A stop by the system cancels the snapshot between steps; the next run removes what was left.
/// </summary>
[Service(Name = "com.pocketmusic.MaintenanceJobService", Permission = "android.permission.BIND_JOB_SERVICE")]
public class MaintenanceJobService : JobService
{
    private static readonly TimeSpan StartTimeout = TimeSpan.FromMinutes(5);

    private CancellationTokenSource? _cancellation;

    /// <inheritdoc />
    public override bool OnStartJob(JobParameters? parameters)
    {
        _cancellation = new CancellationTokenSource();
        _ = RunAsync(parameters, _cancellation.Token);
        return true;
    }

    /// <inheritdoc />
    public override bool OnStopJob(JobParameters? parameters)
    {
        _cancellation?.Cancel();
        return true;
    }

    private async Task RunAsync(JobParameters? parameters, CancellationToken cancellationToken)
    {
        var services = MainApplication.Services;
        var logger = services.GetRequiredService<ILogger<MaintenanceJobService>>();
        var reschedule = false;
        try
        {
            // The job may start the process: wait for the start sequence to reach an outcome (not just for the database to open).
            var collection = services.GetRequiredService<ICollectionStatus>();
            var status = await BackupJobPolicy.WaitForOutcomeAsync(collection, StartTimeout, cancellationToken).ConfigureAwait(false);
            if (BackupJobPolicy.ShouldRun(status))
            {
                // Without access the service itself records «no access» for both parts instead of the job exiting silently.
                var result = await services.GetRequiredService<BackupService>().RunNowAsync(null, cancellationToken).ConfigureAwait(false);
                reschedule = !result.Open.Written && result.Open.ErrorCode is BackupCodes.IoError or BackupCodes.NoSpace;
            }
            else
            {
                // A restore offer waits for the owner's answer (a snapshot of the empty library must not hide the copy), and a
                // database that cannot be opened has nothing to save.
                logger.LogInformation("The nightly snapshot is skipped: the collection is {Status}.", status);
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or TimeoutException)
        {
            logger.LogInformation("The nightly snapshot was stopped before it started or finished.");
            reschedule = true;
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "The nightly snapshot failed.");
        }
        finally
        {
            JobFinished(parameters, reschedule);
        }
    }
}
