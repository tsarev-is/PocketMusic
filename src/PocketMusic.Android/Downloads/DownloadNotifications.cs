using Android.App;
using Android.App.Job;
using Android.Content;
using Android.Graphics.Drawables;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition;
using PocketMusic.Texts;

namespace PocketMusic.Android.Downloads;

/// <summary>
/// The one notification of the download executor: channel «Загрузки» (low importance, no sound), a text updated at most once a
/// second, «Пауза» and «Открыть». Without the permission to post notifications the downloads go on; only the notification is not
/// shown.
/// </summary>
internal sealed class DownloadNotifications
{
    /// <summary>
    /// The ID of the notification.
    /// </summary>
    internal const int NotificationId = 7103;

    /// <summary>
    /// The extra of the intent that opens «Загрузки».
    /// </summary>
    internal const string OpenExtra = "pm.open";

    /// <summary>
    /// The value of <see cref="OpenExtra"/> for «Загрузки».
    /// </summary>
    internal const string OpenDownloads = "downloads";

    private const string ChannelId = "downloads";
    private static readonly TimeSpan UpdateInterval = TimeSpan.FromSeconds(1);

    private readonly DownloadJobStore _store;
    private readonly Core.Podcasts.PodcastDownloads _podcasts;
    private readonly TimeProvider _time;
    private readonly ILogger<DownloadNotifications> _logger;
    private readonly object _gate = new();
    private DateTimeOffset _last = DateTimeOffset.MinValue;
    private bool _scheduled;
    private bool _channelReady;

    /// <summary>
    /// Creates the notification.
    /// </summary>
    /// <param name="store">
    /// The jobs.
    /// </param>
    /// <param name="time">
    /// Clock of the throttle.
    /// </param>
    /// <param name="logger">
    /// Log.
    /// </param>
    /// <param name="podcasts">
    /// The episode sharing the notification with music downloads.
    /// </param>
    public DownloadNotifications(DownloadJobStore store, TimeProvider time, ILogger<DownloadNotifications> logger,
        Core.Podcasts.PodcastDownloads podcasts)
    {
        _podcasts = podcasts;
        _store = store;
        _time = time;
        _logger = logger;
    }

    /// <summary>
    /// Gets when the running job started; the totals of the notification count the jobs finished since then.
    /// </summary>
    public DateTimeOffset? RunStarted { get; private set; }

    /// <summary>
    /// Marks the start of a run of the download job.
    /// </summary>
    public void BeginRun() => RunStarted = _time.GetUtcNow();

    /// <summary>
    /// Builds the notification for the jobs.
    /// </summary>
    /// <param name="context">
    /// The service.
    /// </param>
    /// <param name="jobs">
    /// Every job.
    /// </param>
    /// <returns>
    /// The notification.
    /// </returns>
    public Notification Build(Context context, IReadOnlyList<Core.Acquisition.DownloadJob> jobs)
    {
        EnsureChannel(context);
        var open = new Intent(context, typeof(MainActivity))
            .AddFlags(ActivityFlags.SingleTop | ActivityFlags.NewTask)
            .PutExtra(OpenExtra, OpenDownloads);
        using var openIntent = PendingIntent.GetActivity(context, 1, open, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);
        var pause = new Intent(context, typeof(DownloadPauseReceiver)).SetAction(DownloadPauseReceiver.Action);
        using var pauseIntent = PendingIntent.GetBroadcast(context, 2, pause, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);
        using var builder = new Notification.Builder(context, ChannelId);
        builder.SetSmallIcon(global::Android.Resource.Drawable.StatSysDownload);
        builder.SetContentTitle(DownloadTexts.Channel);
        builder.SetContentText(_podcasts.ActiveTitle is { } title ? DownloadTexts.Episode(title) :
            DownloadTexts.Notification(jobs, RunStarted) ?? DownloadTexts.Downloads);
        builder.SetOngoing(true);
        builder.SetOnlyAlertOnce(true);
        builder.SetContentIntent(openIntent);
        builder.SetProgress(0, 0, true);
        using var pauseIcon = Icon.CreateWithResource(context, global::Android.Resource.Drawable.IcMediaPause);
        using var openIcon = Icon.CreateWithResource(context, global::Android.Resource.Drawable.StatSysDownload);
        using var pauseAction = new Notification.Action.Builder(pauseIcon, DownloadTexts.Pause, pauseIntent).Build();
        using var openAction = new Notification.Action.Builder(openIcon, DownloadTexts.Open, openIntent).Build();
        builder.AddAction(pauseAction);
        builder.AddAction(openAction);
        return builder.Build()!;
    }

    /// <summary>
    /// Updates the notification of a running job, at most once a second; the last change is never lost.
    /// </summary>
    /// <param name="service">
    /// The job service.
    /// </param>
    /// <param name="parameters">
    /// The running job.
    /// </param>
    /// <param name="always">
    /// Rebuilds the notification even when there is nothing new to say (a new interface language).
    /// </param>
    public void Update(JobService service, JobParameters parameters, bool always = false)
    {
        TimeSpan delay;
        lock (_gate)
        {
            if (_scheduled)
            {
                return;
            }

            _scheduled = true;
            var wait = _last + UpdateInterval - _time.GetUtcNow();
            delay = wait > TimeSpan.Zero ? wait : TimeSpan.Zero;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay).ConfigureAwait(false);
                }

                lock (_gate)
                {
                    _scheduled = false;
                    _last = _time.GetUtcNow();
                }

                var jobs = await _store.GetRunAsync(RunStarted).ConfigureAwait(false);
                if (!always && _podcasts.ActiveTitle is null && DownloadTexts.Notification(jobs, RunStarted) is null)
                {
                    return;
                }

                using var notification = Build(service, jobs);
                service.SetNotification(parameters, NotificationId, notification, JobEndNotificationPolicy.Remove);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                lock (_gate)
                {
                    _scheduled = false;
                }

                _logger.LogWarning(exception, "The download notification could not be updated.");
            }
        });
    }

    /// <summary>
    /// Gives the channel its name in a new interface language.
    /// </summary>
    /// <param name="context">
    /// Any context of the app.
    /// </param>
    internal static void RenameChannel(Context context) => Shell.AndroidLanguage.RenameChannel(context, ChannelId, DownloadTexts.Channel);

    private void EnsureChannel(Context context)
    {
        if (_channelReady || context.GetSystemService(Context.NotificationService) is not NotificationManager manager)
        {
            return;
        }

        using var channel = new NotificationChannel(ChannelId, DownloadTexts.Channel, NotificationImportance.Low);
        channel.SetSound(null, null);
        manager.CreateNotificationChannel(channel);
        _channelReady = true;
    }
}

/// <summary>
/// «Пауза» of the notification: pauses every download.
/// </summary>
[BroadcastReceiver(Name = "com.pocketmusic.DownloadPauseReceiver", Exported = false)]
public sealed class DownloadPauseReceiver : BroadcastReceiver
{
    /// <summary>
    /// The action of the intent.
    /// </summary>
    internal const string Action = "com.pocketmusic.downloads.PAUSE";

    /// <inheritdoc />
    public override void OnReceive(Context? context, Intent? intent)
    {
        if (intent?.Action != Action)
        {
            return;
        }

        var pending = GoAsync();
        var services = MainApplication.Services;
        _ = Task.Run(async () =>
        {
            try
            {
                await services.GetRequiredService<Core.Podcasts.PodcastDownloads>().PauseAsync().ConfigureAwait(false);
                await services.GetRequiredService<DownloadCoordinator>().PauseAllAsync().ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                services.GetRequiredService<ILogger<DownloadPauseReceiver>>().LogWarning(exception, "Pause of the notification failed.");
            }
            finally
            {
                pending?.Finish();
            }
        });
    }
}
