using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Search;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;

namespace PocketMusic.Search;

/// <summary>
/// An explicit request to start a network search from another screen.
/// </summary>
public sealed class SearchIntent(string query, SearchChip chip, SearchCopyOrigin? openedFrom = null) : EventArgs
{
    /// <summary>
    /// The text to search, or an empty field when the job has no name.
    /// </summary>
    public string Query { get; } = query.Trim();

    /// <summary>
    /// The result type to show first.
    /// </summary>
    public SearchChip Chip { get; } = chip;

    /// <summary>
    /// The copy that prompted the search, when its identity is known.
    /// </summary>
    public SearchCopyOrigin? OpenedFrom { get; } = openedFrom;

    /// <summary>
    /// Searches by the album title and the credited album artist, when specific.
    /// </summary>
    internal static SearchIntent Album(string? artist, string title, SearchCopyOrigin? openedFrom = null) =>
        new(QueryOf(artist, title), SearchChip.Albums, openedFrom is null ? null : openedFrom with { Kind = RawKind.Album });

    /// <summary>
    /// Searches by the track title and the credited performer, when specific.
    /// </summary>
    internal static SearchIntent Track(string? artist, string title, SearchCopyOrigin? openedFrom = null) =>
        new(QueryOf(artist, title), SearchChip.Tracks, openedFrom is null ? null : openedFrom with { Kind = RawKind.Track });

    /// <summary>
    /// Builds a search using the download's resolved metadata and source identity.
    /// </summary>
    internal static SearchIntent FromDownload(DownloadJob job)
    {
        if (job.Kind == DownloadKind.Discography)
            return new(job.Artist?.Trim() ?? "", SearchChip.Artists, null);

        var (query, kind) = job.Kind switch
        {
            DownloadKind.Track => (QueryOf(job.Artist, job.Title), (RawKind?)RawKind.Track),
            DownloadKind.Album => (QueryOf(job.Artist, string.IsNullOrWhiteSpace(job.Album) ? job.Title : job.Album),
                RawKind.Album),
            DownloadKind.Link => LinkQuery(job),
            _ => ("", null),
        };
        var chip = kind switch
        {
            RawKind.Track => SearchChip.Tracks,
            RawKind.Album => SearchChip.Albums,
            _ => SearchChip.All,
        };
        // YouTube Music returns YouTube videos under its own source ID.
        var source = job.Source == "YouTube" ? "YouTubeMusic" : job.Source;
        var origin = query.Length > 0 ? SearchCopyOrigin.Create(source, job.SourceId, SearchCopyReason.DownloadFailed, kind) : null;
        return new(query, chip, origin);
    }

    private static (string Query, RawKind? Kind) LinkQuery(DownloadJob job)
    {
        var title = LinkTitle(job);
        if (title.Length == 0)
            return ("", null);

        // A source that named the failed item of an address it could not type (soundcloud.com/<account>/<name>) named one track.
        return (QueryOf(job.Artist, title), job.Link switch
        {
            { Type: LinkType.Track } or { Type: LinkType.Unknown, TitleResolved: true } => RawKind.Track,
            { Type: LinkType.Album } => RawKind.Album,
            _ => null,
        });
    }

    private static string QueryOf(string? artist, string title)
    {
        artist = artist?.Trim();
        if (string.Equals(artist, TrackDescriptor.VariousArtistsName, StringComparison.OrdinalIgnoreCase))
            artist = null;
        return string.Join(" ", new[] { artist, title.Trim() }.Where(name => !string.IsNullOrEmpty(name)));
    }

    private static string LinkTitle(DownloadJob job)
    {
        var title = job.Title.Trim();
        if (job.Link?.TitleResolved == true)
            return title;

        var initial = job.Url is { } url ? DownloadLinks.Parse(url)?.InitialTitle : null;
        // Older jobs kept a label even before the extractor resolved the address.
        return title == initial || title == job.Source || title == job.SourceId || title == job.TargetRef || title == job.Url
            || (job.Source == "YouTubeMusic" && title == "YouTube Music")
            || (Uri.TryCreate(title, UriKind.Absolute, out var address) && address.Scheme is "http" or "https")
            ? ""
            : title;
    }
}
