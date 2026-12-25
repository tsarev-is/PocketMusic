using System.Security.Cryptography;
using System.Xml;
using System.Xml.Linq;
using PocketMusic.Core.Platform;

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
                PodcastHttp.Address(reader.GetAttribute("xmlUrl")) is { } address)
            {
                var feed = YouTubeFeed.Canonical(address);
                list[feed] = new(reader.GetAttribute("title") ?? reader.GetAttribute("text") ?? feed.IdnHost, feed);
            }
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

    /// <summary>
    /// Saves subscriptions to a file. The new list is written and read back beside the file and only then takes its place: a full phone or an
    /// end of the app on the way leaves the list saved before.
    /// </summary>
    /// <param name="files">
    /// The file system.
    /// </param>
    /// <param name="path">
    /// Absolute path of the file.
    /// </param>
    /// <param name="subscriptions">
    /// The subscriptions, at least one.
    /// </param>
    public static void Save(IPublishFileSystem files, string path, IEnumerable<Subscription> subscriptions)
    {
        var data = Write(subscriptions);
        files.CreateDirectory(Path.GetDirectoryName(path)!);
        var original = files.FileExists(path) ? files.ComputeSha256(path) : string.Empty;
        // A name nobody has used, and the file must not be there: what is deleted below is always the file of this export.
        var temporary = HiddenName.Beside(path, ".pocketmusic.part");
        var output = files.OpenNew(temporary);
        try
        {
            using (output)
            {
                output.Write(data);
                output.Flush(flushToDisk: true);
            }

            files.Replace(temporary, path, Convert.ToHexStringLower(SHA256.HashData(data)), original);
        }
        catch
        {
            try
            {
                files.Delete(temporary);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // The failure of the export itself is what the owner has to know.
            }

            throw;
        }
    }
}
