using System.Net;
using System.Net.Http.Headers;
using PocketMusic.Core.Metadata.Outbound;

namespace PocketMusic.Core.Networking;

/// <summary>
/// Creates HTTP clients that enforce the outbound registry on every request and redirect.
/// </summary>
/// <param name="boundary">
/// The audit and the permissions.
/// </param>
/// <param name="soundModel">
/// The sound models this app pins: the addresses «Скачать модель» may ask. Without it no model can be downloaded.
/// </param>
public sealed partial class OutboundHttpClientFactory(OutboundBoundary boundary, Analysis.Sound.IEmbeddingModel? soundModel = null)
{
    /// <summary>
    /// The queue of the sources, for work the owner waits for that makes more than one request.
    /// </summary>
    internal Metadata.Outbound.OutboundTurns Turns => boundary.Turns;

    /// <summary>
    /// Makes the line of a run a success after its tentative requests brought a result that proved usable.
    /// </summary>
    /// <param name="intent">
    /// The operation of the run.
    /// </param>
    /// <param name="provider">
    /// The provider of the line.
    /// </param>
    /// <returns>
    /// The update of the journal.
    /// </returns>
    internal Task ConfirmAsync(OutboundIntent intent, OutboundProvider provider) => boundary.ConfirmAsync(intent, provider);

    /// <summary>
    /// Makes the line of a run a failure after its tentative requests brought nothing usable and no other way is left.
    /// </summary>
    /// <param name="intent">
    /// The operation of the run.
    /// </param>
    /// <param name="provider">
    /// The provider of the line.
    /// </param>
    /// <returns>
    /// The update of the journal.
    /// </returns>
    internal Task FailAsync(OutboundIntent intent, OutboundProvider provider) => boundary.FailAsync(intent, provider);

    /// <summary>
    /// Required request option identifying the action that authorized the request.
    /// </summary>
    public static readonly HttpRequestOptionsKey<OutboundIntent> Operation = new("PocketMusic.OutboundOperation");

    /// <summary>
    /// The guard of an automatic request: asked again right before the request leaves, after any wait for its turn. A request
    /// without it is one the owner asked for.
    /// </summary>
    public static readonly HttpRequestOptionsKey<Func<bool>> MayAsk = new("PocketMusic.MayAsk");

    /// <summary>
    /// Throws when the request carries a guard that says no automatic request may go out now (music plays).
    /// </summary>
    /// <param name="request">
    /// The request about to leave.
    /// </param>
    internal static void ThrowIfHeld(HttpRequestMessage request)
    {
        if (request.Options.TryGetValue(MayAsk, out var mayAsk))
        {
            Metadata.PlaybackDeferredException.ThrowIfHeld(mayAsk);
        }
    }

    // The service the audit recognized, for the check of the permission right before the request leaves.
    private static readonly HttpRequestOptionsKey<OutboundProvider> Provider = new("PocketMusic.Provider");

    internal static readonly HttpRequestOptionsKey<CancellationToken> OwnerCancellation = new("PocketMusic.OwnerCancellation");

    // A streaming consumer can finish reading within the audit so a truncated body records an error.
    internal static readonly HttpRequestOptionsKey<Func<HttpResponseMessage, CancellationToken, Task>> ReadBody = new("PocketMusic.ReadBody");

    // A tentative attempt of the line of its operation: another way answers when it fails, so its failure does not fail the line.
    internal static readonly HttpRequestOptionsKey<bool> Tentative = new("PocketMusic.Tentative");

    /// <summary>
    /// Creates a client that audits requests and validates redirect destinations before dispatch.
    /// </summary>
    public HttpClient CreateClient() => CreateClient(new RoutedTransport(Transport(), RouteCounters.Http, RouteMemory.Http));

    /// <summary>
    /// Creates a client whose transport is wrapped by a handler of the caller (a pacing handler, for example). The handler sits below
    /// the audit and the redirect check, so it sees every request that reaches the network, a redirect hop included.
    /// </summary>
    /// <param name="decorate">
    /// Wraps the transport.
    /// </param>
    /// <returns>
    /// The client.
    /// </returns>
    public HttpClient CreateClient(Func<HttpMessageHandler, HttpMessageHandler> decorate) =>
        CreateClient(new RoutedTransport(Transport(), RouteCounters.Http, RouteMemory.Http), decorate);

    internal static readonly HttpRequestOptionsKey<Uri> PermanentFeed = new("PocketMusic.PermanentFeed");

    private static SocketsHttpHandler Transport() => new()
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
        ConnectTimeout = TimeSpan.FromSeconds(15),
        UseCookies = false,
    };

    internal HttpClient CreateClient(HttpMessageHandler transport, Func<HttpMessageHandler, HttpMessageHandler>? decorate = null)
    {
        var dispatch = new GrantDispatch(boundary, transport);
        var client = new HttpClient(new AllowedRedirects(boundary, soundModel?.Spec.Files, decorate?.Invoke(dispatch) ?? dispatch)) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("PocketMusic", "1"));
        return client;
    }

    private sealed class GrantDispatch(OutboundBoundary boundary, HttpMessageHandler transport) : DelegatingHandler(transport)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Options.TryGetValue(Operation, out var intent) && intent.GrantEpoch is not null)
                boundary.CheckPreferences(intent, request.Options.TryGetValue(Provider, out var provider) ? provider : OutboundProvider.YouTubeMusic);

            token.ThrowIfCancellationRequested();
            return await base.SendAsync(request, token).ConfigureAwait(false);
        }
    }

    private sealed class AllowedRedirects(OutboundBoundary boundary, IReadOnlyList<Analysis.Sound.SoundModelFile>? models, HttpMessageHandler transport) : DelegatingHandler(transport)
    {
        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken token) =>
            SendAsync(request, token).GetAwaiter().GetResult();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            request.Options.TryGetValue(Operation, out var intent);
            request.Options.TryGetValue(OwnerCancellation, out var ownerCancellation);
            using var grantCancellation = intent is { GrantEpoch: not null, OwnerCancellation.CanBeCanceled: true }
                ? CancellationTokenSource.CreateLinkedTokenSource(token, intent.OwnerCancellation, intent.AdditionalGrant?.OwnerCancellation ?? default) : null;
            if (grantCancellation is not null)
            {
                token = grantCancellation.Token;
                ownerCancellation = intent!.OwnerCancellation;
            }

            var uri = request.RequestUri!;
            OutboundProvider? origin = null;
            // The turn of an interactive request is held until its answer: the background requests of the source wait so long.
            IDisposable? turn = null;
            try
            {
                for (var hop = 0; ; hop++)
                {
                    var provider = OutboundRegistry.HttpProvider(intent?.Operation, uri, request.Method, hop != 0, models, boundary.Radio,
                        intent?.PodcastAddress, intent?.Videos == true);
                    if (intent is null || provider is null || request.Headers.Host is not null || request.Method == HttpMethod.Get && request.Content is not null ||
                        intent.Operation is OutboundOperation.MusicLinkResolve or OutboundOperation.PodcastSearch && request.Headers.Any(h => h.Key != "User-Agent") ||
                        origin is not null && origin != provider ||
                        hop > 0 && request.Method != HttpMethod.Get || hop >= 5)
                        throw await boundary.BlockedAsync(intent, origin ?? provider, token).ConfigureAwait(false);

                    origin = provider;
                    // Only GET follows redirects. Never forward credentials or custom headers to another host.
                    using var redirected = hop == 0 ? null : new HttpRequestMessage(HttpMethod.Get, uri);
                    if (redirected is not null)
                    {
                        redirected.Options.Set(Operation, intent);
                        // The agent the caller declared (the open databases ask for contact details) follows the redirect; no other header does.
                        if (request.Headers.UserAgent.Count > 0)
                            redirected.Headers.UserAgent.ParseAdd(request.Headers.UserAgent.ToString());
                        else
                            redirected.Headers.UserAgent.ParseAdd("PocketMusic/1");
                        if (provider == OutboundProvider.Bandcamp && intent.Operation is OutboundOperation.Download or OutboundOperation.Preview
                            or OutboundOperation.WishlistRecheck or OutboundOperation.DiscoveryCandidates or OutboundOperation.QualityReplacement ||
                            intent.Operation is OutboundOperation.SoundModelDownload or OutboundOperation.PodcastEpisode)
                        {
                            redirected.Headers.Range = request.Headers.Range;
                            if (intent.Operation == OutboundOperation.PodcastEpisode)
                                redirected.Headers.IfRange = request.Headers.IfRange;
                        }
                    }
                    // Every request of paced work waits for its source here, whoever sends it; a redirect is the answer to the same request.
                    if (hop == 0)
                        turn = await intent.TakeTurnAsync(boundary.Turns, provider.Value, token).ConfigureAwait(false);
                    var dispatch = redirected ?? request;
                    dispatch.Options.Set(Provider, provider.Value);
                    if (intent.MayDispatch is { } mayDispatch && !dispatch.Options.TryGetValue(MayAsk, out _))
                        dispatch.Options.Set(MayAsk, mayDispatch);

                    // The Bandcamp search POST determines the search outcome. Enrichment and image GETs
                    // still count as outbound attempts, and denied requests still mark the run as blocked.
                    var bandcampSearch = provider == OutboundProvider.Bandcamp && intent.Operation == OutboundOperation.SourceSearch;
                    var primarySearch = bandcampSearch && request.Method == HttpMethod.Post;
                    var response = await boundary.SendAsync(intent, provider.Value,
                        () => SendHopAsync(dispatch, request, intent, token), r => r.IsSuccessStatusCode || IsRedirect(r) ||
                            intent.Operation == OutboundOperation.PodcastFeed && r.StatusCode == HttpStatusCode.NotModified ||
                            provider is OutboundProvider.CoverArtArchive or OutboundProvider.Lrclib && r.StatusCode == HttpStatusCode.NotFound, token, ownerCancellation,
                        optional: intent.Cover || bandcampSearch && !primarySearch || RadioLogo(intent, uri),
                        completesRun: primarySearch || RadioAnswer(intent, uri), tentative: request.Options.TryGetValue(Tentative, out var tentative) && tentative)
                        .ConfigureAwait(false);
                    if (response.StatusCode == HttpStatusCode.TooManyRequests)
                        intent.Limited?.Invoke(provider.Value,
                            response.Headers.RetryAfter is { } wait ? wait.Delta ?? wait.Date - DateTimeOffset.UtcNow : null);
                    if (intent.Operation == OutboundOperation.MusicLinkResolve && IsRedirect(response))
                    {
                        if (Uri.TryCreate(uri, response.Headers.Location, out var destination) && OutboundRegistry.MusicDestination(uri, destination))
                            return response;

                        response.Dispose();
                        throw await boundary.BlockedAsync(intent, origin, token).ConfigureAwait(false);
                    }
                    if (!IsRedirect(response))
                    {
                        // As the handler that follows redirects itself does: the response tells the address that answered.
                        if (hop > 0)
                            response.RequestMessage = new HttpRequestMessage(HttpMethod.Get, uri);
                        return response;
                    }

                    using (response)
                    {
                        uri = new Uri(uri, response.Headers.Location!);
                        if (hop == 0 && response.StatusCode == HttpStatusCode.MovedPermanently && intent.Operation == OutboundOperation.PodcastFeed)
                            request.Options.Set(PermanentFeed, uri);
                    }
                }
            }
            finally
            {
                turn?.Dispose();
            }
        }

        private async Task<HttpResponseMessage> SendHopAsync(HttpRequestMessage hop, HttpRequestMessage original, OutboundIntent intent, CancellationToken token)
        {
            ThrowIfHeld(hop);
            if (intent.BeforeRequest is { } before)
                await before(hop.RequestUri!, token).ConfigureAwait(false);
            // The turn is decided again as the request leaves: the owner may have pressed a track while background work waited for its
            // journal or its budget.
            if (intent.IsBackground && hop.Options.TryGetValue(Provider, out var source))
            {
                await boundary.Turns.WaitForInteractiveAsync(source, token).ConfigureAwait(false);
                ThrowIfHeld(hop);
            }

            intent.Timeline?.Invoke(NetworkTracks.NetworkStartStage.Extract);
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

        // The logos of the stations a search showed are attempts of that search's row; one that fails does not make the search fail.
        private bool RadioLogo(OutboundIntent intent, Uri uri) => intent.Operation == OutboundOperation.RadioCatalog && !boundary.Radio.IsServer(uri);

        // The answer of one server of the catalog completes the search, even after another server failed.
        private bool RadioAnswer(OutboundIntent intent, Uri uri) => intent.Operation == OutboundOperation.RadioCatalog && boundary.Radio.IsServer(uri);

        private static bool IsRedirect(HttpResponseMessage response) => response.Headers.Location is not null &&
            response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther
                or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;
    }
}
