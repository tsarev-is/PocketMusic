using PocketMusic.Core.Library;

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
    /// <see langword="true"/> when the address is HTTPS on the default port, has no credentials and belongs to the media servers of a
    /// source: <c>googlevideo.com</c> of YouTube, <c>sndcdn.com</c> and <c>media-streaming.soundcloud.cloud</c> of SoundCloud.
    /// </returns>
    public static bool IsAllowed(string? address) =>
        Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && uri.UserInfo.Length == 0
        && (uri.IdnHost.EndsWith(".googlevideo.com", StringComparison.Ordinal) || IsSoundCloudMedia(uri.IdnHost));

    /// <summary>
    /// Tells whether a host is a media server of SoundCloud (HLS playlists and their segments).
    /// </summary>
    /// <param name="host">
    /// The host.
    /// </param>
    /// <returns>
    /// <see langword="true"/> for <c>*.sndcdn.com</c> and <c>*.media-streaming.soundcloud.cloud</c>.
    /// </returns>
    public static bool IsSoundCloudMedia(string host) =>
        host.EndsWith(".sndcdn.com", StringComparison.Ordinal) && !host.StartsWith("a-v2.", StringComparison.Ordinal)
        || host.EndsWith(".media-streaming.soundcloud.cloud", StringComparison.Ordinal);
    /// <summary>
    /// Checks the address of a copy that waits in «Нужна проверка» («Послушать новую»): a file under the staging directory of the app.
    /// </summary>
    /// <param name="address">
    /// The address of the stream.
    /// </param>
    /// <param name="stagingRoot">
    /// The staging directory.
    /// </param>
    /// <returns>
    /// <see langword="true"/> for a <c>file</c> address inside the staging directory.
    /// </returns>
    public static bool IsStagedCopy(string? address, string stagingRoot)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || !uri.IsFile || uri.Host.Length != 0)
            return false;
        var (path, root) = (Path.GetFullPath(uri.LocalPath), Path.GetFullPath(stagingRoot).TrimEnd(Path.DirectorySeparatorChar));
        return path != root && CollectionPaths.IsInside(path, root);
    }
}
