using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Metadata;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Networking;
using PocketMusic.Core.Search.Matching;

namespace PocketMusic.Core.Sources.Links;

public interface IMusicLinkResolver
{
    Task<LinkResolution> ResolveAsync(MusicLink link, CancellationToken token);
}

public sealed record LinkResolution(MusicLink Link, LinkQuery? Query = null);

/// <summary>
/// Reads a public description under one deadline, including the short link and both Spotify requests.
/// </summary>
public sealed class MusicLinkResolver(HttpClient client, MetadataUserAgent agent, TimeProvider clock,
    ILogger<MusicLinkResolver> logger) : IMusicLinkResolver, IDisposable
{
    public void Dispose() => client.Dispose();

    public async Task<LinkResolution> ResolveAsync(MusicLink link, CancellationToken token)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8), clock);
        using var run = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, token);
        var ct = run.Token;
        try
        {
            if (link.Kind == MusicLinkKind.Short)
            {
                using var response = await GetAsync(link.Url, ct, token).ConfigureAwait(false);
                if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308) ||
                    response.Headers.Location is not { IsAbsoluteUri: true } location ||
                    MusicLinks.Parse(location.AbsoluteUri) is not { } destination || destination.Service != link.Service)
                    return new(link);
                link = destination;
            }
            if (link.Kind is MusicLinkKind.Playlist or MusicLinkKind.Other)
                return new(link);

            var query = link.Service switch
            {
                OutboundProvider.Deezer => Deezer(link, await JsonAsync(
                    $"https://api.deezer.com/{link.Kind.ToString().ToLowerInvariant()}/{link.Id}", ct, token).ConfigureAwait(false)),
                OutboundProvider.AppleMusic => Apple(link, await JsonAsync(
                    $"https://itunes.apple.com/lookup?id={link.Id}&country={link.Country}", ct, token).ConfigureAwait(false)),
                OutboundProvider.Spotify => await SpotifyAsync(link, ct, token).ConfigureAwait(false),
                OutboundProvider.YandexMusic or OutboundProvider.Shazam =>
                    MusicPage.Read(link, await HeadAsync(link.Url, ct, token).ConfigureAwait(false)),
                _ => null,
            };
            ct.ThrowIfCancellationRequested();
            if (query is null || query.Title.Length == 0 || query.Artist.Length == 0 && link.Service != OutboundProvider.Spotify)
                return new(link);
            if (link.Kind == MusicLinkKind.Artist)
                return new(link, query);
            var title = RecordingMatcher.CleanEdition(query.Title);
            return new(link, query with
            {
                Title = title.Length == 0 ? query.Title : title,
                Version = RecordingMatcher.VersionOf(query.Title),
            });
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or OutboundBlockedException
            or RegexMatchTimeoutException or OperationCanceledException)
        {
            token.ThrowIfCancellationRequested();
            logger.LogInformation("Could not read the music link of {Provider} ({Error}).", link.Service, ex.GetType().Name);
            return new(link);
        }
    }

    private async Task<HttpResponseMessage> GetAsync(string url, CancellationToken token, CancellationToken owner)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd("PocketMusic/" + agent.Version);
        request.Options.Set(OutboundHttpClientFactory.Operation, OutboundIntent.ResolveMusicLink);
        request.Options.Set(OutboundHttpClientFactory.OwnerCancellation, owner);
        return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
    }

    private async Task<JsonElement> JsonAsync(string url, CancellationToken token, CancellationToken owner)
    {
        using var response = await GetAsync(url, token, owner).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: token).ConfigureAwait(false);
        return document.RootElement.Clone();
    }

    private async Task<Dictionary<string, string>> HeadAsync(string url, CancellationToken token, CancellationToken owner)
    {
        using var response = await GetAsync(url, token, owner).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        return await MusicPage.HeadAsync(stream, token).ConfigureAwait(false);
    }

    private async Task<LinkQuery?> SpotifyAsync(MusicLink link, CancellationToken token, CancellationToken owner)
    {
        var embed = await JsonAsync("https://open.spotify.com/oembed?url=" + Uri.EscapeDataString(link.Url), token, owner).ConfigureAwait(false);
        var title = Text(embed, "title");
        Dictionary<string, string> page;
        try
        {
            page = await HeadAsync(link.Url, token, owner).ConfigureAwait(false);
        }
        catch (Exception ex) when (title?.Length > 0 && !token.IsCancellationRequested &&
            ex is HttpRequestException or IOException or RegexMatchTimeoutException or OperationCanceledException or OutboundBlockedException)
        {
            logger.LogInformation("The Spotify page was unavailable after oEmbed ({Error}).", ex.GetType().Name);
            page = [];
        }
        return MusicPage.Read(link, page, title);
    }

    private static LinkQuery? Deezer(MusicLink link, JsonElement root)
    {
        if (Field(root, "error").ValueKind != JsonValueKind.Undefined)
            return null;
        var artist = link.Kind == MusicLinkKind.Artist ? Text(root, "name") : Text(Field(root, "artist"), "name");
        var title = link.Kind == MusicLinkKind.Artist ? artist : Text(root, "title");
        var album = link.Kind == MusicLinkKind.Album ? title : Text(Field(root, "album"), "title");
        return new(link.Service, link.Kind, artist ?? "", title ?? "", album,
            Positive(root, "duration") * 1000L, Text(root, "isrc"), Positive(root, "nb_tracks"));
    }

    private static LinkQuery? Apple(MusicLink link, JsonElement root)
    {
        var rows = Field(root, "results");
        if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() == 0)
            return null;
        var row = rows[0];
        var artist = Text(row, "artistName");
        var album = AppleCollectionTitle(Text(row, "collectionName"));
        var title = link.Kind switch
        {
            MusicLinkKind.Artist => artist,
            MusicLinkKind.Album => album,
            _ => Text(row, "trackName"),
        };
        return new(link.Service, link.Kind, artist ?? "", title ?? "", album, Positive(row, "trackTimeMillis"),
            TrackCount: Positive(row, "trackCount"));
    }

    internal static string? AppleCollectionTitle(string? title)
    {
        if (title is null)
            return null;
        if (title.EndsWith(" - Single", StringComparison.OrdinalIgnoreCase))
            return title[..^" - Single".Length].TrimEnd();
        if (title.EndsWith(" - EP", StringComparison.OrdinalIgnoreCase))
            return title[..^" - EP".Length].TrimEnd();
        return title;
    }

    private static JsonElement Field(JsonElement element, string key) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value) ? value : default;

    private static string? Text(JsonElement element, string key) =>
        Field(element, key) is { ValueKind: JsonValueKind.String } value ? value.GetString()?.Trim() : null;

    private static int? Positive(JsonElement element, string key) =>
        Field(element, key) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var n) && n > 0 ? n : null;
}
