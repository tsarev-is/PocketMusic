using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using PocketMusic.Core.Metadata.Outbound;

namespace PocketMusic.Core.Sources.Links;

internal static partial class MusicPage
{
    internal const int Limit = 512 * 1024;

    internal static async Task<Dictionary<string, string>> HeadAsync(Stream stream, CancellationToken token)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[4096];
        var length = 0;
        while (length < Limit)
        {
            var read = await stream.ReadAsync(chunk.AsMemory(0, Math.Min(chunk.Length, Limit - length)), token).ConfigureAwait(false);
            if (read == 0)
                break;
            buffer.Write(chunk, 0, read);
            // Keep the overlap in case the closing tag spans two reads.
            var start = Math.Max(0, length - 6);
            length += read;
            var end = Encoding.ASCII.GetString(buffer.GetBuffer(), start, length - start).IndexOf("</head>", StringComparison.OrdinalIgnoreCase);
            if (end < 0)
                continue;
            length = start + end;
            break;
        }

        var head = Encoding.UTF8.GetString(buffer.GetBuffer(), 0, length);
        var tags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match tag in Meta().Matches(head))
        {
            token.ThrowIfCancellationRequested();
            string? key = null, value = null;
            foreach (Match attribute in Attribute().Matches(tag.Value))
            {
                if (attribute.Groups[1].Value.Equals("content", StringComparison.OrdinalIgnoreCase))
                    value = WebUtility.HtmlDecode(attribute.Groups[3].Value).Trim();
                else
                    key = attribute.Groups[3].Value;
            }
            if (key is not null && value?.Length > 0)
                tags.TryAdd(key, value);
        }
        return tags;
    }

    internal static LinkQuery? Read(MusicLink link, Dictionary<string, string> tags, string? embed = null)
    {
        var title = tags.GetValueOrDefault("og:title") ?? "";
        var description = tags.GetValueOrDefault("og:description") ?? "";
        var artist = tags.GetValueOrDefault("music:musician") ?? "";
        if (Uri.TryCreate(artist, UriKind.Absolute, out _))
            artist = "";
        var album = tags.GetValueOrDefault("music:album");
        if (Uri.TryCreate(album, UriKind.Absolute, out _))
            album = null;
        var count = TrackCount().Match(description);
        int? tracks = int.TryParse(count.Groups[1].Value, out var n) && n > 0 ? n : null;
        long? duration = int.TryParse(tags.GetValueOrDefault("music:duration"), out var seconds) && seconds > 0 ? 1000L * seconds : null;

        if (link.Service == OutboundProvider.Spotify)
        {
            var parts = description.Split('·', StringSplitOptions.TrimEntries);
            if (parts.Length >= 2)
                artist = parts[0];
            if (parts.Length >= 4 && link.Kind == MusicLinkKind.Track)
                album = parts[1];
            if (embed?.Length > 0)
            {
                if (artist.Length == 0 && !title.Equals(embed, StringComparison.OrdinalIgnoreCase))
                {
                    var credit = SpotifyCredit().Match(title);
                    if (credit.Success)
                        artist = credit.Groups[1].Value.Trim();
                    else if (title.StartsWith(embed + " - ", StringComparison.OrdinalIgnoreCase))
                        artist = title[(embed.Length + 3)..];
                }
                title = embed;
            }
        }
        else
        {
            if (title.Length == 0)
                return null;
            title = PageSuffix().Replace(title, "").Trim();
            if (link.Service == OutboundProvider.Shazam && link.Kind == MusicLinkKind.Album &&
                title.LastIndexOf(" - album by ", StringComparison.OrdinalIgnoreCase) is var split && split > 0)
            {
                artist = title[(split + " - album by ".Length)..].Trim();
                title = title[..split].Trim();
                if (description.Split('·') is [_, _, var last] && int.TryParse(last, out var total) && total > 0)
                    tracks = total;
            }
            else if (link.Kind != MusicLinkKind.Artist)
            {
                var parts = title.Split([" — ", " – ", " - ", " · ", " by "], 2, StringSplitOptions.TrimEntries);
                if (parts.Length == 2)
                {
                    if (parts[0].Equals(artist, StringComparison.OrdinalIgnoreCase))
                        title = parts[1];
                    else if (artist.Length == 0 || parts[1].Equals(artist, StringComparison.OrdinalIgnoreCase))
                    {
                        title = parts[0];
                        artist = parts[1];
                    }
                }
                if (artist.Length == 0)
                {
                    var by = description.IndexOf(" by ", StringComparison.OrdinalIgnoreCase);
                    var credit = by < 0 ? description : description[(by + 4)..];
                    artist = ArtistDescription().Match(credit).Groups[1].Value.Trim();
                }
            }
        }

        if (title.Length == 0)
            return null;
        if (link.Kind == MusicLinkKind.Artist)
            return new(link.Service, link.Kind, title, title);
        return new(link.Service, link.Kind, artist, title, link.Kind == MusicLinkKind.Album ? title : album,
            duration, TrackCount: tracks);
    }

    [GeneratedRegex(@"<meta\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 100)]
    private static partial Regex Meta();

    [GeneratedRegex("""\s(property|name|content)\s*=\s*(["'])(.*?)\2""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline, 100)]
    private static partial Regex Attribute();

    [GeneratedRegex(@"\b(\d+)\s+(?:tracks?|songs?|трек[а-я]*|пес[а-я]*)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TrackCount();

    [GeneratedRegex(@"(?:\.?\s+(?:слушать|на Яндекс Музыке)|: (?:Song Lyrics|Song by|Lyrics|Music Videos)| - Shazam$| \| (?:Shazam|Яндекс Музыка)).*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PageSuffix();

    [GeneratedRegex(@"(?:song and lyrics|song|album) by (.+?)(?: \| Spotify)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SpotifyCredit();

    [GeneratedRegex(@"^(?:исполнитель[: ]+)?([^·|]+?)(?:\s+·|\s+\||\. (?:Слушать|Альбом)|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ArtistDescription();
}
