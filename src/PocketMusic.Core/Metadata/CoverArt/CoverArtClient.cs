using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Import;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Networking;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Metadata.CoverArt;

/// <summary>
/// The client of Cover Art Archive: the front cover of a release by its MBID. A cover is kept for good in a private folder of the
/// app (not in the cache folder, which the system may empty), so it is asked for once; the absence of a cover is remembered for a
/// month and is no error.
/// </summary>
public sealed class CoverArtClient
{
    private const string Provider = "caa";

    private readonly HttpClient _http;
    private readonly MetadataCache _cache;
    private readonly MetadataUserAgent _agent;
    private readonly MetadataTuning _tuning;
    private readonly IPublishFileSystem _files;
    private readonly string _folder;
    private readonly TimeProvider _time;
    private readonly ILogger<CoverArtClient> _logger;
    private readonly SemaphoreSlim[] _loads = Enumerable.Range(0, 16).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    /// <summary>
    /// Creates the client.
    /// </summary>
    /// <param name="http">
    /// A client made by <see cref="OutboundHttpClientFactory"/>.
    /// </param>
    /// <param name="cache">
    /// The cache of the answers.
    /// </param>
    /// <param name="agent">
    /// The <c>User-Agent</c>.
    /// </param>
    /// <param name="tuning">
    /// The size of the cover and the limits.
    /// </param>
    /// <param name="files">
    /// File operations.
    /// </param>
    /// <param name="coversFolder">
    /// The private folder of the covers (<c>filesDir/covers</c>).
    /// </param>
    /// <param name="time">
    /// The clock.
    /// </param>
    /// <param name="logger">
    /// Log.
    /// </param>
    public CoverArtClient(HttpClient http, MetadataCache cache, MetadataUserAgent agent, MetadataTuning tuning, IPublishFileSystem files, string coversFolder,
        TimeProvider time, ILogger<CoverArtClient> logger)
    {
        _http = http;
        _cache = cache;
        _agent = agent;
        _tuning = tuning;
        _files = files;
        _folder = coversFolder;
        _time = time;
        _logger = logger;
    }

    /// <summary>
    /// Gets the front cover of a release.
    /// </summary>
    /// <param name="releaseMbid">
    /// The MBID of the release.
    /// </param>
    /// <param name="intent">
    /// The purpose of the request.
    /// </param>
    /// <param name="cancellationToken">
    /// Gives up.
    /// </param>
    /// <returns>
    /// The path of the cover file, or <see langword="null"/> when the archive has none.
    /// </returns>
    /// <exception cref="MetadataUnavailableException">
    /// The archive did not answer.
    /// </exception>
    public async Task<string?> GetFrontAsync(string releaseMbid, OutboundIntent intent, CancellationToken cancellationToken) =>
        (await FindFrontAsync(releaseMbid, false, intent, cancellationToken).ConfigureAwait(false))?.Path;

    private static readonly int[] FrontSizes = [1200, 500, 250];

    internal async Task<CoverSource?> FindFrontAsync(string mbid, bool group, OutboundIntent intent, CancellationToken token,
        bool cachedOnly = false, int aboveSize = 0, Predicate<CoverSource>? accept = null)
    {
        if (!Guid.TryParse(mbid, out var id))
            return null;

        var provider = group ? "caa-group" : Provider;
        var resource = group ? "release-group" : "release";
        MetadataUnavailableException? failure = null;
        foreach (var size in FrontSizes)
        {
            if (size <= aboveSize)
                continue;
            try
            {
                var uri = new Uri($"https://coverartarchive.org/{resource}/{id:D}/front-{size.ToString(CultureInfo.InvariantCulture)}");
                var found = await GetImageAsync(provider, id.ToString("D"), size, uri, intent, token, cachedOnly).ConfigureAwait(false);
                if (found is not null && (accept is null || accept(found)))
                    return found;
            }
            catch (MetadataUnavailableException ex) when (ex.InnerException is OperationCanceledException && !token.IsCancellationRequested)
            {
                failure = ex;
            }
        }

        if (failure is not null)
            throw failure;
        return null;
    }

    private const string Refused = "refused";

    /// <summary>
    /// Tells whether the archive refused a front cover of a release a short time ago, so that nothing is known about it yet.
    /// </summary>
    /// <param name="mbid">
    /// The MBID of the release.
    /// </param>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// <see langword="true"/> while the release is not asked about again.
    /// </returns>
    internal async Task<bool> IsFrontRefusedAsync(string mbid, CancellationToken token)
    {
        foreach (var size in FrontSizes)
        {
            if (Guid.TryParse(mbid, out var id) && await _cache.TryGetAsync(Provider, $"{id:D}:{size}", token).ConfigureAwait(false) is { Payload: Refused } entry
                && !entry.IsExpired(_time.GetUtcNow()))
            {
                return true;
            }
        }

        return false;
    }

    internal async Task<string?> GetEditionPreviewAsync(string mbid, OutboundIntent intent, CancellationToken token)
    {
        if (!Guid.TryParse(mbid, out var release))
            return null;
        var id = release.ToString("D");
        var uri = new Uri("https://coverartarchive.org/release/" + id + "/front-500");
        return (await GetImageAsync("caa", id, 500, uri, intent, token).ConfigureAwait(false))?.Path;
    }

    internal async Task<bool> IsDownloadRepairMissingAsync(string key, CancellationToken token) =>
        await _cache.TryGetAsync("download-cover-repair-miss", key, token).ConfigureAwait(false) is { } entry && !entry.IsExpired(_time.GetUtcNow());

    internal Task RememberMissingDownloadRepairAsync(string key, CancellationToken token) =>
        _cache.PutAsync("download-cover-repair-miss", key, "none", _tuning.MissingCoverTtl, token);

    internal async Task<bool> IsYouTubeLookupMissingAsync(string key, CancellationToken token) =>
        await _cache.TryGetAsync("ytmusic-search", key, token).ConfigureAwait(false) is { } entry && !entry.IsExpired(_time.GetUtcNow());

    internal Task RememberMissingYouTubeLookupAsync(string key, CancellationToken token) =>
        _cache.PutAsync("ytmusic-search", key, "none", _tuning.MissingCoverTtl, token);

    internal async Task<string?> GetGroupFrontAsync(string mbid, OutboundIntent intent, CancellationToken token)
    {
        if (!ValidIdentifier(mbid))
            return null;
        var uri = new Uri("https://coverartarchive.org/release-group/" + Uri.EscapeDataString(mbid) + "/front-250");
        return (await GetImageAsync("caa-group", mbid, 250, uri, intent, token).ConfigureAwait(false))?.Path;
    }

    internal async Task<string?> GetOpenedAlbumArtAsync(string id, Uri uri, CancellationToken token)
    {
        if (!YouTubeCoverSource.IsAlbumId(id))
            return null;

        var size = YouTubeCoverSource.RequestedSize(uri.AbsoluteUri) ?? 0;
        return (await GetImageAsync("youtube-album-art", id, size, uri, OutboundIntent.ArtistDiscography, token).ConfigureAwait(false))?.Path;
    }

    internal Task<string?> GetArtistPictureAsync(string id, Uri uri, CancellationToken token) =>
        Task.Run(() => ReadArtistPictureAsync(id, uri, token), token);

    private async Task<string?> ReadArtistPictureAsync(string id, Uri uri, CancellationToken token)
    {
        var key = NetworkKey(id);
        var path = Existing(key);
        if (path is not null)
            return path;

        var bytes = await FetchAsync(uri, OutboundIntent.ArtistDiscography, token).ConfigureAwait(false);
        var image = bytes is null ? null : CoverImageFacts.Read(bytes, 1, requireSquare: false);
        return image is null ? null : Save(key, bytes!, image.Extension);
    }

    internal string? CachedArtistPicture(string id) => Existing(NetworkKey(id));
    internal string? CachedEditionCover(Acquisition.Discography.DiscographyEdition edition)
    {
        if (edition.IsMusicBrainz)
            return CachedEditionPreview(edition.Id) ?? CachedGroupCover(edition.GroupId);
        if (edition.Source is "YouTube" or "YouTubeMusic")
            return (edition.CoverUrl ?? edition.SearchCoverUrl) is { } url ? CachedOpenedAlbumArt(edition.Id, url) : null;
        return CachedArtistPicture(edition.Id);
    }

    internal string? CachedEditionPreview(string id) =>
        (CacheFileKey("caa", id, 500) is { } key ? Existing(key) : null) ?? LegacyReleaseCover(id);

    internal string? CachedGroupCover(string id) => ValidIdentifier(id) ? Existing("group-" + id) ?? Existing("caa-group-" + id + "-250") : null;
    internal string? LegacyReleaseCover(string id) => Guid.TryParse(id, out _) ? Existing(id) : null;

    internal string? CachedOpenedAlbumArt(string id, string url)
    {
        return YouTubeCoverSource.IsAlbumId(id) && Uri.TryCreate(url, UriKind.Absolute, out var address)
            ? Existing(AlbumImageKey("youtube-album-art", id, address)) : null;
    }

    internal Task<CoverSource?> GetYouTubeAsync(string id, Uri uri, OutboundIntent intent, CancellationToken token) =>
        GetImageAsync("ytmusic", id, 1200, uri, intent, token);

    internal Task<CoverSource?> GetCachedYouTubeAsync(string id, Uri uri, CancellationToken token) =>
        GetImageAsync("ytmusic", id, 1200, uri, null, token, cachedOnly: true);

    // Older cache keys did not distinguish an artist photo from the album URL.
    private static string AlbumImageKey(string provider, string id, Uri uri) => NetworkKey(provider + ":" + id + ":" + uri.AbsoluteUri);

    private static string NetworkKey(string id) =>
        "youtube-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(id)));

    internal static string? CacheFileKey(string? provider, string? id, int? size)
    {
        if (id is null || size is null)
            return null;
        if (provider is "ytmusic" or "youtube-album-art" && YouTubeCoverSource.IsAlbumId(id))
            return NetworkKey(provider + ":" + id + ":" + size.Value.ToString(CultureInfo.InvariantCulture));
        return provider is "caa" or "caa-group" && size is 250 or 500 or 1200 && ValidIdentifier(id)
            ? provider + "-" + id + "-" + size.Value.ToString(CultureInfo.InvariantCulture) : null;
    }

    private static bool ValidIdentifier(string id) => id.Length is > 0 and <= 128 &&
        id.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '-');

    // Discography cards also use this path; file probes and image decoding belong off the UI thread.
    private Task<CoverSource?> GetImageAsync(string provider, string id, int size, Uri? uri, OutboundIntent? intent,
        CancellationToken token, bool cachedOnly = false) =>
        Task.Run(() => ReadOrFetchImageAsync(provider, id, size, uri, intent, token, cachedOnly), token);

    private async Task<CoverSource?> ReadOrFetchImageAsync(string provider, string id, int size, Uri? uri, OutboundIntent? intent,
        CancellationToken token, bool cachedOnly)
    {
        var slot = _loads[(uint)StringComparer.Ordinal.GetHashCode(provider + ":" + id) % _loads.Length];
        await slot.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await LoadImageAsync(provider, id, size, uri, intent, token, cachedOnly).ConfigureAwait(false);
        }
        finally
        {
            slot.Release();
        }
    }

    private async Task<CoverSource?> LoadImageAsync(string provider, string id, int size, Uri? uri, OutboundIntent? intent,
        CancellationToken token, bool cachedOnly)
    {
        var fileKey = CacheFileKey(provider, id, size);
        var key = id + ":" + size.ToString(CultureInfo.InvariantCulture);
        if (fileKey is not null && uri is not null && provider is "ytmusic" or "youtube-album-art")
            fileKey = key = AlbumImageKey(provider, id, uri);
        if (fileKey is null)
            return null;
        if (await _cache.TryGetAsync(provider, key, token).ConfigureAwait(false) is { } entry && !entry.IsExpired(_time.GetUtcNow()))
        {
            if (entry.Payload is "none" or Refused)
                return null;
            if (Existing(fileKey) is { } path && ReadCached(path, entry.Payload, provider == "ytmusic" ? 600 : 1) is { } image)
            {
                if (entry.Payload == image.Sha256)
                    await _cache.PutAsync(provider, key, CachePayload(image), null, token).ConfigureAwait(false);
                return new(provider, id, size, path, image);
            }
        }

        if (cachedOnly || uri is null || intent is null)
            return null;

        // A release missed during the download gets its own attempt during metadata maintenance.
        var missProvider = provider == Provider && intent.Operation == OutboundOperation.Download ? "caa-download-miss" : provider;
        if (missProvider != provider &&
            await _cache.TryGetAsync(missProvider, key, token).ConfigureAwait(false) is { } miss && !miss.IsExpired(_time.GetUtcNow()))
            return null;
        byte[]? bytes;
        try
        {
            bytes = await FetchAsync(uri, intent, token).ConfigureAwait(false);
        }
        catch (MetadataUnavailableException refusal) when (uri.IdnHost == "coverartarchive.org" && refusal.InnerException is HttpRequestException { StatusCode: HttpStatusCode.Forbidden })
        {
            // The archive answers, and refuses this picture: the other albums do not wait for it, and it is asked for again soon.
            await _cache.PutAsync(missProvider, key, Refused, _tuning.RefusedCoverTtl, token).ConfigureAwait(false);
            return null;
        }

        if (bytes is not null && ImageProbe.TryRead(bytes) is { } header && !IsComplete(bytes, header.Mime))
            throw new MetadataUnavailableException("The cover was cut off.");

        // A catalog video still is often 480 by 360. Only the display thumbnail may be rectangular.
        var videoStill = provider == "youtube-album-art" && uri.IdnHost == "i.ytimg.com" &&
            DownloadArtworkAddresses.IsYouTubeThumbnail(uri.AbsolutePath);
        var facts = bytes is null ? null : CoverImageFacts.Read(bytes, provider == "ytmusic" ? 600 : 1, requireSquare: !videoStill);
        if (facts is null)
        {
            await _cache.PutAsync(missProvider, key, "none", _tuning.MissingCoverTtl, token).ConfigureAwait(false);
            return null;
        }

        var saved = Save(fileKey, bytes!, facts.Extension);
        var retry = (provider is "caa" or "caa-group") && size == 1200 && facts.Side < 1200;
        await _cache.PutAsync(provider, key, CachePayload(facts), retry ? _tuning.MissingCoverTtl : null, token).ConfigureAwait(false);
        return new(provider, id, size, saved, facts);
    }

    private static string CachePayload(CoverImageFacts image) => image.Sha256 + ":" + image.PerceptualHash;

    private CoverImageFacts? ReadCached(string path, string payload, int minimumSide)
    {
        var separator = payload.IndexOf(':');
        var expected = separator < 0 ? payload : payload[..separator];
        if (_files.GetStamp(path) is not { Size: <= AlbumCoverPublisher.MaxCoverBytes } || _files.ComputeSha256(path) != expected)
            return null;
        if (separator < 0)
            return Read(path, minimumSide); // Upgrade hash-only entries on their first read.

        var hash = payload[(separator + 1)..];
        if (hash.Length != 16 || !hash.All(char.IsAsciiHexDigit))
            return null;
        using var stream = _files.OpenRead(path);
        var header = new byte[(int)Math.Min(stream.Length, 256 * 1024)];
        stream.ReadExactly(header);
        return ImageProbe.TryRead(header) is { } image && Math.Min(image.Width, image.Height) >= minimumSide
            ? new(expected, hash, image.Mime, image.Width, image.Height) : null;
    }

    internal CoverImageFacts? Read(string path, int minimumSide, bool requireSquare = true) =>
        _files.GetStamp(path) is { Size: <= AlbumCoverPublisher.MaxCoverBytes } ? CoverImageFacts.Read(_files.ReadBytes(path), minimumSide, requireSquare) : null;

    internal async Task<byte[]?> FetchAsync(Uri uri, OutboundIntent intent, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Options.Set(OutboundHttpClientFactory.Operation, intent);
            request.Options.Set(OutboundHttpClientFactory.OwnerCancellation, intent.OwnerCancellation);
            request.Headers.UserAgent.ParseAdd(_agent.Value);
            using var expiry = new CancellationTokenSource(_tuning.RequestTimeout, _time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, expiry.Token);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone or HttpStatusCode.UnavailableForLegalReasons)
                return null;
            if (!response.IsSuccessStatusCode)
                throw new MetadataUnavailableException("The artwork service answered " + (int)response.StatusCode + ".", new HttpRequestException(null, null, response.StatusCode));

            if (response.Content.Headers.ContentLength > _tuning.MaxCoverBytes)
            {
                _logger.LogWarning("MD-002 The artwork response exceeds the byte limit.");
                return null;
            }
            return await ReadLimitedAsync(response, _tuning.MaxCoverBytes, linked.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or HttpRequestException)
        {
            throw new MetadataUnavailableException("The artwork response could not be read.", exception);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MetadataUnavailableException("The artwork service did not answer in time.", exception);
        }
    }

    private static async Task<byte[]?> ReadLimitedAsync(HttpResponseMessage response, long limit, CancellationToken cancellationToken)
    {
        await using var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        while (true)
        {
            var count = await body.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
            if (count == 0)
            {
                return buffer.ToArray();
            }

            if (buffer.Length + count > limit)
            {
                return null;
            }

            buffer.Write(chunk, 0, count);
        }
    }

    /// <summary>
    /// Tells whether an image ends the way its format ends: a JPEG with the end-of-image marker, a PNG with its <c>IEND</c> chunk.
    /// </summary>
    internal static bool IsComplete(byte[] bytes, string mime)
    {
        if (mime == "image/webp")
            return bytes.Length >= 12 && BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4)) + 8L == bytes.Length;

        if (mime == "image/png")
        {
            ReadOnlySpan<byte> end = [0x49, 0x45, 0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82];
            return bytes.Length >= 12 && bytes.AsSpan(bytes.Length - 8).SequenceEqual(end);
        }

        // Padding zeros after the marker are allowed.
        var last = bytes.Length;
        while (last > 2 && bytes[last - 1] == 0)
        {
            last--;
        }

        return last >= 2 && bytes[last - 2] == 0xFF && bytes[last - 1] == 0xD9;
    }

    private string? Existing(string releaseMbid)
    {
        foreach (var extension in new[] { ".jpg", ".png", ".webp" })
        {
            var path = PathOf(releaseMbid, extension);
            if (_files.FileExists(path))
            {
                return path;
            }
        }

        return null;
    }

    private string PathOf(string releaseMbid, string extension) => Path.Combine(_folder, releaseMbid + extension);

    private string Save(string releaseMbid, byte[] bytes, string extension)
    {
        _files.CreateDirectory(_folder);
        var target = PathOf(releaseMbid, extension);
        var part = Path.Combine(_folder, "." + releaseMbid + "." + Guid.NewGuid().ToString("N") + ".part");
        try
        {
            using (var stream = _files.OpenWrite(part))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            _files.Replace(part, target);
            return target;
        }
        catch
        {
            _files.Delete(part);
            throw;
        }
    }
}


internal sealed record CoverSource(string Provider, string Reference, int? RequestedSize, string Path, CoverImageFacts Image, bool Preview = false)
{
    // The YouTube resolver binds a verified source edition to the local release after matching its tracks.
    internal long? VerifiedReleaseId { get; init; }

    internal bool Small => (Preview || Provider is "caa" or "caa-group") && Image.Side < 1200;
}
