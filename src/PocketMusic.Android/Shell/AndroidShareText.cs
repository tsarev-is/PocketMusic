using Android.App;
using Android.Content;
using Microsoft.Extensions.Logging;
using PocketMusic.Player;

namespace PocketMusic.Android.Shell;

/// <summary>
/// Opens the system share sheet with plain text.
/// </summary>
/// <param name="logger">
/// Logger.
/// </param>
public sealed class AndroidShareText(ILogger<AndroidShareText> logger) : IShareText
{
    private static Action? s_sent;

    /// <inheritdoc />
    public bool Share(string text, Action sent, Action returned)
    {
        // Only the last sheet counts: one that was closed never answers.
        s_sent = () =>
        {
            sent();
            MainActivity.OnNextResume(returned);
        };
        return Open(text, report: true);
    }

    /// <inheritdoc />
    public bool Share(string text) => Open(text, report: false);

    private bool Open(string text, bool report)
    {
        if (MainActivity.Current is not { } activity)
        {
            return false;
        }

        try
        {
            var send = new Intent(Intent.ActionSend);
            send.SetType("text/plain");
            send.PutExtra(Intent.ExtraText, text);
            using var chosen = report ? PendingIntent.GetBroadcast(activity, 0, new Intent(activity, typeof(ShareChosenReceiver)),
                PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable) : null;
            activity.StartActivity(chosen is null ? Intent.CreateChooser(send, (string?)null) : Intent.CreateChooser(send, (string?)null, chosen.IntentSender));
            return true;
        }
        catch (ActivityNotFoundException exception)
        {
            logger.LogWarning(exception, "No app takes shared text.");
            return false;
        }
    }

    /// <summary>
    /// The system tells here that the owner has chosen an app in the share sheet.
    /// </summary>
    [BroadcastReceiver(Exported = false)]
    public sealed class ShareChosenReceiver : BroadcastReceiver
    {
        /// <inheritdoc />
        public override void OnReceive(Context? context, Intent? intent) => Interlocked.Exchange(ref s_sent, null)?.Invoke();
    }
}
