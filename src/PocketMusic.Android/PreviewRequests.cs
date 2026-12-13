using Com.Pocketmusic.Playback;
using PocketMusic.Core.Preview;

namespace PocketMusic.Android;

/// <summary>
/// The policy of the preview player, called on the loader thread of Media3 before every request of a preview stream and every redirect.
/// </summary>
/// <param name="guard">
/// The check of the address and of the switch of its source.
/// </param>
internal sealed class PreviewRequests(PreviewStreamGuard guard) : Java.Lang.Object, IStreamPolicy
{
    /// <summary>
    /// Tells whether a request may leave.
    /// </summary>
    /// <param name="url">
    /// The address of the request.
    /// </param>
    /// <param name="redirect">
    /// Whether the address came from a redirect.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the address is a media server of a source that is switched on.
    /// </returns>
    public bool Allows(string? url, bool redirect) => url is not null && guard.Allows(url, redirect);
}
