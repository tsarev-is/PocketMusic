using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Networking;

namespace PocketMusic.Core.Podcasts;

internal static class PodcastHttp
{
    internal static bool Valid(Uri uri) => uri.IsAbsoluteUri && uri.Scheme is "http" or "https" &&
        uri.Host.Length != 0 && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0 &&
        !uri.IdnHost.TrimEnd('.').Equals("itunes.apple.com", StringComparison.OrdinalIgnoreCase);

    internal static Uri? Address(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && Valid(uri) ? uri : null;

    internal static HttpRequestMessage Request(OutboundIntent intent)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, intent.PodcastAddress);
        request.Options.Set(OutboundHttpClientFactory.Operation, intent);
        return request;
    }

    internal static async Task<byte[]> BytesAsync(HttpContent content, int maximum, CancellationToken token)
    {
        if (content.Headers.ContentLength > maximum)
            throw new InvalidDataException();
        using var stream = await content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var result = new MemoryStream();
        var buffer = new byte[32768];
        int length;
        while ((length = await stream.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
        {
            if (result.Length + length > maximum)
                throw new InvalidDataException();
            result.Write(buffer, 0, length);
        }
        return result.ToArray();
    }
}
