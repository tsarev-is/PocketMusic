using System.Text.Json;

namespace PocketMusic.Core.Podcasts;

/// <summary>
/// One of the videos of a list the extractor read.
/// </summary>
/// <param name="Id">
/// The ID of the video.
/// </param>
/// <param name="Title">
/// The title.
/// </param>
/// <param name="At">
/// About when it was published, in milliseconds; <see langword="null"/> when the list does not tell.
/// </param>
/// <param name="Duration">
/// The duration in milliseconds, or zero.
/// </param>
/// <param name="IsReady">
/// Whether it can be listened to: a stream that runs, an announced one and a video for the members of the channel can not.
/// </param>
/// <param name="IsPending">
/// Whether it is a stream that is not over: it runs or is announced.
/// </param>
internal sealed record ListedVideo(string Id, string Title, long? At, long Duration, bool IsReady, bool IsPending);

/// <summary>
/// The lists of a channel or a playlist as the extractor read them, newest first for a channel. The Shorts are left out.
/// </summary>
internal sealed record VideoList(string? ChannelId, string Title, string Author, string Description, Uri? Image,
    IReadOnlyList<ListedVideo> Videos, IReadOnlyList<ListedVideo> Streams)
{
    /// <summary>
    /// How many entries the list of the videos had, with the ones that were left out: only this length tells whether the list has ended.
    /// </summary>
    internal int VideosLength { get; init; }

    /// <summary>
    /// How many entries the list of the streams had.
    /// </summary>
    internal int StreamsLength { get; init; }

    /// <summary>
    /// Whether the reading broke off: the list may go on where it seems to end.
    /// </summary>
    internal bool IsCut { get; init; }

    /// <summary>
    /// The pages of the channel by its names: a shared link tells the name and not the ID.
    /// </summary>
    internal IReadOnlyList<string> Pages { get; init; } = [];

    internal IReadOnlyList<ListedVideo> Of(bool isStream) => isStream ? Streams : Videos;

    internal int Length(bool isStream) => isStream ? StreamsLength : VideosLength;

    /// <summary>
    /// Reads what the extractor printed for the page of a channel (its lists inside one another, or the only list it has), for one of its lists
    /// or for a playlist.
    /// </summary>
    /// <param name="page">
    /// The printed object.
    /// </param>
    /// <returns>
    /// The lists.
    /// </returns>
    internal static VideoList Parse(JsonElement page)
    {
        var videos = new List<ListedVideo>();
        var streams = new List<ListedVideo>();
        var (videosLength, streamsLength) = (0, 0);
        Read(page);
        var author = Text(page, "channel") ?? Text(page, "uploader") ?? "";
        return new(Text(page, "channel_id"), Text(page, "title") ?? author, author, Text(page, "description") ?? "", Picture(page), videos, streams)
        {
            VideosLength = videosLength,
            StreamsLength = streamsLength,
            Pages = VideoLink.Parse(Text(page, "uploader_id") ?? "") is { Kind: VideoLinkKind.Page } named ? [named.Value] : [],
        };

        void Read(JsonElement list)
        {
            var kind = Uri.TryCreate(Text(list, "webpage_url"), UriKind.Absolute, out var address) ? address.AbsolutePath.Split('/')[^1] : "";
            if (kind == "shorts")
                return;
            foreach (var entry in Entries(list))
            {
                if (entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty("entries", out _))
                {
                    Read(entry);
                    continue;
                }
                if (kind == "streams")
                    streamsLength++;
                else
                    videosLength++;
                if (Video(entry) is { } video)
                    (kind == "streams" ? streams : videos).Add(video);
            }
        }
    }

    /// <summary>
    /// Reads the channels of a page of the search.
    /// </summary>
    /// <param name="page">
    /// The printed object.
    /// </param>
    /// <returns>
    /// The channels.
    /// </returns>
    internal static IReadOnlyList<PodcastHit> Channels(JsonElement page) => Entries(page)
        .Select(entry => (Id: Text(entry, "channel_id") ?? Text(entry, "id"), Name: Text(entry, "channel") ?? Text(entry, "title"),
            Handle: Text(entry, "uploader_id") ?? ""))
        // A «Topic» channel YouTube made for the releases of an artist has no videos of its own.
        .Where(row => YouTubeFeed.IsChannelId(row.Id) && !string.IsNullOrWhiteSpace(row.Name) && !row.Name.EndsWith(" - Topic", StringComparison.Ordinal))
        .DistinctBy(row => row.Id)
        .Select(row => new PodcastHit(row.Name!, row.Handle, YouTubeFeed.OfChannel(row.Id!))).ToList();

    private static ListedVideo? Video(JsonElement entry)
    {
        if (Text(entry, "id") is not { } id || !YouTubeFeed.IsVideoId(id) || Text(entry, "title") is not { } title || string.IsNullOrWhiteSpace(title) ||
            title is "[Private video]" or "[Deleted video]" || Text(entry, "url")?.Contains("/shorts/", StringComparison.Ordinal) == true)
            return null;
        var isPending = Text(entry, "live_status") is "is_live" or "is_upcoming" or "post_live";
        var ready = !isPending &&
            Text(entry, "availability") is not ("subscriber_only" or "premium_only" or "needs_auth" or "private");
        return new(id, title.Trim(), Number(entry, "timestamp") is { } at and > 0 ? (long)at * 1000 : null,
            Number(entry, "duration") is { } seconds and > 0 and < 1e6 ? (long)(seconds * 1000) : 0, ready, isPending);
    }

    // The square picture of a channel; for a playlist the picture of its first video, without the marks of the page.
    private static Uri? Picture(JsonElement page)
    {
        if (page.ValueKind != JsonValueKind.Object || !page.TryGetProperty("thumbnails", out var pictures) || pictures.ValueKind != JsonValueKind.Array)
            return null;
        var list = pictures.EnumerateArray().ToList();
        var chosen = list.Where(row => Number(row, "width") is { } width && width == Number(row, "height")).Select(row => Text(row, "url")).LastOrDefault()
            ?? list.Where(row => Text(row, "id") == "avatar_uncropped").Select(row => Text(row, "url")).LastOrDefault()
            ?? list.Select(row => Text(row, "url")).LastOrDefault(url => url?.StartsWith("https://i.ytimg.com/", StringComparison.Ordinal) == true);
        return Uri.TryCreate(chosen?.Split('?')[0], UriKind.Absolute, out var address) ? address : null;
    }

    private static IEnumerable<JsonElement> Entries(JsonElement page) =>
        page.ValueKind == JsonValueKind.Object && page.TryGetProperty("entries", out var entries) && entries.ValueKind == JsonValueKind.Array
            ? entries.EnumerateArray() : [];

    private static double? Number(JsonElement row, string key) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetDouble(out var number) ? number : null;

    private static string? Text(JsonElement row, string key) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
