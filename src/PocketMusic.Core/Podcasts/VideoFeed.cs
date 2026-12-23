using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace PocketMusic.Core.Podcasts;

/// <summary>
/// One of the videos of a feed. The feed tells the exact date and no duration.
/// </summary>
internal sealed record FeedVideo(string Id, string Title, long Published, string Description, bool IsShort);

/// <summary>
/// The public feed of a channel or a playlist: at most fifteen videos, the last ones of a channel and the first ones of a playlist. Streams
/// that run or are only announced are in the feed of a channel without any mark.
/// </summary>
internal sealed record VideoFeed(string Title, string Author, IReadOnlyList<FeedVideo> Videos)
{
    internal const int Size = 15;

    private static readonly XNamespace Atom = "http://www.w3.org/2005/Atom";
    private static readonly XNamespace YouTube = "http://www.youtube.com/xml/schemas/2015";
    private static readonly XNamespace Media = "http://search.yahoo.com/mrss/";

    internal static VideoFeed Parse(byte[] bytes)
    {
        using var reader = FeedParser.Reader(bytes);
        var root = XDocument.Load(reader).Root;
        if (root?.Name != Atom + "feed")
            throw new InvalidDataException();
        var videos = new List<FeedVideo>();
        foreach (var entry in root.Elements(Atom + "entry"))
        {
            var id = entry.Element(YouTube + "videoId")?.Value;
            var title = entry.Element(Atom + "title")?.Value.Trim();
            if (!YouTubeFeed.IsVideoId(id) || string.IsNullOrEmpty(title))
                continue;
            var published = DateTimeOffset.TryParse(entry.Element(Atom + "published")?.Value, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var date) ? date.ToUnixTimeMilliseconds() : 0;
            videos.Add(new(id!, title, published, entry.Element(Media + "group")?.Element(Media + "description")?.Value ?? "",
                entry.Elements(Atom + "link").Any(link => link.Attribute("href")?.Value.Contains("/shorts/", StringComparison.Ordinal) == true)));
        }
        return new(root.Element(Atom + "title")?.Value.Trim() ?? "", root.Element(Atom + "author")?.Element(Atom + "name")?.Value.Trim() ?? "", videos);
    }
}
