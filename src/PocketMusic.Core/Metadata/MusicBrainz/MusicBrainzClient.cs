using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Networking;
using PocketMusic.Core.Text;

namespace PocketMusic.Core.Metadata.MusicBrainz;

/// <summary>
/// An answer of the client with the way it was obtained.
/// </summary>
/// <typeparam name="T">
/// The kind of the answer.
/// </typeparam>
/// <param name="Value">
/// The answer.
/// </param>
/// <param name="FromCache">
/// Whether it came from the cache without waiting for the network.
/// </param>
/// <param name="Refresh">
/// The refresh of an answer whose time was up; <see langword="null"/> when there is none.
/// </param>
public sealed record MbResult<T>(T Value, bool FromCache, Task? Refresh);

/// <summary>
/// What a recording is searched by.
/// </summary>
/// <param name="Title">
/// The title.
/// </param>
/// <param name="Artist">
/// The artist.
/// </param>
/// <param name="Album">
/// The album, when the file has one.
/// </param>
public sealed record RecordingQuery(string Title, string Artist, string? Album);

/// <summary>
/// The thin client of MusicBrainz web service 2 (JSON): the searches and lookups the enrichment and the discography need. Every
/// request goes through the one queue of the app and the outbound boundary, and its answer is cached.
/// </summary>
public sealed class MusicBrainzClient
{
    private const string Provider = "musicbrainz";
    private const string Root = "https://musicbrainz.org/ws/2/";

    private readonly HttpClient _http;
    private readonly MusicBrainzQueue _queue;
    private readonly MetadataCache _cache;
    private readonly MetadataUserAgent _agent;
    private readonly MetadataTuning _tuning;
    private readonly TimeProvider _time;
    private readonly ILogger<MusicBrainzClient> _logger;

    /// <summary>
    /// Creates the client.
    /// </summary>
    /// <param name="http">
    /// A client made by <see cref="OutboundHttpClientFactory"/>.
    /// </param>
    /// <param name="queue">
    /// The queue of the requests to MusicBrainz.
    /// </param>
    /// <param name="cache">
    /// The cache of the answers.
    /// </param>
    /// <param name="agent">
    /// The <c>User-Agent</c>.
    /// </param>
    /// <param name="tuning">
    /// The lifetimes of the cached answers.
    /// </param>
    /// <param name="logger">
    /// Log.
    /// </param>
    /// <param name="time">
    /// The clock the age of the stored credits is told by.
    /// </param>
    public MusicBrainzClient(HttpClient http, MusicBrainzQueue queue, MetadataCache cache, MetadataUserAgent agent, MetadataTuning tuning, ILogger<MusicBrainzClient> logger,
        TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
        _http = http;
        _queue = queue;
        _cache = cache;
        _agent = agent;
        _tuning = tuning;
        _logger = logger;
    }

    /// <summary>
    /// Searches recordings by title, artist and album.
    /// </summary>
    /// <param name="query">
    /// What to search by.
    /// </param>
    /// <param name="intent">
    /// The purpose of the request.
    /// </param>
    /// <param name="cancellationToken">
    /// Gives up.
    /// </param>
    /// <returns>
    /// The recordings in the order of MusicBrainz's score, with the releases they appear on.
    /// </returns>
    public async Task<MbResult<IReadOnlyList<MbRecording>>> SearchRecordingsAsync(RecordingQuery query, OutboundIntent intent, CancellationToken cancellationToken)
    {
        var text = new StringBuilder("recording:").Append(Quote(query.Title)).Append(" AND artist:").Append(Quote(query.Artist));
        if (!string.IsNullOrWhiteSpace(query.Album))
        {
            text.Append(" AND release:").Append(Quote(query.Album));
        }

        var uri = new Uri(Root + "recording?query=" + Uri.EscapeDataString(text.ToString()) + "&limit=10&fmt=json");
        var key = SearchKey(query);
        var answer = await GetCachedAsync(key, _tuning.SearchTtl, uri, intent, MusicBrainzParser.ParseRecordingSearch, cancellationToken).ConfigureAwait(false);
        return new(answer.Value ?? [], answer.FromCache, answer.Refresh);
    }

    /// <summary>
    /// Forgets the remembered answer of one search («Искать снова» asks MusicBrainz again, and other tracks keep their answers).
    /// </summary>
    /// <param name="query">
    /// The search.
    /// </param>
    /// <returns>
    /// A task that completes when the answer is forgotten.
    /// </returns>
    public Task ForgetSearchAsync(RecordingQuery query) => _cache.DeleteAsync(Provider, SearchKey(query));

    /// <summary>
    /// Reads a remembered search without any network request: the answer, current or not, or nothing.
    /// </summary>
    /// <param name="query">
    /// The search.
    /// </param>
    /// <param name="cancellationToken">
    /// Gives up.
    /// </param>
    /// <returns>
    /// The recordings of the remembered answer; <see langword="null"/> when this search was never made.
    /// </returns>
    public async Task<IReadOnlyList<MbRecording>?> TryGetRememberedRecordingsAsync(RecordingQuery query, CancellationToken cancellationToken = default)
    {
        var stored = await RememberedAsync(Provider, SearchKey(query), MusicBrainzParser.ParseRecordingSearch, cancellationToken).ConfigureAwait(false);
        return stored?.Value;
    }

    internal static string SearchKey(RecordingQuery query)
    {
        return "recording-search:" + NameNormalizer.Normalize(query.Title) + "|" + NameNormalizer.Normalize(query.Artist) + "|" + NameNormalizer.Normalize(query.Album);
    }

    /// <summary>
    /// Looks up a recording with its releases.
    /// </summary>
    /// <param name="mbid">
    /// The MBID of the recording.
    /// </param>
    /// <param name="intent">
    /// The purpose of the request.
    /// </param>
    /// <param name="cancellationToken">
    /// Gives up.
    /// </param>
    /// <returns>
    /// The recording, or <see langword="null"/> when MusicBrainz does not know it.
    /// </returns>
    public async Task<MbResult<MbRecording?>> GetRecordingAsync(string mbid, OutboundIntent intent, CancellationToken cancellationToken)
    {
        var uri = new Uri(Root + "recording/" + Uri.EscapeDataString(mbid) + "?inc=releases+artist-credits+release-groups+media&fmt=json");
        var answer = await GetCachedAsync("recording:" + mbid, _tuning.EntityTtl, uri, intent, MusicBrainzParser.ParseRecording, cancellationToken).ConfigureAwait(false);
        return new(answer.Value, answer.FromCache, answer.Refresh);
    }

    /// <summary>
    /// Looks up a release with its tracks.
    /// </summary>
    /// <param name="mbid">
    /// The MBID of the release.
    /// </param>
    /// <param name="intent">
    /// The purpose of the request.
    /// </param>
    /// <param name="cancellationToken">
    /// Gives up.
    /// </param>
    /// <returns>
    /// The release, or <see langword="null"/> when MusicBrainz does not know it.
    /// </returns>
    public async Task<MbResult<MbRelease?>> GetReleaseAsync(string mbid, OutboundIntent intent, CancellationToken cancellationToken)
    {
        var uri = new Uri(Root + "release/" + Uri.EscapeDataString(mbid) + "?inc=recordings+artist-credits+release-groups&fmt=json");
        var answer = await GetCachedAsync("release:" + mbid, _tuning.EntityTtl, uri, intent, MusicBrainzParser.ParseRelease, cancellationToken).ConfigureAwait(false);
        return new(answer.Value, answer.FromCache, answer.Refresh);
    }

    /// <summary>
    /// Searches artists by name.
    /// </summary>
    /// <param name="name">
    /// The name.
    /// </param>
    /// <param name="intent">
    /// The purpose of the request.
    /// </param>
    /// <param name="cancellationToken">
    /// Gives up.
    /// </param>
    /// <returns>
    /// The artists in the order of MusicBrainz's score.
    /// </returns>
    public async Task<MbResult<IReadOnlyList<MbArtist>>> SearchArtistsAsync(string name, OutboundIntent intent, CancellationToken cancellationToken)
    {
        var uri = new Uri(Root + "artist?query=" + Uri.EscapeDataString("artist:" + Quote(name)) + "&limit=5&fmt=json");
        var answer = await GetCachedAsync("artist-search:" + NameNormalizer.Normalize(name), _tuning.SearchTtl, uri, intent, MusicBrainzParser.ParseArtistSearch, cancellationToken)
            .ConfigureAwait(false);
        return new(answer.Value ?? [], answer.FromCache, answer.Refresh);
    }

    /// <summary>
    /// Gets the artists of a remembered search by name, without asking the network.
    /// </summary>
    /// <param name="name">
    /// The name.
    /// </param>
    /// <param name="cancellationToken">
    /// Gives up.
    /// </param>
    /// <returns>
    /// The artists of the remembered answer; <see langword="null"/> when this search was never made.
    /// </returns>
    public async Task<IReadOnlyList<MbArtist>?> TryGetRememberedArtistsAsync(string name, CancellationToken cancellationToken = default)
    {
        var stored = await RememberedAsync(Provider, "artist-search:" + NameNormalizer.Normalize(name), MusicBrainzParser.ParseArtistSearch, cancellationToken).ConfigureAwait(false);
        return stored?.Value;
    }

    /// <summary>
    /// Lists all the release groups of an artist, page by page (100 per request).
    /// </summary>
    /// <param name="artistMbid">
    /// The MBID of the artist.
    /// </param>
    /// <param name="intent">
    /// The purpose of the request.
    /// </param>
    /// <param name="cancellationToken">
    /// Gives up.
    /// </param>
    /// <returns>
    /// The release groups; kept for seven days.
    /// </returns>
    public async Task<MbResult<IReadOnlyList<MbReleaseGroup>>> GetReleaseGroupsAsync(string artistMbid, OutboundIntent intent, CancellationToken cancellationToken)
    {
        await RememberedAsync(Provider, "release-groups:" + artistMbid, MusicBrainzParser.ParseReleaseGroupPage, cancellationToken).ConfigureAwait(false);
        var answer = await _cache.GetAsync(Provider, "release-groups:" + artistMbid, _tuning.ReleaseGroupsTtl,
            token => FetchReleaseGroupsAsync(artistMbid, intent, token), cancellationToken).ConfigureAwait(false);
        return new(MusicBrainzParser.ParseReleaseGroupPage(answer.Payload).Groups, answer.FromCache, answer.Refresh);
    }

    internal const string RelationsProvider = "mb-relations";
    internal const string RelationsQuery = "?inc=artist-rels+aliases&fmt=json";

    /// <summary>
    /// Asks for the groups, members and joint projects of an artist. The caller stores the answer together with what it makes of it.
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
    /// The relations, empty when MusicBrainz knows none, and the answer for <see cref="RelationsProvider"/>.
    /// </returns>
    internal async Task<(MbArtistDetails Details, string Answer)> LoadArtistRelationsAsync(string mbid, OutboundIntent intent,
        CancellationToken cancellationToken)
    {
        var uri = new Uri(Root + "artist/" + Uri.EscapeDataString(mbid) + RelationsQuery);

        // An automatic request is not repeated after a refusal: the next run asks again, and the saved relations stay.
        return await AskAsync(uri, intent, MusicBrainzParser.ParseArtistRelations, cancellationToken, intent.MayDispatch).ConfigureAwait(false)
            ?? (MusicBrainzParser.ParseArtistRelations(NoAnswer), NoAnswer);
    }

    private const string ArtistQueryStart = "?query=recording%3A%22";
    private const string ArtistQueryMiddle = "%22%20AND%20artist%3A%22";
    private const string ArtistQueryEnd = "%22&limit=10&fmt=json";

    /// <summary>
    /// Tells whether a query is the one of <see cref="FindArtistAsync"/>: a track and its artist, nothing else.
    /// </summary>
    /// <param name="query">
    /// The query of the address.
    /// </param>
    /// <returns>
    /// Whether it is.
    /// </returns>
    internal static bool IsArtistQuery(string query) => query.StartsWith(ArtistQueryStart, StringComparison.Ordinal) && query.EndsWith(ArtistQueryEnd, StringComparison.Ordinal) &&
        query.Length > ArtistQueryStart.Length + ArtistQueryEnd.Length &&
        query[ArtistQueryStart.Length..^ArtistQueryEnd.Length].Split(ArtistQueryMiddle) is [{ Length: > 0 } title, { Length: > 0 } artist] &&
        !title.Contains('&', StringComparison.Ordinal) && !artist.Contains('&', StringComparison.Ordinal);

    /// <summary>
    /// Looks for the recordings of an artist by the name and one track, to learn who the artist is. The caller keeps what it makes of the answer.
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
    /// The recordings, none when MusicBrainz knows nothing like it.
    /// </returns>
    internal async Task<IReadOnlyList<MbRecording>> FindArtistAsync(string artist, string title, OutboundIntent intent, CancellationToken cancellationToken)
    {
        var query = Uri.EscapeDataString("recording:" + Quote(title.Trim()) + " AND artist:" + Quote(artist.Trim()));
        return await AskAsync(new Uri(Root + "recording?query=" + query + "&limit=10&fmt=json"), intent, MusicBrainzParser.ParseRecordingSearch, cancellationToken, intent.MayDispatch)
            .ConfigureAwait(false) is { } found ? found.Value : [];
    }

    /// <summary>
    /// The name the credits are kept under in the cache of metadata answers.
    /// </summary>
    public const string CreditsProvider = "mb-credits";

    /// <summary>
    /// Reads the credits of a recording that are kept on the phone, without the network.
    /// </summary>
    /// <param name="mbid">
    /// The MBID of the recording.
    /// </param>
    /// <param name="cancellationToken">
    /// Gives up.
    /// </param>
    /// <returns>
    /// The credits with their age, or <see langword="null"/> when they were never loaded.
    /// </returns>
    public async Task<StoredCredits?> GetStoredCreditsAsync(string mbid, CancellationToken cancellationToken = default)
    {
        return await RememberedAsync(CreditsProvider, mbid, MusicBrainzCreditsParser.Parse, cancellationToken).ConfigureAwait(false) is { } stored
            ? new StoredCredits(stored.Value, stored.Answer.IsExpired(_time.GetUtcNow()))
            : null;
    }

    /// <summary>
    /// Asks MusicBrainz for the credits of a recording (the authors through its work, the performers with instruments and vocals, the
    /// producers and the engineers) and keeps the answer; credits that are kept stay until the new answer is stored.
    /// </summary>
    /// <param name="mbid">
    /// The MBID of the recording.
    /// </param>
    /// <param name="intent">
    /// The purpose of the request.
    /// </param>
    /// <param name="cancellationToken">
    /// Gives up.
    /// </param>
    /// <param name="automatic">
    /// The guard of an automatic request (see <see cref="MusicBrainzQueue.SendAsync"/>); <see langword="null"/> for the owner's request.
    /// </param>
    /// <returns>
    /// The credits; empty when MusicBrainz has none or does not know the recording.
    /// </returns>
    public async Task<MbRecordingCredits> LoadCreditsAsync(string mbid, OutboundIntent intent, CancellationToken cancellationToken, Func<bool>? automatic = null)
    {
        var uri = new Uri(Root + "recording/" + Uri.EscapeDataString(mbid) + "?inc=artist-rels+work-rels+work-level-rels+artist-credits&fmt=json");

        // A recording MusicBrainz does not know is remembered as one without credits, so it is not asked about on every look.
        var (credits, json) = await AskAsync(uri, intent, MusicBrainzCreditsParser.Parse, cancellationToken, automatic).ConfigureAwait(false)
            ?? (MusicBrainzCreditsParser.Parse(NoAnswer), NoAnswer);
        await _cache.PutAsync(CreditsProvider, mbid, json, _tuning.CreditsTtl, cancellationToken).ConfigureAwait(false);
        return credits;
    }

    internal async Task<(IReadOnlyList<MbReleaseGroup> Groups, int Total, bool Capped)> BrowseDiscographyAsync(
        string artistMbid, bool includeUnofficial, CancellationToken token, int? limit = null, OutboundIntent? intent = null)
    {
        var groups = new List<MbReleaseGroup>();
        var status = includeUnofficial ? "all" : "website-default";
        var total = 0;
        var pageSize = limit ?? 100;
        intent ??= OutboundIntent.ArtistDiscography;
        const int maxPages = 10;
        var capped = false;
        for (int pageNumber = 0, offset = 0; pageNumber < maxPages; pageNumber++)
        {
            var uri = new Uri(Root + $"release-group?artist={Uri.EscapeDataString(artistMbid)}&release-group-status={status}&limit={pageSize}&offset={offset}&fmt=json");
            try
            {
                var answer = await GetCachedAsync($"discography:{artistMbid}:{status}:{pageSize}:{offset}", _tuning.ReleaseGroupsTtl,
                    uri, intent, MusicBrainzParser.ParseReleaseGroupPage, token).ConfigureAwait(false);
                if (!answer.Found)
                    break;
                var page = answer.Value;
                total = page.Total;
                groups.AddRange(page.Groups);
                offset += page.Groups.Count;
                if (limit.HasValue || page.Groups.Count == 0 || offset >= total)
                    break;
                capped = pageNumber + 1 == maxPages;
            }
            catch (Exception ex) when (groups.Count > 0 && ex is MetadataUnavailableException)
            {
                _logger.LogInformation("The discography stopped at {Count} of {Total} releases.", groups.Count, total);
                break;
            }
        }

        return (groups.DistinctBy(g => g.Id).ToList(), total, capped);
    }

    /// <summary>
    /// Asks MusicBrainz again for the official release groups of an artist, whatever the cache holds, and keeps the pages where the
    /// discography reads them: the daily check of a followed artist, whose new releases then show in its discography too.
    /// </summary>
    /// <param name="artistMbid">
    /// The MBID of the artist.
    /// </param>
    /// <param name="intent">
    /// The purpose of the requests (the check of new releases).
    /// </param>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// The release groups; empty when MusicBrainz does not know the artist.
    /// </returns>
    /// <exception cref="MetadataUnavailableException">
    /// MusicBrainz did not answer, also after the repeats of a 503.
    /// </exception>
    internal async Task<IReadOnlyList<MbReleaseGroup>> BrowseReleaseGroupsAgainAsync(string artistMbid, OutboundIntent intent,
        CancellationToken token)
    {
        const int pageSize = 100;
        const int maxPages = 10;
        const string status = "website-default";
        var groups = new List<MbReleaseGroup>();
        for (int pageNumber = 0, offset = 0; pageNumber < maxPages; pageNumber++)
        {
            var uri = new Uri(Root + $"release-group?artist={Uri.EscapeDataString(artistMbid)}&release-group-status={status}&limit={pageSize}&offset={offset}&fmt=json");
            // The guard of the automatic check goes with the intent; a 503 is repeated by the queue.
            if (await AskAsync(uri, intent, MusicBrainzParser.ParseReleaseGroupPage, token).ConfigureAwait(false) is not var (page, json))
                break;
            await _cache.PutAsync(Provider, $"discography:{artistMbid}:{status}:{pageSize}:{offset}", json, _tuning.ReleaseGroupsTtl, token)
                .ConfigureAwait(false);
            groups.AddRange(page.Groups);
            offset += page.Groups.Count;
            if (page.Groups.Count == 0 || offset >= page.Total)
                break;
        }

        return groups.DistinctBy(g => g.Id).ToList();
    }

    /// <summary>
    /// Reads the official release groups of an artist the discography keeps on the phone, without the network.
    /// </summary>
    /// <param name="artistMbid">
    /// The MBID of the artist.
    /// </param>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <param name="allowPartial">
    /// Whether to return remembered pages even when the rest of the catalog has not been read.
    /// </param>
    /// <returns>
    /// The remembered groups, or <see langword="null"/> when the required pages are absent.
    /// </returns>
    internal async Task<IReadOnlyList<MbReleaseGroup>?> RememberedReleaseGroupsAsync(string artistMbid, CancellationToken token, bool allowPartial = false)
    {
        var groups = new List<MbReleaseGroup>();
        for (var offset = 0; ; )
        {
            if (await RememberedAsync(Provider, $"discography:{artistMbid}:website-default:100:{offset}", MusicBrainzParser.ParseReleaseGroupPage, token)
                .ConfigureAwait(false)
                is not { } stored)
                return allowPartial && groups.Count > 0 ? groups.DistinctBy(g => g.Id).ToList() : null;
            var page = stored.Value;
            groups.AddRange(page.Groups);
            offset += page.Groups.Count;
            if (page.Groups.Count == 0 || offset >= page.Total)
                return groups.DistinctBy(g => g.Id).ToList();
        }
    }

    internal async Task<IReadOnlyList<MbRelease>> BrowseEditionsAsync(string groupMbid, OutboundIntent intent, CancellationToken token)
    {
        var editions = new List<MbRelease>();
        for (var offset = 0; ; )
        {
            var uri = new Uri(Root + $"release?release-group={Uri.EscapeDataString(groupMbid)}&inc=media+recordings+artist-credits&limit=100&offset={offset}&fmt=json");
            var answer = await GetCachedAsync($"discography-editions:{groupMbid}:{offset}", _tuning.ReleaseGroupsTtl, uri,
                intent, MusicBrainzParser.ParseReleasePage, token).ConfigureAwait(false);
            if (!answer.Found)
                break;
            var (page, total) = answer.Value;
            editions.AddRange(page);
            offset += page.Count;
            if (page.Count == 0 || offset >= total)
                break;
        }

        return editions.DistinctBy(r => r.Id).ToList();
    }

    internal async Task<IReadOnlyList<MbRelease>> RememberedEditionsAsync(string groupMbid, CancellationToken token)
    {
        var editions = new List<MbRelease>();
        for (var offset = 0; ; )
        {
            var page = await RememberedAsync(Provider, $"discography-editions:{groupMbid}:{offset}", MusicBrainzParser.ParseReleasePage, token).ConfigureAwait(false);
            if (page is not { } remembered)
                break;
            var (releases, total) = remembered.Value;
            editions.AddRange(releases);
            offset += releases.Count;
            if (releases.Count == 0 || offset >= total)
                break;
        }

        return editions.DistinctBy(r => r.Id).ToList();
    }

    private async Task<string> FetchReleaseGroupsAsync(string artistMbid, OutboundIntent intent, CancellationToken cancellationToken)
    {
        var groups = new List<JsonElement>();
        var documents = new List<JsonDocument>();
        try
        {
            for (var offset = 0; ; )
            {
                var uri = new Uri(Root + "release-group?artist=" + Uri.EscapeDataString(artistMbid) + "&limit=100&offset=" + offset.ToString(CultureInfo.InvariantCulture) + "&fmt=json");
                if (await AskAsync(uri, intent, MusicBrainzParser.ParseReleaseGroupPage, cancellationToken).ConfigureAwait(false) is not var (page, json))
                {
                    break;
                }

                var document = JsonDocument.Parse(json);
                documents.Add(document);
                var count = document.RootElement.TryGetProperty("release-groups", out var list) && list.ValueKind == JsonValueKind.Array ? list.GetArrayLength() : 0;
                if (count > 0)
                {
                    groups.AddRange(list.EnumerateArray());
                }

                offset += count;
                if (count == 0 || offset >= page.Total)
                {
                    break;
                }
            }

            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream))
            {
                writer.WriteStartObject();
                writer.WriteNumber("release-group-count", groups.Count);
                writer.WriteStartArray("release-groups");
                foreach (var group in groups)
                {
                    group.WriteTo(writer);
                }

                writer.WriteEndArray();
                writer.WriteEndObject();
            }

            return Encoding.UTF8.GetString(stream.ToArray());
        }
        finally
        {
            foreach (var document in documents)
            {
                document.Dispose();
            }
        }
    }

    private async Task<(bool Found, T? Value, bool FromCache, Task? Refresh)> GetCachedAsync<T>(string key, TimeSpan ttl, Uri uri, OutboundIntent intent, Func<string, T> parse,
        CancellationToken cancellationToken)
    {
        try
        {
            await RememberedAsync(Provider, key, parse, cancellationToken).ConfigureAwait(false);
            var answer = await _cache.GetAsync(Provider, key, ttl,
                async token => (await AskAsync(uri, intent, parse, token).ConfigureAwait(false) ?? throw new NotFoundSignal()).Json, cancellationToken).ConfigureAwait(false);
            return (true, parse(answer.Payload), answer.FromCache, answer.Refresh);
        }
        catch (NotFoundSignal)
        {
            // MusicBrainz does not know it: nothing is cached, the caller sees no data.
            return (false, default, false, null);
        }
    }

    private sealed class NotFoundSignal : Exception;

    // What stands for the answer about something MusicBrainz does not know.
    private const string NoAnswer = "{}";

    private async Task<(T Value, string Json)?> AskAsync<T>(Uri uri, OutboundIntent intent, Func<string, T> parse, CancellationToken cancellationToken,
        Func<bool>? automatic = null)
    {
        using var response = await _queue.SendAsync(async token =>
        {
            // An automatic request asks its guard at every attempt, and the transport asks it again after the wait for its turn.
            PlaybackDeferredException.ThrowIfHeld(automatic);
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Options.Set(OutboundHttpClientFactory.Operation, intent);
            if (automatic is not null)
            {
                request.Options.Set(OutboundHttpClientFactory.MayAsk, automatic);
            }

            request.Headers.UserAgent.ParseAdd(_agent.Value);
            request.Headers.Accept.ParseAdd("application/json");
            return await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, token).ConfigureAwait(false);
        }, cancellationToken, repeat: automatic is null, intent.Repeats).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        if (response.StatusCode == HttpStatusCode.BadRequest)
        {
            _logger.LogWarning("MusicBrainz refused a query ({Path}).", uri.AbsolutePath);
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new MetadataUnavailableException("MusicBrainz answered " + (int)response.StatusCode + ".");
        }

        string body;
        try
        {
            body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException exception)
        {
            throw new MetadataUnavailableException("The answer of MusicBrainz was cut off.", exception);
        }

        // A page of something between the phone and the service is not an answer, nor is one of another build, and neither gets into the cache.
        return TryParse(body, parse, out var value) ? (value, body) : throw new MetadataUnavailableException("MusicBrainz answered something that cannot be read.");
    }

    private static bool TryParse<T>(string body, Func<string, T> parse, [MaybeNullWhen(false)] out T value)
    {
        value = default;
        if (!body.AsSpan().TrimStart().StartsWith('{'))
        {
            return false;
        }

        try
        {
            value = parse(body);
            return true;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            return false;
        }
    }

    // An earlier version kept whatever came: what cannot be read is forgotten, and asked for again.
    private async Task<(StoredAnswer Answer, T Value)?> RememberedAsync<T>(string provider, string key, Func<string, T> parse, CancellationToken token)
    {
        if (await _cache.TryGetAsync(provider, key, token).ConfigureAwait(false) is not { } stored)
        {
            return null;
        }

        if (TryParse(stored.Payload, parse, out var value))
        {
            return (stored, value);
        }

        await _cache.DeleteAsync(provider, key).ConfigureAwait(false);
        return null;
    }

    private static string Quote(string? value)
    {
        return "\"" + (value ?? string.Empty).Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
    }
}
