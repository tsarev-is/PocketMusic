using Android;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Microsoft.Extensions.Logging;
using PocketMusic.Android.Downloads;
using PocketMusic.Texts;

namespace PocketMusic.Android.Updates;

/// <summary>
/// The notification of a downloaded version of the app: one per version, without sound; a tap opens the installation.
/// </summary>
/// <param name="logger">
/// Log.
/// </param>
internal sealed class AppUpdateNotifications(ILogger<AppUpdateNotifications> logger)
{
    /// <summary>
    /// The value of <see cref="DownloadNotifications.OpenExtra"/> for the installation.
    /// </summary>
    internal const string OpenUpdate = "app-update";

    private const string ChannelId = "app_updates";
    private const int NotificationId = 7303;

    /// <summary>
    /// Gives the channel its name in a new interface language.
    /// </summary>
    /// <param name="context">
    /// Any context of the app.
    /// </param>
    internal static void RenameChannel(Context context) =>
        Shell.AndroidLanguage.RenameChannel(context, ChannelId, UpdateTexts.Channel, UpdateTexts.ChannelDescription);

    /// <summary>
    /// Posts the notification of a version.
    /// </summary>
    /// <param name="context">
    /// The context.
    /// </param>
    /// <param name="version">
    /// The downloaded version.
    /// </param>
    internal void Show(Context context, string version)
    {
        if (context.CheckSelfPermission(Manifest.Permission.PostNotifications) != Permission.Granted ||
            context.GetSystemService(Context.NotificationService) is not NotificationManager manager || !manager.AreNotificationsEnabled())
            return;
        using (var channel = new NotificationChannel(ChannelId, UpdateTexts.Channel, NotificationImportance.Low))
        {
            channel.Description = UpdateTexts.ChannelDescription;
            manager.CreateNotificationChannel(channel);
        }

        var open = new Intent(context, typeof(MainActivity))
            .AddFlags(ActivityFlags.SingleTop | ActivityFlags.NewTask)
            .PutExtra(DownloadNotifications.OpenExtra, OpenUpdate);
        using var openIntent = PendingIntent.GetActivity(context, 4, open, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);
        using var builder = new Notification.Builder(context, ChannelId);
        builder.SetSmallIcon(global::Android.Resource.Drawable.StatSysDownloadDone);
        builder.SetContentTitle(UpdateTexts.Title);
        builder.SetContentText(UpdateTexts.Downloaded(version));
        builder.SetAutoCancel(true);
        builder.SetContentIntent(openIntent);
        using var notification = builder.Build()!;
        try
        {
            manager.Notify(NotificationId, notification);
        }
        catch (Java.Lang.SecurityException exception)
        {
            logger.LogInformation("The notification of an app update was not posted ({Error}).", exception.GetType().Name);
        }
    }
}
