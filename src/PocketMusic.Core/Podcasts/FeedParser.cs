using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace PocketMusic.Core.Podcasts;

public sealed record FeedItem(string Guid, string Title, long Published, long Duration, Uri Audio, string Mime, long Size,
    string Description, int? Season, int? Number, bool Explicit);

public sealed record PodcastFeed(string Title, string Author, Uri? Image, string Description, IReadOnlyList<FeedItem> Items);

public static partial class FeedParser
{
    static FeedParser() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public const int Limit = 10 * 1024 * 1024;

    internal static XmlReader Reader(byte[] bytes)
    {
        if (bytes.Length > Limit)
            throw new InvalidDataException();
        return XmlReader.Create(new MemoryStream(bytes), new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = Limit,
            IgnoreWhitespace = true, IgnoreComments = true, CloseInput = true,
        });
    }

    /// <summary>
    /// Brings a description to plain text: many feeds write it in HTML.
    /// </summary>
    /// <param name="text">
    /// The description as the feed has it.
    /// </param>
    /// <returns>
    /// The text without tags, a paragraph on a line of its own.
    /// </returns>
    public static string PlainText(string text)
    {
        // In HTML the lines of the source mean nothing; in a plain text they are the paragraphs.
        if (LineTag().IsMatch(text))
            text = LineTag().Replace(Regex.Replace(text, @"\s+", " "), "\n");
        text = WebUtility.HtmlDecode(Tag().Replace(text, ""));
        return string.Join('\n', text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
    }

    [GeneratedRegex("<(?:br|/?(?:p|div|li|ul|ol|h[1-6]|blockquote))(?:\\s[^<>]*)?/?>", RegexOptions.IgnoreCase)]
    private static partial Regex LineTag();

    [GeneratedRegex("</?[a-z][^<>]*>|<!--.*?-->", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Tag();

    public static PodcastFeed Parse(byte[] bytes, CancellationToken token = default)
    {
        using var reader = Reader(bytes);
        if (reader.MoveToContent() != XmlNodeType.Element || reader.Name != "rss" || !reader.ReadToDescendant("channel"))
            throw new InvalidDataException();
        var title = "";
        var author = "";
        var description = "";
        Uri? image = null;
        var items = new PriorityQueue<FeedItem, (long Published, int Order)>();
        var seen = new HashSet<string>();
        var depth = reader.Depth;
        reader.Read();
        while (!reader.EOF && reader.Depth > depth)
        {
            token.ThrowIfCancellationRequested();
            if (reader.NodeType != XmlNodeType.Element)
            {
                reader.Read();
                continue;
            }

            var element = (XElement)XNode.ReadFrom(reader);
            switch (element.Name.LocalName)
            {
                case "title": title = element.Value.Trim(); break;
                case "author": author = element.Value.Trim(); break;
                // Usually a mail address: only when nobody else is named.
                case "managingEditor" when author.Length == 0: author = element.Value.Trim(); break;
                case "description": description = element.Value.Trim(); break;
                case "image":
                    image = PodcastHttp.Address((string?)element.Attribute("href") ?? (string?)element.Element("url")) ?? image;
                    break;
                case "item" when Item(element) is { } item && seen.Add(item.Guid):
                    items.Enqueue(item, (item.Published, -seen.Count));
                    if (items.Count > 2000)
                        items.Dequeue();
                    break;
            }
        }
        while (reader.Read()) { }
        if (items.Count == 0 || title.Length == 0)
            throw new InvalidDataException();
        return new(title, author, image, description, items.UnorderedItems.OrderByDescending(x => x.Priority).Select(x => x.Element).ToList());
    }

    private static FeedItem? Item(XElement item)
    {
        string Text(string name) => item.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value.Trim() ?? "";
        int? Number(string name) => int.TryParse(Text(name), out var value) ? value : null;

        var enclosure = item.Elements("enclosure").FirstOrDefault(e =>
            ((string?)e.Attribute("type"))?.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) == true);
        if (PodcastHttp.Address((string?)enclosure?.Attribute("url")) is not { } audio)
            return null;

        // The name of the day says nothing the date does not, and a wrong or unusual one («Tues») would lose the date.
        var stamp = Weekday().Replace(Text("pubDate"), "");
        stamp = stamp.Replace("Sept ", "Sep ", StringComparison.OrdinalIgnoreCase);
        var zone = stamp.Split(' ').Last();
        var offset = zone switch
        {
            "PST" => "-0800", "PDT" or "MST" => "-0700", "MDT" or "CST" => "-0600",
            "CDT" or "EST" => "-0500", "EDT" => "-0400", "GMT" or "UT" or "UTC" => "+0000", _ => null,
        };
        if (offset is not null)
            stamp = stamp[..^zone.Length] + offset;
        var published = DateTimeOffset.TryParse(stamp,
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date) ? date.ToUnixTimeMilliseconds() : 0;
        long.TryParse((string?)enclosure!.Attribute("length"), out var size);
        var guid = Text("guid");
        return new(guid.Length > 0 ? guid : audio.AbsoluteUri, Text("title"), published, Duration(Text("duration")),
            audio, enclosure.Attribute("type")!.Value, Math.Max(0, size), Text("description"), Number("season"),
            Number("episode"), Text("explicit").ToLowerInvariant() is "true" or "yes" or "1");
    }

    [GeneratedRegex(@"^(mon|tue|wed|thu|fri|sat|sun)[a-z]*\.?\s*,\s*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Weekday();

    private static long Duration(string text)
    {
        var parts = text.Split(':');
        if (parts.Length > 3)
            return 0;
        long seconds = 0;
        foreach (var part in parts)
        {
            if (!int.TryParse(part, out var value) || value < 0)
                return 0;
            seconds = seconds * 60 + value;
        }
        return seconds * 1000;
    }
}
