using Android.Content;
using AndroidX.Core.Content;
using Microsoft.Extensions.Logging;
using PocketMusic.Player;

namespace PocketMusic.Android.Shell;

/// <summary>
/// Opens the system share sheet with a picture from the private cache. The app the owner chooses gets the right to read this one file.
/// </summary>
/// <param name="logger">
/// Logger.
/// </param>
public sealed class AndroidShareImage(ILogger<AndroidShareImage> logger) : IShareImage
{
    /// <summary>
    /// The folder of the cache the file provider opens (<c>diagnostics_paths.xml</c>).
    /// </summary>
    internal const string Folder = "share";

    /// <inheritdoc />
    public bool Share(string path)
    {
        if (MainActivity.Current is not { } activity)
        {
            return false;
        }

        try
        {
            using var file = new Java.IO.File(path);
            using var uri = FileProvider.GetUriForFile(activity, activity.PackageName + ".diagnostics", file);
            using var send = new Intent(Intent.ActionSend);
            send.SetType("image/png");
            send.PutExtra(Intent.ExtraStream, uri);
            send.ClipData = ClipData.NewRawUri("Pocket Music", uri);
            send.AddFlags(ActivityFlags.GrantReadUriPermission);
            using var chooser = Intent.CreateChooser(send, (string?)null)!;
            chooser.AddFlags(ActivityFlags.GrantReadUriPermission);
            activity.StartActivity(chooser);
            return true;
        }
        catch (Exception exception) when (exception is ActivityNotFoundException or Java.Lang.IllegalArgumentException)
        {
            logger.LogWarning(exception, "The picture could not be handed to the share sheet.");
            return false;
        }
    }
}
