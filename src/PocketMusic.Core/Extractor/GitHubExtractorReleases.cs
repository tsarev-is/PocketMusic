using System.Text.Json;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Networking;

namespace PocketMusic.Core.Extractor;

internal sealed class GitHubExtractorReleases(HttpClient http)
{
    public const string Hashes = "SHA2-256SUMS";
    public const string Signature = "SHA2-256SUMS.sig";

    public async Task<ExtractorRelease> LatestAsync(ExtractorChannel channel, OutboundIntent update, CancellationToken cancellationToken)
    {
        var repository = channel == ExtractorChannel.Nightly ? "yt-dlp/yt-dlp-nightly-builds" : "yt-dlp/yt-dlp";
        using var request = UpdateRequest(new Uri($"https://api.github.com/repos/{repository}/releases/latest"), update);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var metadata = new MemoryStream();
        await FetchIntoAsync(request, metadata, 2 * 1024 * 1024, cancellationToken).ConfigureAwait(false);
        using var document = JsonDocument.Parse(metadata.ToArray());
        var release = document.RootElement;
        if (!release.TryGetProperty("tag_name", out var tagProperty) || tagProperty.GetString() is not { } tag
            || !ExtractorVersionStore.IsTag(tag) || !release.TryGetProperty("assets", out var assets))
        {
            throw new InvalidDataException("The update endpoint returned invalid release metadata.");
        }

        var urls = new Dictionary<string, Uri>(StringComparer.Ordinal);
        foreach (var asset in assets.EnumerateArray())
        {
            if (!asset.TryGetProperty("name", out var nameProperty) ||
                nameProperty.GetString() is not (ExtractorVersionStore.Zipapp or Hashes or Signature) ||
                !asset.TryGetProperty("browser_download_url", out var location))
            {
                continue;
            }

            var name = nameProperty.GetString()!;
            var expected = new Uri($"https://github.com/{repository}/releases/download/{tag}/{name}");
            if (location.GetString() == expected.AbsoluteUri)
                urls.TryAdd(name, expected);
        }

        return new ExtractorRelease(tag, urls);
    }

    public async Task FetchAsync(Uri uri, string target, int limit, OutboundIntent update, CancellationToken cancellationToken)
    {
        using var request = UpdateRequest(uri, update);
        await using var output = File.Create(target);
        await FetchIntoAsync(request, output, limit, cancellationToken).ConfigureAwait(false);
        output.Flush(flushToDisk: true);
    }

    private static HttpRequestMessage UpdateRequest(Uri uri, OutboundIntent update)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Options.Set(OutboundHttpClientFactory.Operation, update);
        return request;
    }

    private async Task FetchIntoAsync(HttpRequestMessage request, Stream output, int limit, CancellationToken cancellationToken)
    {
        request.Options.Set(OutboundHttpClientFactory.ReadBody, (response, token) => CopyLimitedAsync(response, output, limit, token));
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }

    private static async Task CopyLimitedAsync(HttpResponseMessage response, Stream output, int limit, CancellationToken cancellationToken)
    {
        await using var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var buffer = new byte[32 * 1024];
        var bytes = 0;
        int received;
        while ((received = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) != 0)
        {
            bytes += received;
            if (bytes > limit)
                throw new InvalidDataException("An extractor release asset exceeds its maximum size.");

            await output.WriteAsync(buffer.AsMemory(0, received), cancellationToken).ConfigureAwait(false);
        }

        if (response.Content.Headers.ContentLength is { } expected && bytes != expected)
            throw new IOException("An extractor release asset was truncated.");
    }
}

internal sealed record ExtractorRelease(string Tag, IReadOnlyDictionary<string, Uri> Assets);
