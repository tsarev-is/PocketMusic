using PocketMusic.Core.Sources.Soulseek;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Text;

namespace PocketMusic.Core.Search.Online;

/// <summary>
/// Builds the download requests for network copies. A card acts on the copy that was shown at the moment of the tap, so every
/// request is made from a copy, never from a card that a later result may change.
/// </summary>
public static class NetworkDownloads
{
    /// <summary>
    /// Gets the address of a copy.
    /// </summary>
    /// <param name="copy">
    /// The copy.
    /// </param>
    /// <returns>
    /// The address that the extractor opens.
    /// </returns>
    public static string UrlOf(RawResult copy) => copy.Source switch
    {
        // The page of the track; yt-dlp opens a SoundCloud track by its ID too.
        Sources.SoundCloud.SoundCloudParser.SourceName => copy.PageUrl ?? copy.Url ?? (copy.Kind == RawKind.Track
            ? "https://api.soundcloud.com/tracks/" + Uri.EscapeDataString(copy.Id)
            : "https://api.soundcloud.com/playlists/" + Uri.EscapeDataString(copy.Id)),
        _ => copy.Url ?? (copy.Kind == RawKind.Track
            ? "https://music.youtube.com/watch?v=" + Uri.EscapeDataString(copy.Id)
            : "https://music.youtube.com/browse/" + Uri.EscapeDataString(copy.Id)),
    };

    /// <summary>
    /// Makes the request that downloads one copy.
    /// </summary>
    /// <param name="copy">
    /// The copy of the card at the moment of the tap.
    /// </param>
    /// <returns>
    /// The request.
    /// </returns>
    public static DownloadRequest Track(NormalizedCopy copy)
    {
        var raw = copy.Raw;
        if (raw.Soulseek is { } soulseek)
        {
            var parsed = SoulseekPaths.Parse(soulseek.Hit.File);
            return new(DownloadKind.Track, new DownloadItem(raw.Source, raw.Id, raw.Url, copy.Title,
                string.Join(", ", copy.Artists), parsed.Album, ExpectedDurationMs: parsed.DurationMs, ExpectedSize: soulseek.Hit.File.Size,
                Quality: parsed.Quality)
            {
                TargetRecordingMbid = copy.Mbid,
                Link = new(LinkType.Track, Year: parsed.Year, TrackNumber: parsed.Number, Matched: true) { Isrc = copy.TargetIsrc },
            });
        }
        return new DownloadRequest(
            DownloadKind.Track,
            new DownloadItem(raw.Source, raw.Id, UrlOf(raw), copy.Title, copy.Artists.Count > 0 ? string.Join(", ", copy.Artists) : null, raw.Album,
                ExpectedDurationMs: raw.DurationMs, Quality: raw.Source == SourceIds.Bandcamp ? "MP3 128" : null)
            {
                TargetRecordingMbid = copy.Mbid,
                Artwork = raw.Source is "YouTube" or "YouTubeMusic"
                    ? new DownloadArtwork(raw.AlbumId is null ? null : raw.Source, raw.AlbumId,
                        Thumbnails: raw.ThumbnailUrl is { } url ? [new(url)] : null)
                    : null,
                Link = new LinkMetadata(LinkType.Track, Officiality: raw.Source == Sources.SoundCloud.SoundCloudParser.SourceName
                    ? Sources.SoundCloud.SoundCloudOfficiality.Label(raw.Officiality)
                    : raw.Officiality >= 1 ? "music_track" : raw.Officiality >= 0.8 ? "official_channel" : "video",
                    Matched: raw.Source != SourceIds.Bandcamp, BandId: raw.Source == SourceIds.Bandcamp ? raw.ArtistId : null,
                    ReleaseId: raw.Source == SourceIds.Bandcamp ? raw.AlbumId : null, SourcePage: raw.SourcePage)
                {
                    Isrc = copy.TargetIsrc,
                    // Several artists of YouTube Music each have a page of their own. A text with commas is only a text.
                    Artists = raw is { Source: "YouTubeMusic", ArtistId: not null, ArtistIsChannel: false, Artists.Count: > 1 } ? copy.Artists : null,
                },
            });
    }

    /// <summary>
    /// Makes the request for a known target after stage 1: the accepted copy, or a job that waits for the owner's choice.
    /// </summary>
    /// <param name="title">
    /// The wanted title.
    /// </param>
    /// <param name="artist">
    /// The wanted artist.
    /// </param>
    /// <param name="album">
    /// The wanted album.
    /// </param>
    /// <param name="durationMs">
    /// The wanted duration.
    /// </param>
    /// <param name="decision">
    /// The decision of stage 1.
    /// </param>
    /// <returns>
    /// The request; <see langword="null"/> when no copy fits.
    /// </returns>
    public static DownloadRequest? Target(string title, string? artist, string? album, long? durationMs, TargetDecision decision)
    {
        switch (decision.Outcome)
        {
            case TargetOutcome.Accept:
                var accepted = Track(decision.Options[0].Copy);
                return accepted with { Item = accepted.Item with { Title = title, Artist = artist ?? accepted.Item.Artist, Album = album } };
            case TargetOutcome.Choose:
                var candidates = decision.Options.Select(o => new DownloadCandidate(
                    o.Copy.Ref, o.Copy.Title, VersionLabels.Of(o.Version) is { Count: > 0 } labels ? string.Join(" · ", labels) : null, null, o.Copy.Raw.Source,
                    o.Copy.Raw.DurationMs, UrlOf(o.Copy.Raw))).ToList();
                return new DownloadRequest(
                    DownloadKind.Track,
                    // The identity of the wanted recording: the job waits for a choice and takes the real ID from the chosen copy, but until
                    // then two different wanted recordings with one title must not collapse into one job.
                    new DownloadItem("YouTubeMusic", WantedId(title, artist, album, durationMs), null, title, artist, album, ExpectedDurationMs: durationMs)
                    {
                        Link = new LinkMetadata(LinkType.Track, Matched: true),
                    },
                    Candidates: candidates);
            default:
                return null;
        }
    }

    public static DownloadRequest SoulseekTrack(NormalizedCopy selected, IEnumerable<NormalizedCopy> alternatives)
    {
        if (selected.Raw.Soulseek is not { } target)
            return Track(selected);
        var profile = QualityProfile.GroupOf(selected.Raw.Format);
        var codec = selected.Raw.Format?.Codec;
        var others = alternatives
            .Where(other => other.Version == selected.Version && other.Raw.Format?.Codec == codec &&
                QualityProfile.GroupOf(other.Raw.Format) == profile)
            .Select(other => other.Raw.Soulseek?.Hit).OfType<SoulseekHit>()
            .Where(hit => SoulseekReference.Id(hit) != selected.Raw.Id);
        var candidates = new[] { target.Hit }.Concat(SoulseekReference.Order(others))
            .DistinctBy(SoulseekReference.Id).Select(hit => SoulseekSearch.Candidate(hit, selected.Raw.DurationMs)).ToArray();
        return Track(selected) with { Candidates = candidates };
    }

    private static string WantedId(string title, string? artist, string? album, long? durationMs) =>
        "target:" + NameNormalizer.Normalize(artist ?? "") + "|" + NameNormalizer.Normalize(title) + "|" + NameNormalizer.Normalize(album ?? "") + "|" + durationMs;
}
