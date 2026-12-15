using PocketMusic.Core.Sources.Links;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.Soulseek;
using System.Text.RegularExpressions;

namespace PocketMusic.Core.Acquisition;

/// <summary>
/// The kind of media inferred from a shared address.
/// </summary>
public enum LinkType
{
    /// <summary>
    /// A site whose extractor determines the media type.
    /// </summary>
    Unknown,
    /// <summary>
    /// One recording.
    /// </summary>
    Track,
    /// <summary>
    /// An ordered release with shared album metadata.
    /// </summary>
    Album,
    /// <summary>
    /// An ordered list of recordings.
    /// </summary>
    Playlist,
    /// <summary>
    /// An artist profile or channel, eligible for artist lookup.
    /// </summary>
    Channel,
    /// <summary>
    /// A Bandcamp address that the bundled runtime cannot download.
    /// </summary>
    Bandcamp,
    /// <summary>
    /// A known page that does not represent downloadable media.
    /// </summary>
    Unsupported,
    /// <summary>
    /// A public description for search or navigation, never an extractor job.
    /// </summary>
    MusicService,
}

/// <summary>
/// A normalized address, its source, and any identity available before resolution.
/// </summary>
/// <param name="Url">
/// Normalized address shared by the owner.
/// </param>
/// <param name="Source">
/// Provider name or host used for acquisition.
/// </param>
/// <param name="Type">
/// Kind inferred locally.
/// </param>
/// <param name="Id">
/// Recording or collection identity, when available.
/// </param>
/// <param name="Artist">
/// Artist name inferred from the address, when available.
/// </param>
public sealed record DownloadLink(string Url, string Source, LinkType Type, string? Id = null, string? Artist = null)
{
    public MusicLink? Music { get; init; }

    /// <summary>
    /// The file another phone shares in Soulseek, when the link names one.
    /// </summary>
    public SoulseekLink? Soulseek { get; init; }

    /// <summary>
    /// What the download of a Bandcamp track needs, when the link carries it.
    /// </summary>
    internal LinkMetadata? Bandcamp { get; init; }

    /// <summary>
    /// Builds the initial job, including local refusals and source preferences.
    /// </summary>
    public DownloadRequest Request(bool youtubeEnabled, bool soundCloudEnabled = true)
    {
        if (Soulseek is { } file)
            return file.Request();
        if (Bandcamp is { } bandcamp)
            return new(DownloadKind.Track, new(Source, Id, SharedPages.WithoutMark(Url), InitialTitle, Quality: "MP3 128") { Link = bandcamp });
        var reason = Type switch
        {
            LinkType.MusicService => throw new InvalidOperationException("Music links must be opened in search."),
            LinkType.Unsupported => DownloadReason.Unsupported,
            LinkType.Channel => DownloadReason.Channel,
            LinkType.Bandcamp => DownloadReason.Bandcamp,
            _ when Source is "YouTube" or "YouTubeMusic" && !youtubeEnabled => DownloadReason.SourceDisabled,
            _ when Source == "SoundCloud" && !soundCloudEnabled => DownloadReason.SourceDisabled,
            _ => DownloadReason.None,
        };
        return new(DownloadKind.Link, new(Source, Id, Url, InitialTitle, Artist)
        {
            Link = new(Type), InitialReason = reason,
        });
    }

    /// <summary>
    /// The job label available before asking the source.
    /// </summary>
    public string InitialTitle =>
        Soulseek is { } file ? file.Title : Bandcamp is not null && BandcampTitle(Url) is { } page ? page
        : Source == "SoundCloud" && SoundCloudTitle(Url) is { } named ? named : Source == "YouTubeMusic" ? "YouTube Music" : Source;

    // The address of a SoundCloud track or set names it (soundcloud.com/<account>/<name>, .../sets/<name>): until SoundCloud is asked,
    // or when it is switched off, the job shows that name rather than the name of the source.
    private static string? SoundCloudTitle(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return null;
        var path = uri.AbsolutePath.Trim('/').Split('/');
        var slug = path switch
        {
            [_, "sets", var set, ..] => set,
            [_, var track, ..] => track,
            _ => null,
        };
        return Words(slug);
    }

    private static string? BandcampTitle(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.AbsolutePath.Trim('/').Split('/') is ["track", var track, ..] ? Words(track) : null;

    private static string? Words(string? slug)
    {
        if (slug is null)
            return null;
        var words = Uri.UnescapeDataString(slug).Replace('-', ' ').Replace('_', ' ').Trim();
        return words.Length == 0 ? null : char.ToUpperInvariant(words[0]) + words[1..];
    }
}

/// <summary>
/// Finds and classifies shared web addresses without contacting a source.
/// </summary>
public static partial class DownloadLinks
{
    [GeneratedRegex("""(?<![\w@./-])(?:https?://|www\.|(?:[a-z0-9-]+\.)+[a-z]{2,63}(?=[/?#]))[^\s<>"«»]+""", RegexOptions.IgnoreCase)]
    private static partial Regex Addresses();

    /// <summary>
    /// Returns distinct downloadable or locally recognized addresses in text order.
    /// </summary>
    public static IReadOnlyList<DownloadLink> Extract(string? text)
    {
        // A link of the site stands for the address it carries.
        text = Sharing.ShareLinks.UnwrapAll(text ?? "");
        // The names inside a link of the app may look like addresses of sites: it is taken first, and the rest is read without it.
        var own = SoulseekLink.Addresses().Matches(text);
        var rest = own.Count == 0 ? text : SoulseekLink.Addresses().Replace(text, m => new string(' ', m.Length));
        return own.Concat(Addresses().Matches(rest)).OrderBy(m => m.Index)
            .Select(m => Parse(TrimPunctuation(m.Value))).OfType<DownloadLink>()
            .DistinctBy(l => (l.Source, Identity: l.Music is null ? l.Id ?? l.Url : l.Url, l.Type)).ToList();
    }

    internal static string WithoutAddresses(string text) => Addresses().Replace(SoulseekLink.Addresses().Replace(text, " "), " ");

    internal static string PlaylistKey(string url) => Parse(url) is { Source: "YouTube" or "YouTubeMusic", Type: LinkType.Playlist, Id: { } id }
        ? "https://www.youtube.com/playlist?list=" + id : url;

    private static string TrimPunctuation(string value)
    {
        value = value.TrimEnd('.', ',', ';', '!', '?', '\'');
        while (value.EndsWith(')') && value.Count(c => c == ')') > value.Count(c => c == '('))
            value = value[..^1];
        return value;
    }

    /// <summary>
    /// Normalizes and classifies an HTTP or HTTPS address, or a link of the app's own scheme.
    /// </summary>
    public static DownloadLink? Parse(string text)
    {
        if (text.StartsWith(SoulseekLink.Scheme + ":", StringComparison.OrdinalIgnoreCase))
            return SoulseekLink.Parse(text) is { } file
                ? new(file.Address, SourceIds.Soulseek, LinkType.Track, SoulseekReference.Id(file.Hit), file.Artist) { Soulseek = file } : null;
        if (SharedPages.BandcampTrack(text) is { } bandcamp)
            return bandcamp;
        if (!text.Contains("://", StringComparison.Ordinal))
            text = "https://" + text;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http")
            || uri.UserInfo.Length != 0 || uri.Host.Length == 0)
            return null;
        // A link of the site of the app that could not be read is no page to download.
        if (Sharing.ShareLinks.IsSiteLink(text))
            return null;

        if (MusicLinks.Parse(text) is { } music)
            return new(music.Url, music.Service.ToString(), LinkType.MusicService, music.Id) { Music = music };

        var query = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Where(s => s.Split('=')[0].ToLowerInvariant() is not ("si" or "feature" or "fbclid" or "gclid")
                && !s.StartsWith("utm_", StringComparison.OrdinalIgnoreCase)).ToList();
        string? Value(string key) => query.FirstOrDefault(q => q.StartsWith(key + "=", StringComparison.Ordinal))?[(key.Length + 1)..];
        var url = new UriBuilder(uri) { Query = string.Join('&', query) }.Uri.AbsoluteUri;
        var host = uri.IdnHost;
        bool Domain(string domain) => host == domain || host.EndsWith("." + domain, StringComparison.Ordinal);
        var path = uri.AbsolutePath.Trim('/').Split('/');
        if (Domain("bandcamp.com")) return new(url, SourceIds.Bandcamp, LinkType.Bandcamp);
        if (Domain("soundcloud.com"))
        {
            if (host is "soundcloud.com" or "www.soundcloud.com" or "m.soundcloud.com" &&
                (path is [var profile] && profile.Length > 0 || path is [_, "tracks" or "albums" or "reposts" or "likes" or "sets"]))
                return new(url, "SoundCloud", LinkType.Channel, Artist: Uri.UnescapeDataString(path[0]));
            return new(url, "SoundCloud", path is [_, "sets", ..] ? LinkType.Playlist : LinkType.Unknown);
        }
        if (!Domain("youtube.com") && host != "youtu.be") return new(url, host, LinkType.Unknown);
        var source = host == "music.youtube.com" ? "YouTubeMusic" : "YouTube";
        var segment = path.ElementAtOrDefault(1);
        if (path[0].StartsWith('@') || path[0] is "channel" or "user" or "c" || path[0] == "browse" && segment?.StartsWith("UC", StringComparison.Ordinal) == true)
            return new(url, source, LinkType.Channel, Artist: path[0].StartsWith('@') ? Uri.UnescapeDataString(path[0][1..])
                : path[0] is "user" or "c" ? segment : null);
        if (path[0] is "feed" or "results") return new(url, source, LinkType.Unsupported);
        var video = host == "youtu.be" ? path[0] : path[0] == "watch" ? Value("v") : path[0] is "shorts" or "embed" or "live" ? segment : null;
        if (!string.IsNullOrEmpty(video)) return new(url, source, LinkType.Track, video);
        if (Value("list") is { } list)
            return new(url, source, list.StartsWith("OLAK5uy", StringComparison.Ordinal) ? LinkType.Album : LinkType.Playlist, list);
        if (path[0] == "browse" && segment?.StartsWith("MPREb_", StringComparison.Ordinal) == true)
            return new(url, source, LinkType.Album, segment);
        return new(url, source, LinkType.Unknown);
    }
}

/// <summary>
/// Persists source metadata and collection availability across retries and publication.
/// </summary>
/// <param name="Type">
/// Resolved item kind.
/// </param>
/// <param name="AlbumArtist">
/// Common artist of an album edition.
/// </param>
/// <param name="Year">
/// Source release year.
/// </param>
/// <param name="TrackNumber">
/// One-based track number within the release.
/// </param>
/// <param name="Officiality">
/// Source classification of the recording or channel.
/// </param>
/// <param name="EditionMismatch">
/// Whether the source duration disagrees with the independent edition.
/// </param>
/// <param name="Container">
/// Original downloaded container.
/// </param>
/// <param name="Bitrate">
/// Original audio bitrate in kbit/s.
/// </param>
/// <param name="Available">
/// Number of available collection entries.
/// </param>
/// <param name="Total">
/// Total number of collection entries.
/// </param>
/// <param name="Matched">
/// Whether the title, artist and album of the job were matched by the app (a copy chosen in the network search); the extractor's
/// own title of the video never replaces them.
/// </param>
public sealed record LinkMetadata(LinkType Type, string? AlbumArtist = null, int? Year = null, int? TrackNumber = null,
    string? Officiality = null, bool EditionMismatch = false, string? Container = null, double? Bitrate = null,
    int? Available = null, int? Total = null, bool Matched = false, string? BandId = null, string? ReleaseId = null, string? SourcePage = null)
{
    /// <summary>
    /// The source supplied the job title before the link could expand into tracks.
    /// </summary>
    public bool TitleResolved { get; init; }

    /// <summary>
    /// The account of the source that uploaded the item (SoundCloud), kept in the provenance.
    /// </summary>
    public string? Account { get; init; }

    public string? Isrc { get; init; }

    /// <summary>
    /// The artists of the track when the source names several separately.
    /// </summary>
    public IReadOnlyList<string>? Artists { get; init; }

    /// <summary>
    /// How the file came: <c>stream</c> for a stream of the source (SoundCloud gives no original without an account).
    /// </summary>
    public string? Delivery { get; init; }
}
