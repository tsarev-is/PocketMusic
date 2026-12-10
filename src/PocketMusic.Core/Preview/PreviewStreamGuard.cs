using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Playback;

namespace PocketMusic.Core.Preview;

/// <summary>
/// The check the player makes before every request of a preview stream, redirects included: the address must be one of the media
/// servers of a source (<see cref="PreviewStreamPolicy"/>), and the source must be switched on. The child playlists and segments of an
/// HLS stream are requested by the player itself, so this check, not the outbound boundary, guards them.
/// </summary>
/// <param name="services">
/// The switches of the services.
/// </param>
public sealed class PreviewStreamGuard(ExternalServices services)
{
    /// <summary>
    /// Tells whether the player may send a request.
    /// </summary>
    /// <param name="address">
    /// The address of the request.
    /// </param>
    /// <param name="redirect">
    /// Whether the address came from a redirect.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the request may leave.
    /// </returns>
    public bool Allows(string address, bool redirect) =>
        PreviewStreamPolicy.IsAllowed(address) && ProviderOf(address) is { } provider && services.IsEnabled(provider);

    /// <summary>
    /// The source whose media servers an address belongs to.
    /// </summary>
    /// <param name="address">
    /// The address.
    /// </param>
    /// <returns>
    /// <see cref="OutboundProvider.SoundCloud"/> or <see cref="OutboundProvider.YouTubeMusic"/>, or <see langword="null"/> for another host.
    /// </returns>
    public static OutboundProvider? ProviderOf(string address) => !Uri.TryCreate(address, UriKind.Absolute, out var uri) ? null
        : PreviewStreamPolicy.IsSoundCloudMedia(uri.IdnHost) ? OutboundProvider.SoundCloud
        : uri.IdnHost.EndsWith(".googlevideo.com", StringComparison.Ordinal) ? OutboundProvider.YouTubeMusic
        : null;
}
