using System.Globalization;
using System.Net;
using System.Text;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Networking;

namespace PocketMusic.Core.Metadata.Lrclib;

/// <summary>
/// The thin client of LRCLIB: the lookup of the lyrics of a track by its tags, and the search that follows a lookup without an
/// answer. Every request goes through the outbound boundary as «Обогащение файла»; the answers are not cached here, their outcome
/// is stored with the recording.
/// </summary>
public sealed class LrclibClient
{
    /// <summary>
    /// The host of the service.
    /// </summary>
    public const string Host = "lrclib.net";

    private const string Root = "https://" + Host + "/api/";

    private readonly HttpClient _http;
    private readonly MetadataUserAgent _agent;
    private readonly MetadataTuning _tuning;
    private readonly TimeProvider _time;
    private readonly ILogger<LrclibClient> _logger;
    private long _resumeAt;

    /// <summary>
    /// Creates the client.
    /// </summary>
    /// <param name="http">
    /// A client made by <see cref="OutboundHttpClientFactory"/>, paced by <see cref="HostRequestSpacing"/>.
    /// </param>
    /// <param name="agent">
    /// The <c>User-Agent</c>.
    /// </param>
    /// <param name="tuning">
    /// The time-out and the tolerance of the duration.
    /// </param>
    /// <param name="time">
    /// The clock of the time-out.
    /// </param>
    /// <param name="logger">
    /// Log.
    /// </param>
    public LrclibClient(HttpClient http, MetadataUserAgent agent, MetadataTuning tuning, TimeProvider time, ILogger<LrclibClient> logger)
    {
        _http = http;
        _agent = agent;
        _tuning = tuning;
        _time = time;
        _logger = logger;
    }

    /// <summary>
    /// Looks for the lyrics of a track: the exact lookup first, then the search with the choice by duration.
    /// </summary>
    /// <param name="query">
    /// The track.
    /// </param>
    /// <param name="intent">
    /// The purpose of the request.
    /// </param>
    /// <param name="cancellationToken">
    /// Gives up.
    /// </param>
    /// <returns>
    /// What LRCLIB knows.
    /// </returns>
    /// <exception cref="MetadataUnavailableException">
    /// LRCLIB did not answer: no network, a time-out, or an answer 5xx or 429.
    /// </exception>
    /// <exception cref="OutboundServiceDisabledException">
    /// LRCLIB is switched off.
    /// </exception>
    /// <exception cref="PlaybackDeferredException">
    /// The guard of an automatic lookup said no before a request left: music plays.
    /// </exception>
    public Task<LyricsAnswer> FindAsync(LyricsQuery query, OutboundIntent intent, CancellationToken cancellationToken) =>
        FindAsync(query, intent, null, cancellationToken);

    /// <summary>
    /// Looks the lyrics of a track up, as <see cref="FindAsync(LyricsQuery, OutboundIntent, CancellationToken)"/>, with the guard
    /// of an automatic lookup asked again before each of its requests (the lookup, then the search).
    /// </summary>
    /// <param name="query">
    /// The track.
    /// </param>
    /// <param name="intent">
    /// The purpose of the request.
    /// </param>
    /// <param name="mayAsk">
    /// Tells whether an automatic request may go out now; <see langword="null"/> for a lookup the owner asked for.
    /// </param>
    /// <param name="cancellationToken">
    /// Gives up.
    /// </param>
    /// <returns>
    /// What LRCLIB knows.
    /// </returns>
    public async Task<LyricsAnswer> FindAsync(LyricsQuery query, OutboundIntent intent, Func<bool>? mayAsk, CancellationToken cancellationToken)
    {
        if (!query.HasNames)
        {
            return LyricsAnswer.None;
        }

        var get = new StringBuilder(Root).Append("get?artist_name=").Append(Uri.EscapeDataString(query.Artist.Trim()))
            .Append("&track_name=").Append(Uri.EscapeDataString(query.Title.Trim()));
        if (!string.IsNullOrWhiteSpace(query.Album))
        {
            get.Append("&album_name=").Append(Uri.EscapeDataString(query.Album.Trim()));
        }

        if (query.Seconds is { } seconds)
        {
            get.Append("&duration=").Append(seconds.ToString(CultureInfo.InvariantCulture));
        }

        if (await GetAsync(new Uri(get.ToString()), intent, mayAsk, cancellationToken).ConfigureAwait(false) is { } body)
        {
            // A body that is not a record is a broken answer: the track is asked about again later, it is not «текста нет».
            var record = LrclibParser.ParseRecord(body) ?? throw new MetadataUnavailableException("LRCLIB answered something that is not a record.");
            var answer = LrclibParser.Evaluate(record, query, _tuning.LyricsDurationTolerance);
            if (answer.Kind != LyricsAnswerKind.None)
            {
                return answer;
            }
        }

        // The lookup needs the album and the duration to match; the search finds the same recording on another edition.
        var search = new Uri(Root + "search?track_name=" + Uri.EscapeDataString(query.Title.Trim()) + "&artist_name=" + Uri.EscapeDataString(query.Artist.Trim()));
        return await GetAsync(search, intent, mayAsk, cancellationToken).ConfigureAwait(false) is { } list
            ? LrclibParser.Choose(LrclibParser.ParseSearch(list) ?? throw new MetadataUnavailableException("LRCLIB answered something that is not a list."),
                query, _tuning.LyricsDurationTolerance)
            : LyricsAnswer.None;
    }

    private async Task<string?> GetAsync(Uri uri, OutboundIntent intent, Func<bool>? mayAsk, CancellationToken cancellationToken)
    {
        try
        {
            await ResumeAsync(cancellationToken).ConfigureAwait(false);
            return await SendAsync(uri, intent, mayAsk, cancellationToken).ConfigureAwait(false);
        }
        catch (LimitedException limited)
        {
            // LRCLIB tells how long to wait, and the lookups of the other tracks wait too.
            Interlocked.Exchange(ref _resumeAt, (_time.GetUtcNow() + limited.Pause).ToUnixTimeMilliseconds());
            await ResumeAsync(cancellationToken).ConfigureAwait(false);
        }

        try
        {
            return await SendAsync(uri, intent, mayAsk, cancellationToken).ConfigureAwait(false);
        }
        catch (LimitedException limited)
        {
            throw new MetadataUnavailableException("LRCLIB asks to slow down.") { RetryAfter = limited.Pause };
        }
    }

    // A part of the pause is added, so that many phones do not come back in the same moment.
    private async Task ResumeAsync(CancellationToken cancellationToken)
    {
        if (DateTimeOffset.FromUnixTimeMilliseconds(Interlocked.Read(ref _resumeAt)) - _time.GetUtcNow() is var left && left > TimeSpan.Zero)
        {
            await Task.Delay(left * (1 + 0.3 * Random.Shared.NextDouble()), _time, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<string?> SendAsync(Uri uri, OutboundIntent intent, Func<bool>? mayAsk, CancellationToken cancellationToken)
    {
        PlaybackDeferredException.ThrowIfHeld(mayAsk);
        using var expiry = new CancellationTokenSource(_tuning.LyricsRequestTimeout, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, expiry.Token);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Options.Set(OutboundHttpClientFactory.Operation, intent);
            if (mayAsk is not null)
            {
                request.Options.Set(OutboundHttpClientFactory.MayAsk, mayAsk);
            }

            request.Headers.UserAgent.ParseAdd(_agent.Value);
            request.Headers.Accept.ParseAdd("application/json");
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, linked.Token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            var pause = response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable && response.Headers.RetryAfter is { } wait
                ? wait.Delta ?? wait.Date - _time.GetUtcNow() : null;
            if (pause <= _tuning.LyricsLongestWait)
            {
                throw new LimitedException(pause > TimeSpan.Zero ? pause.Value : TimeSpan.Zero);
            }

            // These say nothing about the lyrics of the track: it is asked about again later.
            if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.RequestTimeout
                || (int)response.StatusCode >= 500)
            {
                throw new MetadataUnavailableException("LRCLIB answered " + (int)response.StatusCode + ".") { RetryAfter = pause };
            }

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("LRCLIB refused a query ({Path}, {Status}).", uri.AbsolutePath, (int)response.StatusCode);
                return null;
            }

            return await response.Content.ReadAsStringAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MetadataUnavailableException("LRCLIB did not answer in time.");
        }
        catch (HttpRequestException exception)
        {
            throw new MetadataUnavailableException("LRCLIB could not be reached.", exception);
        }
    }

    /// <summary>
    /// LRCLIB asks for a pause that is short enough to be waited out.
    /// </summary>
    private sealed class LimitedException(TimeSpan pause) : Exception
    {
        public TimeSpan Pause => pause;
    }
}
