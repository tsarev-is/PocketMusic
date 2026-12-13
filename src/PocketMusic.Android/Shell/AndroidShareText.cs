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
    /// <inheritdoc />
    public bool Share(string text, Action returned)
    {
        if (!Share(text))
        {
            return false;
        }

        MainActivity.OnNextResume(returned);
        return true;
    }

    /// <inheritdoc />
    public bool Share(string text)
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
            activity.StartActivity(Intent.CreateChooser(send, (string?)null));
            return true;
        }
        catch (ActivityNotFoundException exception)
        {
            logger.LogWarning(exception, "No app takes shared text.");
            return false;
        }
    }
}
