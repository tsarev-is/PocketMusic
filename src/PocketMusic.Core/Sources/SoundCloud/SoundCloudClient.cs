using System.Net;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Metadata;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Networking;

namespace PocketMusic.Core.Sources.SoundCloud;

/// <summary>
/// The constants of the SoundCloud adapter: they tune the adapter, they are not behaviour.
/// </summary>
/// <param name="MinInterval">
/// The least time between two requests to one host: 0.5 s, not more than 2 requests per second.
/// </param>
/// <param name="Backoff">
/// The waits after a 429 or a 5xx: 1 s, 2 s, 4 s, then doubling.
/// </param>
/// <param name="SearchTime">
/// The time of the source in the shared search: the retries end inside it.
/// </param>
/// <param name="LongTime">
/// The time of a catalog, a preview or a download operation: the retries end inside it.
/// </param>
/// <param name="RequestTimeout">
/// The longest wait for one answer.
/// </param>
/// <param name="SearchLimit">
/// Results per kind and request.
/// </param>
/// <param name="PageSize">
/// Items per page of an account catalog.
/// </param>
public sealed record SoundCloudTuning(TimeSpan MinInterval, IReadOnlyList<TimeSpan> Backoff, TimeSpan SearchTime, TimeSpan LongTime,
    TimeSpan RequestTimeout, int SearchLimit = 20, int PageSize = 50)
{
    /// <summary>
    /// The values of the app.
    /// </summary>
    public static SoundCloudTuning Default { get; } = new(TimeSpan.FromMilliseconds(500),
        [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(16), TimeSpan.FromSeconds(29)],
        TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(15));
}

/// <summary>
/// Keeps the requests to each SoundCloud host apart by the least interval; shared by every client of the adapter.
/// </summary>
/// <param name="clock">
/// The clock of the waits.
/// </param>
/// <param name="interval">
/// The least time between two requests to one host.
/// </param>
public sealed class SoundCloudPacer(TimeProvider clock, TimeSpan interval)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Line> _lines = new(StringComparer.Ordinal);

    // The requests that wait for one host, first come, first served. The time of the last slot is monotonic: a corrected clock of the phone
    // must not stop the requests.
    private sealed class Line
    {
        public long? Last { get; set; }

        public ITimer? Timer { get; set; }

        public LinkedList<Place> Waiting { get; } = new();
    }

    private sealed class Place
    {
        public TaskCompletionSource Slot { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public CancellationTokenRegistration Cancellation { get; set; }
    }

    /// <summary>
    /// Waits for the slot of the next request to a host.
    /// </summary>
    /// <param name="host">
    /// The host.
    /// </param>
    /// <param name="token">
    /// Cancels the wait.
    /// </param>
    /// <returns>
    /// A task that completes when the request may go.
    /// </returns>
    public Task WaitAsync(string host, CancellationToken token)
    {
        if (interval <= TimeSpan.Zero)
            return Task.CompletedTask;
        if (token.IsCancellationRequested)
            return Task.FromCanceled(token);
        Line? line;
        var place = new Place();
        lock (_gate)
        {
            if (!_lines.TryGetValue(host, out line))
                _lines[host] = line = new Line();
            var left = Left(line);
            if (line.Waiting.Count == 0 && left <= TimeSpan.Zero)
            {
                line.Last = clock.GetTimestamp();
                return Task.CompletedTask;
            }

            line.Waiting.AddLast(place);
            if (line.Waiting.Count == 1)
                Arm(line, left);
        }

        // A cancelled request leaves the line, so the next ones do not wait for its slot.
        var cancellation = token.Register(() =>
        {
            lock (_gate)
                line.Waiting.Remove(place);
            place.Slot.TrySetCanceled(token);
        });
        lock (_gate)
            place.Cancellation = cancellation;
        if (place.Slot.Task.IsCompleted)
            cancellation.Unregister();
        return place.Slot.Task;
    }

    private TimeSpan Left(Line line) => line.Last is { } last ? interval - clock.GetElapsedTime(last) : TimeSpan.Zero;

    // Under the lock.
    private void Arm(Line line, TimeSpan left)
    {
        var due = left > TimeSpan.Zero ? left : TimeSpan.Zero;
        if (line.Timer is null)
            line.Timer = clock.CreateTimer(_ => Give(line), null, due, Timeout.InfiniteTimeSpan);
        else
            line.Timer.Change(due, Timeout.InfiniteTimeSpan);
    }

    private void Give(Line line)
    {
        lock (_gate)
        {
            if (line.Waiting.First is not { } first)
                return;
            // A new request may have taken a slot after everybody before it had left the line.
            if (Left(line) is var left && left > TimeSpan.Zero)
            {
                Arm(line, left);
                return;
            }

            line.Waiting.RemoveFirst();
            line.Last = clock.GetTimestamp();
            if (line.Waiting.Count > 0)
                Arm(line, interval);
            first.Value.Cancellation.Unregister();
            first.Value.Slot.TrySetResult();
        }
    }

    /// <summary>
    /// Wraps a transport so that every request, a redirect hop included, waits for its slot.
    /// </summary>
    /// <param name="inner">
    /// The transport.
    /// </param>
    /// <returns>
    /// The handler.
    /// </returns>
    public HttpMessageHandler Wrap(HttpMessageHandler inner) => new Pacing(this, inner);

    private sealed class Pacing(SoundCloudPacer pacer, HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            await pacer.WaitAsync(request.RequestUri!.IdnHost, token).ConfigureAwait(false);
            return await base.SendAsync(request, token).ConfigureAwait(false);
        }
    }
}

/// <summary>
/// The anonymous client of the web API of SoundCloud (api-v2) through the outbound boundary: the public key of the site, the pacing of
/// each host, the retries after 429 within the time of the operation, and the classes of errors.
/// </summary>
public sealed partial class SoundCloudClient
{
    /// <summary>
    /// The host of the web API.
    /// </summary>
    public const string ApiHost = "api-v2.soundcloud.com";

    // The site gives the page with the scripts of the web app only to a desktop browser (a mobile one is sent to m.soundcloud.com).
    // The agent says nothing about the owner.
    internal const string BrowserAgent = "Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Safari/537.36";
    private const string KeyProvider = "soundcloud-key";
    private const string KeyName = "client_id";

    private readonly OutboundHttpClientFactory _clients;
    private readonly MetadataCache _cache;
    private readonly SoundCloudHealth _health;
    private readonly TimeProvider _clock;
    private readonly ILogger<SoundCloudClient> _logger;
    private readonly Func<HttpMessageHandler, HttpMessageHandler>? _decorate;
    private readonly SoundCloudPacer _pacer;
    private readonly Lazy<HttpClient> _http;
    private readonly Lock _keyLock = new();
    private KeyState? _keyState;

    /// <summary>
    /// Creates the client.
    /// </summary>
    /// <param name="clients">
    /// The factory of audited clients.
    /// </param>
    /// <param name="cache">
    /// Keeps the key between runs.
    /// </param>
    /// <param name="health">
    /// Records the outcomes.
    /// </param>
    /// <param name="clock">
    /// The clock of the waits and the times of the operations.
    /// </param>
    /// <param name="logger">
    /// The log.
    /// </param>
    /// <param name="tuning">
    /// The constants, or those of the app.
    /// </param>
    /// <param name="decorate">
    /// Replaces the transport in tests.
    /// </param>
    public SoundCloudClient(OutboundHttpClientFactory clients, MetadataCache cache, SoundCloudHealth health, TimeProvider clock,
        ILogger<SoundCloudClient> logger, SoundCloudTuning? tuning = null, Func<HttpMessageHandler, HttpMessageHandler>? decorate = null)
    {
        _clients = clients;
        _cache = cache;
        _health = health;
        _clock = clock;
        _logger = logger;
        _decorate = decorate;
        Tuning = tuning ?? SoundCloudTuning.Default;
        _pacer = new SoundCloudPacer(clock, Tuning.MinInterval);
        // One client for the life of the app: its connections are kept and reused, so a search does not open a new TLS connection per
        // request (each handshake runs the certificate check of the platform, which fails natively when many run at once).
        _http = new Lazy<HttpClient>(() => _clients.CreateClient(inner => _pacer.Wrap(_decorate is null ? inner : _decorate(inner))));
    }

    /// <summary>
    /// The constants of the adapter.
    /// </summary>
    public SoundCloudTuning Tuning { get; }

    /// <summary>
    /// Finds the scripts of the web app on the page of the site, the last first (the key is in one of the last).
    /// </summary>
    /// <param name="html">
    /// The page.
    /// </param>
    /// <returns>
    /// The addresses of the scripts.
    /// </returns>
    public static IReadOnlyList<string> Scripts(string html) =>
        ScriptTags().Matches(html).Select(m => m.Groups["src"].Value).Distinct().Reverse().ToList();

    /// <summary>
    /// Finds the key of the web API in a script.
    /// </summary>
    /// <param name="script">
    /// The script.
    /// </param>
    /// <returns>
    /// The key, or <see langword="null"/>.
    /// </returns>
    public static string? FindKey(string script) => KeyPattern().Match(script) is { Success: true } m ? m.Groups["key"].Value : null;

    /// <summary>
    /// Sends a GET to api-v2 and reads the answer; a 401 gets one new key and one more attempt, a 429 or a 5xx waits and tries again
    /// while the time of the operation allows.
    /// </summary>
    /// <param name="pathAndQuery">
    /// The path and the query without the key (<c>search/tracks?q=...</c>), or the absolute <c>next_href</c> of a page.
    /// </param>
    /// <param name="intent">
    /// The label of the owner's action.
    /// </param>
    /// <param name="deadline">
    /// When the operation must have ended, retries included.
    /// </param>
    /// <param name="token">
    /// Cancels the request.
    /// </param>
    /// <returns>
    /// The body of the answer.
    /// </returns>
    /// <exception cref="SoundCloudException">
    /// The request failed; the class tells why.
    /// </exception>
    public async Task<string> GetAsync(string pathAndQuery, OutboundIntent intent, DateTimeOffset deadline, CancellationToken token)
    {
        try
        {
            return await GetCoreAsync(pathAndQuery, intent, deadline, token).ConfigureAwait(false);
        }
        catch (SoundCloudException ex)
        {
            _logger.LogInformation("SRC-SC SoundCloud request failed: {Error} ({Code}).", ex.Error, ex.Code);
            throw;
        }
    }

    /// <summary>
    /// Makes sure the key of the web API is there: the stored one, or one read from the site now.
    /// </summary>
    /// <param name="intent">
    /// The label of the owner's action.
    /// </param>
    /// <param name="deadline">
    /// When the reading must have ended.
    /// </param>
    /// <param name="token">
    /// Cancels the waiting.
    /// </param>
    /// <returns>
    /// A task that completes when the key is there.
    /// </returns>
    /// <exception cref="SoundCloudException">
    /// The key could not be read.
    /// </exception>
    public async Task EnsureKeyAsync(OutboundIntent intent, DateTimeOffset deadline, CancellationToken token) =>
        _ = await KeyAsync(intent, deadline, token).ConfigureAwait(false);

    /// <summary>
    /// Records the outcome of one operation of the owner (a search, a page of a catalog, a preview, a download) for the row of the
    /// settings: once, after its answers were read.
    /// </summary>
    /// <param name="error">
    /// The class of the error, or <see langword="null"/> for a success.
    /// </param>
    /// <returns>
    /// A task that completes when the outcome is written.
    /// </returns>
    public Task RecordAsync(SoundCloudError? error) => _health.RecordAsync(error);

    /// <summary>
    /// Opens the address of a stream through the outbound boundary before the player gets it: the registry allows only the media servers
    /// of SoundCloud, a redirect is followed only inside them, and the address that answered is given back.
    /// </summary>
    /// <param name="stream">
    /// The address of the stream (an HLS playlist or a progressive file).
    /// </param>
    /// <param name="intent">
    /// The label of the preview.
    /// </param>
    /// <param name="deadline">
    /// When the operation must have ended.
    /// </param>
    /// <param name="token">
    /// Cancels the request.
    /// </param>
    /// <returns>
    /// The address that answered.
    /// </returns>
    /// <exception cref="SoundCloudException">
    /// The stream did not answer.
    /// </exception>
    public async Task<string> ProbeAsync(Uri stream, OutboundIntent intent, DateTimeOffset deadline, CancellationToken token)
    {
        var (status, _, final) = await SendCoreAsync(stream, intent, deadline, browser: true, token, range: true).ConfigureAwait(false);
        if ((int)status is >= 200 and < 300)
            return final;
        throw status == HttpStatusCode.Forbidden
            ? new SoundCloudException(SoundCloudError.Blocked, "stream_403")
            : new SoundCloudException(SoundCloudError.NoAnswer, "stream_" + (int)status);
    }

    /// <summary>
    /// Resolves a stream of a track to the address of its media: the stream with the authorization of the track, under the label of the
    /// owner's action.
    /// </summary>
    /// <param name="track">
    /// The track, read just now.
    /// </param>
    /// <param name="stream">
    /// One of its free streams.
    /// </param>
    /// <param name="intent">
    /// The label of the owner's action.
    /// </param>
    /// <param name="deadline">
    /// When the operation must have ended.
    /// </param>
    /// <param name="token">
    /// Cancels the request.
    /// </param>
    /// <returns>
    /// The address of the media (an HLS playlist or a progressive file).
    /// </returns>
    public async Task<string> StreamAsync(SoundCloudTrack track, SoundCloudTranscoding stream, OutboundIntent intent, DateTimeOffset deadline,
        CancellationToken token)
    {
        var resolve = stream.Url + (track.TrackAuthorization is { Length: > 0 } authorization
            ? (stream.Url.Contains('?', StringComparison.Ordinal) ? "&" : "?") + "track_authorization=" + Uri.EscapeDataString(authorization)
            : "");
        return SoundCloudParser.StreamUrl(await GetAsync(resolve, intent, deadline, token).ConfigureAwait(false));
    }

    /// <summary>
    /// The deadline of an operation that starts now.
    /// </summary>
    /// <param name="time">
    /// The time of the operation.
    /// </param>
    /// <returns>
    /// The deadline.
    /// </returns>
    public DateTimeOffset Deadline(TimeSpan time) => _clock.GetUtcNow() + time;

    private async Task<string> GetCoreAsync(string pathAndQuery, OutboundIntent intent, DateTimeOffset deadline, CancellationToken token)
    {
        var key = await KeyAsync(intent, deadline, token).ConfigureAwait(false);
        var renewed = false;
        var attempt = 0;
        while (true)
        {
            HttpStatusCode status;
            string? body;
            (status, body) = await SendAsync(ApiUri(pathAndQuery, key.Value), intent, deadline, browser: false, token).ConfigureAwait(false);

            switch (status)
            {
                case HttpStatusCode.OK:
                    return body!;
                case HttpStatusCode.Unauthorized when !renewed:
                    // The key was turned: one new key for this operation, then one more attempt.
                    renewed = true;
                    key = await RenewAsync(key, intent, deadline, token).ConfigureAwait(false);
                    continue;
                case HttpStatusCode.Unauthorized:
                    throw new SoundCloudException(SoundCloudError.NoAnswer, "unauthorized");
                case HttpStatusCode.NotFound or HttpStatusCode.Gone:
                    throw new SoundCloudException(SoundCloudError.NotFound, "not_found");
                case HttpStatusCode.Forbidden or HttpStatusCode.UnavailableForLegalReasons:
                    // A protection of the site (DataDome, a check of the TLS print) or a block of the region answers 403.
                    throw new SoundCloudException(SoundCloudError.Blocked, "http_" + (int)status);
                case HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError:
                    if (intent.IsPaced || Pause(ref attempt, deadline) is not { } wait)
                        throw new SoundCloudException(SoundCloudError.NoAnswer, status == HttpStatusCode.TooManyRequests ? "rate_limited" : "http_" + (int)status);
                    await Task.Delay(wait, _clock, token).ConfigureAwait(false);
                    continue;
                default:
                    throw new SoundCloudException(SoundCloudError.Broken, "http_" + (int)status);
            }
        }
    }

    // The next wait of the backoff, or null when it would end after the time of the operation.
    private TimeSpan? Pause(ref int tried, DateTimeOffset deadline)
    {
        var pause = Tuning.Backoff[Math.Min(tried, Tuning.Backoff.Count - 1)];
        tried++;
        return _clock.GetUtcNow() + pause >= deadline ? null : pause;
    }

    // One key at a time, with its generation. The requests that were refused with one generation share the one refresh that replaces
    // it, also when the site still gives the same key or the refresh fails: the page is loaded once for them.
    private sealed record KeyState(Task<string> Task, int Generation, OutboundIntent Owner);

    private readonly record struct Key(string Value, int Generation);

    private async Task<Key> KeyAsync(OutboundIntent intent, DateTimeOffset deadline, CancellationToken token)
    {
        KeyState state;
        lock (_keyLock)
        {
            // A failed load is shared by the requests of the action that started it; the next action of the owner tries again.
            if (_keyState is null || _keyState.Task.IsFaulted && _keyState.Owner != intent || _keyState.Task.IsCanceled)
                _keyState = new KeyState(LoadKeyAsync(intent, deadline, Lifetime(intent, token)), (_keyState?.Generation ?? 0) + 1, intent);
            state = _keyState;
        }

        try
        {
            return new Key(await state.Task.WaitAsync(token).ConfigureAwait(false), state.Generation);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && state.Task.IsCanceled && state.Owner != intent)
        {
            // Work without a press began the reading and was stopped: this action reads the key itself.
            return await KeyAsync(intent, deadline, token).ConfigureAwait(false);
        }
    }

    private async Task<Key> RenewAsync(Key rejected, OutboundIntent intent, DateTimeOffset deadline, CancellationToken token)
    {
        KeyState state;
        lock (_keyLock)
        {
            if (_keyState is null || _keyState.Generation == rejected.Generation || _keyState.Task.IsFaulted && _keyState.Owner != intent
                || _keyState.Task.IsCanceled)
                _keyState = new KeyState(RefreshKeyAsync(intent, deadline, Lifetime(intent, token)), (_keyState?.Generation ?? 0) + 1, intent);
            state = _keyState;
        }

        try
        {
            return new Key(await state.Task.WaitAsync(token).ConfigureAwait(false), state.Generation);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && state.Task.IsCanceled && state.Owner != intent)
        {
            return await RenewAsync(new Key(rejected.Value, state.Generation), intent, deadline, token).ConfigureAwait(false);
        }
    }

    // The key is shared by several requests, so no single action of the owner cancels its reading; the time of the operation bounds it.
    // Work under a consent has no such time: its reading ends with it.
    private static CancellationToken Lifetime(OutboundIntent intent, CancellationToken token) => intent.GrantEpoch is null ? CancellationToken.None : token;

    private async Task<string> LoadKeyAsync(OutboundIntent intent, DateTimeOffset deadline, CancellationToken token)
    {
        if (await _cache.TryGetAsync(KeyProvider, KeyName).ConfigureAwait(false) is { } stored)
            return stored.Payload;
        return await RefreshKeyAsync(intent, deadline, token).ConfigureAwait(false);
    }

    private async Task<string> RefreshKeyAsync(OutboundIntent intent, DateTimeOffset deadline, CancellationToken token)
    {
        var fresh = await ExtractKeyAsync(intent, deadline, token).ConfigureAwait(false);
        await _cache.PutAsync(KeyProvider, KeyName, fresh, null).ConfigureAwait(false);
        _logger.LogInformation("SRC-SC-KEY The key of the SoundCloud web API was read from the site.");
        return fresh;
    }

    private async Task<string> ExtractKeyAsync(OutboundIntent intent, DateTimeOffset deadline, CancellationToken token)
    {
        var (status, page) = await SendAsync(new Uri("https://soundcloud.com/"), intent, deadline, browser: true, token).ConfigureAwait(false);
        if (status != HttpStatusCode.OK)
            throw status is HttpStatusCode.Forbidden or HttpStatusCode.UnavailableForLegalReasons
                ? new SoundCloudException(SoundCloudError.Blocked, "key_page_" + (int)status)
                : new SoundCloudException(SoundCloudError.NoAnswer, "key_page_" + (int)status);
        foreach (var script in Scripts(page!))
        {
            var (code, text) = await SendAsync(new Uri(script), intent, deadline, browser: true, token).ConfigureAwait(false);
            if (code == HttpStatusCode.OK && FindKey(text!) is { } key)
                return key;
        }

        throw new SoundCloudException(SoundCloudError.SiteChanged, "key_not_found");
    }

    private static Uri ApiUri(string pathAndQuery, string key)
    {
        var address = pathAndQuery.StartsWith("https://", StringComparison.Ordinal) ? pathAndQuery : "https://" + ApiHost + "/" + pathAndQuery.TrimStart('/');
        var uri = new Uri(address);
        if (uri.IdnHost != ApiHost)
            throw new SoundCloudException(SoundCloudError.Broken, "foreign_next_page");
        // The next page carries the query of the search; only the key is replaced.
        var query = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Where(p => !p.StartsWith("client_id=", StringComparison.Ordinal)).Append("client_id=" + Uri.EscapeDataString(key));
        return new UriBuilder(uri) { Query = string.Join('&', query) }.Uri;
    }

    private async Task<(HttpStatusCode Status, string? Body)> SendAsync(Uri uri, OutboundIntent intent, DateTimeOffset deadline, bool browser,
        CancellationToken token)
    {
        var (status, body, _) = await SendCoreAsync(uri, intent, deadline, browser, token).ConfigureAwait(false);
        return (status, body);
    }

    // A reset or a broken connection may pass: it is tried again inside the time of the operation, and only a reset that stays is a
    // block. The owner's cancel is never tried again.
    private async Task<(HttpStatusCode Status, string? Body, string Final)> SendCoreAsync(Uri uri, OutboundIntent intent, DateTimeOffset deadline,
        bool browser, CancellationToken token, bool range = false)
    {
        var attempt = 0;
        SoundCloudException? broken = null;
        while (true)
        {
            try
            {
                return await SendOnceAsync(uri, intent, deadline, browser, token, range).ConfigureAwait(false);
            }
            catch (SoundCloudException ex) when (ex is { Error: SoundCloudError.Blocked, Code: "connection" } && !intent.IsPaced
                && Pause(ref attempt, deadline) is { } pause)
            {
                _logger.LogInformation("SRC-SC The connection to SoundCloud broke; it is tried again.");
                broken = ex;
                await Task.Delay(pause, _clock, token).ConfigureAwait(false);
            }
            catch (SoundCloudException ex) when (ex is { Error: SoundCloudError.NoAnswer, Code: "timeout" } && broken is not null)
            {
                // The last attempt of a run of broken connections ran out of time: the connection is what failed, not the answer.
                throw broken;
            }
        }
    }

    private async Task<(HttpStatusCode Status, string? Body, string Final)> SendOnceAsync(Uri uri, OutboundIntent intent, DateTimeOffset deadline,
        bool browser, CancellationToken token, bool range)
    {
        var client = _http.Value;
        // Paced work waits for its turn as long as it takes: only the answer has a time then.
        await intent.WaitForTurnAsync(OutboundProvider.SoundCloud, token).ConfigureAwait(false);
        var left = intent.IsPaced ? Tuning.RequestTimeout : deadline - _clock.GetUtcNow();
        // When the time of the operation ends before the time of one answer, a timeout means that the source did not answer in time.
        var lastChance = intent.IsPaced || left < Tuning.RequestTimeout;
        // The wait for the answer runs on the clock of the operation, the same one its deadline and its retries are measured by.
        using var expiry = new CancellationTokenSource(lastChance ? left > TimeSpan.Zero ? left : TimeSpan.FromMilliseconds(1) : Tuning.RequestTimeout, _clock);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, expiry.Token);
        // HTTP/2 where the server speaks it: the requests of one search share one connection to a host.
        using var request = new HttpRequestMessage(HttpMethod.Get, uri) { Version = HttpVersion.Version20, VersionPolicy = HttpVersionPolicy.RequestVersionOrLower };
        request.Headers.UserAgent.ParseAdd(BrowserAgent);
        if (!browser)
            request.Headers.Accept.ParseAdd("application/json");
        if (range)
            request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 0);
        request.Options.Set(OutboundHttpClientFactory.Operation, intent);
        request.Options.Set(OutboundHttpClientFactory.OwnerCancellation, intent.OwnerCancellation.CanBeCanceled ? intent.OwnerCancellation : token);
        string? body = null;
        if (!range)
        {
            request.Options.Set(OutboundHttpClientFactory.ReadBody, async (response, ct) =>
                body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        }

        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            return (response.StatusCode, body, response.RequestMessage?.RequestUri?.AbsoluteUri ?? uri.AbsoluteUri);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            // No answer in time: when the time of the operation is over the source did not answer, otherwise the connection hangs the
            // way a block does.
            throw lastChance || _clock.GetUtcNow() >= deadline
                ? new SoundCloudException(SoundCloudError.NoAnswer, "timeout", ex)
                : new SoundCloudException(SoundCloudError.Blocked, "timeout", ex);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException && token.IsCancellationRequested)
        {
            // The owner cancelled while the connection broke: a cancel, never a block to try again.
            throw new OperationCanceledException("The owner cancelled the request.", ex, token);
        }
        catch (HttpRequestException ex) when (ex.StatusCode is null)
        {
            // A reset, a refused or a broken TLS connection: what a block of the provider looks like.
            throw new SoundCloudException(SoundCloudError.Blocked, "connection", ex);
        }
        catch (IOException ex)
        {
            throw new SoundCloudException(SoundCloudError.Blocked, "connection", ex);
        }
        catch (OutboundServiceDisabledException ex)
        {
            throw new SoundCloudException(SoundCloudError.Disabled, "service_disabled", ex);
        }
        catch (OutboundWifiRequiredException ex)
        {
            throw new SoundCloudException(SoundCloudError.WifiRequired, "wifi_required", ex);
        }
        catch (OutboundBlockedException ex)
        {
            _logger.LogError(ex, "OUT-001 A SoundCloud request was blocked by the outbound list.");
            throw new SoundCloudException(SoundCloudError.Broken, "outbound_blocked", ex);
        }
    }

    [GeneratedRegex("""<script[^>]*\bsrc="(?<src>https://a-v2\.sndcdn\.com/assets/[^"]+\.js)"[^>]*>""", RegexOptions.IgnoreCase)]
    private static partial Regex ScriptTags();

    [GeneratedRegex("""client_id\s*[:=]\s*["'](?<key>[A-Za-z0-9]{20,40})["']""")]
    private static partial Regex KeyPattern();
}
