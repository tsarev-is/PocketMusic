namespace PocketMusic.Core.Playback;

/// <summary>
/// Which stream addresses a preview may open. The address comes from the extractor, so the player does not trust it: only an HTTPS
/// address of the media servers of YouTube is played.
/// </summary>
public static class PreviewStreamPolicy
{
    /// <summary>
    /// Checks the address of a stream handled by the Bandcamp HTTP data source.
    /// </summary>
    public static bool IsBandcamp(string? address) => Uri.TryCreate(address, UriKind.Absolute, out var uri) &&
        Sources.Bandcamp.BandcampAddresses.IsMedia(uri);

    /// <summary>
    /// Maps a failed Bandcamp HTTP stream to the preview action it requires.
    /// </summary>
    public static PlaybackIssue BandcampHttpFailure(int status) => status switch
    {
        403 or 410 => PlaybackIssue.StreamExpired,
        402 or 429 => PlaybackIssue.StreamRestricted,
        _ => PlaybackIssue.DecodeFailed,
    };

    /// <summary>
    /// Checks an address.
    /// </summary>
    /// <param name="address">
    /// The address of the stream.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the address is HTTPS on the default port, has no credentials and belongs to <c>googlevideo.com</c>.
    /// </returns>
    public static bool IsAllowed(string? address) =>
        Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && uri.UserInfo.Length == 0
        && uri.IdnHost.EndsWith(".googlevideo.com", StringComparison.Ordinal);
}
