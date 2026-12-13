using Android.Content;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Platform;

namespace PocketMusic.Android.Shell;

/// <summary>
/// Opens the source without matching PocketMusic's own incoming share filter.
/// </summary>
public sealed class AndroidSourceLinkLauncher(ILogger<AndroidSourceLinkLauncher> logger) : ISourceLinkLauncher
{
    /// <inheritdoc />
    public void Open(Uri address)
    {
        if (address.Scheme is not ("http" or "https") || MainActivity.Current is not { } activity) return;
        using var intent = new Intent(Intent.ActionView, global::Android.Net.Uri.Parse(address.AbsoluteUri));
        intent.AddCategory(Intent.CategoryBrowsable);
        try { activity.StartActivity(intent); }
        catch (ActivityNotFoundException ex) { logger.LogWarning(ex, "No browser can open the track source."); }
    }
}
