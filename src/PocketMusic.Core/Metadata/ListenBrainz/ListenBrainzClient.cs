using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Networking;

namespace PocketMusic.Core.Metadata.ListenBrainz;

/// <summary>
/// An artist the listeners of another one often listen to.
/// </summary>
/// <param name="Mbid">
/// The MusicBrainz ID.
/// </param>
/// <param name="Name">
/// The name.
/// </param>
/// <param name="Score">
/// From 0 to 1, relative to the closest artist of the answer.
/// </param>
internal sealed record LbSimilarArtist(string Mbid, string Name, double Score);

/// <summary>
/// A recording of one artist, found by the name and the track.
/// </summary>
/// <param name="Artist">
/// The credited name.
/// </param>
/// <param name="Title">
/// The title of the recording.
/// </param>
/// <param name="ArtistMbid">
/// The artist of MusicBrainz.
/// </param>
internal sealed record LbRecording(string Artist, string Title, string ArtistMbid);

/// <summary>
/// A release of the common feed.
/// </summary>
/// <param name="ReleaseGroup">
/// The release group of MusicBrainz.
/// </param>
/// <param name="Title">
/// The release.
/// </param>
/// <param name="Artist">
/// The credited name.
/// </param>
/// <param name="ArtistMbids">
/// The artists of MusicBrainz.
/// </param>
/// <param name="Date">
/// The release date.
/// </param>
/// <param name="Type">
/// «Album», «Single», «EP».
/// </param>
/// <param name="SecondaryType">
/// «Compilation», «Live» and others, when there is one.
/// </param>
internal sealed record LbFreshRelease(string ReleaseGroup, string Title, string Artist, IReadOnlyList<string> ArtistMbids, string Date, string? Type, string? SecondaryType);

/// <summary>
/// ListenBrainz asked to wait longer than a batch can.
/// </summary>
/// <param name="until">
/// The earliest moment for the next request.
/// </param>
internal sealed class ListenBrainzBusyException(DateTimeOffset until) : Exception("ListenBrainz limits the requests.")
{
    internal DateTimeOffset Until { get; } = until;
}

/// <summary>
/// The anonymous client of ListenBrainz. A request for similar artists holds the MusicBrainz ID of one artist and nothing else, a request for an unknown ID
/// the name of the artist and one track; the feed of new releases is one request without any data of the owner.
/// </summary>
internal sealed partial class ListenBrainzClient(HttpClient http, MetadataCache cache, MetadataUserAgent agent, TimeProvider time,
    ILogger<ListenBrainzClient> logger)
{
    internal const string CacheProvider = "lb-similar";
    internal const string LimitProvider = "lb-limit";
    internal const string Path = "/similar-artists/json";
    internal const string LookupPath = "/acr-lookup/json";
    internal const string FreshPath = "/1/explore/fresh-releases/";
    internal const string FreshQuery = "?days=14&past=true&future=false&sort=release_date";

    // The data sets of Labs are renamed from time to time. An unknown name is an error of the request: the saved answers stay in use.
    internal const string Algorithm = "session_based_days_7500_session_300_contribution_5_threshold_10_limit_100_filter_True_skip_30";

    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan DefaultPause = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan LongestWait = TimeSpan.FromMinutes(2);

    private static readonly TimeSpan LongestPause = TimeSpan.FromDays(1);

    private const string LimitKey = "not-before";

    private DateTimeOffset _notBefore;
    private bool _limitRead;

    internal static bool IsQuery(string query) => Query().IsMatch(query);

    /// <summary>
    /// Tells whether a query is the one of <see cref="FindArtistAsync"/>: an artist and one track, nothing else.
    /// </summary>
    /// <param name="query">
    /// The query of the address.
    /// </param>
    /// <returns>
    /// Whether it is.
    /// </returns>
    internal static bool IsLookup(string query) => Lookup().IsMatch(query);

    /// <summary>
    /// Asks for the artists similar to one. The caller stores the answer together with what it makes of it.
    /// </summary>
    /// <param name="mbid">
    /// The artist.
    /// </param>
    /// <param name="intent">
    /// The declared operation.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels the request.
    /// </param>
    /// <returns>
    /// The similar artists, closest first, and the answer for <see cref="CacheProvider"/>.
    /// </returns>
    /// <exception cref="ListenBrainzBusyException">
    /// The service limits the requests for longer than two minutes.
    /// </exception>
    /// <exception cref="MetadataUnavailableException">
    /// The service does not answer.
    /// </exception>
    internal async Task<(IReadOnlyList<LbSimilarArtist> Similar, string Answer)> LoadSimilarAsync(string mbid, OutboundIntent intent, CancellationToken cancellationToken)
    {
        var json = await GetAsync($"https://labs.api.listenbrainz.org{Path}?artist_mbids={Uri.EscapeDataString(mbid)}&algorithm={Algorithm}", intent, cancellationToken)
            .ConfigureAwait(false);
        try
        {
            return (Parse(json, mbid), json);
        }
        catch (JsonException exception)
        {
            throw new MetadataUnavailableException("The answer of ListenBrainz could not be read.", exception);
        }
    }

    /// <summary>
    /// Looks for the recording of an artist by the name and one track, to learn who the artist is. The caller keeps what it makes of the answer.
    /// </summary>
    /// <param name="artist">
    /// The name of the artist.
    /// </param>
    /// <param name="title">
    /// The title of the track.
    /// </param>
    /// <param name="intent">
    /// The declared operation.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels the request.
    /// </param>
    /// <returns>
    /// The recordings of one artist each, none when ListenBrainz knows nothing like it: a joint one does not tell whose the ID is.
    /// </returns>
    /// <exception cref="ListenBrainzBusyException">
    /// The service limits the requests for longer than two minutes.
    /// </exception>
    /// <exception cref="MetadataUnavailableException">
    /// The service does not answer.
    /// </exception>
    internal async Task<IReadOnlyList<LbRecording>> FindArtistAsync(string artist, string title, OutboundIntent intent, CancellationToken cancellationToken)
    {
        var json = await GetAsync($"https://labs.api.listenbrainz.org{LookupPath}?artist_credit_name={Uri.EscapeDataString(artist.Trim())}&recording_name={Uri.EscapeDataString(title.Trim())}",
            intent, cancellationToken).ConfigureAwait(false);
        try
        {
            return ParseLookup(json);
        }
        catch (JsonException exception)
        {
            throw new MetadataUnavailableException("The answer of ListenBrainz could not be read.", exception);
        }
    }

    private static IReadOnlyList<LbRecording> ParseLookup(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
        {
            throw new JsonException("The list of recordings is expected.");
        }

        var result = new List<LbRecording>();
        foreach (var row in document.RootElement.EnumerateArray())
        {
            if (row.ValueKind == JsonValueKind.Object && Text(row, "artist_credit_name") is { Length: > 0 } artist && Text(row, "recording_name") is { Length: > 0 } title &&
                row.TryGetProperty("artist_mbids", out var ids) && ids.ValueKind == JsonValueKind.Array && ids.GetArrayLength() == 1 && ids[0].ValueKind == JsonValueKind.String)
            {
                result.Add(new LbRecording(artist, title, ids[0].GetString()!));
            }
        }

        return result;
    }

    /// <summary>
    /// Asks for the common feed of the releases of the last 14 days. The request is the same for everybody: nothing of the owner is in it.
    /// </summary>
    /// <param name="intent">
    /// The declared operation.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels the request.
    /// </param>
    /// <returns>
    /// The releases.
    /// </returns>
    /// <exception cref="ListenBrainzBusyException">
    /// The service limits the requests for longer than two minutes.
    /// </exception>
    /// <exception cref="MetadataUnavailableException">
    /// The service does not answer.
    /// </exception>
    internal async Task<IReadOnlyList<LbFreshRelease>> LoadFreshAsync(OutboundIntent intent, CancellationToken cancellationToken)
    {
        var json = await GetAsync("https://api.listenbrainz.org" + FreshPath + FreshQuery, intent, cancellationToken).ConfigureAwait(false);
        try
        {
            return ParseFresh(json);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            throw new MetadataUnavailableException("The feed of ListenBrainz could not be read.", exception);
        }
    }

    internal static IReadOnlyList<LbFreshRelease> ParseFresh(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("payload", out var payload) ||
            !payload.TryGetProperty("releases", out var releases) || releases.ValueKind != JsonValueKind.Array)
        {
            throw new JsonException("The list of releases is expected.");
        }

        var result = new List<LbFreshRelease>();
        foreach (var row in releases.EnumerateArray())
        {
            if (row.ValueKind == JsonValueKind.Object && Text(row, "release_group_mbid") is { Length: > 0 } group && Text(row, "release_name") is { Length: > 0 } title &&
                Text(row, "artist_credit_name") is { Length: > 0 } artist && Text(row, "release_date") is { Length: > 0 } date &&
                row.TryGetProperty("artist_mbids", out var artists) && artists.ValueKind == JsonValueKind.Array)
            {
                result.Add(new LbFreshRelease(group, title, artist,
                    artists.EnumerateArray().Where(a => a.ValueKind == JsonValueKind.String).Select(a => a.GetString()!).ToArray(), date,
                    Text(row, "release_group_primary_type"), Text(row, "release_group_secondary_type")));
            }
        }

        return result.DistinctBy(r => r.ReleaseGroup).ToArray();
    }

    private static string? Text(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private async Task<string> GetAsync(string address, OutboundIntent intent, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            await WaitAsync(cancellationToken).ConfigureAwait(false);
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            request.Options.Set(OutboundHttpClientFactory.Operation, intent);
            request.Headers.UserAgent.ParseAdd(agent.Value);
            request.Headers.Accept.ParseAdd("application/json");
            using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
            var limited = response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable;
            await RememberAsync(response, limited).ConfigureAwait(false);
            if (limited)
            {
                logger.LogInformation("ListenBrainz answered {Status}.", (int)response.StatusCode);
                if (attempt > 0)
                {
                    throw new ListenBrainzBusyException(_notBefore);
                }

                continue;
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new MetadataUnavailableException("ListenBrainz answered " + (int)response.StatusCode + ".");
            }

            try
            {
                return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (HttpRequestException exception)
            {
                throw new MetadataUnavailableException("The answer of ListenBrainz could not be read.", exception);
            }
        }
    }

    internal static IReadOnlyList<LbSimilarArtist> Parse(string json, string mbid)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
        {
            throw new JsonException("The list of similar artists is expected.");
        }

        var rows = document.RootElement.EnumerateArray()
            .Where(row => row.ValueKind == JsonValueKind.Object && Text(row, "artist_mbid") is { Length: > 0 } id && id != mbid && Text(row, "name") is { Length: > 0 })
            .Select(row => (Id: Text(row, "artist_mbid")!, Name: Text(row, "name")!,
                Score: row.TryGetProperty("score", out var score) && score.ValueKind == JsonValueKind.Number ? score.GetDouble() : 0))
            .Where(row => row.Score > 0).DistinctBy(row => row.Id).ToList();
        var top = rows.Count == 0 ? 1 : rows.Max(row => row.Score);
        return rows.OrderByDescending(row => row.Score).ThenBy(row => row.Id, StringComparer.Ordinal)
            .Select(row => new LbSimilarArtist(row.Id, row.Name, row.Score / top)).ToArray();
    }

    private async Task WaitAsync(CancellationToken cancellationToken)
    {
        if (!_limitRead)
        {
            // The pause the service asked for outlives the process.
            if (await cache.TryGetAsync(LimitProvider, LimitKey, cancellationToken).ConfigureAwait(false) is { } stored &&
                long.TryParse(stored.Payload, NumberStyles.None, CultureInfo.InvariantCulture, out var until) && until < DateTimeOffset.MaxValue.ToUnixTimeMilliseconds() &&
                DateTimeOffset.FromUnixTimeMilliseconds(until) is var deadline && deadline > _notBefore && deadline - time.GetUtcNow() <= LongestPause)
            {
                _notBefore = deadline;
            }

            _limitRead = true;
        }

        var wait = _notBefore - time.GetUtcNow();
        if (wait > LongestWait)
        {
            throw new ListenBrainzBusyException(_notBefore);
        }

        if (wait > TimeSpan.Zero)
        {
            await Task.Delay(wait, time, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var expiry = new CancellationTokenSource(RequestTimeout, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, expiry.Token);
        try
        {
            return await http.SendAsync(request, HttpCompletionOption.ResponseContentRead, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MetadataUnavailableException("ListenBrainz did not answer in time.");
        }
        catch (HttpRequestException exception)
        {
            throw new MetadataUnavailableException("ListenBrainz could not be reached.", exception);
        }
    }

    private async Task RememberAsync(HttpResponseMessage response, bool limited)
    {
        var now = time.GetUtcNow();
        var pause = Interval;
        if (limited)
        {
            pause = response.Headers.RetryAfter switch
            {
                { Delta: { } delta } => delta,
                { Date: { } date } => date - now,
                _ => Reset() ?? DefaultPause,
            };
        }
        else if (Seconds("X-RateLimit-Remaining") is { } remaining && remaining <= TimeSpan.Zero)
        {
            pause = Reset() ?? Interval;
        }

        _notBefore = now + (pause > LongestPause ? LongestPause : pause > Interval ? pause : Interval);
        if (pause > Interval)
        {
            await cache.PutAsync(LimitProvider, LimitKey, _notBefore.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture), null).ConfigureAwait(false);
        }

        // The seconds that are left, or else the moment itself, in seconds of the Unix time.
        TimeSpan? Reset() => Seconds("X-RateLimit-Reset-In") ?? (Number("X-RateLimit-Reset") is { } at ? TimeSpan.FromSeconds(at) - (now - DateTimeOffset.UnixEpoch) : null);

        TimeSpan? Seconds(string header) => Number(header) is < 1e6 and var number ? TimeSpan.FromSeconds(number) : null;

        double? Number(string header) => response.Headers.TryGetValues(header, out var values) &&
            double.TryParse(values.First(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && number is >= 0 and < 1e11 ? number : null;
    }

    [GeneratedRegex(@"^\?artist_mbids=[0-9a-fA-F-]{36}&algorithm=[A-Za-z0-9_]+$")]
    private static partial Regex Query();

    [GeneratedRegex(@"^\?artist_credit_name=[^&=]+&recording_name=[^&=]+$")]
    private static partial Regex Lookup();
}
