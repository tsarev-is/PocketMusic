using System.Text;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Networking;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.InternetRadio;

/// <summary>
/// What became of a link in «Добавить по ссылке».
/// </summary>
public enum RadioLinkOutcome
{
    /// <summary>
    /// The station is among the favourites.
    /// </summary>
    Added,

    /// <summary>
    /// The text is not an <c>http</c> or <c>https</c> address.
    /// </summary>
    NotAddress,

    /// <summary>
    /// «По этой ссылке нет радиопотока»: the address answered, but with no sound.
    /// </summary>
    NoStream,

    /// <summary>
    /// The consent «Интернет-радио» is not given; nothing was sent.
    /// </summary>
    NoConsent,

    /// <summary>
    /// The server did not answer.
    /// </summary>
    Unreachable,

    /// <summary>
    /// «Радио только по Wi-Fi» is on and the phone is not on Wi-Fi: nothing was sent («Изменить»).
    /// </summary>
    WifiOnly,
}

/// <summary>
/// The result of «Добавить по ссылке».
/// </summary>
/// <param name="Outcome">
/// What happened.
/// </param>
/// <param name="Station">
/// The added station.
/// </param>
public sealed record RadioLinkResult(RadioLinkOutcome Outcome, RadioStation? Station = null);

/// <summary>
/// «Добавить по ссылке»: a playlist <c>.pls</c>, <c>.m3u</c> or <c>.m3u8</c> gives its first stream. The stream must
/// answer with sound a player decodes (its first bytes are checked; of an HLS stream, its first segment), and only then the station is
/// added to the favourites. The requests are those of «Поток радиостанции», to the servers of that link only, under «Радио только по
/// Wi-Fi»; a withdrawal of the consent stops them, also while an answer is read.
/// </summary>
/// <param name="http">
/// A client of <see cref="OutboundHttpClientFactory"/>.
/// </param>
/// <param name="services">
/// The consent and the allowed addresses.
/// </param>
/// <param name="stations">
/// The favourite stations.
/// </param>
/// <param name="logger">
/// The log.
/// </param>
/// <param name="settings">
/// The settings of the app, with «Радио только по Wi-Fi».
/// </param>
public sealed class RadioLinkCheck(HttpClient http, ExternalServices services, RadioStations stations, ILogger<RadioLinkCheck> logger,
    IAppSettings? settings = null)
{
    private const int HeadBytes = 16 * 1024;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Checks the link and adds its station to the favourites.
    /// </summary>
    /// <param name="link">
    /// The pasted address.
    /// </param>
    /// <param name="name">
    /// The name the owner gave; the name of the server when it is empty.
    /// </param>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// What happened, with the station when it was added.
    /// </returns>
    public async Task<RadioLinkResult> AddAsync(string link, string? name, CancellationToken token)
    {
        if (RadioLinks.ParseAddress(link) is not { } address)
            return new(RadioLinkOutcome.NotAddress);
        var wifiOnly = settings?.Get(RadioStreamGuard.WifiOnlyKey) == "on";
        var intent = await services.InternetRadio.StartAsync(wifiOnly, token, operation: OutboundOperation.RadioStream).ConfigureAwait(false);
        if (intent is null)
            return new(RadioLinkOutcome.NoConsent);

        var check = new Check(http, services.RadioAddresses, intent, token);
        try
        {
            var stream = address;
            var hls = false;
            for (var hop = 0; ; hop++)
            {
                if (hop == 3)
                    return new(RadioLinkOutcome.NoStream);
                using var response = await check.SendAsync(stream).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                    return new(RadioLinkOutcome.NoStream);

                var type = response.Content.Headers.ContentType?.MediaType;
                var icy = response.Headers.Any(h => h.Key.StartsWith("icy-", StringComparison.OrdinalIgnoreCase));
                var playlist = RadioLinks.PlaylistType(type) ?? (RadioLinks.KindOf(stream) is var kind && kind != RadioLinkKind.Stream &&
                    !RadioLinks.IsAudio(type, icy) ? kind : null);
                if (playlist is null)
                {
                    if (!RadioLinks.IsAudio(type, icy) || !RadioLinks.IsAudioData(await check.ReadHeadAsync(response).ConfigureAwait(false)))
                        return new(RadioLinkOutcome.NoStream);
                    break;
                }

                var text = await check.ReadTextAsync(response).ConfigureAwait(false);
                if (text is null)
                    return new(RadioLinkOutcome.NoStream);
                if (RadioLinks.IsHlsMedia(text))
                {
                    if (!await check.HlsSoundsAsync(stream, text).ConfigureAwait(false))
                        return new(RadioLinkOutcome.NoStream);
                    hls = true;
                    break;
                }

                var next = playlist == RadioLinkKind.Pls ? RadioLinks.FirstOfPls(text, stream) : RadioLinks.FirstOfM3u(text, stream);
                if (next is null)
                    return new(RadioLinkOutcome.NoStream);
                stream = next;
            }

            // An answer that arrived after a withdrawal adds nothing.
            if (intent.OwnerCancellation.IsCancellationRequested || !services.InternetRadio.IsCurrent(intent))
                return new(RadioLinkOutcome.NoConsent);
            var title = string.IsNullOrWhiteSpace(name) ? stream.IdnHost : name.Trim();
            var station = new RadioStation(RadioSource.Url, null, title, stream.AbsoluteUri) { Hls = hls };
            await stations.AddFavoriteAsync(station).ConfigureAwait(false);
            return new(RadioLinkOutcome.Added, station);
        }
        catch (OutboundWifiRequiredException)
        {
            return new(RadioLinkOutcome.WifiOnly);
        }
        catch (Exception exception) when (exception is OutboundServiceDisabledException or RadioConsentRequiredException ||
            exception is OperationCanceledException && !token.IsCancellationRequested && intent.OwnerCancellation.IsCancellationRequested)
        {
            return new(RadioLinkOutcome.NoConsent);
        }
        catch (Exception exception) when (exception is HttpRequestException or OutboundBlockedException or IOException
            || exception is OperationCanceledException && !token.IsCancellationRequested)
        {
            logger.LogInformation("The link of a station did not answer ({ErrorType}).", exception.GetType().Name);
            return new(exception is OutboundBlockedException ? RadioLinkOutcome.NoStream : RadioLinkOutcome.Unreachable);
        }
        finally
        {
            check.Dispose();
        }
    }

    // The requests of one check: each to a server the link led to, each read under the consent and a timeout.
    private sealed class Check(HttpClient http, RadioAllowlist addresses, OutboundIntent intent, CancellationToken token) : IDisposable
    {
        private readonly List<IDisposable> _allowances = [];
        private CancellationTokenSource? _timeout;

        public async Task<HttpResponseMessage> SendAsync(Uri uri)
        {
            _allowances.Add(addresses.AllowStream(uri.AbsoluteUri));
            _timeout?.Dispose();
            _timeout = CancellationTokenSource.CreateLinkedTokenSource(token, intent.OwnerCancellation);
            _timeout.CancelAfter(Timeout);
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Options.Set(OutboundHttpClientFactory.Operation, intent.ForStream(uri.IdnHost));
            request.Options.Set(OutboundHttpClientFactory.OwnerCancellation, intent.OwnerCancellation);
            return await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, _timeout.Token).ConfigureAwait(false);
        }

        // The first bytes of a stream that never ends.
        public async Task<byte[]> ReadHeadAsync(HttpResponseMessage response)
        {
            await using var body = await response.Content.ReadAsStreamAsync(_timeout!.Token).ConfigureAwait(false);
            var buffer = new byte[HeadBytes];
            var total = 0;
            int read;
            while (total < buffer.Length && (read = await body.ReadAsync(buffer.AsMemory(total), _timeout.Token).ConfigureAwait(false)) > 0)
                total += read;
            return buffer[..total];
        }

        public async Task<string?> ReadTextAsync(HttpResponseMessage response)
        {
            if (response.Content.Headers.ContentLength > RadioLinks.MaxPlaylistBytes)
                return null;
            await using var body = await response.Content.ReadAsStreamAsync(_timeout!.Token).ConfigureAwait(false);
            var buffer = new byte[RadioLinks.MaxPlaylistBytes + 1];
            var total = 0;
            int read;
            while (total < buffer.Length && (read = await body.ReadAsync(buffer.AsMemory(total), _timeout.Token).ConfigureAwait(false)) > 0)
                total += read;
            if (total > RadioLinks.MaxPlaylistBytes)
                return null;
            var text = Encoding.UTF8.GetString(buffer, 0, total);
            return text.Contains('\0', StringComparison.Ordinal) ? null : text;
        }

        // An HLS stream sounds when its first segment (of the first variant of a master playlist) is sound.
        public async Task<bool> HlsSoundsAsync(Uri playlist, string text)
        {
            if (RadioLinks.FirstVariant(text, playlist) is { } variant)
            {
                using var media = await SendAsync(variant).ConfigureAwait(false);
                if (!media.IsSuccessStatusCode || await ReadTextAsync(media).ConfigureAwait(false) is not { } mediaText ||
                    !RadioLinks.IsHlsMedia(mediaText))
                    return false;
                (playlist, text) = (variant, mediaText);
            }

            if (RadioLinks.FirstSegment(text, playlist) is not { } first)
                return false;
            using var segment = await SendAsync(first).ConfigureAwait(false);
            return segment.IsSuccessStatusCode && RadioLinks.IsAudioData(await ReadHeadAsync(segment).ConfigureAwait(false));
        }

        public void Dispose()
        {
            foreach (var allowance in _allowances)
                allowance.Dispose();
            _timeout?.Dispose();
        }
    }
}
