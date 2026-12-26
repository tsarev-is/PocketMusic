namespace PocketMusic.Core.Platform;

/// <summary>
/// Opens a recording's source in an external browser or source app.
/// </summary>
public interface ISourceLinkLauncher
{
    /// <summary>
    /// Hands the HTTP or HTTPS address to a browser-capable activity.
    /// </summary>
    /// <param name="address">
    /// The address.
    /// </param>
    /// <returns>
    /// <see langword="false"/> when nothing here can open it.
    /// </returns>
    bool Open(Uri address);
}
