using PocketMusic.Core.Sources.YouTube;

namespace PocketMusic.Core.Acquisition;

/// <summary>
/// Source artwork associated with a download, including the size of the full release when known.
/// </summary>
public sealed record DownloadArtwork(string? AlbumSource = null, string? AlbumId = null, string? AlbumUrl = null,
    int? TrackCount = null, IReadOnlyList<DownloadThumbnail>? Thumbnails = null)
{
    internal string? ReleaseKey => AlbumSource is not null && AlbumId is not null ? AlbumSource + ":" + AlbumId : null;

    internal static DownloadArtwork YouTubeAlbum(string id, AlbumEdition edition) =>
        new("YouTubeMusic", edition.BrowseId ?? id, edition.CoverUrl, edition.Tracks.Count);

    internal static bool IsSingle(DownloadArtwork? artwork, LinkMetadata? link, long? parentId) =>
        artwork?.TrackCount == 1 ||
        (artwork is { AlbumId: null, TrackCount: null } or null) && parentId is null && link is (null or { Type: LinkType.Track });

    internal static DownloadArtwork? Combine(DownloadArtwork? known, DownloadArtwork? resolved)
    {
        if (known is null || resolved is null)
            return known ?? resolved;
        var sameRelease = known.ReleaseKey is null || resolved.ReleaseKey is null || known.ReleaseKey == resolved.ReleaseKey;
        return new(known.AlbumSource ?? resolved.AlbumSource, known.AlbumId ?? resolved.AlbumId,
            known.AlbumUrl ?? (sameRelease ? resolved.AlbumUrl : null),
            known.TrackCount ?? (sameRelease ? resolved.TrackCount : null),
            (resolved.Thumbnails ?? []).Concat(known.Thumbnails ?? []).DistinctBy(t => t.Url).ToArray());
    }
}

/// <summary>
/// A track image offered by a source, with any dimensions it advertises.
/// </summary>
public sealed record DownloadThumbnail(string Url, int? Width = null, int? Height = null);
