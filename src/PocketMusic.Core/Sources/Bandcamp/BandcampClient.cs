using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Networking;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Sources.Bandcamp;

/// <summary>
/// Bandcamp search, release and page operations through the app's outbound boundary.
/// </summary>
public sealed class BandcampClient(OutboundHttpClientFactory factory, ExternalServices services, INetworkStatus network,
    TimeProvider clock, ILogger<BandcampClient> logger) : ISearchSource, ICandidateSource, IStyleReleases
{
    internal static readonly AudioFormat Mp3 = new("mp3", 128);
    private const int SearchDetailLimit = 8;
    private const int KnownTrackDetails = 3;
    private static readonly TimeSpan Spacing = TimeSpan.FromMilliseconds(200);
    private readonly object _pacing = new();
    // The least wait, counted on the monotonic clock from the moment it was set: a corrected clock of the phone must not stop the requests.
    private (long Set, TimeSpan Wait) _pause;
    private SourceFailure? _failure;
    private bool _hasOutcome;
    private readonly HttpClient _http = factory.CreateClient();

    internal BandcampClient(HttpMessageHandler transport, OutboundHttpClientFactory factory, ExternalServices services,
        INetworkStatus network, TimeProvider clock, ILogger<BandcampClient> logger) : this(factory, services, network, clock, logger)
    {
        _http.Dispose();
        _http = factory.CreateClient(transport);
    }

    /// <inheritdoc />
    public string Id => SourceIds.Bandcamp;

    /// <inheritdoc />
    public string DisplayName => SourceIds.Bandcamp;

    /// <inheritdoc />
    public OutboundProvider Provider => OutboundProvider.Bandcamp;

    /// <inheritdoc />
    public bool IsEnabled => services.IsEnabled(Provider);

    /// <inheritdoc />
    public bool CanPreview => true;

    /// <summary>
    /// The outcome of the last completed API operation.
    /// </summary>
    public SourceFailure? Failure
    {
        get { lock (_pacing) return _failure; }
    }

    /// <summary>
    /// Whether an API operation has reported a result in this session.
    /// </summary>
    public bool HasOutcome
    {
        get { lock (_pacing) return _hasOutcome; }
    }

    /// <summary>
    /// Raised when the outcome shown in the source settings changes.
    /// </summary>
    public event Action? HealthChanged;

    /// <inheritdoc />
    public async IAsyncEnumerable<RawResult> SearchAsync(string query, OutboundIntent intent, [EnumeratorCancellation] CancellationToken token)
    {
        using var detailDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(3.5), clock);
        using var enrichment = CancellationTokenSource.CreateLinkedTokenSource(token, detailDeadline.Token);
        var items = await SearchResultsAsync(query, intent, token).ConfigureAwait(false);
        var details = new Dictionary<(string Band, string Id, string Type), Task<BandcampRelease?>>();
        // Return artist pages immediately. Start release lookups together so one slow response does not hold up the others.
        foreach (var item in items.Where(i => i.Kind == RawKind.Artist))
            yield return item;

        var releases = items.Where(i => i.Kind != RawKind.Artist).ToList();
        var pending = releases.Take(SearchDetailLimit).Select(EnrichAsync).ToList();
        try
        {
            while (pending.Count > 0)
            {
                var ready = await Task.WhenAny(pending).ConfigureAwait(false);
                pending.Remove(ready);
                yield return await ready.ConfigureAwait(false);
            }
            foreach (var release in releases.Skip(SearchDetailLimit))
            {
                token.ThrowIfCancellationRequested();
                yield return release;
            }
        }
        finally
        {
            await enrichment.CancelAsync().ConfigureAwait(false);
            try { await Task.WhenAll(pending).ConfigureAwait(false); }
            catch (Exception ex) when (ex is SourceSearchException or OperationCanceledException) { }
        }

        async Task<RawResult> EnrichAsync(RawResult item)
        {
            var key = (item.ArtistId!, item.AlbumId ?? item.Id, item.AlbumId is not null || item.Kind == RawKind.Album ? "a" : "t");
            if (!details.TryGetValue(key, out var work))
                details[key] = work = ReleaseAsync(key.Item1, key.Item2, key.Item3, intent, enrichment.Token, reportHealth: false);
            BandcampRelease? release;
            try { release = await work.ConfigureAwait(false); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { return item; }
            catch (SourceSearchException ex) when (ex.Failure != SourceFailure.Disabled) { return item; }
            if (release is null)
                return item;
            if (item.Kind == RawKind.Album)
                return item with { TrackCount = release.Tracks.Count, StreamAvailable = release.Tracks.Any(t => t.Available), Format = Mp3 };

            var track = release.Tracks.FirstOrDefault(t => t.Id == item.Id);
            if (track is null)
                return item;
            return item with
            {
                DurationMs = track.DurationMs, StreamAvailable = track.Available, Format = track.Available ? Mp3 : null,
                ReleaseUrl = release.Url,
            };
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<RawResult>> FindTracksAsync(string query, Func<RawResult, bool> suits, OutboundIntent intent, CancellationToken token)
    {
        // The answer of the search names no duration and no stream: the release is read for the results that may be the recording.
        var found = new List<RawResult>();
        var read = 0;
        foreach (var item in (await SearchResultsAsync(query, intent, token, "t").ConfigureAwait(false)).Where(i => i.Kind == RawKind.Track && suits(i)))
        {
            if (read++ == KnownTrackDetails)
                break;
            var album = item.AlbumId;
            var release = item.ArtistId is null ? null
                : await ReleaseAsync(item.ArtistId, album ?? item.Id, album is null ? "t" : "a", intent, token).ConfigureAwait(false);
            if (release?.Tracks.FirstOrDefault(t => t.Id == item.Id) is { Available: true } track)
                found.Add(item with { DurationMs = track.DurationMs, StreamAvailable = true, Format = Mp3, ReleaseUrl = release.Url });
        }

        return found;
    }

    internal Task<IReadOnlyList<RawResult>> SearchResultsAsync(string query, OutboundIntent intent, CancellationToken token,
        string filter = "") => RequestAsync(BandcampAddresses.Search, intent, BandcampJson.Search, token,
            JsonSerializer.Serialize(new Dictionary<string, object?> { ["search_text"] = query, ["search_filter"] = filter,
                ["full_page"] = true, ["fan_id"] = null }, BandcampPayloadJson.Default.DictionaryStringObject));

    /// <inheritdoc />
    public async Task<IReadOnlyList<RawResult>> FindTracksAsync(string query, OutboundIntent intent, CancellationToken token) =>
        (await SearchResultsAsync(query, intent, token, "t").ConfigureAwait(false)).Where(r => r.Kind == RawKind.Track).ToList();

    /// <inheritdoc />
    public Task<IReadOnlyList<StyleRelease>> NewReleasesAsync(string style, OutboundIntent intent, CancellationToken token)
    {
        // Bandcamp writes its tags with hyphens: «dream pop» is dream-pop.
        var tag = string.Join('-', style.ToLowerInvariant().Split([' ', '/', '-', '_'], StringSplitOptions.RemoveEmptyEntries));
        return tag.Length == 0 ? Task.FromResult<IReadOnlyList<StyleRelease>>([])
            : RequestAsync(BandcampAddresses.Discover, intent, BandcampJson.Discover, token, BandcampJson.DiscoverRequest(tag));
    }

    internal Task<BandcampRelease?> ReleaseAsync(string bandId, string id, string type, OutboundIntent intent, CancellationToken token,
        bool reportHealth = true)
    {
        if (!BandcampAddresses.IsId(bandId) || !BandcampAddresses.IsId(id) || type is not ("a" or "t"))
            return Task.FromResult<BandcampRelease?>(null);
        return RequestAsync<BandcampRelease?>(
            $"{BandcampAddresses.Release}?band_id={bandId}&tralbum_id={id}&tralbum_type={type}", intent, root =>
            {
                if (BandcampJson.NotFound(root))
                    return null;
                var release = BandcampJson.Release(root, bandId);
                if (release.Id != id || release.Type != type)
                    throw new JsonException("Bandcamp returned a different release.");
                return release;
            }, token, reportHealth: reportHealth);
    }

    internal Task<IReadOnlyList<BandcampListing>?> CatalogAsync(string id, OutboundIntent intent, CancellationToken token)
    {
        if (!BandcampAddresses.IsId(id))
            return Task.FromResult<IReadOnlyList<BandcampListing>?>(null);
        return RequestAsync<IReadOnlyList<BandcampListing>?>($"{BandcampAddresses.Band}?band_id={id}", intent,
            root => BandcampJson.NotFound(root) ? null : BandcampJson.Catalog(root, id), token);
    }

    internal async Task<HttpResponseMessage> OpenMediaAsync(string address, long start, long? end, OutboundIntent intent, CancellationToken token,
        Func<HttpResponseMessage, CancellationToken, Task>? consume = null)
    {
        CheckAvailable();
        await intent.WaitForTurnAsync(Provider, token).ConfigureAwait(false);
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        request.Options.Set(OutboundHttpClientFactory.Operation, intent);
        request.Options.Set(OutboundHttpClientFactory.OwnerCancellation, token);
        if (start > 0 || end is not null)
            request.Headers.Range = new RangeHeaderValue(start, end);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        if (consume is not null)
        {
            request.Options.Set(OutboundHttpClientFactory.ReadBody, async (response, ct) =>
            {
                timeout.CancelAfter(Timeout.InfiniteTimeSpan);
                await consume(response, ct).ConfigureAwait(false);
            });
        }
        return await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
    }

    private async Task<T> RequestAsync<T>(string resource, OutboundIntent intent, Func<JsonElement, T> parse, CancellationToken token,
        string? payload = null, bool reportHealth = true)
    {
        CheckAvailable();
        await intent.WaitForTurnAsync(Provider, token).ConfigureAwait(false);
        // Paced work sends one request a look-up; a failure is left for another night.
        var last = intent.IsPaced ? 0 : 2;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4.5), clock);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token, deadline.Token);
        var ct = cancellation.Token;
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                await PaceAsync(ct).ConfigureAwait(false);
                CheckAvailable();
                using var request = new HttpRequestMessage(payload is null ? HttpMethod.Get : HttpMethod.Post, "https://bandcamp.com" + resource);
                if (payload is not null)
                    request.Content = new StringContent(payload, Encoding.UTF8, "application/json");
                request.Options.Set(OutboundHttpClientFactory.Operation, intent);
                request.Options.Set(OutboundHttpClientFactory.OwnerCancellation, intent.OwnerCancellation.CanBeCanceled ? intent.OwnerCancellation : token);
                T? result = default;
                request.Options.Set(OutboundHttpClientFactory.ReadBody, async (response, cancellationToken) =>
                {
                    await using var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                    using var json = await JsonDocument.ParseAsync(body, cancellationToken: cancellationToken).ConfigureAwait(false);
                    result = parse(json.RootElement);
                });

                // Reserve part of the endpoint budget for a fresh attempt if the first request stalls.
                using var firstAttempt = attempt == 0 && last > 0 ? new CancellationTokenSource(TimeSpan.FromSeconds(2), clock) : null;
                using var attemptCancellation = firstAttempt is null ? null : CancellationTokenSource.CreateLinkedTokenSource(ct, firstAttempt.Token);
                try
                {
                    using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, attemptCancellation?.Token ?? ct).ConfigureAwait(false);
                    if (response.IsSuccessStatusCode)
                    {
                        if (reportHealth) SetFailure(null);
                        return result!;
                    }
                    if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone && default(T) is null && payload is null)
                    {
                        if (reportHealth) SetFailure(null);
                        return default!;
                    }
                    if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.UnavailableForLegalReasons)
                        throw new SourceSearchException(SourceFailure.Blocked);
                    if (response.StatusCode == HttpStatusCode.TooManyRequests)
                    {
                        var delay = response.Headers.RetryAfter?.Delta ??
                            response.Headers.RetryAfter?.Date - clock.GetUtcNow() ?? Backoff(attempt);
                        DelayNext(delay);
                        if (attempt < last)
                            continue;
                    }
                    if ((int)response.StatusCode >= 500 && attempt < last)
                    {
                        await Task.Delay(Backoff(attempt), clock, ct).ConfigureAwait(false);
                        continue;
                    }
                    throw new SourceSearchException(SourceFailure.Unreachable);
                }
                catch (OperationCanceledException) when (firstAttempt?.IsCancellationRequested == true && !ct.IsCancellationRequested)
                {
                    logger.LogDebug("The first Bandcamp API attempt timed out. Retrying within the endpoint deadline.");
                }
                catch (Exception ex) when (attempt < last &&
                    (ex is IOException || ex is HttpRequestException { HttpRequestError: not HttpRequestError.SecureConnectionError }))
                {
                    await Task.Delay(Backoff(attempt), clock, ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException ex) when (!token.IsCancellationRequested)
        {
            throw Failed(SourceFailure.Unreachable, ex, reportHealth);
        }
        catch (SourceSearchException ex) when (ex.Failure != SourceFailure.Disabled)
        {
            throw Failed(ex.Failure, ex.InnerException, reportHealth);
        }
        catch (OutboundServiceDisabledException ex)
        {
            throw new SourceSearchException(SourceFailure.Disabled, ex);
        }
        catch (OutboundBlockedException ex)
        {
            throw Failed(SourceFailure.Blocked, ex, reportHealth);
        }
        catch (HttpRequestException ex)
        {
            throw Failed(ex.HttpRequestError == HttpRequestError.SecureConnectionError ? SourceFailure.Blocked : SourceFailure.Unreachable, ex, reportHealth);
        }
        catch (IOException ex)
        {
            throw Failed(SourceFailure.Unreachable, ex, reportHealth);
        }
        catch (JsonException ex)
        {
            throw Failed(SourceFailure.Broken, ex, reportHealth);
        }
    }

    private void CheckAvailable()
    {
        if (!IsEnabled)
            throw new SourceSearchException(SourceFailure.Disabled);
        if (!network.IsConnected)
            throw new SourceSearchException(SourceFailure.Unreachable);
    }

    private SourceSearchException Failed(SourceFailure failure, Exception? inner, bool reportHealth)
    {
        if (reportHealth && (failure != SourceFailure.Unreachable || network.IsConnected))
            SetFailure(failure);
        logger.LogInformation("Bandcamp API operation ended with {Failure} ({Error}).", failure, inner?.GetType().Name);
        return new SourceSearchException(failure, inner);
    }

    private void SetFailure(SourceFailure? failure)
    {
        lock (_pacing)
        {
            if (_hasOutcome && _failure == failure)
                return;
            _hasOutcome = true;
            _failure = failure;
        }
        HealthChanged?.Invoke();
    }

    private void DelayNext(TimeSpan delay)
    {
        lock (_pacing)
        {
            if (delay > PauseLeft())
                _pause = (clock.GetTimestamp(), delay);
        }
    }

    private TimeSpan PauseLeft() => _pause.Wait - clock.GetElapsedTime(_pause.Set);

    private async Task PaceAsync(CancellationToken token)
    {
        while (true)
        {
            TimeSpan wait;
            lock (_pacing)
            {
                wait = PauseLeft();
                if (wait <= TimeSpan.Zero)
                {
                    _pause = (clock.GetTimestamp(), Spacing);
                    return;
                }
            }
            await Task.Delay(wait, clock, token).ConfigureAwait(false);
        }
    }

    private static TimeSpan Backoff(int attempt) => TimeSpan.FromMilliseconds(400 * (attempt + 1));
}

[System.Text.Json.Serialization.JsonSerializable(typeof(Dictionary<string, object?>))]
[System.Text.Json.Serialization.JsonSerializable(typeof(string))]
[System.Text.Json.Serialization.JsonSerializable(typeof(bool))]
internal sealed partial class BandcampPayloadJson : System.Text.Json.Serialization.JsonSerializerContext;
