using PocketMusic.Core.Acquisition;

namespace PocketMusic.Core.Podcasts;

/// <summary>
/// The addresses of YouTube a podcast is made of. A subscription keeps the public feed of its channel or playlist as its address, so the same
/// address goes into OPML and is understood by other apps.
/// </summary>
public static class YouTubeFeed
{
    private const string Base = "https://www.youtube.com/feeds/videos.xml";
    internal const string ChannelKey = "channel_id";
    internal const string PlaylistKey = "playlist_id";

    // The list of the videos of a channel without its Shorts and streams.
    private const string LongVideosPrefix = "UULF";

    // The servers the podcasts of YouTube are read from are the ones an ordinary podcast is not.
    private const string Media = ".googlevideo.com";
    private static readonly string[] Pictures = [".yt3.googleusercontent.com", ".yt3.ggpht.com", ".i.ytimg.com"];
    private static readonly string[] Hosts =
        [".youtube.com", ".youtu.be", ".youtube-nocookie.com", ".youtube.googleapis.com", ".ytimg.com", Media, .. Pictures];

    internal static Uri OfChannel(string id) => new($"{Base}?{ChannelKey}={id}");

    /// <summary>
    /// The feed of a playlist; the automatic lists of the uploads of a channel stand for the channel.
    /// </summary>
    /// <param name="id">
    /// The ID of the playlist.
    /// </param>
    /// <returns>
    /// The address.
    /// </returns>
    internal static Uri OfPlaylist(string id) =>
        id.StartsWith("UU", StringComparison.Ordinal) && id.Length is 24 or 26 ? OfChannel("UC" + id[^22..]) : new($"{Base}?{PlaylistKey}={id}");

    /// <summary>
    /// The feed of the videos of a channel without Shorts and streams.
    /// </summary>
    /// <param name="channel">
    /// The ID of the channel.
    /// </param>
    /// <returns>
    /// The address.
    /// </returns>
    internal static Uri LongVideos(string channel) => new($"{Base}?{PlaylistKey}={LongVideosPrefix}{channel[2..]}");

    internal static string? Channel(Uri feed) => Value(feed, ChannelKey) is { } id && IsChannelId(id) ? id : null;

    internal static string? Playlist(Uri feed) => Value(feed, PlaylistKey) is { } id && IsPlaylistId(id) ? id : null;

    /// <summary>
    /// Whether the address is the feed of a channel or a playlist, exactly as the app writes it.
    /// </summary>
    /// <param name="feed">
    /// The address.
    /// </param>
    /// <returns>
    /// <see langword="true"/> for a feed of YouTube.
    /// </returns>
    public static bool Is(Uri feed) => Channel(feed) is not null || Playlist(feed) is not null;

    /// <summary>
    /// Whether the address is on a server of YouTube: its pages, its pictures or its media. Nothing of them is asked for as an ordinary feed.
    /// </summary>
    /// <param name="address">
    /// The address.
    /// </param>
    /// <returns>
    /// <see langword="true"/> for a server of YouTube, however its name is written.
    /// </returns>
    internal static bool IsHost(Uri address)
    {
        var host = "." + address.IdnHost.TrimEnd('.');
        return Hosts.Any(name => host.EndsWith(name, StringComparison.OrdinalIgnoreCase));
    }

    internal static bool IsMedia(Uri address) => address.IdnHost.EndsWith(Media, StringComparison.Ordinal);

    internal static bool IsPicture(Uri address) => address.AbsolutePath.Length > 1 && address.Query.Length == 0 && Pictures.Contains("." + address.IdnHost);

    /// <summary>
    /// Brings the ways other apps write the address of a channel or a playlist to the one address of its feed.
    /// </summary>
    /// <param name="address">
    /// The address of a subscription.
    /// </param>
    /// <returns>
    /// The address of the feed; the address of the page for a channel known by its name only; any other address as it is.
    /// </returns>
    internal static Uri Canonical(Uri address)
    {
        if (!IsHost(address) || VideoLink.Parse(address.AbsoluteUri) is not { } link)
            return address;
        return link.Kind == VideoLinkKind.Page ? new(link.Value) : link.Feed ?? address;
    }

    internal static Uri Watch(string video) => new("https://www.youtube.com/watch?v=" + video);

    internal static string? Video(Uri address) => address.IdnHost == "www.youtube.com" && address.AbsolutePath == "/watch" &&
        address.Query.StartsWith("?v=", StringComparison.Ordinal) && IsVideoId(address.Query[3..]) ? address.Query[3..] : null;

    internal static bool IsVideoId(string? id) => id?.Length == 11 && IsId(id);

    internal static bool IsChannelId(string? id) => id?.Length == 24 && id.StartsWith("UC", StringComparison.Ordinal) && IsId(id);

    // «LL», «WL» and the mixes of YouTube («RD…») belong to one person: they have no public list.
    internal static bool IsPlaylistId(string? id) => id?.Length is >= 13 and <= 80 && !id.StartsWith("RD", StringComparison.Ordinal) && IsId(id);

    private static bool IsId(string id) => id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static string? Value(Uri feed, string key) => feed.AbsoluteUri.StartsWith($"{Base}?{key}=", StringComparison.Ordinal)
        ? feed.AbsoluteUri[(Base.Length + key.Length + 2)..] : null;
}

public enum VideoLinkKind
{
    Channel,
    Playlist,
    Video,

    /// <summary>
    /// The page of a channel by its name (<c>/@name</c>, <c>/c/name</c>, <c>/user/name</c>): YouTube tells its ID.
    /// </summary>
    Page,
}

/// <summary>
/// What a link of YouTube names for a subscription.
/// </summary>
/// <param name="Kind">
/// The kind of the link.
/// </param>
/// <param name="Value">
/// The ID, or the address of the page of a channel.
/// </param>
public sealed record VideoLink(VideoLinkKind Kind, string Value)
{
    /// <summary>
    /// The address of the feed, when the link tells it by itself.
    /// </summary>
    internal Uri? Feed => Kind switch
    {
        VideoLinkKind.Channel => YouTubeFeed.OfChannel(Value),
        VideoLinkKind.Playlist => YouTubeFeed.OfPlaylist(Value),
        _ => null,
    };

    /// <summary>
    /// Reads the first link of YouTube in a text; a name with «@» alone is a channel too.
    /// </summary>
    /// <param name="text">
    /// The text the owner entered or shared.
    /// </param>
    /// <returns>
    /// The link; <see langword="null"/> when the text has none.
    /// </returns>
    public static VideoLink? Parse(string text)
    {
        text = text.Trim();
        if (text.StartsWith('@') && text.Length > 1 && !text.Any(char.IsWhiteSpace) && !text.Contains('/'))
            return new(VideoLinkKind.Page, "https://www.youtube.com/" + Uri.EscapeDataString(text).Replace("%40", "@", StringComparison.Ordinal));
        foreach (var link in DownloadLinks.Extract(text))
        {
            if (!Uri.TryCreate(link.Url, UriKind.Absolute, out var address) || !YouTubeFeed.IsHost(address))
                continue;
            if (Read(link, address) is { } found)
                return found;
        }
        return null;
    }

    private static VideoLink? Read(DownloadLink link, Uri address)
    {
        var path = address.AbsolutePath.Trim('/').Split('/');
        if (path is ["feeds", "videos.xml"])
            return address.Query.TrimStart('?').Split('&').Select(ReadFeed).FirstOrDefault(found => found is not null);
        if (path is ["channel" or "browse", var id, ..] && YouTubeFeed.IsChannelId(id))
            return new(VideoLinkKind.Channel, id);
        if (path[0].StartsWith('@') && path[0].Length > 1)
            return new(VideoLinkKind.Page, "https://www.youtube.com/" + path[0]);
        if (path is ["c" or "user", var name, ..] && name.Length > 0)
            return new(VideoLinkKind.Page, $"https://www.youtube.com/{path[0]}/{name}");
        return link.Type switch
        {
            LinkType.Track when YouTubeFeed.IsVideoId(link.Id) => new(VideoLinkKind.Video, link.Id!),
            LinkType.Playlist or LinkType.Album when YouTubeFeed.IsPlaylistId(link.Id) => new(VideoLinkKind.Playlist, link.Id!),
            _ => null,
        };
    }

    // One part of the query of a feed. The oldest feeds name the channel by its user.
    private static VideoLink? ReadFeed(string part)
    {
        var split = part.IndexOf('=');
        var value = part[(split + 1)..];
        return (split < 0 ? "" : part[..split]) switch
        {
            YouTubeFeed.ChannelKey when YouTubeFeed.IsChannelId(value) => new(VideoLinkKind.Channel, value),
            // The list of the uploads of a channel stands for the channel.
            YouTubeFeed.PlaylistKey when YouTubeFeed.IsPlaylistId(value) => YouTubeFeed.Channel(YouTubeFeed.OfPlaylist(value)) is { } channel
                ? new(VideoLinkKind.Channel, channel) : new(VideoLinkKind.Playlist, value),
            "user" when value.Length > 0 => new(VideoLinkKind.Page, "https://www.youtube.com/user/" + value),
            _ => null,
        };
    }
}
