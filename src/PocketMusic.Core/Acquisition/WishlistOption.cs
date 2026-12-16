using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.Soulseek;

namespace PocketMusic.Core.Acquisition;

/// <summary>
/// One copy of «Нужен ваш выбор» for a track of «Желаемое».
/// </summary>
/// <param name="Source">
/// The source of the copy.
/// </param>
/// <param name="SourceId">
/// Its ID there.
/// </param>
/// <param name="Candidate">
/// The row of the sheet: the source, the version, the quality and the duration.
/// </param>
/// <param name="Request">
/// The download of the copy.
/// </param>
public sealed record WishlistOption(string Source, string SourceId, DownloadCandidate Candidate, DownloadRequest Request)
{
    /// <summary>
    /// The file of the collection the copy is for, when the wish «Копия лучше» already has its track.
    /// </summary>
    public WishlistReplacement? Replacement { get; init; }

    /// <summary>
    /// Describes a copy a search found.
    /// </summary>
    /// <param name="item">
    /// The wish: its title, artist and album go into the download, not those of the source.
    /// </param>
    /// <param name="copy">
    /// The copy.
    /// </param>
    /// <param name="version">
    /// The version the copy names.
    /// </param>
    /// <returns>
    /// The option.
    /// </returns>
    internal static WishlistOption Of(WishlistItem item, NormalizedCopy copy, RecordingVersion version)
    {
        var raw = copy.Raw;
        var request = RequestOf(item, copy);
        var quality = QualityOf(raw)?.Caption;
        var candidate = raw.Soulseek is { } soulseek ? SoulseekSearch.Candidate(soulseek.Hit, raw.DurationMs)
            : new DownloadCandidate(raw.Ref, copy.Title, VersionLabels.Of(version) is { Count: > 0 } labels ? string.Join(" · ", labels) : null, quality,
                raw.Source, raw.DurationMs, NetworkDownloads.UrlOf(raw))
            {
                PageId = raw.Source == SourceIds.Bandcamp ? raw.ArtistId : null,
                ReleaseId = raw.Source == SourceIds.Bandcamp ? raw.AlbumId : null,
            };
        return new(raw.Source, raw.Id, candidate, request);
    }

    /// <summary>
    /// The download of a copy for a wish.
    /// </summary>
    internal static DownloadRequest RequestOf(WishlistItem item, NormalizedCopy copy)
    {
        var request = NetworkDownloads.Track(copy);
        return request with
        {
            Item = request.Item with
            {
                Title = item.Title,
                Artist = item.Artist ?? request.Item.Artist,
                Album = item.Album ?? request.Item.Album,
                ExpectedDurationMs = request.Item.ExpectedDurationMs ?? item.DurationMs,
                ExpectedSize = request.Item.ExpectedSize ?? copy.Raw.SizeBytes,
                Quality = request.Item.Quality ?? QualityOf(copy.Raw)?.Caption,
            },
        };
    }

    /// <summary>
    /// The quality a source declares for a copy.
    /// </summary>
    internal static QualityFacts? QualityOf(RawResult raw) => (raw.Format ?? (raw.Soulseek is null ? null : BetterCopySearch.FormatOf(raw))) is { } format
        ? new QualityFacts(format.Codec, format.BitrateKbps)
        {
            Evidence = QualityEvidence.Declared, Officiality = raw.Officiality,
            V0 = format.Codec == "mp3" && QualityTarget.NamesV0(raw.Soulseek?.Hit.File.Path, raw.Title),
        } : null;
}

/// <summary>
/// What a copy of «Желаемое» replaces: the track, the version of its file the copy was weighed against, and what the source told.
/// </summary>
/// <param name="TrackId">
/// The track.
/// </param>
/// <param name="FileId">
/// Its file.
/// </param>
/// <param name="Sha256">
/// The bytes of the file.
/// </param>
/// <param name="Candidate">
/// The facts of the copy, for the check after the download.
/// </param>
public sealed record WishlistReplacement(long TrackId, long FileId, string Sha256, CopyCandidate Candidate);
