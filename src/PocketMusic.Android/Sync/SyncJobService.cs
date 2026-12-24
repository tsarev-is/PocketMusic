using Android.App;
using Android.App.Job;
using Android.Content;
using Android.Net;
using Android.OS;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Sync;
using PocketMusic.Core.Text;
using PocketMusic.Texts;
using Phone = Android.Provider.Settings;

namespace PocketMusic.Android.Sync;

/// <summary>
/// Runs a sync inside a user-initiated data transfer job, so that it goes on while the screen is off or another app is in front.
/// </summary>
/// <param name="context">
/// The application context.
/// </param>
/// <param name="logger">
/// The log.
/// </param>
internal sealed class AndroidSyncKeeper(Context context, ILogger<AndroidSyncKeeper> logger) : ISyncKeeper
{
    // The system starts the job of a visible app at once; without it the sync still works while the app is open.
    private static readonly TimeSpan StartLimit = TimeSpan.FromSeconds(3);

    private SyncRun? _run;

    /// <summary>
    /// The sync the job is there for, or <see langword="null"/> when its process has ended since.
    /// </summary>
    internal SyncRun? Run => Volatile.Read(ref _run);

    /// <inheritdoc />
    public string DeviceName => Phone.Global.GetString(context.ContentResolver, Phone.Global.DeviceName) is { Length: > 0 } name ? name : Build.Model ?? "Android";

    /// <inheritdoc />
    public async Task RunAsync(Func<CancellationToken, Task> work)
    {
        using var run = new SyncRun();
        Volatile.Write(ref _run, run);
        try
        {
            if (Schedule())
                await Task.WhenAny(run.Started.Task, Task.Delay(StartLimit)).ConfigureAwait(false);
            if (!run.Started.Task.IsCompleted)
                logger.LogWarning("The sync runs without a job of the system.");
            await work(run.Stop.Token).ConfigureAwait(false);
        }
        finally
        {
            // A later sync may have begun meanwhile.
            Interlocked.CompareExchange(ref _run, null, run);
            run.Over.TrySetResult();
            // A job that has not started yet has nothing to do any more; a running one ends itself.
            if (!run.Started.Task.IsCompleted)
                (context.GetSystemService(Context.JobSchedulerService) as JobScheduler)?.Cancel(SyncJobService.JobId);
        }
    }

    private bool Schedule()
    {
        try
        {
            if (context.GetSystemService(Context.JobSchedulerService) is not JobScheduler scheduler)
                return false;
            using var component = new ComponentName(context, Java.Lang.Class.FromType(typeof(SyncJobService)));
            // Any network: one without the internet will do, and the owner has chosen this moment.
            using var networks = new NetworkRequest.Builder();
            using var network = networks.Build();
            using var builder = new JobInfo.Builder(SyncJobService.JobId, component);
            builder.SetUserInitiated(true);
            builder.SetRequiredNetwork(network);
            using var job = builder.Build()!;
            return scheduler.Schedule(job) == JobScheduler.ResultSuccess;
        }
        catch (Exception exception) when (exception is Java.Lang.RuntimeException)
        {
            logger.LogWarning($"The job of the sync was refused ({exception.GetType().Name}).");
            return false;
        }
    }

    /// <summary>
    /// A sync and the job around it.
    /// </summary>
    internal sealed class SyncRun : IDisposable
    {
        /// <summary>
        /// Set when the job runs.
        /// </summary>
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>
        /// Set when the sync is over.
        /// </summary>
        public TaskCompletionSource Over { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>
        /// Cancelled when the system or the owner ends the job.
        /// </summary>
        public CancellationTokenSource Stop { get; } = new();

        /// <inheritdoc />
        public void Dispose() => Stop.Dispose();
    }
}

/// <summary>
/// The job of the system around a running sync: it shows the notification and does nothing else.
/// </summary>
[Service(Name = "com.pocketmusic.SyncJobService", Permission = "android.permission.BIND_JOB_SERVICE")]
public sealed class SyncJobService : JobService
{
    /// <summary>
    /// The ID of the job.
    /// </summary>
    internal const int JobId = 7052;

    private const int NotificationId = 7104;
    private const string ChannelId = "sync";
    private static readonly TimeSpan UpdateInterval = TimeSpan.FromSeconds(1);

    // The sync this job was started for. The system makes a service object for the jobs of one time, and stops a job when its successor may run already.
    private AndroidSyncKeeper.SyncRun? _run;

    /// <summary>
    /// Gives the channel its name in a new interface language.
    /// </summary>
    /// <param name="context">
    /// Any context of the app.
    /// </param>
    internal static void RenameChannel(Context context) => Shell.AndroidLanguage.RenameChannel(context, ChannelId, SyncTexts.Title);

    /// <inheritdoc />
    public override bool OnStartJob(JobParameters? parameters)
    {
        // The process was ended in between: the owner starts the sync again, it goes on from where it was.
        var keeper = MainApplication.Services.GetRequiredService<AndroidSyncKeeper>();
        if (parameters is null || keeper.Run is not { } run)
            return false;
        var sync = MainApplication.Services.GetRequiredService<DeviceSync>();
        Show(parameters, sync.Status);
        Volatile.Write(ref _run, run);
        run.Started.TrySetResult();
        _ = FollowAsync(parameters, run, sync);
        return true;
    }

    /// <inheritdoc />
    public override bool OnStopJob(JobParameters? parameters)
    {
        try
        {
            Volatile.Read(ref _run)?.Stop.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // It has just ended by itself.
        }

        // Nothing runs again by itself: the owner starts a sync.
        return false;
    }

    private async Task FollowAsync(JobParameters parameters, AndroidSyncKeeper.SyncRun run, DeviceSync sync)
    {
        try
        {
            var shown = sync.Status;
            while (await Task.WhenAny(run.Over.Task, Task.Delay(UpdateInterval)).ConfigureAwait(false) != run.Over.Task)
            {
                if (sync.Status == shown)
                    continue;
                shown = sync.Status;
                Show(parameters, shown);
            }
        }
        catch (Exception exception) when (exception is Java.Lang.RuntimeException)
        {
            // The job was stopped while its notification was being changed.
            MainApplication.Services.GetRequiredService<ILogger<SyncJobService>>().LogInformation($"The notification of the sync was not changed ({exception.GetType().Name}).");
            await run.Over.Task.ConfigureAwait(false);
        }

        JobFinished(parameters, false);
    }

    private void Show(JobParameters parameters, SyncStatus status)
    {
        if (GetSystemService(NotificationService) is NotificationManager manager)
        {
            using var channel = new NotificationChannel(ChannelId, SyncTexts.Title, NotificationImportance.Low);
            channel.SetSound(null, null);
            manager.CreateNotificationChannel(channel);
        }

        using var open = new Intent(this, typeof(MainActivity));
        open.AddFlags(ActivityFlags.SingleTop | ActivityFlags.NewTask);
        using var pending = PendingIntent.GetActivity(this, 5, open, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);
        using var builder = new Notification.Builder(this, ChannelId);
        builder.SetSmallIcon(global::Android.Resource.Drawable.StatNotifySync);
        builder.SetContentTitle(SyncTexts.Title);
        builder.SetContentText(SyncTexts.Phase(status));
        builder.SetOngoing(true);
        builder.SetOnlyAlertOnce(true);
        builder.SetContentIntent(pending);
        var counted = status.Phase is SyncPhase.Copying or SyncPhase.Applying && status.Total > 0;
        builder.SetProgress(counted ? status.Total : 0, counted ? status.Done : 0, !counted);
        if (counted)
            builder.SetSubText($"{TextFormat.Number(status.Done)} / {TextFormat.Number(status.Total)}");
        using var notification = builder.Build()!;
        SetNotification(parameters, NotificationId, notification, JobEndNotificationPolicy.Remove);
    }
}
