using System.Globalization;
using System.Text.RegularExpressions;

namespace PocketMusic.Core.Sources.Bandcamp;

internal static partial class BandcampAddresses
{
    internal const string Search = "/api/bcsearch_public_api/1/autocomplete_elastic";
    internal const string Discover = "/api/discover/1/discover_web";
    internal const string Release = "/api/mobile/25/tralbum_details";
    internal const string Band = "/api/mobile/25/band_details";

    internal static bool IsId(string? value) =>
        uint.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id != 0;

    internal static bool IsMedia(Uri uri) => Https(uri) &&
        (uri.IdnHost == "bandcamp.com" && uri.AbsolutePath == "/stream_redirect" ||
         MediaHost().IsMatch(uri.IdnHost) && StreamPath().IsMatch(uri.AbsolutePath));

    internal static bool IsArtwork(Uri uri) => Https(uri) && uri.Query.Length == 0 &&
        uri.IdnHost == "f4.bcbits.com" && ArtworkPath().IsMatch(uri.AbsolutePath);

    internal static bool Https(Uri uri) => uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && uri.UserInfo.Length == 0 &&
        uri.Fragment.Length == 0;

    internal static string? HomePage(string? address) => Uri.TryCreate(address, UriKind.Absolute, out var uri) && Https(uri)
        ? uri.GetLeftPart(UriPartial.Authority) : null;

    internal static string? Page(string? address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || !Https(uri))
            return null;
        return uri.GetLeftPart(UriPartial.Path);
    }

    /// <summary>
    /// Whether an address is on a site of Bandcamp itself and not on a domain of an artist, which anyone could name in a link.
    /// </summary>
    internal static bool IsOwnSite(string address) => Uri.TryCreate(address, UriKind.Absolute, out var uri) && ArtistHost().IsMatch(uri.IdnHost);

    internal static Uri? ArchivePage(string? comment)
    {
        if (comment is null)
            return null;
        foreach (Match match in CommentUrl().Matches(comment))
        {
            if (Uri.TryCreate(match.Value.TrimEnd('.', ',', ')', ']', '>', ';'), UriKind.Absolute, out var uri) &&
                uri.IsDefaultPort && uri.UserInfo.Length == 0 && ArtistHost().IsMatch(uri.IdnHost))
                return uri;
        }
        return null;
    }

    internal static string? Artwork(string? imageId) => IsId(imageId)
        ? "https://f4.bcbits.com/img/a" + imageId!.PadLeft(10, '0') + "_3.jpg" : null;

    [GeneratedRegex(@"\bhttps?://[^\s<>""']+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CommentUrl();

    [GeneratedRegex(@"^[a-z0-9-]+\.bandcamp\.com$", RegexOptions.CultureInvariant)]
    private static partial Regex ArtistHost();

    [GeneratedRegex(@"^t[0-9]+\.bcbits\.com$", RegexOptions.CultureInvariant)]
    private static partial Regex MediaHost();

    [GeneratedRegex(@"^/stream/[a-f0-9]+/mp3-128/[0-9]+$", RegexOptions.CultureInvariant)]
    private static partial Regex StreamPath();

    [GeneratedRegex(@"^/img/a?[0-9]+_[0-9]+\.jpg$", RegexOptions.CultureInvariant)]
    private static partial Regex ArtworkPath();
}
