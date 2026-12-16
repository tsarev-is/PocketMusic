using Android;
using Android.App;
using Android.App.Job;
using Android.Content;
using Android.Content.PM;
using Android.Net;
using Microsoft.Extensions.Logging;
using PocketMusic.Android.Work;
using PocketMusic.Core.Platform;
using DownloadNetwork = PocketMusic.Core.Platform.DownloadNetwork;

namespace PocketMusic.Android.Downloads;

/// <summary>
/// Schedules <see cref="DownloadJobService"/> as a user-initiated job: only from the visible app, with the network of the strictest
/// unfinished job and the estimated bytes; the result of <c>schedule()</c> is checked.
/// </summary>
internal sealed class AndroidBackgroundWork : IBackgroundWork
{
    /// <summary>
    /// The request code of the notification permission.
    /// </summary>
    internal const int NotificationPermissionRequest = 7201;

    private const string NotificationsAskedKey = "downloads.notifications-asked";

    private readonly object _scheduleGate = new();
    private readonly Context _context;
    private readonly PowerJobs _power;
    private readonly IAppSettings _settings;
    private readonly ILogger<AndroidBackgroundWork> _logger;

    /// <summary>
    /// Creates the scheduler.
    /// </summary>
    /// <param name="context">
    /// The application.
    /// </param>
    /// <param name="settings">
    /// Remembers that the notification permission was asked.
    /// </param>
    /// <param name="logger">
    /// Log.
    /// </param>
    public AndroidBackgroundWork(Context context, IAppSettings settings, PowerJobs power, ILogger<AndroidBackgroundWork> logger)
    {
        _context = context;
        _power = power;
        _settings = settings;
        _logger = logger;
    }

    /// <inheritdoc />
    public bool IsDownloadJobPending => Scheduler?.GetPendingJob(DownloadJobService.JobId) is not null || Scheduler?.GetPendingJob(DownloadJobService.LocalJobId) is not null;

    /// <inheritdoc />
    public DownloadProcessExit PreviousDownloadProcessExit
    {
        get
        {
            if (_context.GetSystemService(Context.ActivityService) is not ActivityManager manager)
                return DownloadProcessExit.Unknown;

            var previous = manager.GetHistoricalProcessExitReasons(_context.PackageName, 0, 0)?
                .FirstOrDefault(exit => exit.ProcessName == _context.PackageName);
            return ((ApplicationExitInfoReason?)previous?.Reason) switch
            {
                ApplicationExitInfoReason.UserRequested => DownloadProcessExit.OwnerStopped,
                ApplicationExitInfoReason.Signaled or ApplicationExitInfoReason.Crash or ApplicationExitInfoReason.CrashNative
                    or ApplicationExitInfoReason.LowMemory => DownloadProcessExit.Interrupted,
                _ => DownloadProcessExit.Unknown,
            };
        }
    }

    private JobScheduler? Scheduler => _context.GetSystemService(Context.JobSchedulerService) as JobScheduler;

    /// <inheritdoc />
    public ScheduleResult ScheduleDownloads(DownloadNetwork network, long estimatedBytes)
    {
        if (!IsVisible())
        {
            return ScheduleResult.NotVisible;
        }

        if (Scheduler is not { } scheduler)
        {
            return ScheduleResult.Refused;
        }

        lock (_scheduleGate)
        {
            // Foreground, startup, and network callbacks can all ask for the same transfer.
            // Replacing an equivalent UIDT job cancels the running executor on Android.
            if (scheduler.GetPendingJob(DownloadJobService.JobId)?.RequiredNetwork is { } pending &&
                pending.HasTransport(TransportType.Wifi) == (network == DownloadNetwork.Unmetered))
                return ScheduleResult.Accepted;

            AskForNotificationsOnce();
            using var component = new ComponentName(_context, Java.Lang.Class.FromType(typeof(DownloadJobService)));
            using var networkBuilder = new NetworkRequest.Builder();
            networkBuilder.AddCapability(NetCapability.Internet);
            if (network == DownloadNetwork.Unmetered)
            {
                // Wi-Fi by its transport, as the outbound boundary and the running transfer check it.
                networkBuilder.AddTransportType(TransportType.Wifi);
            }

            using var request = networkBuilder.Build();
            using var builder = new JobInfo.Builder(DownloadJobService.JobId, component);
            builder.SetUserInitiated(true);
            builder.SetRequiredNetwork(request);
            builder.SetEstimatedNetworkBytes(Math.Max(estimatedBytes, 0), 0);
            using var job = builder.Build()!;
            var result = scheduler.Schedule(job);
            if (result != JobScheduler.ResultSuccess)
            {
                _logger.LogWarning("The download job was refused by the system (result {Result}).", result);
                return ScheduleResult.Refused;
            }

            return ScheduleResult.Accepted;
        }
    }

    /// <inheritdoc />
    public ScheduleResult ScheduleAutomaticDownloads(long estimatedBytes)
    {
        if (Scheduler is not { } scheduler)
            return ScheduleResult.Refused;
        lock (PowerJobs.Gate)
        {
            // An ordinary job of the same executor on Wi-Fi: the automatic downloads of subscriptions are not the owner's transfer.
            if (scheduler.GetPendingJob(DownloadJobService.AutomaticJobId) is not null)
                return ScheduleResult.Accepted;
            using var component = new ComponentName(_context, Java.Lang.Class.FromType(typeof(DownloadJobService)));
            using var builder = new JobInfo.Builder(DownloadJobService.AutomaticJobId, component);
            builder.SetRequiredNetworkType(NetworkType.Unmetered);
            _power.Ask(builder);
            builder.SetEstimatedNetworkBytes(Math.Max(estimatedBytes, 0), 0);
            builder.SetPersisted(true);
            using var job = builder.Build()!;
            if (scheduler.Schedule(job) != JobScheduler.ResultSuccess)
            {
                _logger.LogWarning("The automatic download job was refused by the system.");
                return ScheduleResult.Refused;
            }

            return ScheduleResult.Accepted;
        }
    }

    /// <inheritdoc />
    public ScheduleResult ScheduleLocalDownloads()
    {
        if (Scheduler is not { } scheduler)
            return ScheduleResult.Refused;
        lock (_scheduleGate)
        {
            if (scheduler.GetPendingJob(DownloadJobService.LocalJobId) is not null)
                return ScheduleResult.Accepted;
            using var component = new ComponentName(_context, Java.Lang.Class.FromType(typeof(DownloadJobService)));
            using var builder = new JobInfo.Builder(DownloadJobService.LocalJobId, component);
            // Nothing is transferred, so it waits for nothing: a user-initiated job always wants a network.
            builder.SetRequiredNetworkType(NetworkType.None);
            builder.SetOverrideDeadline(0);
            builder.SetPersisted(true);
            using var job = builder.Build()!;
            if (scheduler.Schedule(job) != JobScheduler.ResultSuccess)
            {
                _logger.LogWarning("The job that finishes the downloads on the phone was refused by the system.");
                return ScheduleResult.Refused;
            }

            return ScheduleResult.Accepted;
        }
    }

    /// <inheritdoc />
    public void CancelDownloads()
    {
        lock (_scheduleGate)
        {
            Scheduler?.Cancel(DownloadJobService.JobId);
            Scheduler?.Cancel(DownloadJobService.LocalJobId);
        }

        lock (PowerJobs.Gate)
            Scheduler?.Cancel(DownloadJobService.AutomaticJobId);
    }

    private static bool IsVisible()
    {
        var state = new ActivityManager.RunningAppProcessInfo();
        ActivityManager.GetMyMemoryState(state);
        return state.Importance is Importance.Foreground or Importance.Visible && MainActivity.Current is not null;
    }

    private void AskForNotificationsOnce()
    {
        if (_context.CheckSelfPermission(Manifest.Permission.PostNotifications) == Permission.Granted
            || _settings.Get(NotificationsAskedKey) == "yes" || MainActivity.Current is not { } activity)
        {
            return;
        }

        _settings.Set(NotificationsAskedKey, "yes");
        activity.RunOnUiThread(() => activity.RequestPermissions([Manifest.Permission.PostNotifications], NotificationPermissionRequest));
    }
}
