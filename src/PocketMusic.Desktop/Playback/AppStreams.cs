using System.Net;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.InternetRadio;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Podcasts;
using PocketMusic.Core.Preview;
using PocketMusic.Core.Recommendations.Fragments;
using PocketMusic.Core.Sources.Bandcamp;

namespace PocketMusic.Desktop.Playback;

/// <summary>
/// The server has refused to give a stream.
/// </summary>
/// <param name="status">
/// Its answer.
/// </param>
internal sealed class StreamRefusedException(HttpStatusCode status) : IOException($"HTTP {(int)status}")
{
    /// <summary>
    /// The answer.
    /// </summary>
    public HttpStatusCode Status => status;
}

/// <summary>
/// The streams of the network for the player: previews, stations and episodes. Every request, also a redirect, asks the permission
/// of its section first, and the player gets only the bytes.
/// </summary>
/// <param name="previews">
/// The permission of the previews.
/// </param>
/// <param name="radio">
/// The permission of the stations.
/// </param>
/// <param name="episodes">
/// The permission of the podcasts.
/// </param>
/// <param name="bandcamp">
/// The client whose media go through the boundary of the network.
/// </param>
/// <param name="logger">
/// The log.
/// </param>
/// <param name="transport">
/// Sends the requests; <c>null</c> is the network.
/// </param>
internal sealed class AppStreams(PreviewStreamGuard previews, RadioStreamGuard radio, EpisodeStream episodes, BandcampClient bandcamp, ILogger<AppStreams> logger,
    HttpMessageHandler? transport = null)
    : IStreamOpener, IDisposable
{
    /// <summary>
    /// The scheme of the addresses the player asks the app about.
    /// </summary>
    public const string Scheme = "pocketmusic";

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Func<NetworkSource>> _known = [];
    private readonly List<NetworkSource> _given = [];
    // The address of a video is looked for by yt-dlp, which has its own limits; this one only ends a wait for nothing.
    private static readonly TimeSpan VideoLimit = TimeSpan.FromSeconds(90);
    private readonly HttpClient _http = new(transport ?? new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(15),
    })
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };

    private EpisodeStream.Ticket? _episode;
    private int _number;

    /// <summary>
    /// Why the last stream could not be opened.
    /// </summary>
    public PlaybackIssue? LastIssue { get; private set; }

    /// <inheritdoc />
    public VideoFailure? EpisodeFailure => _episode?.Failure;

    /// <inheritdoc />
    public bool HasEpisodeChanged => _episode?.HasChanged == true;

    /// <summary>
    /// Hears a block with the name of a song and the number of the stream it came with.
    /// </summary>
    public Action<byte[], long>? RadioBlock { get; set; }

    /// <summary>
    /// Finds the stream the player asks for.
    /// </summary>
    /// <param name="address">
    /// The address one of the methods below gave out.
    /// </param>
    /// <returns>
    /// The stream, or <c>null</c> when it is not known any more.
    /// </returns>
    public NetworkSource? Find(string address)
    {
        lock (_gate)
        {
            if (!_known.TryGetValue(address, out var make))
                return null;
            var source = make();
            _given.Add(source);
            return source;
        }
    }

    /// <inheritdoc />
    public string Preview(PreviewItem item)
    {
        if (PreviewStreamPolicy.IsBandcamp(item.StreamUrl))
            return Register(() => new((position, _) => OpenBandcampAsync(item.StreamUrl, position), seekable: true) { Late = OnLate });
        var request = new Requests(previews.Allows, _ => 0, (_, _) => { });
        return Register(() => item.Hls
            ? new((_, token) => OpenPartsAsync(item, request, token), seekable: false) { Late = OnLate }
            : new((position, token) => OpenAsync(new(item.StreamUrl), position, item.Headers, request, token), seekable: true) { Late = OnLate });
    }

    /// <inheritdoc />
    public string? Episode(Episode episode)
    {
        _episode?.Close();
        _episode = episodes.Open(episode);
        if (_episode is not { } ticket)
            return null;
        var request = new Requests(ticket.Allows, ticket.Begin, ticket.Opened);
        if (episode.Video is not null)
            return Register(() => new((position, token) => OpenVideoAsync(ticket, position, request, token), seekable: true, VideoLimit) { Late = OnLate });
        return Register(() => new((position, token) => OpenAsync(episode.Audio, position, NoHeaders, request, token), seekable: true) { Late = OnLate });
    }

    /// <inheritdoc />
    public string Station(RadioStation station, long generation)
    {
        // The ticket of the station that is open now: a later one belongs to another stream.
        var ticket = radio.Ticket;
        var request = ticket is null
            ? new Requests((_, _) => false, _ => -1, (_, _) => { })
            : new Requests(ticket.Allows, ticket.Begin, ticket.Opened);
        return Register(() => new((_, token) => OpenStationAsync(station, generation, request, token), seekable: false) { Late = OnLate });
    }

    /// <summary>
    /// Asks for the bytes of a track outside the collection. What becomes of it is no matter of the previews, stations and episodes.
    /// </summary>
    /// <param name="stream">
    /// The stream.
    /// </param>
    /// <param name="position">
    /// The first byte.
    /// </param>
    /// <param name="allows">
    /// Whether a request to an address may leave.
    /// </param>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// The open answer.
    /// </returns>
    public Task<OpenBody> OpenTrackAsync(NetworkStream stream, long position, Func<string, bool> allows, CancellationToken token) =>
        // The search for the address stands in the journal for all requests of the track.
        OpenAsync(new(stream.Url), position, stream.Headers, new((address, _) => allows(address), _ => 0, (_, _) => { }, IsTrack: true), token);

    /// <inheritdoc />
    public void Close()
    {
        _episode?.Close();
        _episode = null;
        Forget();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Forget();
        _http.Dispose();
    }

    private static readonly IReadOnlyDictionary<string, string> NoHeaders = new Dictionary<string, string>();

    private string Register(Func<NetworkSource> make)
    {
        // One stream plays at a time: the addresses given out before are of no use.
        Forget();
        LastIssue = null;
        lock (_gate)
        {
            var address = $"{Scheme}://stream/{++_number}";
            _known[address] = make;
            return address;
        }
    }

    // Also ends the ones that are still being opened: the player waits for them and does nothing else meanwhile.
    private void Forget()
    {
        NetworkSource[] given;
        lock (_gate)
        {
            _known.Clear();
            given = [.. _given];
            _given.Clear();
        }

        foreach (var source in given)
            source.Cancel();
    }

    private void OnLate()
    {
        LastIssue = PlaybackIssue.NetworkLost;
        logger.LogInformation("A stream could not be opened: no answer in time.");
    }

    private async Task<OpenBody> OpenBandcampAsync(string address, long position)
    {
        var stream = new BandcampPreviewStream(bandcamp);
        var length = await stream.OpenAsync(address, position, -1).ConfigureAwait(false);
        if (length < -1)
        {
            stream.Dispose();
            throw Fail(PreviewStreamPolicy.BandcampHttpFailure((int)-length), $"HTTP {-length}");
        }

        return new(new BandcampBody(stream), length < 0 ? null : position + length);
    }

    private async Task<OpenBody> OpenAsync(Uri address, long position, IReadOnlyDictionary<string, string> headers, Requests requests, CancellationToken token)
    {
        var response = await SendAsync(address, position, headers, requests, token).ConfigureAwait(false);
        if (position > 0 && (response.StatusCode != HttpStatusCode.PartialContent || response.Content.Headers.ContentRange?.From != position))
        {
            response.Dispose();
            throw Fail(PlaybackIssue.DecodeFailed, "the server ignores the position", requests);
        }

        var length = response.Content.Headers.ContentRange?.Length ?? response.Content.Headers.ContentLength + position;
        return new(await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false), length);
    }

    // The address answers for a few hours and in one network only: it is asked for at every opening, and once more when the servers refuse it.
    private async Task<OpenBody> OpenVideoAsync(EpisodeStream.Ticket ticket, long position, Requests requests, CancellationToken token)
    {
        var (address, headers) = FindVideo(ticket, null);
        try
        {
            return await OpenAsync(address, position, headers, requests, token).ConfigureAwait(false);
        }
        catch (StreamRefusedException refused) when (refused.Status is HttpStatusCode.Forbidden or HttpStatusCode.Gone)
        {
            LastIssue = null;
            (address, headers) = FindVideo(ticket, address.OriginalString);
            return await OpenAsync(address, position, headers, requests, token).ConfigureAwait(false);
        }
    }

    private (Uri Address, IReadOnlyDictionary<string, string> Headers) FindVideo(EpisodeStream.Ticket ticket, string? refused)
    {
        var found = ticket.Find(refused) ?? throw Fail(PlaybackIssue.DecodeFailed, "the video has no audio to play");
        if (found.Length == 0)
            throw Fail(PlaybackIssue.NetworkLost, "the address of the audio was not found");
        return (new(found[0]), found.Skip(1).Chunk(2).ToDictionary(pair => pair[0], pair => pair[1]));
    }

    private async Task<OpenBody> OpenStationAsync(RadioStation station, long generation, Requests requests, CancellationToken token)
    {
        if (station.Hls)
            throw Fail(PlaybackIssue.StationRefused, "a live HLS stream");
        var response = await SendAsync(new(station.StreamUrl), 0, new Dictionary<string, string> { ["Icy-MetaData"] = "1" }, requests, token).ConfigureAwait(false);
        var body = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var interval = response.Headers.TryGetValues("icy-metaint", out var values) && int.TryParse(values.First(), out var bytes) ? bytes : 0;
        return new(interval > 0 ? new IcyStream(body, interval, block => RadioBlock?.Invoke(block, generation)) : body, null);
    }

    private async Task<OpenBody> OpenPartsAsync(PreviewItem item, Requests requests, CancellationToken token)
    {
        var address = new Uri(item.StreamUrl);
        for (var depth = 0; depth < 2; depth++)
        {
            using var response = await SendAsync(address, 0, item.Headers, requests, token).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            HlsPlaylist playlist;
            try
            {
                playlist = HlsPlaylist.Parse(text, address);
            }
            catch (Exception exception) when (exception is InvalidDataException or NotSupportedException or UriFormatException)
            {
                break;
            }

            if (playlist.Segments.Count > 0)
            {
                return new(new PartsStream(playlist.Whole, async (part, stop) =>
                {
                    var answer = await SendAsync(part, 0, item.Headers, requests, stop).ConfigureAwait(false);
                    return await answer.Content.ReadAsStreamAsync(stop).ConfigureAwait(false);
                }), null);
            }

            if (playlist.Variant is not { } variant)
                break;
            address = variant;
        }

        throw Fail(PlaybackIssue.DecodeFailed, "an unknown playlist");
    }

    private async Task<HttpResponseMessage> SendAsync(Uri address, long position, IReadOnlyDictionary<string, string> headers, Requests requests,
        CancellationToken token)
    {
        // One row of the journal for the request and its redirects.
        var attempt = requests.Allows(address.AbsoluteUri, false) ? requests.Begin(address.AbsoluteUri) : -1;
        if (attempt < 0)
            throw Fail(PlaybackIssue.StationRefused, "the address is not permitted", requests);
        for (var hop = 0; hop < 5; hop++)
        {
            if (hop > 0 && !requests.Allows(address.AbsoluteUri, true))
            {
                requests.Opened(attempt, false);
                throw Fail(PlaybackIssue.StationRefused, "the redirect is not permitted", requests);
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            foreach (var (name, value) in headers)
                request.Headers.TryAddWithoutValidation(name, value);
            if (position > 0)
                request.Headers.Range = new(position, null);
            HttpResponseMessage response;
            try
            {
                response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                requests.Opened(attempt, false);
                throw;
            }
            catch (HttpRequestException exception)
            {
                requests.Opened(attempt, false);
                throw Fail(exception.HttpRequestError is HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError
                    ? PlaybackIssue.NetworkLost : PlaybackIssue.DecodeFailed, exception.HttpRequestError.ToString(), requests);
            }

            if (response.IsSuccessStatusCode)
            {
                requests.Opened(attempt, true);
                return response;
            }

            using (response)
            {
                if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } location)
                {
                    address = new Uri(address, location);
                    continue;
                }

                requests.Opened(attempt, false);
                if (!requests.IsTrack)
                    LastIssue = (int)response.StatusCode is >= 400 and < 500 ? PlaybackIssue.StreamExpired : PlaybackIssue.DecodeFailed;
                logger.LogInformation($"A stream could not be opened: HTTP {(int)response.StatusCode}.");
                throw new StreamRefusedException(response.StatusCode);
            }
        }

        requests.Opened(attempt, false);
        throw Fail(PlaybackIssue.DecodeFailed, "too many redirects", requests);
    }

    private IOException Fail(PlaybackIssue issue, string reason, Requests? requests = null)
    {
        if (requests is not { IsTrack: true })
            LastIssue = issue;
        logger.LogInformation($"A stream could not be opened: {reason}.");
        return new(reason);
    }

    private sealed record Requests(Func<string, bool, bool> Allows, Func<string, long> Begin, Action<long, bool> Opened, bool IsTrack = false);

    /// <summary>
    /// The parts of one recording as one stream.
    /// </summary>
    private sealed class PartsStream(IReadOnlyList<Uri> parts, Func<Uri, CancellationToken, Task<Stream>> open) : ForwardStream
    {
        private int _next;
        private Stream? _part;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            while (true)
            {
                if (_part is null)
                {
                    if (_next >= parts.Count)
                        return 0;
                    _part = await open(parts[_next++], cancellationToken).ConfigureAwait(false);
                }

                var read = await _part.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (read > 0)
                    return read;
                await _part.DisposeAsync().ConfigureAwait(false);
                _part = null;
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                _part?.Dispose();
            base.Dispose(disposing);
        }
    }

    private sealed class BandcampBody(BandcampPreviewStream source) : ForwardStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Math.Max(0, await source.ReadAsync(buffer).WaitAsync(cancellationToken).ConfigureAwait(false));

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                source.Dispose();
            base.Dispose(disposing);
        }
    }
}
