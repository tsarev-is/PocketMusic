using System.Text.RegularExpressions;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Metadata.Outbound;

namespace PocketMusic.Core.Sources.Links;

public enum MusicLinkKind { Other, Short, Track, Album, Artist, Playlist }

public sealed record MusicLink(OutboundProvider Service, MusicLinkKind Kind, string Url,
    string? Id = null, string? Country = null, string? Slug = null);

/// <summary>
/// Classifies addresses locally. Only the identity, country and canonical page survive tracking parameters.
/// </summary>
public static partial class MusicLinks
{
    public static MusicLink? Parse(string url)
    {
        if (!url.Contains("://", StringComparison.Ordinal))
            url = "https://" + url;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http")
            || uri.UserInfo.Length != 0 || !uri.IsDefaultPort)
            return null;

        var host = uri.IdnHost;
        var path = uri.AbsolutePath.Trim('/').Split('/');
        var page = "https://" + host + uri.AbsolutePath;
        MusicLink Other(OutboundProvider service) => new(service, MusicLinkKind.Other, page);
        switch (host)
        {
            case "spotify.link" or "spotify.app.link" or "deezer.page.link" or "link.deezer.com":
                var service = host.StartsWith("spotify.", StringComparison.Ordinal) ? OutboundProvider.Spotify : OutboundProvider.Deezer;
                return (host == "link.deezer.com" ? path is ["s", _] : path.Length == 1) && Code(path[^1])
                    ? new(service, MusicLinkKind.Short, page) : Other(service);

            case "open.spotify.com":
                if (path is [var locale, _, _] && locale.StartsWith("intl-", StringComparison.Ordinal) && Language(locale[5..]))
                    path = path[1..];
                return path is [var type, var id] && Code(id) && type is "track" or "album" or "artist" or "playlist"
                    ? new(OutboundProvider.Spotify, Kind(type), $"https://open.spotify.com/{type}/{id}", id)
                    : Other(OutboundProvider.Spotify);

            case "music.apple.com" or "geo.music.apple.com" or "itunes.apple.com":
                if (path.Length is 3 or 4 && Language(path[0]) && path[1] is "album" or "song" or "artist" or "playlist")
                {
                    var kind = Kind(path[1]);
                    var appleId = path[^1].StartsWith("id", StringComparison.Ordinal) ? path[^1][2..] : path[^1];
                    if (kind == MusicLinkKind.Album && uri.Query.TrimStart('?').Split('&')
                        .FirstOrDefault(q => q.StartsWith("i=", StringComparison.Ordinal)) is { } song)
                    {
                        kind = MusicLinkKind.Track;
                        appleId = song[2..];
                        page += "?i=" + appleId;
                    }
                    if (Number(appleId) || kind == MusicLinkKind.Playlist)
                        return new(OutboundProvider.AppleMusic, kind, page, appleId, path[0].ToLowerInvariant(),
                            path.Length == 4 ? Uri.UnescapeDataString(path[2]) : null);
                }
                return Other(OutboundProvider.AppleMusic);

            case "www.deezer.com" or "deezer.com" or "m.deezer.com":
                if (path.Length == 3 && Language(path[0]))
                    path = path[1..];
                return path is ["track" or "album" or "artist" or "playlist", var deezerId] && Number(deezerId)
                    ? new(OutboundProvider.Deezer, Kind(path[0]), page, deezerId) : Other(OutboundProvider.Deezer);

            case "music.yandex.ru" or "music.yandex.com" or "music.yandex.by" or "music.yandex.kz":
                return path switch
                {
                    ["album", var a, "track", var t] when Number(a) && Number(t) =>
                        new(OutboundProvider.YandexMusic, MusicLinkKind.Track, page, t),
                    ["album" or "artist" or "track", var n] when Number(n) =>
                        new(OutboundProvider.YandexMusic, Kind(path[0]), page, n),
                    ["users", _, "playlists", _] or ["playlists", _] =>
                        new(OutboundProvider.YandexMusic, MusicLinkKind.Playlist, page, path[^1]),
                    _ => Other(OutboundProvider.YandexMusic),
                };

            case "shazam.com" or "www.shazam.com" or "m.shazam.com":
                if (Language(path[0]) || path[0] is { Length: 5 } region && region[2] == '-' &&
                    Language(region[..2]) && Language(region[3..]))
                    path = path[1..];
                if (path.Length is 2 or 3 && path[0] is "track" or "song" or "album" or "artist" or "playlist")
                {
                    var lastId = path.Length == 3 && Number(path[2]) && !Number(path[1]);
                    var shazamId = lastId ? path[2] : path[1];
                    if (Number(shazamId))
                        return new(OutboundProvider.Shazam, Kind(path[0]), "https://www.shazam.com/" + string.Join('/', path),
                            shazamId, Slug: path.Length == 3 ? Uri.UnescapeDataString(path[lastId ? 1 : 2]) : null);
                }
                return Other(OutboundProvider.Shazam);

            case "music.youtube.com":
                if (path[0].StartsWith('@') && path[0].Length > 1)
                    return new(OutboundProvider.YouTubeMusic, MusicLinkKind.Artist, page, Slug: Uri.UnescapeDataString(path[0][1..]));
                if (path is ["channel" or "browse", var channel, ..] && channel.StartsWith("UC", StringComparison.Ordinal) && Code(channel))
                    return new(OutboundProvider.YouTubeMusic, MusicLinkKind.Artist, page, channel);
                if (path is ["user" or "c", var name, ..] && name.Length > 0)
                    return new(OutboundProvider.YouTubeMusic, MusicLinkKind.Artist, page, Slug: Uri.UnescapeDataString(name));
                return null;
            default:
                return null;
        }
    }

    private static bool Code(string value) => value.Length > 0 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    private static bool Number(string value) => value.Length is > 0 and < 20 && value.All(char.IsAsciiDigit);
    private static bool Language(string value) => value.Length == 2 && value.All(char.IsAsciiLetter);

    private static MusicLinkKind Kind(string type) => type switch
    {
        "track" or "song" => MusicLinkKind.Track,
        "album" => MusicLinkKind.Album,
        "artist" => MusicLinkKind.Artist,
        "playlist" => MusicLinkKind.Playlist,
        _ => MusicLinkKind.Other,
    };

    public static string SharedArtist(string text, MusicLink link, string title)
    {
        var words = Fallback(text, link);
        foreach (var separator in new[] { " by ", " - ", " – ", " — " })
        {
            if (words.StartsWith(title + separator, StringComparison.OrdinalIgnoreCase))
                return words[(title.Length + separator.Length)..].Trim();
            if (words.EndsWith(separator + title, StringComparison.OrdinalIgnoreCase))
                return words[..^(title.Length + separator.Length)].Trim();
        }
        return "";
    }

    public static string Fallback(string text, MusicLink link)
    {
        var words = ServiceText().Replace(DownloadLinks.WithoutAddresses(text), " ");
        words = Regex.Replace(words, @"\s+", " ").Trim(' ', ':', '-', '–', '—', '.', ',', '«', '»');
        if (link.Service is OutboundProvider.AppleMusic or OutboundProvider.Shazam && link.Slug is { } slug)
        {
            var title = Regex.Replace(slug, @"[-_\s]+", " ").Trim();
            if (!words.Contains(title, StringComparison.OrdinalIgnoreCase))
                words = (words + " " + title).Trim();
        }
        return words.Any(char.IsLetterOrDigit) ? words : "";
    }

    [GeneratedRegex(@"\b(listen to|слушать|слушайте|on (spotify|apple music|deezer|shazam|yandex music)|в яндекс музыке|на яндекс музыке)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ServiceText();
}
