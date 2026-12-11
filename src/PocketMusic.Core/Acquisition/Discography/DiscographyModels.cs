using System.Text.RegularExpressions;
using PocketMusic.Core.Metadata.MusicBrainz;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Text;

namespace PocketMusic.Core.Acquisition.Discography;

/// <summary>
/// The catalog categories shown by the discography filters.
/// </summary>
[Flags]
public enum ReleaseTypes
{
    None = 0,
    Album = 1,
    Ep = 2,
    Single = 4,
    Live = 8,
    Compilation = 16,
    Soundtrack = 32,
    Remix = 64,
    DjMix = 128,
    Demo = 256,
    Mixtape = 512,
    Other = 1024,
}

public sealed record DiscographyArtist(string Name, long? LocalId = null, string? NetworkId = null, string? NetworkImage = null, string Source = "YouTubeMusic")
{
    internal string Key => LocalId is { } id ? "artist:" + id :
        NetworkId is { Length: > 0 } source ? Source + ":" + source : "name:" + NameNormalizer.Normalize(Name);
}

public sealed record ArtistChoice(MbArtist Artist, IReadOnlyList<string> Covers);

public sealed record CatalogRelease(string Id, string Title, ReleaseTypes Types, string? Date = null, bool Official = true, string? PrimaryType = null, string? CoverUrl = null)
{
    public bool IsMusicBrainz => Types != ReleaseTypes.None;
    public string? Source { get; init; }
    public string? SourceId { get; init; }
    public string? SourcePageId { get; init; }
    public string? SourceType { get; init; }
    public string? Artist { get; init; }
    public string? ArtworkUrl { get; init; }
}

public sealed record DiscographyOptions(string? ArtistMbid = null, bool ByName = false, bool IncludeUnofficial = false,
    ReleaseTypes Types = ReleaseTypes.Album | ReleaseTypes.Ep, bool UseYouTube = false);

public sealed record ArtistCatalog(string? ArtistMbid, IReadOnlyList<CatalogRelease> Releases, int Total,
    IReadOnlyList<ArtistChoice> Choices, bool YouTube = false, bool Capped = false, string? Source = null);

public sealed record DiscographyTrack(int Position, int Disc, int Number, string Title, long? DurationMs,
    string? RecordingMbid = null, string? VideoId = null, string? Artist = null, string? ArtistMbid = null, long? RecordingDurationMs = null, IReadOnlyList<long>? RelatedDurationsMs = null)
{
    public string? SourceUrl { get; init; }
    public bool? StreamAvailable { get; init; }

    /// <summary>
    /// The public SoundCloud copy, including its access policy, uploader and available stream format.
    /// </summary>
    public RawResult? SoundCloudCopy { get; init; }
}

public sealed record DiscographyEdition(string Id, string GroupId, string Title, string Artist, string? Date,
    string? Country, bool Official, IReadOnlyList<DiscographyTrack> Tracks, string? ArtistMbid = null,
    ReleaseTypes Types = ReleaseTypes.None, string? CoverUrl = null, int DiscCount = 1, IReadOnlyList<string>? RelatedMbids = null, string? PrimaryType = null)
{
    public string? SearchCoverUrl { get; init; }

    public bool IsMusicBrainz => Types != ReleaseTypes.None;
    public string Source { get; init; } = "YouTubeMusic";
    public string? SourcePageId { get; init; }
    public string? SourceType { get; init; }
    public string? SourceId { get; init; }
    public string? SourceUrl { get; init; }
    public bool FreeArchive { get; init; }

    /// <summary>
    /// Gets whether the edition is a playlist of its source (a SoundCloud set that is not an album), shown with the playlist picture.
    /// </summary>
    public bool IsPlaylist { get; init; }

    /// <summary>
    /// The path of the cached edition cover available to a queued download.
    /// </summary>
    public string? CachedCover { get; init; }
    /// <summary>
    /// The release playlist ID shared by album search and artist discography.
    /// </summary>
    public string? PlaylistId { get; init; }
    /// <summary>
    /// The YouTube Music album page corresponding to a release opened by playlist ID.
    /// </summary>
    public string? BrowseId { get; init; }
    internal string PositionKey(int position) => $"edition:{Source}:{PlaylistId ?? Id}:{position}";
    internal string? SourceEdition => IsMusicBrainz ? null : Source + ":" + (PlaylistId ?? Id);
    internal string? PreviousSourceEdition => BrowseId is not null ? Source + ":" + BrowseId :
        PlaylistId is not null && PlaylistId != Id ? Source + ":" + Id : null;

    public int? Year => Date is { Length: >= 4 } && int.TryParse(Date.AsSpan(0, 4), out var year) ? year : null;
}

public sealed record OwnedTrack(long Id, string Title, long? DurationMs, string? RecordingMbid, string? Format, string? Provenance, int? Disc = null, int? Number = null);
public sealed record OwnedAlbum(long Id, string Artist, string Title, string? ReleaseMbid, string? GroupMbid, IReadOnlyList<OwnedTrack> Tracks, string? SourceEdition = null);

public sealed record EditionPresence(IReadOnlyDictionary<int, OwnedTrack> Tracks, int Total, OwnedAlbum? Review = null)
{
    public bool Complete => Total > 0 && Tracks.Count == Total;
    public string? Format => Complete && Tracks.Values.Select(t => t.Format).Distinct().Count() == 1 ? Tracks.Values.First().Format : null;
}

public sealed record AlbumCopyTrack(int Index, string Id, string Title, long? DurationMs, long? Size = null, string? Url = null);

public sealed record AlbumCopy(string Id, string Title, string Artist, IReadOnlyList<AlbumCopyTrack> Tracks, double Officiality,
    AudioFormat? Format = null, string Source = "YouTubeMusic", double Availability = 1, bool IsPlaylist = true)
{
    public string? Url => IsPlaylist ? "https://music.youtube.com/playlist?list=" + Uri.EscapeDataString(Id) : null;
    public Sources.Soulseek.SoulseekPeer? Peer { get; init; }
}

public sealed record AlbumCandidate(AlbumCopy Copy, IReadOnlyDictionary<int, AlbumCopyTrack> Matches, int Total, int DurationsMatched = 0)
{
    public long Estimate(IEnumerable<int> positions) => positions.Distinct().Where(Matches.ContainsKey)
        .Sum(p => Matches[p].Size ?? DiscographyMatching.TrackEstimate(Matches[p].DurationMs, Copy.Format?.BitrateKbps ?? 160));
}

public sealed record PreparedAlbum(DiscographyEdition Edition, EditionPresence Presence, IReadOnlyList<AlbumCandidate> Candidates,
    IReadOnlyDictionary<int, DownloadRequest>? Singles = null, int Selected = 0, bool SearchFailed = false)
{
    public AlbumCandidate? Candidate => Candidates.ElementAtOrDefault(Selected);
    public IEnumerable<int> Missing => Edition.Tracks.Select(t => t.Position).Where(p => !Presence.Tracks.ContainsKey(p));
    public long Estimate => Candidate?.Estimate(Missing) ?? Singles?.Values.Sum(r => r.Item.ExpectedSize ?? 0) ?? 0;
}

/// <summary>
/// Selection, presence and candidate rules shared by the artist page, album page and wishlist.
/// </summary>
public static partial class DiscographyMatching
{
    public const string NominalFormat = "Opus 160";
    public const long DurationToleranceMs = 3000;

    public static string DateSortKey(string? date) => string.IsNullOrWhiteSpace(date) ? "\uffff" : date;

    public static long TrackEstimate(long? durationMs, int bitrateKbps = 160) =>
        (durationMs is > 0 ? durationMs.Value : 600_000) * bitrateKbps / 8;

    public static ReleaseTypes TypeOf(MbReleaseGroup group)
    {
        var type = ReleaseTypes.None;
        foreach (var secondary in group.SecondaryTypes)
            type |= secondary switch
            {
                "Live" => ReleaseTypes.Live,
                "Compilation" => ReleaseTypes.Compilation,
                "Soundtrack" => ReleaseTypes.Soundtrack,
                "Remix" => ReleaseTypes.Remix,
                "DJ-mix" => ReleaseTypes.DjMix,
                "Demo" => ReleaseTypes.Demo,
                "Mixtape/Street" => ReleaseTypes.Mixtape,
                _ => ReleaseTypes.Other,
            };
        return type != ReleaseTypes.None ? type : group.PrimaryType switch
        {
            "Album" => ReleaseTypes.Album,
            "EP" => ReleaseTypes.Ep,
            "Single" => ReleaseTypes.Single,
            _ => ReleaseTypes.Other,
        };
    }

    public static DiscographyEdition? SelectEdition(IEnumerable<DiscographyEdition> editions, string? selected)
    {
        var list = editions.Where(e => e.Tracks.Count > 0).ToList();
        if (list.FirstOrDefault(e => e.Id == selected) is { } chosen)
            return chosen;
        var official = list.Where(e => e.Official).ToList();
        var eligible = official.Count > 0 ? official : list;
        return eligible.GroupBy(e => DateSortKey(e.Date))
            .OrderBy(g => g.Key, StringComparer.Ordinal).FirstOrDefault()?
            .GroupBy(e => string.Join('|', e.Tracks.Select(t => t.RecordingMbid ?? t.Title)))
            .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).First()
            .OrderBy(e => e.Id, StringComparer.Ordinal).First();
    }

    public static EditionPresence Presence(DiscographyEdition edition, IReadOnlyList<OwnedAlbum> albums)
    {
        var tracks = new Dictionary<int, OwnedTrack>();
        albums = albums.Where(a => edition.IsMusicBrainz || a.SourceEdition is null || a.SourceEdition == edition.SourceEdition || a.SourceEdition == edition.PreviousSourceEdition).ToList();
        var candidates = albums.Where(a => !edition.IsMusicBrainz || a.ReleaseMbid == edition.Id || a.GroupMbid == edition.GroupId ||
            a.ReleaseMbid is { } mbid && edition.RelatedMbids?.Contains(mbid) == true).ToList();
        var positioned = albums.Where(a => a.SourceEdition is not null && !edition.IsMusicBrainz)
            .SelectMany(a => a.Tracks).ToLookup(t => (t.Disc, t.Number));
        var used = new HashSet<long>();
        foreach (var target in edition.Tracks)
        {
            var known = positioned[(target.Disc, target.Number)].FirstOrDefault(t => !used.Contains(t.Id) && TrackKey(t.Title) == TrackKey(target.Title))
                ?? albums.Where(a => edition.IsMusicBrainz || a.SourceEdition is null).SelectMany(a => a.Tracks).FirstOrDefault(t => !used.Contains(t.Id) &&
                (target.RecordingMbid is { Length: > 0 } mbid && t.RecordingMbid == mbid ||
                 target.VideoId is { } video && t.Provenance == edition.Source + ":" + video));
            if (known is null)
                known = candidates.Where(a => a.SourceEdition is null).Where(a => edition.IsMusicBrainz || AlbumKey(a.Artist) == AlbumKey(edition.Artist) && AlbumKey(a.Title) == AlbumKey(edition.Title))
                    .SelectMany(a => a.Tracks).FirstOrDefault(t => !used.Contains(t.Id) &&
                        (!edition.IsMusicBrainz || string.IsNullOrEmpty(t.RecordingMbid)) &&
                        TrackKey(t.Title) == TrackKey(target.Title) && MatchesDuration(target, t.DurationMs));
            if (known is not null)
            {
                tracks[target.Position] = known;
                used.Add(known.Id);
            }
        }

        var review = edition.IsMusicBrainz && tracks.Count < edition.Tracks.Count
            ? albums.FirstOrDefault(a => a.ReleaseMbid is null && a.GroupMbid is null &&
                AlbumKey(a.Artist) == AlbumKey(edition.Artist) && AlbumKey(a.Title) == AlbumKey(edition.Title) &&
                Math.Abs(a.Tracks.Count - edition.Tracks.Count) <= 1)
            : null;
        return new(tracks, edition.Tracks.Count, review);
    }

    public static IReadOnlyList<AlbumCandidate> Rank(DiscographyEdition edition, IEnumerable<AlbumCopy> copies)
    {
        var results = new List<AlbumCandidate>();
        foreach (var copy in copies)
        {
            var matches = new Dictionary<int, AlbumCopyTrack>();
            var used = new HashSet<int>();
            var durations = 0;
            foreach (var target in edition.Tracks)
            {
                var wanted = target.Artist ?? edition.Artist;
                var query = new MatchQuery(target.Title, [wanted], target.DurationMs);
                var options = copy.Tracks.Where(t => !used.Contains(t.Index) &&
                    (MatchesDuration(target, t.DurationMs) ||
                     target.DurationMs is null && target.VideoId == t.Id)).ToList();
                var match = options.FirstOrDefault(t => target.VideoId == t.Id);
                if (match is null)
                {
                    var evidence = options.Select(t =>
                    {
                        var separator = t.Title.IndexOf(" - ", StringComparison.Ordinal);
                        var credited = copy.IsPlaylist && separator > 0 && AlbumKey(t.Title[..separator]) == AlbumKey(copy.Artist);
                        var normalized = ResultNormalizer.Normalize(new(RawKind.Track, copy.Source, t.Id, t.Title, [copy.Artist], null,
                            t.DurationMs, copy.Officiality) { ArtistIsChannel = credited });
                        var duration = DurationMatches(target.DurationMs, t.DurationMs) ? t.DurationMs
                            : target.DurationMs; // The recording duration already matched in the eligibility check.
                        return new MatchCandidate<AlbumCopyTrack>(t, normalized.Title, normalized.Artists, duration);
                    }).ToList();
                    var exact = evidence.Where(c => TrackKey(c.Title) == TrackKey(target.Title) &&
                        RecordingMatcher.ArtistSimilarity(query.Artists, c.Artists) >= 0.95 && RecordingMatcher.Score(query, c).Identity > 0)
                        .OrderBy(c => Math.Abs((c.Item.DurationMs ?? 0) - (target.DurationMs ?? target.RecordingDurationMs ?? 0)))
                        .ThenBy(c => c.Item.Index).FirstOrDefault();
                    if (exact is not null)
                        match = exact.Item;
                    else if (RecordingMatcher.Decide(query, evidence) is { Kind: MatchKind.Accepted } decision)
                        match = decision.Ranked[0].Item;
                }
                if (match is not null)
                {
                    matches[target.Position] = match;
                    used.Add(match.Index);
                    if (MatchesDuration(target, match.DurationMs))
                        durations++;
                }
            }

            if (edition.Tracks.Count > 0 && matches.Count * 10 >= edition.Tracks.Count * 9)
                results.Add(new(copy, matches, edition.Tracks.Count, durations));
        }

        var ranked = new List<AlbumCandidate>();
        foreach (var group in results.GroupBy(c => c.Copy.Officiality).OrderByDescending(g => g.Key))
        {
            // Unknown formats keep their availability positions. Known formats use stage 2
            // against each other, so an unknown format cannot invert the order of two known ones.
            var slots = group.OrderByDescending(c => c.Copy.Availability).ThenByDescending(c => c.Matches.Count)
                .ThenBy(c => c.Copy.Id, StringComparer.Ordinal).ToList();
            var known = new Queue<AlbumCandidate>(slots.Where(c => c.Copy.Format is not null)
                .OrderBy(c => new CopyRank(c.Copy.Officiality, c.Copy.Format, c.Copy.Availability), CopyRanking.Instance));
            ranked.AddRange(slots.Select(c => c.Copy.Format is null ? c : known.Dequeue()));
        }
        return ranked;
    }

    private static bool MatchesDuration(DiscographyTrack track, long? duration) =>
        DurationMatches(track.DurationMs, duration) || DurationMatches(track.RecordingDurationMs, duration) ||
        track.RelatedDurationsMs?.Any(length => DurationMatches(length, duration)) == true;

    public static bool DurationMatches(long? first, long? second) =>
        first is > 0 && second is > 0 && Math.Abs(first.Value - second.Value) <= DurationToleranceMs;

    public static string AlbumKey(string? text) => TrackKey(EditionSuffix().Replace(NameNormalizer.Normalize(text), ""));

    private static string TrackKey(string? text) => new(NameNormalizer.Normalize(text).Where(char.IsLetterOrDigit).ToArray());

    [GeneratedRegex(@"\s*(?:[-–—]\s*|\(\s*|\[\s*)?(?:\d{4}\s+)?(?:\d+(?:st|nd|rd|th)\s+anniversary|deluxe|remastered|remaster)(?:\s+edition)?(?:\s+\d{4})?[\])]?\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex EditionSuffix();
}
