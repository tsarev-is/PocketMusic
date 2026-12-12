using System.Text.Json;
using PocketMusic.Core.Extractor;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Networking;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Preview;
using PocketMusic.Core.Search.Online;

namespace PocketMusic.Core.Sources.YouTube;

/// <summary>
/// Resolves the address of the audio stream of a YouTube Music copy with yt-dlp. The full resolution takes seconds, so the interface shows
/// the wait and the music that plays is not interrupted; the stream is not saved as a file.
/// </summary>
/// <param name="runtime">
/// The extractor runtime.
/// </param>
/// <param name="directories">
/// The folders of the app.
/// </param>
/// <param name="http">
/// The outbound clients: the address is checked with a request through the boundary, so the registry decides on every redirect.
/// </param>
/// <param name="decorate">
/// Wraps the transport (a test seam).
/// </param>
public sealed class YouTubeStreamResolver(IExtractorRuntime runtime, IAppDirectories directories, OutboundHttpClientFactory http,
    Func<HttpMessageHandler, HttpMessageHandler>? decorate = null) : IPreviewStreamResolver, NetworkTracks.INetworkStreamSource
{
    /// <summary>
    /// The selector of the format: Opus first, then AAC in M4A; E-AC-3 and other formats that Media3 may not decode are never taken.
    /// </summary>
    public const string FormatSelector = "bestaudio[acodec=opus]/bestaudio[acodec^=mp4a]/bestaudio[ext=m4a]";

    /// <summary>
    /// Builds the arguments of the resolution.
    /// </summary>
    /// <param name="url">
    /// The address of the copy.
    /// </param>
    /// <returns>
    /// The arguments for yt-dlp.
    /// </returns>
    public static IReadOnlyList<string> Arguments(string url) => Arguments(url, FormatSelector);

    private static IReadOnlyList<string> Arguments(string url, string selector) =>
        ["--no-playlist", "--no-warnings", "-f", selector, "--print", "%(.{webpage_url,url,http_headers})j", "--", url];

    /// <summary>
    /// Reads the line that yt-dlp printed.
    /// </summary>
    /// <param name="json">
    /// The JSON with the address and the headers.
    /// </param>
    /// <param name="copy">
    /// The copy.
    /// </param>
    /// <returns>
    /// The stream; <see langword="null"/> when the line has no address.
    /// </returns>
    public static PreviewItem? Parse(string json, NormalizedCopy copy)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("url", out var url) || url.GetString() is not { Length: > 0 } address
            || !PreviewStreamPolicy.IsAllowed(address))
            return null;
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (doc.RootElement.TryGetProperty("http_headers", out var map) && map.ValueKind == JsonValueKind.Object)
        {
            foreach (var header in map.EnumerateObject())
            {
                if (header.Value.GetString() is { } value && !header.Name.Equals("Cookie", StringComparison.OrdinalIgnoreCase))
                    headers[header.Name] = value;
            }
        }

        return new PreviewItem(copy.Ref, address, headers, copy.Title, copy.Artists.Count > 0 ? string.Join(", ", copy.Artists) : null, copy.Raw.DurationMs);
    }

    /// <summary>
    /// Resolves the stream.
    /// </summary>
    public Task<PreviewItem> ResolveAsync(NormalizedCopy copy, CancellationToken token) => ResolveAsync(copy, OutboundIntent.SelectedPreview, FormatSelector, token);

    /// <inheritdoc />
    public async Task<PreviewItem> ResolveAsync(NormalizedCopy copy, OutboundIntent intent, string selector, CancellationToken token)
    {
        var staging = Path.Combine(directories.StagingDirectory, "preview");
        Directory.CreateDirectory(staging);
        var provider = copy.Raw.Source == "YouTube" ? OutboundProvider.YouTube : OutboundProvider.YouTubeMusic;
        await foreach (var line in runtime.RunAsync(intent, provider, Arguments(NetworkDownloads.UrlOf(copy.Raw), selector), staging,
            runtime.ActiveVersion.Id, token).ConfigureAwait(false))
        {
            if (line.Stream == ExtractorStream.Stdout && line.Text.StartsWith('{') && Parse(line.Text, copy) is { } item)
                return await VerifyAsync(item, intent, token).ConfigureAwait(false);
        }

        throw new InvalidOperationException("yt-dlp printed no stream address.");
    }

    // The player opens the address itself, so the address is first fetched (one byte) through the outbound boundary: the registry
    // allows the media servers only, follows a redirect only inside them, and the player then gets the address that answered.
    private async Task<PreviewItem> VerifyAsync(PreviewItem item, OutboundIntent intent, CancellationToken token)
    {
        using var client = decorate is null ? http.CreateClient() : http.CreateClient(decorate);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var request = new HttpRequestMessage(HttpMethod.Get, item.StreamUrl);
        request.Options.Set(OutboundHttpClientFactory.Operation, intent);
        foreach (var header in item.Headers)
        {
            if (header.Key is not ("Host" or "Range" or "Cookie" or "Authorization"))
                request.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 0);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var final = response.RequestMessage?.RequestUri?.AbsoluteUri ?? item.StreamUrl;
        if (!PreviewStreamPolicy.IsAllowed(final))
            throw new InvalidOperationException("The stream moved outside the media servers.");
        return item with { StreamUrl = final };
    }
}
