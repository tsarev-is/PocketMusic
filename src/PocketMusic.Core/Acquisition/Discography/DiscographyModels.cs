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

    /// <summary>
    /// The sources that know this release, the source of the card first; empty for a release of MusicBrainz.
    /// </summary>
    public IReadOnlyList<string> KnownSources { get; init; } = [];

    /// <summary>
    /// The same release in the other sources, for the editions when the source of the card gives none.
    /// </summary>
    public IReadOnlyList<CatalogRelease> Alternates { get; init; } = [];

    /// <summary>
    /// The other IDs of the same release (the channel playlist of a release of the page of YouTube Music; the releases of the sources a
    /// release group of MusicBrainz took the place of), under which earlier downloads of it were made.
    /// </summary>
    public IReadOnlyList<string> Aliases { get; init; } = [];

    /// <summary>
    /// Gets the ID of the release and its other IDs.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public IEnumerable<string> AllIds => Aliases.Prepend(Id);

    /// <summary>
    /// The category the release is filtered and grouped by: the one MusicBrainz gave, or the one its source names.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public ReleaseTypes Category => IsMusicBrainz ? Types : SourceType == "t" ? ReleaseTypes.Single : DiscographyMatching.TypeOf(PrimaryType ?? "Album");

    /// <summary>
    /// Whether the title of another catalog matches only without «Deluxe» or «Remastered»: «Проверьте издание».
    /// </summary>
    public bool CheckEdition { get; init; }

    /// <summary>
    /// The number of tracks, when the catalog tells it.
    /// </summary>
    public int? TrackCount { get; init; }

    /// <summary>
    /// The year, when the date tells it.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public int? Year => Date is { Length: >= 4 } && int.TryParse(Date.AsSpan(0, 4), out var year) ? year : null;
}

/// <summary>
/// The choices of the owner for the discography of an artist.
/// </summary>
/// <param name="ArtistMbid">
/// The artist of MusicBrainz.
/// </param>
/// <param name="ByName">
/// Whether the releases go by their names; otherwise by their dates, the newest first.
/// </param>
/// <param name="IncludeUnofficial">
/// Whether bootlegs and other unofficial releases are shown.
/// </param>
/// <param name="Types">
/// The categories that are shown.
/// </param>
/// <param name="UseYouTube">
/// Whether the owner said that MusicBrainz does not have the artist.
/// </param>
/// <param name="OldestFirst">
/// Whether the releases in the order of their dates begin with the oldest.
/// </param>
public sealed record DiscographyOptions(string? ArtistMbid = null, bool ByName = false, bool IncludeUnofficial = false,
    ReleaseTypes Types = ReleaseTypes.Album | ReleaseTypes.Ep, bool UseYouTube = false, bool OldestFirst = false);

public sealed record ArtistCatalog(string? ArtistMbid, IReadOnlyList<CatalogRelease> Releases, int Total,
    IReadOnlyList<ArtistChoice> Choices, bool YouTube = false, bool Capped = false, string? Source = null)
{
    /// <summary>
    /// The catalogs that did not answer: the page shows the part of the catalog the others gave.
    /// </summary>
    public IReadOnlyList<string> FailedSources { get; init; } = [];

    /// <summary>
    /// Whether MusicBrainz did not answer and the catalogs of the sources are shown in its place.
    /// </summary>
    public bool MusicBrainzUnavailable { get; init; }

    /// <summary>
    /// Whether MusicBrainz is switched off in «Внешние сервисы» and the catalogs of the sources are shown in its place.
    /// </summary>
    public bool MusicBrainzDisabled { get; init; }

    /// <summary>
    /// Whether these are the releases of the sources that answered first: MusicBrainz is still asked, and the catalog that follows
    /// completes this one.
    /// </summary>
    public bool Completing { get; init; }
}

public sealed record DiscographyTrack(int Position, int Disc, int Number, string Title, long? DurationMs,
    string? RecordingMbid = null, string? VideoId = null, string? Artist = null, string? ArtistMbid = null, long? RecordingDurationMs = null, IReadOnlyList<long>? RelatedDurationsMs = null)
{
    public string? SourceUrl { get; init; }
    public bool? StreamAvailable { get; init; }

    /// <summary>
    /// The artists of a joint credit, each with the own MBID.
    /// </summary>
    public IReadOnlyList<Library.Tags.CreditedArtist>? CreditedArtists { get; init; }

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

    /// <summary>
    /// The artists of the joint credit of the album, each with the own MBID.
    /// </summary>
    public IReadOnlyList<Library.Tags.CreditedArtist>? CreditedArtists { get; init; }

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

    /// <summary>
    /// The copies of the same release in the other catalogs that know it (a release of Bandcamp and SoundCloud), candidates of the album.
    /// </summary>
    public IReadOnlyList<AlbumCopy> OtherCopies { get; init; } = [];

    internal string PositionKey(int position) => $"edition:{Source}:{PlaylistId ?? Id}:{position}";
    internal string? SourceEdition => IsMusicBrainz ? null : Source + ":" + (PlaylistId ?? Id);
    internal string? PreviousSourceEdition => BrowseId is not null ? Source + ":" + BrowseId :
        PlaylistId is not null && PlaylistId != Id ? Source + ":" + Id : null;

    public int? Year => Date is { Length: >= 4 } && int.TryParse(Date.AsSpan(0, 4), out var year) ? year : null;
}

public sealed record OwnedTrack(long Id, string Title, long? DurationMs, string? RecordingMbid, string? Format, string? Provenance, int? Disc = null, int? Number = null)
{
    /// <summary>
    /// The owner hid the track or its album: it is not played from a page of the network, and not downloaded again.
    /// </summary>
    public bool Hidden { get; init; }

    /// <summary>
    /// Whether the track has a file. Only a hidden one is read without it (a library restored without its audio).
    /// </summary>
    public bool HasFile { get; init; } = true;
}
public sealed record OwnedAlbum(long Id, string Artist, string Title, string? ReleaseMbid, string? GroupMbid, IReadOnlyList<OwnedTrack> Tracks, string? SourceEdition = null);

public sealed record EditionPresence(IReadOnlyDictionary<int, OwnedTrack> Tracks, int Total, OwnedAlbum? Review = null)
{
    /// <summary>
    /// The positions the owner hid whose files are gone: they are neither downloaded nor counted as downloaded.
    /// </summary>
    public IReadOnlyDictionary<int, OwnedTrack> HiddenMissing { get; init; } = new Dictionary<int, OwnedTrack>();

    /// <summary>
    /// The tracks of the edition the owner wants: all but the hidden ones without a file.
    /// </summary>
    public int Wanted => Total - HiddenMissing.Count;

    public bool Complete => Total > 0 && Tracks.Count == Wanted;

    /// <summary>
    /// Whether the position is to be downloaded.
    /// </summary>
    public bool IsMissing(int position) => !Tracks.ContainsKey(position) && !HiddenMissing.ContainsKey(position);

    public string? Format => Complete && Tracks.Count > 0 && Tracks.Values.Select(t => t.Format).Distinct().Count() == 1 ? Tracks.Values.First().Format : null;
}

public sealed record AlbumCopyTrack(int Index, string Id, string Title, long? DurationMs, long? Size = null, string? Url = null)
{
    /// <summary>
    /// The format of the file, when the source tells it (a file of a Soulseek folder).
    /// </summary>
    public AudioFormat? Format { get; init; }
}

public sealed record AlbumCopy(string Id, string Title, string Artist, IReadOnlyList<AlbumCopyTrack> Tracks, double Officiality,
    AudioFormat? Format = null, string Source = "YouTubeMusic", double Availability = 1, bool IsPlaylist = true)
{
    public string? Url => IsPlaylist ? "https://music.youtube.com/playlist?list=" + Uri.EscapeDataString(Id) : null;

    /// <summary>
    /// The peer of a Soulseek folder: its name, slot, queue and speed.
    /// </summary>
    public Sources.Soulseek.SoulseekPeer? Peer { get; init; }

    /// <summary>
    /// Whether the tracks may lack a duration (the files of a peer or a channel): a track without one is matched by its name.
    /// </summary>
    public bool Files { get; init; }

    /// <summary>
    /// The page of the release on its source and the IDs its downloader needs (the band and the album of Bandcamp).
    /// </summary>
    public AlbumCopyPage? Page { get; init; }
}

/// <summary>
/// The page of an album copy on its source.
/// </summary>
/// <param name="Url">
/// The address of the release page.
/// </param>
/// <param name="PageId">
/// The ID of the account or band that published it.
/// </param>
/// <param name="ReleaseId">
/// The ID of the release.
/// </param>
public sealed record AlbumCopyPage(string? Url, string? PageId, string? ReleaseId);

public sealed record AlbumCandidate(AlbumCopy Copy, IReadOnlyDictionary<int, AlbumCopyTrack> Matches, int Total, int DurationsMatched = 0)
{
    public long Estimate(IEnumerable<int> positions) => positions.Distinct().Where(Matches.ContainsKey)
        .Sum(p => Matches[p].Size ?? DiscographyMatching.TrackEstimate(Matches[p].DurationMs, Copy.Format?.BitrateKbps ?? AlbumSourcePolicy.FormatOf(Copy)?.BitrateKbps ?? 160));

    /// <summary>
    /// The size of the matched files: what the files tell, or an estimate by the duration and the bitrate.
    /// </summary>
    public long Size => Estimate(Matches.Keys);

    /// <summary>
    /// The format of the candidate: the format of the copy, of its files, or Opus 160 of YouTube Music.
    /// </summary>
    public AudioFormat? Format => AlbumSourcePolicy.FormatOf(Copy);
}

public sealed record PreparedAlbum(DiscographyEdition Edition, EditionPresence Presence, IReadOnlyList<AlbumCandidate> Candidates,
    IReadOnlyDictionary<int, DownloadRequest>? Singles = null, int Selected = 0, bool SearchFailed = false)
{
    /// <summary>
    /// The copies that lack more tracks than a candidate may, filled for «Желаемое» alone: they are offered and never
    /// downloaded by themselves.
    /// </summary>
    public IReadOnlyList<AlbumCandidate> Partial { get; init; } = [];

    public AlbumCandidate? Candidate => Candidates.ElementAtOrDefault(Selected);
    public IEnumerable<int> Missing => Edition.Tracks.Select(t => t.Position).Where(Presence.IsMissing);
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
        return type != ReleaseTypes.None ? type : TypeOf(group.PrimaryType);
    }

    internal static ReleaseTypes TypeOf(string? primary) => primary switch
    {
        "Album" => ReleaseTypes.Album,
        "EP" => ReleaseTypes.Ep,
        "Single" => ReleaseTypes.Single,
        _ => ReleaseTypes.Other,
    };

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
        IReadOnlyList<OwnedAlbum> Having(bool file) => albums.Select(a => a with { Tracks = a.Tracks.Where(t => t.HasFile == file).ToList() })
            .Where(a => a.Tracks.Count > 0).ToList();
        var owned = Having(file: true);
        var found = Match(edition, owned, edition.Tracks);
        var hidden = Match(edition, Having(file: false), edition.Tracks.Where(t => !found.ContainsKey(t.Position)));
        var review = edition.IsMusicBrainz && found.Count + hidden.Count < edition.Tracks.Count
            ? owned.FirstOrDefault(a => a.ReleaseMbid is null && a.GroupMbid is null &&
                AlbumKey(a.Artist) == AlbumKey(edition.Artist) && AlbumKey(a.Title) == AlbumKey(edition.Title) &&
                Math.Abs(a.Tracks.Count - edition.Tracks.Count) <= 1)
            : null;
        return new(found, edition.Tracks.Count, review) { HiddenMissing = hidden };
    }

    private static Dictionary<int, OwnedTrack> Match(DiscographyEdition edition, IReadOnlyList<OwnedAlbum> albums, IEnumerable<DiscographyTrack> targets)
    {
        var tracks = new Dictionary<int, OwnedTrack>();
        albums = albums.Where(a => edition.IsMusicBrainz || a.SourceEdition is null || a.SourceEdition == edition.SourceEdition || a.SourceEdition == edition.PreviousSourceEdition).ToList();
        var candidates = albums.Where(a => !edition.IsMusicBrainz || a.ReleaseMbid == edition.Id || a.GroupMbid == edition.GroupId ||
            a.ReleaseMbid is { } mbid && edition.RelatedMbids?.Contains(mbid) == true).ToList();
        var positioned = albums.Where(a => a.SourceEdition is not null && !edition.IsMusicBrainz)
            .SelectMany(a => a.Tracks).ToLookup(t => (t.Disc, t.Number));
        var used = new HashSet<long>();
        foreach (var target in targets)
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

        return tracks;
    }

    public static IReadOnlyList<AlbumCandidate> Rank(DiscographyEdition edition, IEnumerable<AlbumCopy> copies) =>
        Rank(edition, copies, AlbumSourcePriority.Official);

    /// <summary>
    /// Finds the candidates of an album among copies of every source: a copy that covers 90 % of the edition or more, whose matched
    /// durations agree, whose files have one format and whose tracks are of the version of the edition.
    /// </summary>
    /// <param name="edition">
    /// The edition.
    /// </param>
    /// <param name="copies">
    /// The copies: albums of YouTube Music, pages of Bandcamp, folders of Soulseek, playlists of SoundCloud.
    /// </param>
    /// <param name="priority">
    /// «Приоритет источников для альбомов», read when the source is chosen.
    /// </param>
    /// <returns>
    /// The candidates, the one to choose first.
    /// </returns>
    public static IReadOnlyList<AlbumCandidate> Rank(DiscographyEdition edition, IEnumerable<AlbumCopy> copies, AlbumSourcePriority priority) =>
        Rank(edition, copies, priority, LeastPercent);

    // The part of the tracks a copy of the album has at least.
    private const int LeastPercent = 90;

    // The part a copy has at least to be offered to the owner at all.
    private const int OfferPercent = 50;

    internal static IReadOnlyList<AlbumCandidate> RankPartial(DiscographyEdition edition, IEnumerable<AlbumCopy> copies, AlbumSourcePriority priority) =>
        Rank(edition, copies, priority, OfferPercent);

    private static IReadOnlyList<AlbumCandidate> Rank(DiscographyEdition edition, IEnumerable<AlbumCopy> copies, AlbumSourcePriority priority, int percent)
    {
        var results = new List<AlbumCandidate>();
        foreach (var copy in copies)
        {
            // A folder with FLAC and MP3 is not an album: the album would come out of two formats.
            if (AlbumFormats.Mixed(copy))
                continue;
            var matches = new Dictionary<int, AlbumCopyTrack>();
            var used = new HashSet<int>();
            var durations = 0;
            foreach (var target in edition.Tracks)
            {
                var wanted = target.Artist ?? edition.Artist;
                var query = new MatchQuery(ResultNormalizer.WithoutVersionMarks(target.Title), [wanted], target.DurationMs)
                    { Version = RecordingMatcher.VersionOf(target.Title) };
                var options = copy.Tracks.Where(t => !used.Contains(t.Index) &&
                    (MatchesDuration(target, t.DurationMs) ||
                     target.DurationMs is null && target.VideoId == t.Id ||
                     copy.Files && t.DurationMs is null)).ToList();
                var evidence = options.Select(t =>
                {
                    var separator = t.Title.IndexOf(" - ", StringComparison.Ordinal);
                    var credited = copy.IsPlaylist && separator > 0 && AlbumKey(t.Title[..separator]) == AlbumKey(copy.Artist);
                    var normalized = ResultNormalizer.Normalize(new(RawKind.Track, copy.Source, t.Id, t.Title, [copy.Artist], null,
                        t.DurationMs, copy.Officiality) { ArtistIsChannel = credited, FilePath = copy.Files ? t.Title : null });
                    var duration = t.DurationMs is null ? null : DurationMatches(target.DurationMs, t.DurationMs) ? t.DurationMs
                        : target.DurationMs; // The recording duration already matched in the eligibility check.
                    return new MatchCandidate<AlbumCopyTrack>(t, normalized.Title, normalized.Artists, duration) { Version = normalized.Version };
                }).ToList();
                var match = evidence.FirstOrDefault(c => target.VideoId == c.Item.Id && RecordingMatcher.Score(query, c).Identity > 0)?.Item;
                if (match is null)
                {
                    var exact = evidence.Where(c => TrackKey(c.Title) == TrackKey(query.Title) &&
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

            if (edition.Tracks.Count > 0 && matches.Count * 100 >= edition.Tracks.Count * percent)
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
        return AlbumSourcePolicy.Apply(ranked, priority);
    }

    /// <summary>
    /// Gets the key of a title for one release across catalogs: the normalized letters and digits, with «Deluxe» and «Remastered» kept.
    /// </summary>
    /// <param name="text">
    /// The title.
    /// </param>
    /// <returns>
    /// The key.
    /// </returns>
    public static string ExactKey(string? text) => TrackKey(text);

    private static bool MatchesDuration(DiscographyTrack track, long? duration) =>
        DurationMatches(track.DurationMs, duration) || DurationMatches(track.RecordingDurationMs, duration) ||
        track.RelatedDurationsMs?.Any(length => DurationMatches(length, duration)) == true;

    public static bool DurationMatches(long? first, long? second) =>
        first is > 0 && second is > 0 && Math.Abs(first.Value - second.Value) <= DurationToleranceMs;

    public static string AlbumKey(string? text) => TrackKey(EditionSuffix().Replace(CatalogNumber().Replace(NameNormalizer.Normalize(text), ""), ""));

    private static string TrackKey(string? text) => new(NameNormalizer.Normalize(text).Where(char.IsLetterOrDigit).ToArray());

    [GeneratedRegex(@"\s*(?:[-–—]\s*|\(\s*|\[\s*)?(?:\d{4}\s+)?(?:\d+(?:st|nd|rd|th)\s+anniversary|deluxe|remastered|remaster)(?:\s+edition)?(?:\s+\d{4})?[\])]?\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex EditionSuffix();

    // The number of the label that rippers write after the title: «(DCC GZS-1031)», «[CCGCD-23-2]».
    [GeneratedRegex(@"\s*[\(\[](?:[a-z0-9]+\s+)*[a-z]{2,}-\d[\d-]{2,}[\)\]]\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex CatalogNumber();
}
