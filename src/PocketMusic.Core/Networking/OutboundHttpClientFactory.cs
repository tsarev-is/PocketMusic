using System.Net;
using System.Net.Http.Headers;
using PocketMusic.Core.Metadata.Outbound;

namespace PocketMusic.Core.Networking;

/// <summary>
/// Creates HTTP clients that enforce the outbound registry on every request and redirect.
/// </summary>
public sealed class OutboundHttpClientFactory(OutboundBoundary boundary)
{
    /// <summary>
    /// Required request option identifying the action that authorized the request.
    /// </summary>
    public static readonly HttpRequestOptionsKey<OutboundIntent> Operation = new("PocketMusic.OutboundOperation");

    // A streaming consumer can finish reading within the audit so a truncated body records an error.
    internal static readonly HttpRequestOptionsKey<Func<HttpResponseMessage, CancellationToken, Task>> ReadBody = new("PocketMusic.ReadBody");

    /// <summary>
    /// Creates a client that audits requests and validates redirect destinations before dispatch.
    /// </summary>
    public HttpClient CreateClient() => CreateClient(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        ConnectTimeout = TimeSpan.FromSeconds(15),
        UseCookies = false,
    });

    internal HttpClient CreateClient(HttpMessageHandler transport)
    {
        var client = new HttpClient(new AllowedRedirects(boundary, transport)) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("PocketMusic", "1"));
        return client;
    }

    private sealed class AllowedRedirects(OutboundBoundary boundary, HttpMessageHandler transport) : DelegatingHandler(transport)
    {
        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken token) =>
            SendAsync(request, token).GetAwaiter().GetResult();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            request.Options.TryGetValue(Operation, out var intent);
            var uri = request.RequestUri!;
            OutboundProvider? origin = null;
            for (var hop = 0; ; hop++)
            {
                var provider = OutboundRegistry.HttpProvider(intent?.Operation, uri, request.Method, hop != 0);
                if (intent is null || provider is null || request.Headers.Host is not null || request.Method == HttpMethod.Get && request.Content is not null ||
                    origin is not null && origin != provider ||
                    hop > 0 && request.Method != HttpMethod.Get || hop >= 5)
                    throw await boundary.BlockedAsync(intent, origin ?? provider, token).ConfigureAwait(false);

                origin = provider;
                // Only GET follows redirects. Never forward credentials or custom headers to another host.
                using var redirected = hop == 0 ? null : new HttpRequestMessage(HttpMethod.Get, uri);
                if (redirected is not null)
                    redirected.Headers.UserAgent.ParseAdd("PocketMusic/1");
                var response = await boundary.SendAsync(intent, provider.Value,
                    () => SendHopAsync(redirected ?? request, request, token), r => r.IsSuccessStatusCode || IsRedirect(r) ||
                        provider == OutboundProvider.CoverArtArchive && r.StatusCode == HttpStatusCode.NotFound, token)
                    .ConfigureAwait(false);
                if (!IsRedirect(response))
                    return response;

                using (response)
                    uri = new Uri(uri, response.Headers.Location!);
            }
        }

        private async Task<HttpResponseMessage> SendHopAsync(HttpRequestMessage hop, HttpRequestMessage original, CancellationToken token)
        {
            var response = await base.SendAsync(hop, token).ConfigureAwait(false);
            if (response.IsSuccessStatusCode && original.Options.TryGetValue(ReadBody, out var consume))
            {
                try
                {
                    await consume(response, token).ConfigureAwait(false);
                }
                catch
                {
                    response.Dispose();
                    throw;
                }
            }

            return response;
        }

        private static bool IsRedirect(HttpResponseMessage response) => response.Headers.Location is not null &&
            response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther
                or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;
    }
}
