using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Search;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;

namespace PocketMusic.Search;

/// <summary>
/// A request from Downloads to look for another copy of a job.
/// </summary>
public sealed class SearchIntent(string query, SearchChip chip, FailedCopy? failedCopy) : EventArgs
{
    /// <summary>
    /// The text to search, or an empty field when the job has no name.
    /// </summary>
    public string Query { get; } = query;

    /// <summary>
    /// The result type to show first.
    /// </summary>
    public SearchChip Chip { get; } = chip;

    /// <summary>
    /// The failed copy, if the job knows its identity.
    /// </summary>
    public FailedCopy? FailedCopy { get; } = failedCopy;

    internal static SearchIntent FromDownload(DownloadJob job)
    {
        if (job.Kind == DownloadKind.Discography)
            return new(job.Artist?.Trim() ?? "", SearchChip.Artists, null);

        var (query, kind) = job.Kind switch
        {
            DownloadKind.Track => (Join(job.Artist, job.Title), (RawKind?)RawKind.Track),
            DownloadKind.Album => (Join(job.Artist, string.IsNullOrWhiteSpace(job.Album) ? job.Title : job.Album),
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
        var failed = query.Length > 0 && !string.IsNullOrWhiteSpace(source) && !string.IsNullOrWhiteSpace(job.SourceId)
            ? new FailedCopy(source, job.SourceId, kind)
            : null;
        return new(query, chip, failed);
    }

    private static (string Query, RawKind? Kind) LinkQuery(DownloadJob job)
    {
        var title = LinkTitle(job);
        if (title.Length == 0)
            return ("", null);

        return (Join(job.Artist, title), job.Link?.Type switch
        {
            LinkType.Track => RawKind.Track,
            LinkType.Album => RawKind.Album,
            _ => null,
        });
    }

    private static string Join(string? artist, string title) =>
        string.Join(" ", new[] { artist?.Trim(), title.Trim() }.Where(name => !string.IsNullOrEmpty(name)));

    private static string LinkTitle(DownloadJob job)
    {
        var title = job.Title.Trim();
        if (job.Link?.TitleResolved == true)
            return title;

        var initial = job.Url is { } url ? DownloadLinks.Parse(url)?.InitialTitle : null;
        // Older jobs kept a label even before the extractor resolved the address.
        return title == initial || title == job.Source || title == job.SourceId || title == job.TargetRef || title == job.Url
            || (job.Source == "YouTubeMusic" && title == "YouTube Music")
            ? ""
            : title;
    }
}
