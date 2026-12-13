using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Metadata.Outbound;

namespace PocketMusic.Core.Sources.YouTube;

/// <summary>
/// An album or a single of an artist.
/// </summary>
/// <param name="BrowseId">
/// The ID of its page (<c>MPREb_...</c>).
/// </param>
/// <param name="Title">
/// The title.
/// </param>
/// <param name="Year">
/// The year, when it is shown.
/// </param>
/// <param name="Type">
/// «Album», «Single» or «EP».
/// </param>
/// <param name="CoverUrl">
/// A thumbnail of this release on the artist page.
/// </param>
public sealed record ArtistRelease(string BrowseId, string Title, int? Year, string Type, string? CoverUrl = null);

/// <summary>
/// The entry page of an artist: the name and the discography.
/// </summary>
/// <param name="Name">
/// The name.
/// </param>
/// <param name="Releases">
/// The albums, singles and EPs.
/// </param>
/// <param name="Description">
/// The description supplied by YouTube Music.
/// </param>
/// <param name="ImageUrl">
/// The artist picture supplied by YouTube Music.
/// </param>
public sealed record ArtistPage(string? Name, IReadOnlyList<ArtistRelease> Releases, string? Description = null, string? ImageUrl = null)
{
    /// <summary>
    /// The page that could not be read: no name and no releases, told apart from an artist without a page.
    /// </summary>
    public static ArtistPage Unavailable { get; } = new(null, []) { Failed = true };

    /// <summary>
    /// Whether YouTube Music did not give the page.
    /// </summary>
    public bool Failed { get; init; }
}

/// <summary>
/// Reads the page of an artist of YouTube Music. It is read when the owner opens the artist or repeats it.
/// </summary>
/// <param name="client">
/// The client of YouTube Music.
/// </param>
/// <param name="logger">
/// The log.
/// </param>
public sealed class YouTubeArtistPage(YouTubeMusicClient client, ILogger<YouTubeArtistPage> logger)
{
    /// <summary>
    /// Reads the page of an artist.
    /// </summary>
    /// <param name="browseId">
    /// The ID of the artist (<c>UC...</c>).
    /// </param>
    /// <param name="token">
    /// Cancels the request.
    /// </param>
    /// <returns>
    /// The page, or <see langword="null"/> when it could not be read.
    /// </returns>
    public async Task<ArtistPage?> OpenAsync(string browseId, CancellationToken token)
    {
        var started = Stopwatch.GetTimestamp();
        int? status = null;
        try
        {
            using var response = await client.PostAsync("browse", "browseId", browseId, OutboundIntent.ArtistDiscography, token, onStatus: code => status = code).ConfigureAwait(false);
            var page = Parse(response.RootElement);
            var explicitlyEmpty = response.RootElement.ValueKind == JsonValueKind.Object
                && response.RootElement.TryGetProperty("contents", out var contents)
                && contents.ValueKind == JsonValueKind.Array && contents.GetArrayLength() == 0;
            if (!explicitlyEmpty && page.Name is null && page.Releases.Count == 0 && page.ImageUrl is null && page.Description is null)
                throw new InnerTubeFormatException("Unrecognized artist page.");
            return page;
        }
        catch (Exception ex) when (YouTubeDiagnostics.IsFailure(ex, token))
        {
            YouTubeDiagnostics.Write(logger, YouTubeDiagnostics.Catalog, "artist-page", ex, started, status: status);
            return null;
        }
    }

    // Both the artist page and flat channel playlists offer a list of sizes, sometimes just a single URL.
    internal static string? ReleaseThumbnail(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object)
            return null;

        static string? Allowed(string? url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var address))
                return null;
            // The video still is available without the size and signature parameters in flat listings.
            if (address.IdnHost == "i.ytimg.com" && DownloadArtworkAddresses.IsYouTubeThumbnail(address.AbsolutePath))
                address = new Uri(address.GetLeftPart(UriPartial.Path));
            return OutboundRegistry.HttpProvider(OutboundOperation.ArtistCatalog, address, HttpMethod.Get, redirect: false)
                == OutboundProvider.YouTubeMusic ? address.AbsoluteUri : null;
        }

        var thumbnails = YouTubeAlbums.Properties(item, "thumbnails")
            .Where(list => list.ValueKind == JsonValueKind.Array)
            .SelectMany(list => list.EnumerateArray())
            .Where(t => t.ValueKind == JsonValueKind.Object && t.TryGetProperty("url", out var url) && url.ValueKind == JsonValueKind.String)
            .OrderBy(t => t.TryGetProperty("width", out var width) && width.ValueKind == JsonValueKind.Number &&
                width.TryGetInt32(out var pixels) ? pixels : 0);
        return thumbnails.Select(t => Allowed(t.GetProperty("url").GetString())).LastOrDefault(url => url is not null)
            ?? (item.TryGetProperty("thumbnail", out var single) && single.ValueKind == JsonValueKind.String
                ? Allowed(single.GetString()) : null);
    }

    internal static ArtistPage Parse(JsonElement root)
    {
        var header = YouTubeAlbums.Properties(root, "musicImmersiveHeaderRenderer").Concat(YouTubeAlbums.Properties(root, "musicVisualHeaderRenderer")).FirstOrDefault();
        var name = header.ValueKind == JsonValueKind.Object && header.TryGetProperty("title", out var title)
            ? YouTubeAlbums.Properties(title, "text").FirstOrDefault().ToString()
            : null;
        var releases = new List<ArtistRelease>();
        foreach (var item in YouTubeAlbums.Properties(root, "musicTwoRowItemRenderer"))
        {
            var id = YouTubeAlbums.Properties(item, "browseId").Select(p => p.ToString()).FirstOrDefault(s => s.StartsWith("MPREb_", StringComparison.Ordinal));
            if (id is null || !item.TryGetProperty("title", out var itemTitle))
                continue;
            var text = YouTubeAlbums.Properties(itemTitle, "text").FirstOrDefault().ToString();
            if (text.Length == 0 || releases.Any(r => r.BrowseId == id))
                continue;
            var parts = item.TryGetProperty("subtitle", out var subtitle)
                ? YouTubeAlbums.Properties(subtitle, "text").Select(p => p.ToString().Trim(' ', '•')).Where(s => s.Length > 0).ToList()
                : [];
            int? year = parts.Select(p => int.TryParse(p, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n is >= 1000 and <= 9999 ? (int?)n : null)
                .FirstOrDefault(n => n.HasValue);
            var type = parts.FirstOrDefault(p => p is "Single" or "EP" or "Album") ?? "Album";
            releases.Add(new ArtistRelease(id, text, year, type, ReleaseThumbnail(item)));
        }

        var description = YouTubeAlbums.Properties(header, "description")
            .Concat(YouTubeAlbums.Properties(root, "musicDescriptionShelfRenderer").SelectMany(shelf => YouTubeAlbums.Properties(shelf, "description")))
            .Select(value => string.Concat(YouTubeAlbums.Properties(value, "text").Select(t => t.ToString())))
            .FirstOrDefault(text => !string.IsNullOrWhiteSpace(text));
        var image = YouTubeAlbums.Properties(header, "thumbnails").Where(t => t.ValueKind == JsonValueKind.Array)
            .SelectMany(t => t.EnumerateArray())
            .Select(t => t.TryGetProperty("url", out var url) ? url.GetString() : null)
            .LastOrDefault(u => Uri.TryCreate(u, UriKind.Absolute, out var address) && address.Scheme == "https" &&
                address.IdnHost is "yt3.googleusercontent.com" or "yt3.ggpht.com" or "lh3.googleusercontent.com");
        return new ArtistPage(string.IsNullOrWhiteSpace(name) ? null : name, releases, description, image);
    }
}
