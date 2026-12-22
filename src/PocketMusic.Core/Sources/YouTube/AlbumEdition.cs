using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Metadata.Outbound;

namespace PocketMusic.Core.Sources.YouTube;

/// <summary>
/// An edition recording and its independent duration in milliseconds.
/// </summary>
public sealed record EditionTrack(string? VideoId, long? DurationMs, string? Title = null);
/// <summary>
/// Edition metadata and the tracks in release order.
/// </summary>
public sealed record AlbumEdition(string? Title, string? Artist, int? Year, IReadOnlyList<EditionTrack> Tracks)
{
    internal string? BrowseId { get; init; }
    internal string? PlaylistId { get; init; }
    internal string? CoverUrl { get; init; }
}

/// <summary>
/// Looks up the edition used to check a downloaded album against its release.
/// </summary>
public sealed class YouTubeAlbums(YouTubeMusicClient client, ILogger<YouTubeAlbums> logger)
{
    /// <summary>
    /// Reads the page of an album that the owner opened.
    /// </summary>
    /// <param name="browseId">
    /// The ID of the album.
    /// </param>
    /// <param name="token">
    /// Cancels the request.
    /// </param>
    /// <returns>
    /// The album with its tracks, or <see langword="null"/> when it could not be read.
    /// </returns>
    public Task<AlbumEdition?> OpenAsync(string browseId, CancellationToken token) => ReadAsync(browseId, OutboundIntent.ArtistDiscography, token);

    // Some releases tabs contain only playlist IDs and titles. Their playlist page can have the
    // album image on the first track even when there is no header or link to an edition.
    internal async Task<string?> PlaylistThumbnailAsync(string id, CancellationToken token)
    {
        var started = Stopwatch.GetTimestamp();
        int? status = null;
        try
        {
            using var page = await client.PostAsync("browse", "browseId", "VL" + id, OutboundIntent.ArtistDiscography, token, onStatus: code => status = code)
                .ConfigureAwait(false);
            return YouTubeArtistPage.ReleaseThumbnail(Header(page.RootElement))
                ?? YouTubeArtistPage.ReleaseThumbnail(Rows(page.RootElement).FirstOrDefault());
        }
        catch (Exception ex) when (YouTubeDiagnostics.IsFailure(ex, token))
        {
            YouTubeDiagnostics.Write(logger, YouTubeDiagnostics.Catalog, "album-page", ex, started, status: status);
            throw;
        }
    }

    internal async Task<AlbumEdition?> ReadAsync(string id, OutboundIntent intent, CancellationToken token)
    {
        var started = Stopwatch.GetTimestamp();
        int? status = null;
        try
        {
            var browse = id.StartsWith("OLAK", StringComparison.Ordinal) ? "VL" + id : id;
            using var response = await Browse(browse);
            // The playlist page may link to the edition's own browse page.
            var header = Header(response.RootElement);
            var firstTrack = Rows(response.RootElement).FirstOrDefault();
            var albumId = Properties(header, "browseId").Concat(Properties(firstTrack, "browseId")).FirstOrDefault(p =>
                p.ValueKind == JsonValueKind.String && p.GetString()!.StartsWith("MPREb_", StringComparison.Ordinal));
            if (browse.StartsWith("VL", StringComparison.Ordinal) && albumId.ValueKind == JsonValueKind.String)
            {
                using var album = await Browse(albumId.GetString()!);
                return Checked(album.RootElement) with { BrowseId = albumId.GetString() };
            }
            return Checked(response.RootElement) with { BrowseId = browse == id ? id : null };
        }
        catch (Exception ex) when (YouTubeDiagnostics.IsFailure(ex, token))
        {
            YouTubeDiagnostics.Write(logger, YouTubeDiagnostics.Catalog, "album-page", ex, started, status: status);
            if (ex is OutboundBlockedException or OutboundServiceDisabledException or OutboundWifiRequiredException) throw;
            return null;
        }

        static AlbumEdition Checked(JsonElement root)
        {
            var result = Parse(root);
            if (result.Title is null && result.Tracks.Count == 0 && result.CoverUrl is null)
                throw new InnerTubeFormatException("Unrecognized album page.");
            return result;
        }

        Task<JsonDocument> Browse(string browseId)
        {
            started = Stopwatch.GetTimestamp();
            status = null;
            return client.PostAsync("browse", "browseId", browseId, intent, token, onStatus: code => status = code);
        }
    }

    internal static AlbumEdition Parse(JsonElement root)
    {
        var header = Header(root);
        var title = header.ValueKind == JsonValueKind.Object && header.TryGetProperty("title", out var t)
            ? Properties(t, "text").FirstOrDefault().ToString() : null;
        var artist = Properties(header, "runs").Where(e => e.ValueKind == JsonValueKind.Array)
            .SelectMany(e => e.EnumerateArray()).FirstOrDefault(r => Properties(r, "browseId").Any(p => p.ToString().StartsWith("UC", StringComparison.Ordinal))).Text("text");
        // The title comes before the subtitle and may be a number itself («1989»).
        var subtitle = header.ValueKind == JsonValueKind.Object && header.TryGetProperty("subtitle", out var line) ? line : default;
        var year = Properties(subtitle, "text").Select(p => int.TryParse(p.ToString(), out var n) && n is >= 1000 and <= 9999 ? (int?)n : null).FirstOrDefault(n => n.HasValue);
        var tracks = Rows(root).Select(row =>
        {
            // A track that cannot be played has no video.
            var id = Properties(row, "videoId").FirstOrDefault().ToString() is { Length: > 0 } video ? video : null;
            var columns = row.TryGetProperty("flexColumns", out var flex) && flex.ValueKind == JsonValueKind.Array ? flex.EnumerateArray().ToArray() : [];
            // The length has a column of its own; the title may look like one («4:44»), so its column is never read for the length.
            var length = row.TryGetProperty("fixedColumns", out var fixedColumns) ? [fixedColumns] : columns.Length > 0 ? columns.Skip(1) : [row];
            var duration = length.SelectMany(column => Properties(column, "text")).Select(t => t.ToString()).FirstOrDefault(s =>
                TimeSpan.TryParseExact(s, [@"m\:ss", @"mm\:ss", @"h\:mm\:ss"], CultureInfo.InvariantCulture, out _));
            var ms = duration?.Split(':').Aggregate(0L, (n, part) => n * 60 + int.Parse(part, CultureInfo.InvariantCulture)) * 1000;
            var name = columns.Length > 0
                ? Properties(columns[0], "text").Where(t => t.ValueKind == JsonValueKind.String).Select(t => t.GetString()!).FirstOrDefault(t => t.Length > 0) : null;
            return new EditionTrack(id, ms, name);
        }).ToList();
        var cover = header.ValueKind == JsonValueKind.Object &&
            (header.TryGetProperty("thumbnail", out var image) || header.TryGetProperty("croppedSquareThumbnailRenderer", out image))
            ? Properties(image, "thumbnails").Where(t => t.ValueKind == JsonValueKind.Array)
            .SelectMany(t => t.EnumerateArray()).Select(t => t.Text("url"))
            .LastOrDefault(u => Uri.TryCreate(u, UriKind.Absolute, out var uri) && uri.Scheme == "https" &&
                uri.IdnHost is "lh3.googleusercontent.com" or "yt3.googleusercontent.com" or "i.ytimg.com") : null;
        // The album's own rows identify the release playlist. Suggested editions elsewhere on the page have other IDs.
        var playlists = Rows(root).SelectMany(row => Properties(row, "playlistId"))
            .Where(p => p.ValueKind == JsonValueKind.String).Select(p => p.GetString()!)
            .Where(id => id.StartsWith("OLAK5uy", StringComparison.Ordinal)).Distinct().Take(2).ToList();
        return new(title, artist, year, tracks) { CoverUrl = cover, PlaylistId = playlists is [var playlist] ? playlist : null };
    }

    private static JsonElement Header(JsonElement root) =>
        Properties(root, "musicResponsiveHeaderRenderer").Concat(Properties(root, "musicDetailHeaderRenderer")).FirstOrDefault();

    private static IEnumerable<JsonElement> Rows(JsonElement root)
    {
        var shelf = Properties(root, "musicPlaylistShelfRenderer").Concat(Properties(root, "musicShelfRenderer")).FirstOrDefault();
        return Properties(shelf, "musicResponsiveListItemRenderer");
    }

    internal static IEnumerable<JsonElement> Properties(JsonElement e, string key)
    {
        if (e.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in e.EnumerateArray())
                foreach (var match in Properties(child, key)) yield return match;
        }
        else if (e.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in e.EnumerateObject())
            {
                if (p.NameEquals(key)) yield return p.Value;
                foreach (var match in Properties(p.Value, key)) yield return match;
            }
        }
    }
}
