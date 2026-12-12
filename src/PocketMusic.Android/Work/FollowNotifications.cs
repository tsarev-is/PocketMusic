using Android;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Microsoft.Extensions.Logging;
using PocketMusic.Android.Downloads;
using PocketMusic.Core.Acquisition.Follow;
using PocketMusic.Texts;

namespace PocketMusic.Android.Work;

/// <summary>
/// The notification of new releases: one per check in the channel «Новые релизы» (low importance, no sound); a tap opens «Подписки».
/// Without the permission to post notifications, or with the channel off, nothing is posted: the new releases stay on the screens.
/// </summary>
/// <param name="logger">
/// Log.
/// </param>
internal sealed class FollowNotifications(ILogger<FollowNotifications> logger)
{
    /// <summary>
    /// The value of <see cref="DownloadNotifications.OpenExtra"/> for «Подписки».
    /// </summary>
    internal const string OpenSubscriptions = "subscriptions";

    private const string ChannelId = "new_releases";
    private const int NotificationId = 7302;

    /// <summary>
    /// Posts the notification of a check.
    /// </summary>
    /// <param name="context">
    /// The context.
    /// </param>
    /// <param name="found">
    /// The new releases of the check.
    /// </param>
    internal void Show(Context context, IReadOnlyList<FollowedRelease> found)
    {
        if (FollowTexts.Notification(found) is not { } text ||
            context.CheckSelfPermission(Manifest.Permission.PostNotifications) != Permission.Granted ||
            context.GetSystemService(Context.NotificationService) is not NotificationManager manager || !manager.AreNotificationsEnabled())
            return;
        using (var channel = new NotificationChannel(ChannelId, FollowTexts.Channel, NotificationImportance.Low))
        {
            channel.Description = FollowTexts.ChannelDescription;
            channel.SetSound(null, null);
            manager.CreateNotificationChannel(channel);
        }

        if (manager.GetNotificationChannel(ChannelId)?.Importance == NotificationImportance.None)
            return;
        var open = new Intent(context, typeof(MainActivity))
            .AddFlags(ActivityFlags.SingleTop | ActivityFlags.NewTask)
            .PutExtra(DownloadNotifications.OpenExtra, OpenSubscriptions);
        using var openIntent = PendingIntent.GetActivity(context, 3, open, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);
        using var builder = new Notification.Builder(context, ChannelId);
        builder.SetSmallIcon(global::Android.Resource.Drawable.StatNotifyMore);
        builder.SetContentTitle(FollowTexts.NotificationTitle);
        builder.SetContentText(text);
        builder.SetAutoCancel(true);
        builder.SetContentIntent(openIntent);
        using var notification = builder.Build()!;
        try
        {
            manager.Notify(NotificationId, notification);
        }
        catch (Java.Lang.SecurityException exception)
        {
            logger.LogInformation("The notification of new releases was not posted ({Error}).", exception.GetType().Name);
        }
    }
}
