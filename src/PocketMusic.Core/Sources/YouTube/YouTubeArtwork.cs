using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Networking;

namespace PocketMusic.Core.Sources.YouTube;

/// <summary>
/// Pictures of network search results. The outbound boundary journals them under the search or restored artwork intent.
/// The shared memory cache keeps recent pictures, and a row asks for the size it shows.
/// </summary>
/// <param name="clients">
/// The only way to the network.
/// </param>
/// <param name="logger">
/// The log.
/// </param>
/// <param name="decorate">
/// Wraps the transport (the tests put their network here), or <see langword="null"/>.
/// </param>
public sealed partial class YouTubeArtwork(OutboundHttpClientFactory clients, ILogger<YouTubeArtwork> logger,
    Func<HttpMessageHandler, HttpMessageHandler>? decorate = null) : IArtworkSource
{
    /// <summary>
    /// How many pictures the memory keeps.
    /// </summary>
    public const int Capacity = 200;

    /// <summary>
    /// The largest picture that is accepted, in bytes.
    /// </summary>
    public const int MaxBytes = 512 * 1024;

    private const int Parallel = 4;

    private readonly object _gate = new();
    private readonly Dictionary<string, LinkedListNode<(string Key, byte[] Bytes)>> _cache = new(StringComparer.Ordinal);
    private readonly LinkedList<(string Key, byte[] Bytes)> _order = new();
    private readonly Dictionary<string, Task<byte[]?>> _loading = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _slots = new(Parallel);

    /// <summary>
    /// Gets the address for the size a row needs: the covers and avatars are asked in the size of the row, rounded up to 32 pixels, a
    /// frame of a video is taken as the source gave it.
    /// </summary>
    /// <param name="url">
    /// The address from the result.
    /// </param>
    /// <param name="sizePx">
    /// The size that the row shows, in pixels.
    /// </param>
    /// <returns>
    /// The address to load.
    /// </returns>
    public static string Sized(string url, int sizePx)
    {
        // A multiple of 32, so that rows of about one size share a picture.
        var size = Math.Clamp((sizePx + 31) / 32 * 32, 32, 544);
        return Dimensions().Replace(url, $"=w{size}-h{size}", 1);
    }

    /// <inheritdoc />
    public async Task<byte[]?> LoadAsync(OutboundIntent? intent, string url, int sizePx, CancellationToken token)
    {
        if (intent is not null && (!Uri.TryCreate(url, UriKind.Absolute, out var address) ||
            OutboundRegistry.HttpProvider(intent.Operation, address, HttpMethod.Get, redirect: false) is not (OutboundProvider.YouTubeMusic or OutboundProvider.SoundCloud or OutboundProvider.Bandcamp)))
            return null;

        var key = Sized(url, sizePx);
        Task<byte[]?> loading;
        TaskCompletionSource<byte[]?>? own = null;
        lock (_gate)
        {
            if (_cache.TryGetValue(key, out var hit))
            {
                _order.Remove(hit);
                _order.AddFirst(hit);
                return hit.Value.Bytes;
            }

            if (intent is null)
                return null;
            if (!_loading.TryGetValue(key, out loading!))
            {
                own = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
                _loading[key] = loading = own.Task;
            }
        }

        if (own is not null)
        {
            // The load is not tied to the row that started it: a row that scrolls away stops waiting, and the picture, which is small, arrives
            // for the memory (a cancelled request would only leave a failed attempt in the journal).
            var started = FetchAsync(intent!, key, CancellationToken.None);
            _ = started.ContinueWith(t => own.TrySetResult(t.IsCompletedSuccessfully ? t.Result : null), TaskScheduler.Default);
            return await started.WaitAsync(token).ConfigureAwait(false);
        }

        // Another row is already loading this picture; the picture is shared.
        return await loading.WaitAsync(token).ConfigureAwait(false);
    }

    private async Task<byte[]?> FetchAsync(OutboundIntent intent, string key, CancellationToken token)
    {
        byte[]? bytes = null;
        try
        {
            await _slots.WaitAsync(token).ConfigureAwait(false);
            try
            {
                bytes = await DownloadAsync(intent, key, token).ConfigureAwait(false);
            }
            finally
            {
                _slots.Release();
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OutboundBlockedException or OutboundServiceDisabledException
            or OutboundWifiRequiredException or OperationCanceledException)
        {
            logger.LogDebug("A picture of a result could not be loaded ({Error}).", ex.GetType().Name);
        }
        finally
        {
            // Also after an error of another kind (the journal cannot be written, the work is put off): a picture that stays in the list of
            // the loading ones would never be asked for again.
            lock (_gate)
            {
                _loading.Remove(key);
                if (bytes is not null)
                {
                    _cache[key] = _order.AddFirst((key, bytes));
                    while (_order.Count > Capacity)
                    {
                        _cache.Remove(_order.Last!.Value.Key);
                        _order.RemoveLast();
                    }
                }
            }
        }

        return bytes;
    }

    private async Task<byte[]?> DownloadAsync(OutboundIntent intent, string url, CancellationToken token)
    {
        using var client = decorate is null ? clients.CreateClient() : clients.CreateClient(decorate);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Options.Set(OutboundHttpClientFactory.Operation, intent);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaxBytes)
            return null;
        if (response.Content.Headers.ContentType?.MediaType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == false)
            return null;
        await using var body = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await body.ReadAsync(chunk, timeout.Token).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > MaxBytes)
                return null;
            buffer.Write(chunk, 0, read);
        }

        return buffer.Length == 0 ? null : buffer.ToArray();
    }

    internal byte[]? CachedAlbumImage(string url)
    {
        var key = Dimensions().Replace(url, "", 1);
        lock (_gate)
        {
            return _order.Where(entry => Dimensions().Replace(entry.Key, "", 1) == key)
                .Select(entry => entry.Bytes).MaxBy(bytes =>
                {
                    var image = Library.Tags.ImageProbe.TryRead(bytes);
                    return image is null ? 0 : Math.Min(image.Width, image.Height);
                });
        }
    }

    [GeneratedRegex(@"=w\d+-h\d+")]
    private static partial Regex Dimensions();
}
