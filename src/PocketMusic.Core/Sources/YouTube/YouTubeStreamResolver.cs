using System.Net;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Extractor;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Networking;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Preview;
using PocketMusic.Core.Search.Online;

namespace PocketMusic.Core.Sources.YouTube;

/// <summary>
/// Resolves the address of the audio stream of a YouTube Music copy with yt-dlp. The full resolution takes seconds, so the interface shows
/// the wait and the music that plays is not interrupted; the stream is not saved as a file.
/// </summary>
/// <param name="runtime">
/// The extractor runtime.
/// </param>
/// <param name="directories">
/// The folders of the app.
/// </param>
/// <param name="http">
/// The outbound clients: the address is checked with a request through the boundary, so the registry decides on every redirect.
/// </param>
/// <param name="decorate">
/// Wraps the transport (a test seam).
/// </param>
/// <param name="music">
/// The client of the search of YouTube Music: it asks the player of the source for the address of a track the owner waits for, before yt-dlp.
/// <see langword="null"/> leaves every address to yt-dlp.
/// </param>
/// <param name="timeline">
/// Measures the start of a preview, or <see langword="null"/>.
/// </param>
/// <param name="clock">
/// Measures the waits for a fresh address; the system clock when <see langword="null"/>.
/// </param>
/// <param name="logger">
/// The log, or <see langword="null"/>.
/// </param>
public sealed class YouTubeStreamResolver(IExtractorRuntime runtime, IAppDirectories directories, OutboundHttpClientFactory http,
    Func<HttpMessageHandler, HttpMessageHandler>? decorate = null, YouTubeMusicClient? music = null, NetworkTracks.NetworkStartTimeline? timeline = null,
    TimeProvider? clock = null, ILogger<YouTubeStreamResolver>? logger = null)
    : IPreviewStreamResolver, NetworkTracks.INetworkStreamSource
{
    /// <summary>
    /// How long a fresh address of yt-dlp may be refused before it counts as refused, at the least. YouTube refuses an address of its TV
    /// client for a few seconds after it gave it out; QuickJS took longer than that to solve its challenges, V8 does not.
    /// </summary>
    internal static readonly TimeSpan FreshRefusal = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How long past the moment its format becomes available (<c>available_at</c> of yt-dlp: the end of the advertisement the player would
    /// show first) a fresh address may still be refused. YouTube answers an address before that moment as a rule.
    /// </summary>
    internal static readonly TimeSpan AvailabilityGrace = TimeSpan.FromSeconds(2);

    /// <summary>
    /// The longest the check of a fresh address waits for its format to become available, the grace included.
    /// </summary>
    internal static readonly TimeSpan LongestAvailability = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long the check of a refused fresh address waits before it asks again.
    /// </summary>
    internal static readonly TimeSpan RefusalStep = TimeSpan.FromSeconds(1);

    /// <summary>
    /// The least time a check of a refused address is given; when less is left of the wait, the refusal counts.
    /// </summary>
    internal static readonly TimeSpan ShortestCheck = TimeSpan.FromSeconds(1);

    /// <summary>
    /// How long one check of an address may take.
    /// </summary>
    internal static readonly TimeSpan CheckPatience = TimeSpan.FromSeconds(15);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>
    /// How long the direct request may take before yt-dlp is asked instead.
    /// </summary>
    internal static readonly TimeSpan FastPatience = TimeSpan.FromSeconds(3);

    // Nobody waits, and yt-dlp costs the phone half a minute of its processor.
    private static readonly TimeSpan QuietPatience = TimeSpan.FromSeconds(20);

    /// <summary>
    /// The selector of the format: Opus first, then AAC in M4A; E-AC-3 and other formats that Media3 may not decode are never taken.
    /// </summary>
    public const string FormatSelector = "bestaudio[acodec=opus]/bestaudio[acodec^=mp4a]/bestaudio[ext=m4a]";

    /// <summary>
    /// Builds the arguments of the resolution.
    /// </summary>
    /// <param name="url">
    /// The address of the copy.
    /// </param>
    /// <returns>
    /// The arguments for yt-dlp.
    /// </returns>
    public static IReadOnlyList<string> Arguments(string url) => Arguments(url, FormatSelector);

    private static IReadOnlyList<string> Arguments(string url, string selector) =>
        ["--no-playlist", "--no-warnings", "-f", selector, "--print", "%(.{webpage_url,url,http_headers,available_at})j", "--", url];

    /// <summary>
    /// Reads the line that yt-dlp printed.
    /// </summary>
    /// <param name="json">
    /// The JSON with the address and the headers.
    /// </param>
    /// <param name="copy">
    /// The copy.
    /// </param>
    /// <returns>
    /// The stream; <see langword="null"/> when the line has no address.
    /// </returns>
    public static PreviewItem? Parse(string json, NormalizedCopy copy)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("url", out var url) || url.GetString() is not { Length: > 0 } address
            || !PreviewStreamPolicy.IsAllowed(address))
            return null;
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (doc.RootElement.TryGetProperty("http_headers", out var map) && map.ValueKind == JsonValueKind.Object)
        {
            foreach (var header in map.EnumerateObject())
            {
                if (header.Value.GetString() is { } value && !header.Name.Equals("Cookie", StringComparison.OrdinalIgnoreCase))
                    headers[header.Name] = value;
            }
        }

        return new PreviewItem(copy.Ref, address, headers, copy.Title, copy.Artists.Count > 0 ? string.Join(", ", copy.Artists) : null, copy.Raw.DurationMs);
    }

    /// <summary>
    /// Reads from the line that yt-dlp printed the moment its format becomes available: the end of the advertisement the player would show
    /// first. Until about then YouTube may refuse the address.
    /// </summary>
    /// <param name="json">
    /// The JSON with the address.
    /// </param>
    /// <returns>
    /// The moment; <see langword="null"/> when the line does not tell.
    /// </returns>
    internal static DateTimeOffset? AvailableAt(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.TryGetProperty("available_at", out var at) && at.ValueKind == JsonValueKind.Number && at.TryGetDouble(out var seconds)
            && seconds is > 0 and < 1e11 ? DateTimeOffset.FromUnixTimeMilliseconds((long)(seconds * 1000)) : null;
    }

    /// <summary>
    /// The smallest whole size of the audio behind a direct address: less is not a track.
    /// </summary>
    internal const long MinimumAudioBytes = 32 * 1024;

    /// <summary>
    /// Resolves the stream of a preview the owner started: its requests go first in the queue of the source.
    /// </summary>
    public Task<PreviewItem> ResolveAsync(NormalizedCopy copy, CancellationToken token) =>
        ResolveAsync(copy, OutboundIntent.StartedPreview(timeline is null ? null : stage => timeline.Mark(copy.Ref, stage)), FormatSelector, token);

    /// <inheritdoc />
    public async Task<PreviewItem> ResolveAsync(NormalizedCopy copy, OutboundIntent intent, string selector, CancellationToken token, string? known = null)
    {
        var provider = copy.Raw.Source == "YouTube" ? OutboundProvider.YouTube : OutboundProvider.YouTubeMusic;
        // The owner waits for the whole lookup: background work of the source stays behind it between its requests too.
        using var hold = intent.Interactive ? http.Turns.EnterInteractive(provider) : null;
        if (await TryFastAsync(copy, intent, known, token).ConfigureAwait(false) is { } fast)
        {
            // The line of the journal is a success only once the direct address proved to be audio.
            await http.ConfirmAsync(intent, provider).ConfigureAwait(false);
            return fast;
        }

        // The extractions below learn how to solve their JavaScript challenges here, and tell whether V8 solved them.
        var solving = new ChallengeSolving { Patient = intent.Patient };
        ChallengeSolving.Current = solving;
        var checks = new Checks();
        try
        {
            try
            {
                var item = await ExtractAsync(copy, intent, provider, selector, checks, token).ConfigureAwait(false);
                solving.AcceptV8();
                return item;
            }
            catch (HttpRequestException exception) when (exception.StatusCode == HttpStatusCode.Forbidden && checks.GaveUp && solving.SolvedByV8
                && !token.IsCancellationRequested)
            {
                // A wrong answer of V8 must not make a track unplayable: QuickJS solves the challenges of one more extraction, without what
                // yt-dlp kept of the answers of V8 in its cache, and V8 is charged.
                logger?.LogInformation("The address from an extraction V8 solved stayed refused; QuickJS solves the next one.");
                solving.RejectV8();
                ChallengeSolving.Current = new ChallengeSolving { WithoutV8 = true };
                checks.GaveUp = false;
                return await ExtractAsync(copy, intent, provider, selector, checks, token, afresh: true).ConfigureAwait(false);
            }
        }
        catch (Exception) when (checks.GaveUp && !token.IsCancellationRequested)
        {
            // Every check of the address was tentative: the line of the media servers fails once the resolution gives the address up.
            await http.FailAsync(intent, MediaServers).ConfigureAwait(false);
            throw;
        }
    }

    // The media servers of YouTube answer on the line of YouTube Music (OutboundRegistry).
    private const OutboundProvider MediaServers = OutboundProvider.YouTubeMusic;

    private async Task<PreviewItem> ExtractAsync(NormalizedCopy copy, OutboundIntent intent, OutboundProvider provider, string selector, Checks checks,
        CancellationToken token, bool afresh = false)
    {
        var staging = Path.Combine(directories.StagingDirectory, "preview");
        Directory.CreateDirectory(staging);
        // Afresh, the extraction keeps away from the cache of yt-dlp, so that no answer of V8 kept there is used.
        IReadOnlyList<string> args = afresh ? ["--no-cache-dir", .. Arguments(NetworkDownloads.UrlOf(copy.Raw), selector)]
            : Arguments(NetworkDownloads.UrlOf(copy.Raw), selector);
        string? error = null;
        try
        {
            await foreach (var line in runtime.RunAsync(intent, provider, args, staging, runtime.ActiveVersion.Id, token).ConfigureAwait(false))
            {
                if (line.Stream == ExtractorStream.Stdout && line.Text.StartsWith('{') && Parse(line.Text, copy) is { } item)
                    return await VerifyFreshAsync(item with { Origin = "yt-dlp" }, AvailableAt(line.Text), intent, checks, token).ConfigureAwait(false);
                if (line.Text.StartsWith("ERROR:", StringComparison.Ordinal))
                    error = line.Text;
            }
        }
        catch (ExtractorProcessException exception) when (error is not null)
        {
            // Whoever waits for the audio may tell why there is none.
            throw new ExtractorProcessException(exception.ExitCode) { Error = error };
        }

        throw new InvalidOperationException("yt-dlp printed no stream address.");
    }

    // An address yt-dlp has just given out may be refused for a moment: up to when its format becomes available, and for a few seconds at
    // the least. It is asked again until then, on a clock that counts the checks too, each given no more than the time left.
    private async Task<PreviewItem> VerifyFreshAsync(PreviewItem item, DateTimeOffset? availableAt, OutboundIntent intent, Checks checks,
        CancellationToken token)
    {
        var started = _clock.GetTimestamp();
        var wait = FreshRefusal;
        if (availableAt is { } available)
            wait = Max(wait, Min(available - _clock.GetUtcNow() + AvailabilityGrace, LongestAvailability));
        HttpRequestException? refusal = null;
        try
        {
            while (true)
            {
                var patience = CheckPatience;
                if (refusal is not null)
                {
                    var left = wait - _clock.GetElapsedTime(started);
                    if (left < ShortestCheck)
                        ExceptionDispatchInfo.Throw(refusal);
                    patience = Min(patience, left);
                }

                try
                {
                    var verified = await VerifyAsync(item, intent, patience, token).ConfigureAwait(false);
                    if (refusal is not null)
                    {
                        logger?.LogInformation("A fresh address of yt-dlp answered after {Seconds:0.#} s of refusals.",
                            _clock.GetElapsedTime(started).TotalSeconds);
                    }

                    await http.ConfirmAsync(intent, MediaServers).ConfigureAwait(false);
                    return verified;
                }
                catch (HttpRequestException exception) when (exception.StatusCode == HttpStatusCode.Forbidden)
                {
                    refusal = exception;
                }
                catch (OperationCanceledException) when (refusal is not null && !token.IsCancellationRequested)
                {
                    // The wait ran out while the address was asked again: the refusal stands.
                }

                token.ThrowIfCancellationRequested();
                if (wait - _clock.GetElapsedTime(started) < RefusalStep + ShortestCheck)
                    ExceptionDispatchInfo.Throw(refusal);
                await Task.Delay(RefusalStep, _clock, token).ConfigureAwait(false);
            }
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            checks.GaveUp = true;
            throw;
        }
    }

    private static TimeSpan Min(TimeSpan one, TimeSpan other) => one < other ? one : other;

    private static TimeSpan Max(TimeSpan one, TimeSpan other) => one > other ? one : other;

    // Whether the checks of an address gave it up; they are tentative, so the resolution tells the journal.
    private sealed class Checks
    {
        public bool GaveUp { get; set; }
    }

    /// <summary>
    /// Whether the address of a copy is first asked of the player of YouTube Music: a track of YouTube Music the owner waits for, under the
    /// operation of a network track or of a preview. Automatic work keeps to yt-dlp.
    /// </summary>
    /// <param name="copy">
    /// The copy.
    /// </param>
    /// <param name="intent">
    /// The operation of the requests.
    /// </param>
    /// <returns>
    /// <see langword="true"/> for the direct request.
    /// </returns>
    internal bool TakesFastPath(NormalizedCopy copy, OutboundIntent intent) =>
        music is not null && (intent.Operation == OutboundOperation.NetworkTrackStream || intent.Operation == OutboundOperation.Preview && intent.Interactive && OutboundIntent.CurrentAutomatic is null) &&
        copy.Raw.Source == "YouTubeMusic" && YouTubeMusicStreamFast.IsVideoId(copy.Raw.Id);

    // One request of the client and the operation of the search: the direct address of the audio, checked the way an address of yt-dlp is.
    // Whatever fails leaves the address to yt-dlp within the patience of the player.
    private async Task<PreviewItem?> TryFastAsync(NormalizedCopy copy, OutboundIntent intent, string? known, CancellationToken token)
    {
        if (!TakesFastPath(copy, intent))
            return null;
        try
        {
            using var patience = CancellationTokenSource.CreateLinkedTokenSource(token);
            patience.CancelAfter(intent.Interactive ? FastPatience : QuietPatience);
            string? address;
            using (var answer = await music!.PostAsync("player", "videoId", copy.Raw.Id, intent, patience.Token, tentative: true).ConfigureAwait(false))
                address = YouTubeMusicStreamFast.Address(answer.RootElement, known, ahead: !intent.Interactive);
            if (address is null || !PreviewStreamPolicy.IsAllowed(address))
                return null;
            var item = new PreviewItem(copy.Ref, address, new Dictionary<string, string>(), copy.Title,
                copy.Artists.Count > 0 ? string.Join(", ", copy.Artists) : null, copy.Raw.DurationMs) { Origin = YouTubeMusicStreamFast.Origin };
            return await VerifyAsync(item, intent, CheckPatience, patience.Token, audio: true).ConfigureAwait(false);
        }
        catch (Exception exception) when (!token.IsCancellationRequested && exception is HttpRequestException or OperationCanceledException or JsonException
            or InvalidOperationException or SourceRateLimitException)
        {
            return null;
        }
    }

    // The player opens the address itself, so the address is first fetched (one byte) through the outbound boundary: the registry
    // allows the media servers only, follows a redirect only inside them, and the player then gets the address that answered. The check is
    // tentative: its caller confirms the line of the journal once the address proved usable.
    private async Task<PreviewItem> VerifyAsync(PreviewItem item, OutboundIntent intent, TimeSpan patience, CancellationToken token, bool audio = false)
    {
        using var client = decorate is null ? http.CreateClient() : http.CreateClient(decorate);
        using var timeout = new CancellationTokenSource(patience, _clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, timeout.Token);
        using var request = new HttpRequestMessage(HttpMethod.Get, item.StreamUrl);
        request.Options.Set(OutboundHttpClientFactory.Operation, intent);
        request.Options.Set(OutboundHttpClientFactory.Tentative, true);
        foreach (var header in item.Headers)
        {
            if (header.Key is not ("Host" or "Range" or "Cookie" or "Authorization"))
                request.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 0);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var final = response.RequestMessage?.RequestUri?.AbsoluteUri ?? item.StreamUrl;
        if (!PreviewStreamPolicy.IsAllowed(final))
            throw new InvalidOperationException("The stream moved outside the media servers.");
        if (audio && !IsAudio(response))
            throw new InvalidOperationException("The direct address answered without audio.");
        return item with { StreamUrl = final };
    }

    // The direct address is taken only when its answer is audio of a real length: a server may answer 2xx with a page or with nothing.
    private static bool IsAudio(HttpResponseMessage response)
    {
        var headers = response.Content.Headers;
        var size = headers.ContentRange?.Length ?? (response.StatusCode == System.Net.HttpStatusCode.OK ? headers.ContentLength : null);
        return headers.ContentType?.MediaType?.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) == true && size >= MinimumAudioBytes;
    }
}
