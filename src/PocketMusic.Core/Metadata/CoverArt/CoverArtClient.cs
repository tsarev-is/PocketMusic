using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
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
    private readonly Lock _saving = new();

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
    public Task<string?> GetFrontAsync(string releaseMbid, OutboundIntent intent, CancellationToken cancellationToken) =>
        GetFrontAsync("release", releaseMbid, _tuning.CoverSize, intent, cancellationToken);

    internal Task<string?> GetGroupFrontAsync(string mbid, OutboundIntent intent, CancellationToken token) =>
        GetFrontAsync("release-group", mbid, 250, intent, token);

    private Task<string?> GetFrontAsync(string resource, string mbid, int size, OutboundIntent intent, CancellationToken cancellationToken)
    {
        var key = resource == "release" ? mbid : "group-" + mbid;
        var uri = new Uri("https://coverartarchive.org/" + resource + "/" + Uri.EscapeDataString(mbid) + "/front-" + size.ToString(CultureInfo.InvariantCulture));
        return GetImageAsync(Provider, key, uri, intent, cancellationToken);
    }

    internal Task<string?> GetOpenedAlbumArtAsync(string id, Uri uri, CancellationToken token)
    {
        return GetImageAsync("youtube-album-art", NetworkKey(id), uri, OutboundIntent.ArtistDiscography, token);
    }

    internal string? CachedArtistPicture(string id) => Existing(NetworkKey(id));
    internal string? CachedGroupCover(string id) => Existing("group-" + id);

    private static string NetworkKey(string id) =>
        "youtube-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id))).ToLowerInvariant();

    // Visible discography cards can request a cover on the UI thread, including a file already in the cache.
    private Task<string?> GetImageAsync(string provider, string releaseMbid, Uri uri, OutboundIntent intent, CancellationToken cancellationToken) =>
        Task.Run(() => ReadOrFetchImageAsync(provider, releaseMbid, uri, intent, cancellationToken), cancellationToken);

    private async Task<string?> ReadOrFetchImageAsync(string provider, string releaseMbid, Uri uri, OutboundIntent intent, CancellationToken cancellationToken)
    {
        if (Existing(releaseMbid) is { } kept)
        {
            return kept;
        }

        var key = "front:" + releaseMbid;
        if (await _cache.TryGetAsync(provider, key, cancellationToken).ConfigureAwait(false) is { } none && !none.IsExpired(_time.GetUtcNow()))
        {
            return null;
        }

        byte[] bytes;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Options.Set(OutboundHttpClientFactory.Operation, intent);
            request.Headers.UserAgent.ParseAdd(_agent.Value);
            using var expiry = new CancellationTokenSource(_tuning.RequestTimeout, _time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, expiry.Token);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                await _cache.PutAsync(provider, key, "none", _tuning.MissingCoverTtl, cancellationToken).ConfigureAwait(false);
                return null;
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new MetadataUnavailableException("Cover Art Archive answered " + (int)response.StatusCode + ".");
            }

            if (response.Content.Headers.ContentLength > _tuning.MaxCoverBytes)
            {
                _logger.LogWarning("{Code} The cover of a release is too big ({Bytes} bytes).", "MD-002", response.Content.Headers.ContentLength);
                await _cache.PutAsync(provider, key, "none", _tuning.MissingCoverTtl, cancellationToken).ConfigureAwait(false);
                return null;
            }

            // A body without a length is read up to the limit and not a byte more.
            var read = await ReadLimitedAsync(response, _tuning.MaxCoverBytes, linked.Token).ConfigureAwait(false);
            if (read is null)
            {
                _logger.LogWarning("{Code} The cover of a release is too big.", "MD-002");
                await _cache.PutAsync(provider, key, "none", _tuning.MissingCoverTtl, cancellationToken).ConfigureAwait(false);
                return null;
            }

            bytes = read;
        }
        catch (IOException exception)
        {
            // The connection ended before the body did.
            throw new MetadataUnavailableException("The cover was cut off.", exception);
        }
        catch (HttpRequestException exception)
        {
            throw new MetadataUnavailableException("Cover Art Archive could not be reached.", exception);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MetadataUnavailableException("Cover Art Archive did not answer in time.");
        }

        var image = ImageProbe.TryRead(bytes);
        if (image is null)
        {
            _logger.LogWarning("{Code} The cover of a release does not decode.", "MD-002");
            await _cache.PutAsync(provider, key, "none", _tuning.MissingCoverTtl, cancellationToken).ConfigureAwait(false);
            return null;
        }

        if (!IsComplete(bytes, image.Mime))
        {
            // A cut-off image is not kept (the next try may get the whole one) and is not remembered as «нет обложки».
            _logger.LogWarning("{Code} The cover of a release was cut off.", "MD-002");
            throw new MetadataUnavailableException("The cover was cut off.");
        }

        return Save(releaseMbid, bytes, image.Mime == "image/png" ? ".png" : ".jpg");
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
        foreach (var extension in new[] { ".jpg", ".png" })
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
            File.WriteAllBytes(part, bytes);
            lock (_saving)
            {
                _files.Delete(target);
                _files.Move(part, target);
            }
            return target;
        }
        catch
        {
            _files.Delete(part);
            throw;
        }
    }
}
