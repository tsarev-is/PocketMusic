using System.Globalization;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Networking;

namespace PocketMusic.Core.InternetRadio;

/// <summary>
/// What the owner looks for in the catalog: a part of the name, a genre, a country.
/// </summary>
/// <param name="Name">
/// The text of the field «Найти станцию».
/// </param>
/// <param name="Tag">
/// The chosen genre.
/// </param>
/// <param name="CountryCode">
/// The ISO 3166-1 code of the chosen country.
/// </param>
public sealed record RadioQuery(string? Name, string? Tag, string? CountryCode)
{
    /// <summary>
    /// Whether the query asks for anything: an empty query sends nothing.
    /// </summary>
    public bool IsEmpty => string.IsNullOrWhiteSpace(Name) && string.IsNullOrWhiteSpace(Tag) && string.IsNullOrWhiteSpace(CountryCode);
}

/// <summary>
/// One page of the stations the catalog found.
/// </summary>
/// <param name="Stations">
/// The stations.
/// </param>
/// <param name="HasMore">
/// Whether the next page may have more: the catalog gave a full page, counting the entries that were not shown.
/// </param>
/// <param name="NextOffset">
/// The offset of the next page in the catalog: past every entry it gave, also those that were dropped.
/// </param>
public sealed record RadioPage(IReadOnlyList<RadioStation> Stations, bool HasMore, int NextOffset = 0);

/// <summary>
/// A genre of the catalog.
/// </summary>
/// <param name="Name">
/// The genre.
/// </param>
/// <param name="StationCount">
/// How many stations have it.
/// </param>
public sealed record RadioTag(string Name, int StationCount);

/// <summary>
/// A country of the catalog.
/// </summary>
/// <param name="Code">
/// The ISO 3166-1 code.
/// </param>
/// <param name="Name">
/// The English name the catalog gives.
/// </param>
/// <param name="StationCount">
/// How many stations it has.
/// </param>
public sealed record RadioCountry(string Code, string Name, int StationCount);

/// <summary>
/// The consent «Интернет-радио» is not given: nothing was sent.
/// </summary>
public sealed class RadioConsentRequiredException() : InvalidOperationException("The consent to internet radio is not given.");

/// <summary>
/// No server of the catalog answered.
/// </summary>
public sealed class RadioCatalogUnavailableException() : Exception("No server of the radio catalog answered.");

/// <summary>
/// The catalog of Radio Browser. The servers come from the DNS list <c>all.api.radio-browser.info</c> (kept for a
/// day) and are asked in a random order, the next one after an error. Only the search, the genres and the countries are asked; the
/// addresses that count clicks and votes are never reached. Every request goes out under the consent «Интернет-радио».
/// </summary>
public sealed class RadioBrowserClient
{
    /// <summary>
    /// The stations of one page.
    /// </summary>
    public const int PageSize = 50;

    /// <summary>
    /// The name whose DNS records list the servers of the catalog.
    /// </summary>
    public const string DiscoveryName = "all.api.radio-browser.info";

    private const int MaxLogoBytes = 256 * 1024;
    private const int MaxAnswerBytes = 4 * 1024 * 1024;
    private static readonly TimeSpan ServersLifetime = TimeSpan.FromDays(1);
    private static readonly TimeSpan FreshList = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan ListsLifetime = TimeSpan.FromDays(7);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);

    private readonly HttpClient _http;
    private readonly ExternalServices _services;
    private readonly TimeProvider _time;
    private readonly ILogger<RadioBrowserClient> _logger;
    private readonly Func<CancellationToken, Task<IReadOnlyList<string>>> _discover;
    private readonly Random _random;
    private readonly SemaphoreSlim _discovery = new(1, 1);
    private (IReadOnlyList<string> Hosts, DateTimeOffset At)? _servers;
    private (IReadOnlyList<RadioTag> Tags, DateTimeOffset At)? _tags;
    private (IReadOnlyList<RadioCountry> Countries, DateTimeOffset At)? _countries;
    private OutboundIntent? _logoIntent;

    // Nothing under an address: its server answered, but not with a picture that can be shown.
    private readonly Dictionary<string, byte[]?> _logos = new(StringComparer.Ordinal);
    private readonly Queue<string> _logoOrder = new();
    private const int LogoCacheSize = 200;

    /// <summary>
    /// Creates the client.
    /// </summary>
    /// <param name="http">
    /// A client of <see cref="OutboundHttpClientFactory"/>.
    /// </param>
    /// <param name="services">
    /// The consent and the allowed addresses.
    /// </param>
    /// <param name="time">
    /// The clock of the caches.
    /// </param>
    /// <param name="logger">
    /// The log.
    /// </param>
    /// <param name="discover">
    /// Lists the names of the servers; the DNS list when <see langword="null"/>.
    /// </param>
    /// <param name="random">
    /// The order of the servers.
    /// </param>
    public RadioBrowserClient(HttpClient http, ExternalServices services, TimeProvider time, ILogger<RadioBrowserClient> logger,
        Func<CancellationToken, Task<IReadOnlyList<string>>>? discover = null, Random? random = null)
    {
        _http = http;
        _services = services;
        _time = time;
        _logger = logger;
        _discover = discover ?? DiscoverAsync;
        _random = random ?? Random.Shared;
    }

    /// <summary>
    /// Finds stations: up to <see cref="PageSize"/> of them from <paramref name="offset"/>, the most voted first, without broken ones.
    /// </summary>
    /// <param name="query">
    /// What the owner looks for.
    /// </param>
    /// <param name="offset">
    /// How many were shown before.
    /// </param>
    /// <param name="token">
    /// Gives up (a newer search, the screen went away).
    /// </param>
    /// <returns>
    /// The page.
    /// </returns>
    /// <exception cref="RadioConsentRequiredException">
    /// Without the consent; nothing was sent.
    /// </exception>
    /// <exception cref="RadioCatalogUnavailableException">
    /// No server answered.
    /// </exception>
    public async Task<RadioPage> SearchAsync(RadioQuery query, int offset, CancellationToken token)
    {
        if (query.IsEmpty)
            return new RadioPage([], false, offset);
        var intent = await StartAsync(token).ConfigureAwait(false);
        var parameters = new List<string>();
        if (!string.IsNullOrWhiteSpace(query.Name))
            parameters.Add("name=" + Uri.EscapeDataString(query.Name.Trim()));
        if (!string.IsNullOrWhiteSpace(query.Tag))
            parameters.Add("tag=" + Uri.EscapeDataString(query.Tag.Trim()) + "&tagExact=true");
        if (!string.IsNullOrWhiteSpace(query.CountryCode))
            parameters.Add("countrycode=" + Uri.EscapeDataString(query.CountryCode.Trim().ToUpperInvariant()));
        parameters.Add(string.Create(CultureInfo.InvariantCulture, $"limit={PageSize}&offset={Math.Max(0, offset)}"));
        parameters.Add("hidebroken=true&order=votes&reverse=true");
        var (stations, given) = await GetAsync(intent, "/json/stations/search?" + string.Join('&', parameters), ReadPage, token).ConfigureAwait(false);
        _logoIntent = intent;
        _services.RadioAddresses.AllowLogos(stations.Select(s => s.FaviconUrl));
        return new RadioPage(stations, given >= PageSize, Math.Max(0, offset) + given);
    }

    /// <summary>
    /// The most common genres for the chips (kept for seven days).
    /// </summary>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// Forty genres, the most common first.
    /// </returns>
    public async Task<IReadOnlyList<RadioTag>> TagsAsync(CancellationToken token)
    {
        if (_tags is { } cached && _time.GetUtcNow() - cached.At < ListsLifetime)
            return cached.Tags;
        var intent = await StartAsync(token).ConfigureAwait(false);
        var tags = await GetAsync(intent, "/json/tags?order=stationcount&reverse=true&limit=40", ReadTags, token).ConfigureAwait(false);
        _tags = (tags, _time.GetUtcNow());
        return tags;
    }

    /// <summary>
    /// The countries of the catalog (kept for seven days).
    /// </summary>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// The countries with stations.
    /// </returns>
    public async Task<IReadOnlyList<RadioCountry>> CountriesAsync(CancellationToken token)
    {
        if (_countries is { } cached && _time.GetUtcNow() - cached.At < ListsLifetime)
            return cached.Countries;
        var intent = await StartAsync(token).ConfigureAwait(false);
        var countries = await GetAsync(intent, "/json/countries", ReadCountries, token).ConfigureAwait(false);
        _countries = (countries, _time.GetUtcNow());
        return countries;
    }

    /// <summary>
    /// The logo of a station the last search showed, from its own address over HTTPS; a part of that search in the journal.
    /// </summary>
    /// <param name="url">
    /// The address the catalog gave.
    /// </param>
    /// <param name="token">
    /// Gives up (the row left the screen).
    /// </param>
    /// <returns>
    /// The picture, or <see langword="null"/> when there is none or it may not be loaded.
    /// </returns>
    public async Task<byte[]?> LogoAsync(string url, CancellationToken token)
    {
        lock (_logos)
        {
            if (_logos.TryGetValue(url, out var known))
                return known;
        }

        if (_logoIntent is not { } intent || !_services.InternetRadio.Enabled || !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            !_services.RadioAddresses.IsLogo(uri))
            return null;
        try
        {
            // The body is read under the consent too: a withdrawal after the headers stops the reading.
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, intent.OwnerCancellation);
            timeout.CancelAfter(RequestTimeout);
            using var request = Request(intent, uri);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType is { } type && !type.StartsWith("image/", StringComparison.Ordinal))
            {
                // A server in trouble is asked again; an answer without a picture stays one.
                if ((int)response.StatusCode is < 500 and not (408 or 429))
                    Remember(url, null);
                return null;
            }

            var bytes = await ReadLimitedAsync(response, MaxLogoBytes, timeout.Token).ConfigureAwait(false);
            if (!IsCurrent(intent))
                return null;
            Remember(url, bytes);
            return bytes;
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or OutboundBlockedException or OutboundServiceDisabledException
            or OperationCanceledException && !token.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>
    /// The names of the servers of the catalog from the DNS: the addresses of <see cref="DiscoveryName"/> and their reverse names.
    /// </summary>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// The names, like <c>de1.api.radio-browser.info</c>.
    /// </returns>
    public static async Task<IReadOnlyList<string>> DiscoverAsync(CancellationToken token)
    {
        var addresses = await Dns.GetHostAddressesAsync(DiscoveryName, token).ConfigureAwait(false);
        var names = new List<string>();
        foreach (var address in addresses)
        {
            try
            {
                var entry = await Dns.GetHostEntryAsync(address.ToString(), token).ConfigureAwait(false);
                if (RadioAllowlist.IsCatalogName(entry.HostName))
                    names.Add(entry.HostName.TrimEnd('.').ToLowerInvariant());
            }
            catch (System.Net.Sockets.SocketException)
            {
                // A server without a reverse name cannot be asked by its name; the others can.
            }
        }

        return names.Distinct(StringComparer.Ordinal).ToArray();
    }

    private void Remember(string url, byte[]? logo)
    {
        lock (_logos)
        {
            if (!_logos.TryAdd(url, logo))
                return;
            _logoOrder.Enqueue(url);
            while (_logoOrder.Count > LogoCacheSize)
                _logos.Remove(_logoOrder.Dequeue());
        }
    }

    private async Task<OutboundIntent> StartAsync(CancellationToken token) =>
        await _services.InternetRadio.StartAsync(false, token).ConfigureAwait(false) ?? throw new RadioConsentRequiredException();

    // The list that was asked without success is not given again. A newer one, read by another request meanwhile, is.
    private async Task<(IReadOnlyList<string> Hosts, DateTimeOffset At)> ServersAsync(OutboundIntent intent, IReadOnlyList<string>? failed,
        CancellationToken token)
    {
        await _discovery.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_servers is { } cached && cached.Hosts != failed && _time.GetUtcNow() - cached.At < ServersLifetime && cached.Hosts.Count > 0)
            {
                _services.RadioAddresses.SetServers(cached.Hosts);
                return cached;
            }

            IReadOnlyList<string> hosts;
            try
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, intent.OwnerCancellation);
                linked.CancelAfter(RequestTimeout);
                hosts = (await _discover(linked.Token).ConfigureAwait(false)).Where(RadioAllowlist.IsCatalogName)
                    .Select(h => h.TrimEnd('.').ToLowerInvariant()).Distinct(StringComparer.Ordinal).ToArray();
            }
            catch (Exception exception) when (exception is System.Net.Sockets.SocketException or OperationCanceledException && !token.IsCancellationRequested
                && !intent.OwnerCancellation.IsCancellationRequested)
            {
                _logger.LogWarning("{Code}: the servers of the radio catalog could not be listed ({ErrorType}).", "RADIO-001", exception.GetType().Name);
                hosts = _servers?.Hosts ?? [];
            }

            var servers = (hosts, _time.GetUtcNow());
            if (hosts.Count > 0)
                _servers = servers;
            _services.RadioAddresses.SetServers(hosts);
            return servers;
        }
        finally
        {
            _discovery.Release();
        }
    }

    private async Task<T> GetAsync<T>(OutboundIntent intent, string pathAndQuery, Func<JsonElement, T> read, CancellationToken token)
    {
        var asked = new HashSet<string>(StringComparer.Ordinal);
        IReadOnlyList<string>? failed = null;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var list = await ServersAsync(intent, failed, token).ConfigureAwait(false);
            failed = list.Hosts;
            var servers = list.Hosts.Where(asked.Add).OrderBy(_ => _random.Next()).ToArray();
            foreach (var server in servers)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    // The body is read under the consent too: a withdrawal after the headers stops the reading.
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, intent.OwnerCancellation);
                    timeout.CancelAfter(RequestTimeout);
                    using var request = Request(intent, new Uri("https://" + server + pathAndQuery));
                    using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                    if (!response.IsSuccessStatusCode)
                    {
                        _logger.LogInformation("A server of the radio catalog answered {Status}.", (int)response.StatusCode);
                        continue;
                    }

                    var bytes = await ReadLimitedAsync(response, MaxAnswerBytes, timeout.Token).ConfigureAwait(false)
                        ?? throw new InvalidDataException("The answer of the catalog is too long.");
                    using var document = JsonDocument.Parse(bytes);
                    var result = read(document.RootElement);
                    // An answer that arrived after a withdrawal is not used.
                    if (!IsCurrent(intent))
                        throw new RadioConsentRequiredException();
                    return result;
                }
                catch (Exception exception) when (exception is HttpRequestException or IOException or JsonException or InvalidDataException or InvalidOperationException
                    && exception is not (OutboundServiceDisabledException or RadioConsentRequiredException)
                    || exception is OperationCanceledException && !token.IsCancellationRequested && !intent.OwnerCancellation.IsCancellationRequested)
                {
                    _logger.LogInformation("A server of the radio catalog failed ({ErrorType}); the next one is asked.", exception.GetType().Name);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested && intent.OwnerCancellation.IsCancellationRequested)
                {
                    throw new RadioConsentRequiredException();
                }
            }

            // A list kept since earlier may name servers that are gone; one listed just now has no others to offer.
            if (servers.Length > 0 && _time.GetUtcNow() - list.At < FreshList)
                break;
        }

        token.ThrowIfCancellationRequested();
        if (intent.OwnerCancellation.IsCancellationRequested)
            throw new RadioConsentRequiredException();
        throw new RadioCatalogUnavailableException();
    }

    private bool IsCurrent(OutboundIntent intent) => !intent.OwnerCancellation.IsCancellationRequested && _services.InternetRadio.IsCurrent(intent);

    private static HttpRequestMessage Request(OutboundIntent intent, Uri uri)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Options.Set(OutboundHttpClientFactory.Operation, intent);
        request.Options.Set(OutboundHttpClientFactory.OwnerCancellation, intent.OwnerCancellation);
        return request;
    }

    private static async Task<byte[]?> ReadLimitedAsync(HttpResponseMessage response, int limit, CancellationToken token)
    {
        if (response.Content.Headers.ContentLength > limit)
            return null;
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(chunk, token).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > limit)
                return null;
            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    // The stations that can be shown, and how many entries the catalog gave.
    private static (IReadOnlyList<RadioStation> Stations, int Given) ReadPage(JsonElement root) =>
        (ReadStations(root), root.ValueKind == JsonValueKind.Array ? root.GetArrayLength() : 0);

    internal static IReadOnlyList<RadioStation> ReadStations(JsonElement root)
    {
        var stations = new List<RadioStation>();
        if (root.ValueKind != JsonValueKind.Array)
            return stations;
        foreach (var item in root.EnumerateArray())
        {
            var id = Text(item, "stationuuid");
            var name = Text(item, "name")?.Trim();
            var url = Text(item, "url_resolved") is { Length: > 0 } resolved ? resolved : Text(item, "url");
            // A stream on an address of the catalog would count a click: such a station is not shown.
            if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(name) || RadioLinks.ParseAddress(url) is not { } stream ||
                RadioAllowlist.IsCatalogAddress(stream))
                continue;
            stations.Add(new RadioStation(RadioSource.RadioBrowser, id, name, stream.AbsoluteUri)
            {
                Homepage = RadioLinks.ParseAddress(Text(item, "homepage"))?.AbsoluteUri,
                FaviconUrl = Uri.TryCreate(Text(item, "favicon"), UriKind.Absolute, out var logo) && logo.Scheme == Uri.UriSchemeHttps &&
                    !RadioAllowlist.IsCatalogAddress(logo) ? logo.AbsoluteUri : null,
                Tags = Text(item, "tags") ?? "",
                CountryCode = Text(item, "countrycode") is { Length: 2 } country ? country.ToUpperInvariant() : null,
                Codec = Text(item, "codec"),
                Bitrate = Number(item, "bitrate") is > 0 and var bitrate ? bitrate : null,
                Hls = Number(item, "hls") == 1,
            });
        }

        return stations;
    }

    private static IReadOnlyList<RadioTag> ReadTags(JsonElement root) => root.ValueKind != JsonValueKind.Array ? [] :
        root.EnumerateArray().Select(item => (Name: Text(item, "name")?.Trim(), Count: Number(item, "stationcount") ?? 0))
            .Where(t => !string.IsNullOrEmpty(t.Name) && t.Name.Length <= 40)
            .Select(t => new RadioTag(t.Name!, t.Count)).ToArray();

    private static IReadOnlyList<RadioCountry> ReadCountries(JsonElement root) => root.ValueKind != JsonValueKind.Array ? [] :
        root.EnumerateArray().Select(item => (Code: Text(item, "iso_3166_1"), Name: Text(item, "name"), Count: Number(item, "stationcount") ?? 0))
            .Where(c => c.Code is { Length: 2 } && c.Count > 0)
            .GroupBy(c => c.Code!.ToUpperInvariant())
            .Select(g => new RadioCountry(g.Key, g.First().Name ?? g.Key, g.Sum(c => c.Count))).ToArray();

    private static string? Text(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static int? Number(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt32(out var number) ? number : null;
}
