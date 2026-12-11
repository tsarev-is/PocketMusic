using System.Text.RegularExpressions;

namespace PocketMusic.Core.Metadata.Outbound;

internal static partial class DownloadArtworkAddresses
{
    internal static bool IsYouTubeThumbnail(string path) => VideoImage().IsMatch(path);
    internal static bool IsVideoId(string? id) => id is { Length: 11 } &&
        id.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_');

    [GeneratedRegex(@"^/(vi|vi_webp)/[a-zA-Z0-9_-]{11}/[a-zA-Z0-9_-]+\.(jpg|webp)$", RegexOptions.CultureInvariant)]
    private static partial Regex VideoImage();
}
