using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Metadata.Outbound;

namespace PocketMusic.Core.Sources.YouTube;

/// <summary>
/// An album or a single of an artist.
/// </summary>
/// <param name="BrowseId">
/// The ID of its page (<c>MPREb_…</c>).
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
public sealed record ArtistRelease(string BrowseId, string Title, int? Year, string Type);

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
    /// The ID of the artist (<c>UC…</c>).
    /// </param>
    /// <param name="token">
    /// Cancels the request.
    /// </param>
    /// <returns>
    /// The page, or <see langword="null"/> when it could not be read.
    /// </returns>
    public async Task<ArtistPage?> OpenAsync(string browseId, CancellationToken token)
    {
        try
        {
            using var response = await client.PostAsync("browse", "browseId", browseId, OutboundIntent.ArtistDiscography, token).ConfigureAwait(false);
            return Parse(response.RootElement);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException || ex is OperationCanceledException && !token.IsCancellationRequested)
        {
            logger.LogInformation("The artist page was unavailable ({Error}).", ex.GetType().Name);
            return null;
        }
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
            releases.Add(new ArtistRelease(id, text, year, type));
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
