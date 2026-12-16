using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Library.Import;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.YouTube;
using SkiaSharp;

namespace PocketMusic.Core.Metadata.CoverArt;

/// <summary>
/// Resolves the best artwork for the selected download before its audio is published.
/// </summary>
public sealed partial class DownloadCoverService(CoverArtClient images, YouTubeAlbums albums,
    AlbumCoverPublisher publisher, ILogger<DownloadCoverService> logger, YouTubeMusicSearch search)
{
    private readonly ConditionalWeakTable<OutboundIntent, ConcurrentDictionary<(string?, string?, string?), Lazy<Task<ReleaseArtwork>>>> _downloads = new();

    internal CoverSource? PrepareStagedRelease(string path, string reference)
    {
        try
        {
            return publisher.ReadImage(path, 600) is { } image
                ? publisher.StoreDownloadArtwork(new("download-release", reference, image.Side, path, image), CancellationToken.None)
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug("The staged release cover could not be saved ({ErrorType}).", ex.GetType().Name);
            return null;
        }
    }

    internal async Task<CoverSource?> PrepareAsync(DownloadArtwork? artwork, string? mbid, string? source, string? id,
        bool single, OutboundIntent intent, CancellationToken token, byte[]? pinned = null, DiscographyEdition? edition = null,
        bool verifyAlbum = false, Action? retryRequired = null, OutboundIntent? archiveIntent = null)
    {
        var attempt = new ArtworkAttempt(logger);
        try
        {
            var key = (mbid, artwork?.ReleaseKey, artwork?.AlbumUrl);
            var known = key != (null, null, null);
            var archiveRequest = archiveIntent ?? (intent.Operation is OutboundOperation.CoverFromSources or OutboundOperation.WishlistRecheck
                or OutboundOperation.QualityReplacement ? null : intent);
            var release = known && intent.Operation == OutboundOperation.Download
                ? await _downloads.GetValue(intent, _ => new()).GetOrAdd(key,
                    _ => new(() => FindReleaseAsync(artwork, mbid, single, intent, token, pinned, edition, verifyAlbum, attempt, archiveRequest))).Value.ConfigureAwait(false)
                : await FindReleaseAsync(artwork, mbid, single, intent, token, pinned, edition, verifyAlbum, attempt, archiveRequest).ConfigureAwait(false);
            if (release.Cover is not null)
                return release.Cover;

            if (!verifyAlbum && ((release.Single ?? single) || source == "SoundCloud") &&
                await BestThumbnailAsync(artwork?.Thumbnails ?? [], source, id, intent, token, attempt).ConfigureAwait(false) is { } thumbnail)
                return publisher.StoreDownloadArtwork(thumbnail.Bytes, thumbnail.Image, "download-thumbnail", source + ":" + id, token);
        }
        catch (Exception ex) when (IsArtworkFailure(ex))
        {
            attempt.Record(ex);
            logger.LogDebug("The download cover could not be saved ({ErrorType}).", ex.GetType().Name);
        }
        finally
        {
            if (attempt.RetryRequired)
                retryRequired?.Invoke();
        }
        return null;
    }

    private sealed record ReleaseArtwork(CoverSource? Cover, bool? Single = null);

    private async Task<ReleaseArtwork> FindReleaseAsync(DownloadArtwork? artwork, string? mbid, bool single,
        OutboundIntent intent, CancellationToken token, byte[]? pinned, DiscographyEdition? edition, bool verifyAlbum,
        ArtworkAttempt attempt, OutboundIntent? archiveIntent)
    {
        if (mbid is not null && archiveIntent is not null &&
            await attempt.TryAsync(() => images.FindFrontAsync(mbid, false, archiveIntent, token)).ConfigureAwait(false) is { } archive &&
            publisher.StoreDownloadArtwork(archive, token) is { } stored)
            return new(stored);

        var reference = artwork?.ReleaseKey ?? mbid;
        CoverSource? preview = null;
        if (!verifyAlbum && reference is not null && edition is { CachedCover: { } path } &&
            (edition.Source is not ("YouTube" or "YouTubeMusic") || path == images.CachedEditionCover(edition)) &&
            images.Read(path, 1) is { } previewImage)
        {
            preview = new("download-release", reference, previewImage.Side, path, previewImage, Preview: true);
            if (previewImage.Side >= 1200 && publisher.StoreDownloadArtwork(preview, token) is { } large)
                return new(large);
        }

        // Old saved URLs and cached images can point to the artist picture. Resolve the saved edition afresh.
        var albumUrl = verifyAlbum ? null : artwork?.AlbumUrl;
        var searchUrl = verifyAlbum ? artwork?.AlbumUrl : null;
        if (!verifyAlbum && pinned is not null && artwork?.ReleaseKey is { } pinnedRelease &&
            CoverImageFacts.Read(pinned, 1200) is { } pinnedImage)
            return new(publisher.StoreDownloadArtwork(pinned, pinnedImage, "download-release", pinnedRelease, token));

        bool? singleEdition = artwork?.TrackCount is { } count ? count == 1 : null;
        if (albumUrl is not null &&
            await FindAlbumImageAsync(albumUrl, artwork?.ReleaseKey ?? albumUrl, singleEdition ?? single, intent, token, attempt, preview)
                .ConfigureAwait(false) is { } provided)
            return new(provided);

        if (preview is not null && publisher.StoreDownloadArtwork(preview, token) is { } cached)
            return new(cached);

        if ((albumUrl is null || intent.Operation == OutboundOperation.CoverFromSources) &&
            artwork is { AlbumSource: "YouTube" or "YouTubeMusic", AlbumId: { } albumId } &&
            YouTubeCoverSource.IsAlbumId(albumId) &&
            await attempt.TryAsync(() => albums.ReadAsync(albumId, intent, token)).ConfigureAwait(false) is { } album)
        {
            singleEdition = album.Tracks.Count == 1;
            if (album.CoverUrl is { } resolvedUrl && resolvedUrl != albumUrl &&
                await FindAlbumImageAsync(resolvedUrl, artwork.ReleaseKey!, singleEdition.Value, intent, token, attempt)
                    .ConfigureAwait(false) is { } resolved)
                return new(resolved);

            if (verifyAlbum && searchUrl is null && album.CoverUrl is null &&
                intent.Operation == OutboundOperation.CoverFromSources &&
                album.BrowseId is { } browseId && browseId.StartsWith("MPREb_", StringComparison.Ordinal) &&
                album.Title is { } title)
            {
                var query = string.Join(' ', new[] { album.Artist, title }.OfType<string>());
                searchUrl = await attempt.TryAsync(async () => (await search.FindAlbumsAsync(query, intent, token).ConfigureAwait(false))
                    .FirstOrDefault(result => result.Id == browseId)?.ThumbnailUrl).ConfigureAwait(false);
            }
        }

        // The album's own search result can supply art if its browse response has none.
        if (searchUrl is not null && artwork?.ReleaseKey is { } searchRelease &&
            await FindAlbumImageAsync(searchUrl, searchRelease, singleEdition ?? single, intent, token, attempt).ConfigureAwait(false) is { } searchCover)
            return new(searchCover);

        if (!verifyAlbum && pinned is not null && artwork?.ReleaseKey is { } fallbackRelease &&
            CoverImageFacts.Read(pinned, 600) is { } fallbackImage)
            return new(publisher.StoreDownloadArtwork(pinned, fallbackImage, "download-release", fallbackRelease, token));

        return new(null, verifyAlbum ? false : singleEdition);
    }

    private async Task<CoverSource?> FindAlbumImageAsync(string url, string reference, bool single, OutboundIntent intent, CancellationToken token, ArtworkAttempt attempt, CoverSource? preview = null)
    {
        if (!single && Uri.TryCreate(url, UriKind.Absolute, out var address) &&
            address.IdnHost == "i.ytimg.com" && DownloadArtworkAddresses.IsYouTubeThumbnail(address.AbsolutePath))
            return null;

        foreach (var candidate in AlbumAddresses(url))
        {
            if (preview is not null && candidate == url)
                break;
            if (await ReadAsync(candidate, squareCrop: false, intent, token, attempt).ConfigureAwait(false) is { } picture &&
                (preview is null || picture.Image.Side >= preview.Image.Side))
                return publisher.StoreDownloadArtwork(picture.Bytes, picture.Image, "download-release", reference, token);
        }
        return null;
    }

    private async Task<(byte[] Bytes, CoverImageFacts Image)?> BestThumbnailAsync(IReadOnlyList<DownloadThumbnail> thumbnails,
        string? source, string? id, OutboundIntent intent, CancellationToken token, ArtworkAttempt attempt)
    {
        var youtubeVideo = source is "YouTube" or "YouTubeMusic" && DownloadArtworkAddresses.IsVideoId(id);
        var variants = thumbnails
            .Where(t => !youtubeVideo || !Uri.TryCreate(t.Url, UriKind.Absolute, out var address) || address.IdnHost != "i.ytimg.com")
            .SelectMany(t => AlbumAddresses(t.Url).Select(url => url == t.Url ? t : new DownloadThumbnail(url)));
        if (youtubeVideo)
        {
            // yt-dlp lists duplicate JPEG and WebP variants without dimensions. Use the known video sizes.
            var root = "https://i.ytimg.com/vi/" + id + "/";
            variants = variants.Concat([
                new(root + "maxresdefault.jpg", 1280, 720), new(root + "hq720.jpg", 1280, 720),
                new(root + "sddefault.jpg", 640, 480), new(root + "hqdefault.jpg", 480, 360),
            ]);
        }

        static int Side(DownloadThumbnail item) => Math.Min(1200, Math.Min(item.Width ?? 1200, item.Height ?? 1200));

        (byte[] Bytes, CoverImageFacts Image)? best = null;
        foreach (var candidate in variants.Where(t => ArtworkAddress(t.Url, intent) is not null)
                     .OrderByDescending(Side).DistinctBy(t => t.Url).Take(8))
        {
            if (best is { } previous && Side(candidate) <= previous.Image.Side)
                break;
            if (await ReadAsync(candidate.Url, squareCrop: true, intent, token, attempt).ConfigureAwait(false) is { } picture &&
                (best is null || picture.Image.Side > best.Value.Image.Side))
                best = picture;
        }
        return best;
    }

    private async Task<(byte[] Bytes, CoverImageFacts Image)?> ReadAsync(string url, bool squareCrop, OutboundIntent intent, CancellationToken token, ArtworkAttempt attempt)
    {
        if (ArtworkAddress(url, intent) is not { } address)
            return null;

        var bytes = await attempt.TryAsync(() => images.FetchAsync(address, intent, token)).ConfigureAwait(false);
        if (bytes is null)
            return null;
        return squareCrop ? CropThumbnail(bytes) : CoverImageFacts.Read(bytes, 1) is { } facts ? (bytes, facts) : null;
    }

    private static Uri? ArtworkAddress(string url, OutboundIntent intent) =>
        Uri.TryCreate(url, UriKind.Absolute, out var address) &&
        OutboundRegistry.HttpProvider(intent.Operation, address, HttpMethod.Get, redirect: false) is
            OutboundProvider.YouTubeMusic or OutboundProvider.Bandcamp or OutboundProvider.SoundCloud ? address : null;

    internal static (byte[] Bytes, CoverImageFacts Image)? CropThumbnail(byte[] bytes)
    {
        if (CoverImageFacts.Read(bytes, 1, requireSquare: false) is not { } original)
            return null;
        if (original.Width == original.Height && original.Side <= 1200)
            return (bytes, original);

        using var bitmap = SKBitmap.Decode(bytes);
        if (bitmap is null)
            return null;
        var x = (bitmap.Width - original.Side) / 2f;
        var y = (bitmap.Height - original.Side) / 2f;
        var size = Math.Min(1200, original.Side);
        using var surface = SKSurface.Create(new SKImageInfo(size, size, SKColorType.Bgra8888, SKAlphaType.Premul));
        if (surface is null)
            return null;
        surface.Canvas.Clear(SKColors.White);
        using var decoded = SKImage.FromBitmap(bitmap);
        surface.Canvas.DrawImage(decoded, new SKRect(x, y, x + original.Side, y + original.Side),
            new SKRect(0, 0, size, size), new SKSamplingOptions(SKFilterMode.Linear));
        using var image = surface.Snapshot();
        using var encoded = image.Encode(SKEncodedImageFormat.Jpeg, 94);
        if (encoded is null)
            return null;
        var cropped = encoded.ToArray();
        return CoverImageFacts.Read(cropped, 1) is { } facts ? (cropped, facts) : null;
    }

    private static IEnumerable<string> AlbumAddresses(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            yield break;
        var large = uri.IdnHost switch
        {
            "lh3.googleusercontent.com" or "yt3.googleusercontent.com" => GoogleSize().Replace(url, "=w1200-h1200", 1),
            "f4.bcbits.com" => BandcampSize().Replace(url, "_10.jpg", 1),
            var host when host.EndsWith(".sndcdn.com", StringComparison.Ordinal) => SoundCloudSize().Replace(url, "-original.", 1),
            _ => url,
        };
        yield return large;
        if (large != url)
            yield return url;
    }

    private sealed class ArtworkAttempt(ILogger logger)
    {
        internal bool RetryRequired { get; private set; }

        internal void Record(Exception exception) =>
            RetryRequired |= exception is IOException or UnauthorizedAccessException or HttpRequestException or
                MetadataUnavailableException or OutboundServiceDisabledException or OutboundWifiRequiredException or SourceSearchException;

        internal async Task<T?> TryAsync<T>(Func<Task<T?>> action) where T : class
        {
            try { return await action().ConfigureAwait(false); }
            catch (Exception ex) when (IsArtworkFailure(ex))
            {
                Record(ex);
                logger.LogDebug("A download artwork source was unavailable ({ErrorType}).", ex.GetType().Name);
                return null;
            }
        }
    }

    private static bool IsArtworkFailure(Exception ex) => ex is IOException or UnauthorizedAccessException or HttpRequestException or
        MetadataUnavailableException or OutboundServiceDisabledException or OutboundBlockedException or OutboundWifiRequiredException or SourceSearchException;

    [GeneratedRegex(@"=w\d+-h\d+")]
    private static partial Regex GoogleSize();

    [GeneratedRegex(@"_\d+\.jpg$")]
    private static partial Regex BandcampSize();

    [GeneratedRegex(@"-(large|t\d+x\d+)\.")]
    private static partial Regex SoundCloudSize();
}
