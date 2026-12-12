using System.Xml;
using System.Xml.Linq;

namespace PocketMusic.Core.Podcasts;

public sealed record Subscription(string Title, Uri Feed);

public static class Opml
{
    public static IReadOnlyList<Subscription> Read(byte[] bytes)
    {
        using var reader = FeedParser.Reader(bytes);
        var list = new Dictionary<Uri, Subscription>();
        while (reader.Read())
            if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "outline" &&
                PodcastHttp.Address(reader.GetAttribute("xmlUrl")) is { } feed)
                list[feed] = new(reader.GetAttribute("title") ?? reader.GetAttribute("text") ?? feed.IdnHost, feed);
        if (list.Count == 0)
            throw new InvalidDataException();
        return list.Values.ToList();
    }

    public static byte[] Write(IEnumerable<Subscription> subscriptions)
    {
        using var data = new MemoryStream();
        new XDocument(new XElement("opml", new XAttribute("version", "2.0"), new XElement("body",
            subscriptions.Select(row => new XElement("outline", new XAttribute("type", "rss"),
                new XAttribute("text", row.Title), new XAttribute("xmlUrl", row.Feed.AbsoluteUri)))))).Save(data);
        return data.ToArray();
    }
}
