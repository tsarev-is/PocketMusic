using System.Net;
using System.Security;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PocketMusic.Core.Extractor;
using static PocketMusic.Tests.Podcasts.PodcastRig;

namespace PocketMusic.Tests.Podcasts;

/// <summary>
/// One channel and one playlist of YouTube: their feeds, the lists the extractor reads and the media servers.
/// </summary>
internal sealed class FakeTube
{
    internal const string Channel = "UCabcdefghijklmnopqrstuv";
    internal const string List = "PLabcdefghijklmnop";
    internal const string Page = "https://www.youtube.com/@space";
    internal const string Feed = "https://www.youtube.com/feeds/videos.xml?channel_id=" + Channel;
    private readonly PodcastRig _rig;

    internal FakeTube(PodcastRig rig, int videos = 0)
    {
        _rig = rig;
        var now = rig.Library.Time.GetUtcNow();
        for (var i = 0; i < videos; i++)
            Videos.Add(new($"v{i:D10}", $"Видео {i}", now.AddDays(-i - 1), 600 + i));
        rig.Http.Handler = (request, _) => Task.FromResult(Answer(request));
        rig.Runtime.Reply = Lines;
    }

    internal sealed record Item(string Id, string Title, DateTimeOffset At, int Seconds, string? Status = null);

    // Newest first, as the channel shows them.
    internal List<Item> Videos { get; } = [];
    internal List<Item> Streams { get; } = [];
    internal List<Item> Shorts { get; } = [];

    // In the order of its author.
    internal List<Item> Playlist { get; } = [];
    internal bool IsGone { get; set; }

    // What the feed of the videos without Shorts and streams answers with instead of them.
    internal HttpStatusCode? VideosStatus { get; set; }
    internal string? Error { get; set; }

    // How many lists the extractor reads before it is refused; null when it never is.
    internal int? Readings { get; set; }

    // Whether a list breaks off in its middle.
    internal bool IsCut { get; set; }
    internal string Audio { get; set; } = "abcdef";
    internal int Addresses { get; private set; }
    internal List<string> Ranges { get; } = [];
    internal Func<string, HttpResponseMessage?>? Media { get; set; }

    internal Item Add(List<Item> list, string id, string title, string? status = null)
    {
        var item = new Item(id.PadLeft(11, 'n'), title, _rig.Library.Time.GetUtcNow(), status is null ? 300 : 0, status);
        list.Insert(0, item);
        return item;
    }

    internal IEnumerable<string> Pages => _rig.Runtime.Calls.Select(call => call.Arguments[^1]);

    private HttpResponseMessage Answer(HttpRequestMessage request)
    {
        var address = request.RequestUri!;
        if (address.Host.EndsWith(".googlevideo.com", StringComparison.Ordinal))
            return Bytes(request);
        if (address.Host is "yt3.googleusercontent.com" or "i.ytimg.com")
            return Reply(Picture, "image/png");
        if (address.AbsolutePath == "/youtubei/v1/player")
        {
            var id = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult()).RootElement.GetProperty("videoId").GetString();
            return Reply(JsonSerializer.SerializeToUtf8Bytes(new { videoDetails = new { videoId = id, channelId = Channel, author = "Космос", title = "x" } }), "application/json");
        }
        if (address.AbsolutePath != "/feeds/videos.xml" || IsGone)
            return new(HttpStatusCode.NotFound);
        if (VideosStatus is { } status && address.Query.Contains("playlist_id=UULF", StringComparison.Ordinal))
            return new(status);
        IEnumerable<Item> items = address.Query.Contains("playlist_id=UULF", StringComparison.Ordinal) ? Videos
            : address.Query.Contains("playlist_id=", StringComparison.Ordinal) ? Playlist
            : Videos.Concat(Streams).Concat(Shorts).OrderByDescending(item => item.At);
        var xml = new StringBuilder("<feed xmlns:yt='http://www.youtube.com/xml/schemas/2015' xmlns:media='http://search.yahoo.com/mrss/' xmlns='http://www.w3.org/2005/Atom'><title>Космос</title><author><name>Космос</name></author>");
        foreach (var item in items.Take(15))
            xml.Append($"<entry><yt:videoId>{item.Id}</yt:videoId><title>{SecurityElement.Escape(item.Title)}</title><link rel='alternate' href='https://www.youtube.com/" +
                $"{(Shorts.Contains(item) ? "shorts/" : "watch?v=")}{item.Id}'/><published>{item.At:yyyy-MM-ddTHH:mm:sszzz}</published></entry>");
        return Reply(Encoding.UTF8.GetBytes(xml.Append("</feed>").ToString()));
    }

    private HttpResponseMessage Bytes(HttpRequestMessage request)
    {
        // The resolver looks at the first byte of an address before anybody gets it.
        var range = request.Headers.Range?.ToString() ?? "";
        if (range != "bytes=0-0")
            Ranges.Add(range);
        if (range != "bytes=0-0" && Media?.Invoke(range) is { } answer)
            return answer;
        var from = (int)(request.Headers.Range?.Ranges.Single().From ?? 0);
        var part = range == "bytes=0-0" ? Audio[..1] : Audio[from..];
        var response = Reply(Encoding.UTF8.GetBytes(part), "audio/webm", HttpStatusCode.PartialContent);
        response.Content.Headers.ContentRange = new(from, from + part.Length - 1, Audio.Length);
        return response;
    }

    private IEnumerable<string> Lines(IReadOnlyList<string> args)
    {
        if (Error is not null)
        {
            yield return "ERROR: [youtube] " + Error;
            throw new ExtractorProcessException(1);
        }
        var url = args[^1];
        if (url.Contains("/watch?v=", StringComparison.Ordinal))
        {
            var expire = _rig.Library.Time.GetUtcNow().AddHours(6).ToUnixTimeSeconds();
            var address = $"https://rr1---sn-a.googlevideo.com/videoplayback?id={url[^11..]}&itag=251&clen={Audio.Length}&lmt=1&expire={expire}&n={++Addresses}";
            yield return "{\"url\":\"" + address + "\",\"http_headers\":{\"User-Agent\":\"Mozilla\"}}";
            yield break;
        }
        if (Readings-- <= 0)
        {
            yield return "ERROR: [youtube] x: Sign in to confirm you’re not a bot.";
            throw new ExtractorProcessException(1);
        }
        var range = Regex.Match(string.Join(' ', args), @"-I (\d+):(\d+)");
        var (first, last) = (int.Parse(range.Groups[1].Value), int.Parse(range.Groups[2].Value));
        if (IsCut)
            last = (first + last) / 2;
        if (url.Contains("/results?", StringComparison.Ordinal))
            yield return Encoding.UTF8.GetString(Fixture("YouTube/channels.json"));
        else if (url.Contains("/playlist?", StringComparison.Ordinal))
            yield return Json(url, Entries(Playlist, first, last), "Лекции");
        else if (url.EndsWith("/videos", StringComparison.Ordinal))
            yield return Json(url, Entries(Videos, first, last));
        else if (url.EndsWith("/streams", StringComparison.Ordinal))
            yield return Json(url, Entries(Streams, first, last));
        else
        {
            var page = "https://www.youtube.com/channel/" + Channel;
            var tabs = new List<object> { Tab(page + "/videos", Entries(Videos, first, last)) };
            if (Streams.Count > 0)
                tabs.Add(Tab(page + "/streams", Entries(Streams, first, last)));
            tabs.Add(Tab(page + "/shorts", Entries(Shorts, first, last)));
            yield return Json(page, tabs);
        }
        if (IsCut)
            yield return "ERROR: [youtube] x: The page needs to be reloaded.";
    }

    private static object Tab(string url, List<object> entries) => new { webpage_url = url, entries };

    private static string Json(string url, List<object> entries, string title = "Космос") => JsonSerializer.Serialize(new
    {
        id = Channel, channel_id = Channel, uploader_id = "@space", channel = "Космос", title, webpage_url = url, description = "О звёздах", entries,
        thumbnails = new[] { new { url = "https://yt3.googleusercontent.com/picture=s900", width = 900, height = 900 } },
    });

    // A list tells «3 weeks ago»: the date made of it is later than the real one, never earlier.
    private long Rough(DateTimeOffset at)
    {
        var now = _rig.Library.Time.GetUtcNow();
        var age = now - at;
        var unit = age.TotalMinutes < 60 ? TimeSpan.FromMinutes(1) : age.TotalHours < 24 ? TimeSpan.FromHours(1) : age.TotalDays < 7 ? TimeSpan.FromDays(1)
            : age.TotalDays < 30 ? TimeSpan.FromDays(7) : age.TotalDays < 365 ? TimeSpan.FromDays(30) : TimeSpan.FromDays(365);
        return (now - unit * Math.Floor(age / unit)).ToUnixTimeSeconds();
    }

    private List<object> Entries(List<Item> items, int first, int last) => [.. items.Skip(first - 1).Take(last - first + 1).Select(item => new
    {
        id = item.Id, title = item.Title, url = "https://www.youtube.com/watch?v=" + item.Id, live_status = item.Status,
        duration = item.Seconds > 0 ? item.Seconds : (int?)null,
        timestamp = item.Status is null ? Rough(item.At) : (long?)null,
    })];
}
