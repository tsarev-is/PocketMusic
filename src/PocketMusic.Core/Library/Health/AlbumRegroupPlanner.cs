using System.Globalization;
using System.Text.RegularExpressions;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Core.Metadata.MusicBrainz;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Search.Text;
using PocketMusic.Core.Text;

namespace PocketMusic.Core.Library.Health;

/// <summary>
/// A file that may belong to an album: what its tags say, and the recording its sound is.
/// </summary>
/// <param name="FileId">
/// The file.
/// </param>
/// <param name="TrackId">
/// Its track.
/// </param>
/// <param name="Path">
/// Its path.
/// </param>
/// <param name="Tags">
/// Its tags.
/// </param>
internal sealed record RegroupTrack(long FileId, long TrackId, string Path, TagSnapshot Tags)
{
    /// <summary>
    /// The recording recognized by the fingerprint, else the one its tags name.
    /// </summary>
    public string? Recording { get; init; }

    /// <summary>
    /// Whether the fingerprint named the recording. A recording that only the tags name proves nothing by itself: the tags may be those of another file.
    /// </summary>
    public bool Heard { get; init; }

    /// <summary>
    /// Whether the fingerprint says the sound is another recording than the tags name: the tags of such a file place it nowhere.
    /// </summary>
    public bool Contradicted { get; init; }

    /// <summary>
    /// The album of the library the track is in.
    /// </summary>
    public long? ReleaseId { get; init; }

    /// <summary>
    /// The length of the file.
    /// </summary>
    public long? DurationMs { get; init; }

    /// <summary>
    /// Whether the file came with the import or the folder that is looked at; the other files of the library only complete an album.
    /// </summary>
    public bool InCohort { get; init; } = true;

    /// <summary>
    /// Whether the owner edited the file or left it as it is: nothing of it is changed.
    /// </summary>
    public bool Protected { get; init; }

    /// <summary>
    /// Whether the file is the one its track plays.
    /// </summary>
    public bool Primary { get; init; } = true;

    /// <summary>
    /// The size of the file.
    /// </summary>
    public long Size { get; init; }

    /// <summary>
    /// Whether the sound is stored without loss.
    /// </summary>
    public bool Lossless { get; init; }

    /// <summary>
    /// The SHA-256 of the bytes the tags were read from.
    /// </summary>
    public string? Source { get; init; }
}

/// <summary>
/// How a file was matched with a place of an edition.
/// </summary>
internal enum RegroupEvidence
{
    /// <summary>
    /// By its recording and its length.
    /// </summary>
    Recording,

    /// <summary>
    /// By its number, its title and its length together: the fingerprint is not known.
    /// </summary>
    Position,
}

/// <summary>
/// A file in its place of an edition.
/// </summary>
/// <param name="Track">
/// The file.
/// </param>
/// <param name="Disc">
/// The disc.
/// </param>
/// <param name="Slot">
/// The track of the edition.
/// </param>
/// <param name="Evidence">
/// How it was matched.
/// </param>
/// <param name="LesserOf">
/// The better copy of the same track, when there is one.
/// </param>
internal sealed record RegroupMatch(RegroupTrack Track, MbMedium Disc, MbTrack Slot, RegroupEvidence Evidence, long? LesserOf = null);

/// <summary>
/// An edition with the files that are its tracks.
/// </summary>
/// <param name="Edition">
/// The edition.
/// </param>
/// <param name="Group">
/// Its release group.
/// </param>
/// <param name="Matches">
/// The files in their places.
/// </param>
internal sealed record RegroupPlan(MbRelease Edition, MbReleaseGroup Group, IReadOnlyList<RegroupMatch> Matches)
{
    /// <summary>
    /// The number of tracks of the edition.
    /// </summary>
    public int Total { get; } = Edition.Media.Sum(m => m.Tracks.Count);

    /// <summary>
    /// The number of different tracks of it the library has.
    /// </summary>
    public int Matched { get; } = Matches.Select(m => (m.Disc.Position, m.Slot.Position)).Distinct().Count();
}

/// <summary>
/// What was decided about an album.
/// </summary>
/// <param name="Best">
/// The album to gather, or the first of the editions to choose from.
/// </param>
/// <param name="Choices">
/// The editions to choose from: those that fit equally well, or the only one when its tracks are not proven by their sound. Empty when
/// <paramref name="Best"/> is sure.
/// </param>
internal sealed record RegroupDecision(RegroupPlan Best, IReadOnlyList<RegroupPlan> Choices)
{
    /// <summary>
    /// Whether the album may be gathered without asking the owner.
    /// </summary>
    public bool Sure => Choices.Count == 0;
}

/// <summary>
/// Decides which tracks are one album and in which edition, from the recordings the fingerprints gave and the tracklists of MusicBrainz. It
/// touches neither the library nor the files.
/// </summary>
internal static partial class AlbumRegroupPlanner
{
    /// <summary>
    /// The artist of MusicBrainz that stands for a compilation of various artists.
    /// </summary>
    public const string VariousArtistsMbid = "89ad4ac3-39f7-470e-963a-56509c546377";

    /// <summary>
    /// At most this many editions are offered to the owner.
    /// </summary>
    public const int MaxChoices = 5;

    // A compilation holds songs of many albums: without a word of the tags it is the album only when nearly all of it is here.
    private const double CompilationCoverage = 0.8;
    private const double OfferCoverage = 0.5;
    private const double SameTitle = 0.85;

    /// <summary>
    /// Chooses the album of a set of tracks.
    /// </summary>
    /// <param name="groups">
    /// The release groups the recordings are on, with all their editions and full tracklists.
    /// </param>
    /// <param name="tracks">
    /// The files of the cohort and the files of the library that may complete its albums.
    /// </param>
    /// <param name="chosen">
    /// The edition the owner chose, if they did.
    /// </param>
    /// <returns>
    /// The decision, or <see langword="null"/> when no album is certain enough even to offer.
    /// </returns>
    public static RegroupDecision? Decide(IReadOnlyList<(MbReleaseGroup Group, IReadOnlyList<MbRelease> Editions)> groups, IReadOnlyList<RegroupTrack> tracks,
        string? chosen = null)
    {
        var decision = Decide(groups, tracks, chosen, trusted: false);
        if (decision is not { Sure: true } || chosen is not null)
        {
            return decision;
        }

        // Without the owner only tracks with a proof of their own are gathered, and they have to lead to this edition without the rest.
        return Decide(groups, tracks, null, trusted: true) is { Sure: true } proven && proven.Best.Edition.Id == decision.Best.Edition.Id
            ? proven
            : new RegroupDecision(decision.Best, [decision.Best]);
    }

    private static RegroupDecision? Decide(IReadOnlyList<(MbReleaseGroup Group, IReadOnlyList<MbRelease> Editions)> groups, IReadOnlyList<RegroupTrack> tracks,
        string? chosen, bool trusted)
    {
        var candidates = new List<Scored>();
        foreach (var (group, editions) in groups)
        {
            var fitting = editions.Where(e => chosen is null || e.Id == chosen).Select(e => Score(group, e with { Group = group }, tracks, trusted)).OfType<Scored>().ToList();
            if (fitting.Count > 0)
            {
                candidates.Add(fitting.OrderDescending(ByEvidence).First() with { Siblings = fitting });
            }
        }

        if (candidates.Count == 0)
        {
            return null;
        }

        candidates = [.. candidates.OrderDescending(ByGroup).ThenBy(s => s.Plan.Group.FirstReleaseDate ?? "9999", StringComparer.Ordinal)
            .ThenBy(s => s.Plan.Group.Id, StringComparer.Ordinal)];
        var best = candidates[0];
        if (chosen is not null)
        {
            return new RegroupDecision(best.Plan, []);
        }

        var rivals = candidates.Skip(1).TakeWhile(other => ByGroup.Compare(best, other) == 0).ToList();
        var editionsLeft = Editions(best);
        if (rivals.Count == 0 && editionsLeft.Count == 1 && best is { Doubtful: false, Proven: true })
        {
            return new RegroupDecision(editionsLeft[0], []);
        }

        if (best.Doubtful && best.Coverage < OfferCoverage)
        {
            return null;
        }

        var choices = editionsLeft.Concat(rivals.SelectMany(Editions)).Take(MaxChoices).ToList();
        return new RegroupDecision(choices[0], choices);
    }

    /// <summary>
    /// Puts the tracks in their places of an edition.
    /// </summary>
    /// <param name="edition">
    /// The edition with its full tracklist.
    /// </param>
    /// <param name="tracks">
    /// The files.
    /// </param>
    /// <param name="trusted">
    /// Whether a recording that only the tags name counts only when the number, the title and the length of the file agree with its place.
    /// </param>
    /// <returns>
    /// The files that are tracks of the edition.
    /// </returns>
    public static IReadOnlyList<RegroupMatch> Match(MbRelease edition, IReadOnlyList<RegroupTrack> tracks, bool trusted = false)
    {
        var slots = edition.Media.SelectMany(disc => disc.Tracks.Select(slot => (Disc: disc, Slot: slot))).ToList();
        var matches = new List<RegroupMatch>();
        foreach (var track in tracks)
        {
            if (track.Recording is not { } recording || !MayJoin(track, edition))
            {
                continue;
            }

            var places = slots.Where(place => SameId(place.Slot.RecordingId, recording) && FitsLength(track, place.Slot)).ToList();
            if (places.Count > 0)
            {
                // A recording repeated on the edition stands where the tags or the name of the file say, else at its first place.
                var place = places.FirstOrDefault(p => AtPosition(track, edition, p.Disc, p.Slot));
                var match = place.Slot is null
                    ? new RegroupMatch(track, places[0].Disc, places[0].Slot, RegroupEvidence.Recording)
                    : new RegroupMatch(track, place.Disc, place.Slot, RegroupEvidence.Recording);
                if (!trusted || track.Heard || Corroborated(match, edition))
                {
                    matches.Add(match);
                }
            }
        }

        // What the fingerprint did not name joins only one vacant place that its number, title and length point at together.
        var taken = matches.Select(m => m.Slot).ToHashSet();
        foreach (var track in tracks.Where(t => t is { InCohort: true, Recording: null, Contradicted: false } && MayJoin(t, edition)))
        {
            var places = slots.Where(place => !taken.Contains(place.Slot) && track.DurationMs is not null && LengthOf(place.Slot) is not null
                && FitsLength(track, place.Slot) && AtPosition(track, edition, place.Disc, place.Slot) && TitleFits(track, place.Slot)).ToList();
            if (places is [var only])
            {
                matches.Add(new RegroupMatch(track, only.Disc, only.Slot, RegroupEvidence.Position));
                taken.Add(only.Slot);
            }
        }

        return [.. matches.GroupBy(m => (m.Disc.Position, m.Slot.Position)).OrderBy(g => g.Key).SelectMany(WithBest)];
    }

    /// <summary>
    /// Tells whether an album tag may name an album: it says the same in other words, in another script, or with a note of the edition.
    /// </summary>
    /// <param name="tag">
    /// The album tag.
    /// </param>
    /// <param name="title">
    /// The title of the album.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when they agree.
    /// </returns>
    public static bool AlbumAgrees(string? tag, string title)
    {
        if (string.IsNullOrWhiteSpace(tag))
        {
            return false;
        }

        var (a, b) = (WithoutNotes(tag), WithoutNotes(title));
        if (a.Length == 0 || b.Length == 0)
        {
            return false;
        }

        if (a == b || TranslitKey.Compute(a) == TranslitKey.Compute(b))
        {
            return true;
        }

        // «Out of It» in «Brad Sucks - Out of It» and an album name that was cut off; a short word inside a long one proves nothing.
        var (small, large) = a.Length < b.Length ? (a, b) : (b, a);
        return small.Length >= 4 && small.Length * 3 >= large.Length && $" {large} ".Contains($" {small} ", StringComparison.Ordinal)
            || small.Length >= 8 && large.StartsWith(small, StringComparison.Ordinal)
            || RecordingMatcher.Similarity(a, b) >= 0.95 && Numbers(a) == Numbers(b);
    }

    /// <summary>
    /// Tells whether an album tag names no album at all: it is empty, junk of a site, or only the number of a disc.
    /// </summary>
    /// <param name="tag">
    /// The album tag.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the tag speaks neither for an album nor against it.
    /// </returns>
    public static bool SaysNothing(string? tag) =>
        string.IsNullOrWhiteSpace(tag) || TagNoise.IsJunkAlbum(tag) || DiscOnly().IsMatch(NameNormalizer.Normalize(tag));

    /// <summary>
    /// Tells whether a release group is a collection of songs of other albums.
    /// </summary>
    /// <param name="group">
    /// The release group.
    /// </param>
    /// <returns>
    /// <see langword="true"/> for a compilation or a mix.
    /// </returns>
    public static bool IsCompilation(MbReleaseGroup group) =>
        group.SecondaryTypes.Any(type => type.Equals("Compilation", StringComparison.OrdinalIgnoreCase)
            || type.Equals("DJ-mix", StringComparison.OrdinalIgnoreCase) || type.Equals("Mixtape/Street", StringComparison.OrdinalIgnoreCase));

    private sealed record Scored(RegroupPlan Plan, int Verified, int Agreeing, int Positions, bool Full, bool SameName, bool SameYear, bool Doubtful, double Coverage,
        bool Proven)
    {
        public IReadOnlyList<Scored> Siblings { get; init; } = [];
    }

    private static Scored? Score(MbReleaseGroup group, MbRelease edition, IReadOnlyList<RegroupTrack> tracks, bool trusted)
    {
        if (edition.Media.Count == 0 || edition.Media.Any(m => m.Tracks.Count == 0 || m.Tracks.Count < m.TrackCount))
        {
            // Without the whole tracklist neither the places nor the totals are known.
            return null;
        }

        var matches = Match(edition, tracks, trusted);
        if (!matches.Any(m => m.Track.InCohort))
        {
            return null;
        }

        var plan = new RegroupPlan(edition, group, matches);
        var movable = matches.Where(m => !m.Track.Protected).ToList();
        var tagged = tracks.Where(t => SameId(t.Tags.ReleaseMbid, edition.Id)).ToList();
        var named = tagged.Count > 0 && tagged.TrueForAll(t => matches.Any(m => m.Track == t)) ? tagged.Count : 0;

        // The edition the tags name goes before the others only when the files agree with it: a tag may have been copied with the rest.
        var verified = named > 0 && matches.Where(m => tagged.Contains(m.Track)).All(m => m.Track.Heard || Corroborated(m, edition)) ? named : 0;
        var heard = movable.Where(m => m.Evidence == RegroupEvidence.Recording).Select(m => m.Track.Recording!.ToLowerInvariant()).Distinct().Count();
        if (movable.Count == 0 || heard < 2 && (named == 0 || heard == 0))
        {
            // One song is on many albums: it takes a second one, or the edition named by the files themselves.
            return null;
        }

        // Two songs the fingerprints named, or files whose own tags name this edition and agree with it in every place: the recording, the number, the title
        // and the length. Recordings that only stand in the tags may have been copied with them.
        var proven = movable.Where(m => m.Track.Heard && m.Evidence == RegroupEvidence.Recording).Select(m => m.Track.Recording!.ToLowerInvariant()).Distinct().Count() >= 2
            || verified > 0;

        var agreeing = matches.Count(m => AlbumAgrees(m.Track.Tags.Album, edition.Title) || AlbumAgrees(m.Track.Tags.Album, group.Title));
        var coverage = (double)plan.Matched / plan.Total;
        var doubtful = IsCompilation(group) && verified == 0 && agreeing * 2 < matches.Count && coverage < CompilationCoverage;
        var exact = matches.Count(m => NameNormalizer.Normalize(m.Track.Tags.Album) == NameNormalizer.Normalize(edition.Title));
        return new Scored(plan, verified, agreeing, matches.Count(m => AtPosition(m.Track, edition, m.Disc, m.Slot)), plan.Matched == plan.Total,
            exact * 2 > matches.Count, edition.Year is { } year && matches.Count(m => m.Track.Tags.Year == year) * 2 > matches.Count, doubtful, coverage, proven);
    }

    private static bool Corroborated(RegroupMatch match, MbRelease edition) => match.Track.DurationMs is not null && LengthOf(match.Slot) is not null
        && FitsLength(match.Track, match.Slot) && AtPosition(match.Track, edition, match.Disc, match.Slot) && TitleFits(match.Track, match.Slot);

    // Between albums: the one the files name, then the one with most of the tracks; an album of its own before a collection, a longer kind before a single.
    private static readonly Comparer<Scored> ByGroup = Comparer<Scored>.Create((a, b) => FirstDifference(
        (!a.Doubtful).CompareTo(!b.Doubtful),
        (a.Verified > 0).CompareTo(b.Verified > 0),
        a.Agreeing.CompareTo(b.Agreeing),
        a.Plan.Matched.CompareTo(b.Plan.Matched),
        Own(a).CompareTo(Own(b)),
        Kind(a).CompareTo(Kind(b))));

    // Between editions of one album: the one the files name, then how much of it is here, then what else the files say of it.
    private static readonly Comparer<Scored> ByEvidence = Comparer<Scored>.Create((a, b) => FirstDifference(
        a.Verified.CompareTo(b.Verified),
        a.Plan.Matched.CompareTo(b.Plan.Matched),
        a.Full.CompareTo(b.Full),
        a.Positions.CompareTo(b.Positions),
        a.SameName.CompareTo(b.SameName),
        a.SameYear.CompareTo(b.SameYear)));

    private static int FirstDifference(params int[] differences) => Array.Find(differences, d => d != 0);

    private static bool Own(Scored s) => s.Plan.Group.SecondaryTypes.Count == 0;

    private static int Kind(Scored s) => s.Plan.Group.PrimaryType?.ToLowerInvariant() switch
    {
        "album" => 2,
        "ep" => 1,
        _ => 0,
    };

    // The editions of an album nothing tells apart. Those with the same recordings in the same places of the same discs under one title are one for the listener:
    // the official one with the fewest discs and the earliest date stands for all of them.
    private static List<RegroupPlan> Editions(Scored best) =>
        [.. best.Siblings.Where(s => ByEvidence.Compare(best, s) == 0)
            .GroupBy(s => Tracklist(s.Plan.Edition))
            .Select(same => same.OrderByDescending(s => s.Plan.Edition.IsOfficial).ThenBy(s => s.Plan.Edition.Media.Count)
                .ThenBy(s => string.IsNullOrEmpty(s.Plan.Edition.Date) ? "9999" : s.Plan.Edition.Date, StringComparer.Ordinal)
                .ThenBy(s => s.Plan.Edition.Id, StringComparer.Ordinal).First().Plan)
            .OrderByDescending(p => p.Edition.IsOfficial).ThenBy(p => p.Edition.Date ?? "9999", StringComparer.Ordinal)
            .ThenBy(p => p.Edition.Id, StringComparer.Ordinal)];

    private static string Tracklist(MbRelease edition) => NameNormalizer.Normalize(edition.Title) + "\n"
        + string.Join('\n', edition.Media.OrderBy(m => m.Position).SelectMany(m => m.Tracks.OrderBy(t => t.Position)
            .Select(t => $"{m.Position}/{t.Position}/{(t.RecordingId.Length > 0 ? t.RecordingId.ToLowerInvariant() : NameNormalizer.Normalize(t.Title))}")));

    // Every file of one place, the best first: without loss, then the one the track plays, then the larger.
    private static IEnumerable<RegroupMatch> WithBest(IGrouping<(int, int), RegroupMatch> place)
    {
        var ordered = place.OrderByDescending(m => m.Track.Lossless).ThenByDescending(m => m.Track.Primary)
            .ThenByDescending(m => m.Track.Tags.Bitrate ?? 0).ThenByDescending(m => m.Track.Size).ThenBy(m => m.Track.FileId).ToList();
        return ordered.Select((m, i) => i == 0 ? m : m with { LesserOf = ordered[0].Track.FileId });
    }

    // A track of another album stays there, whatever else its recording is on; so does one of another edition that is in the library already.
    private static bool MayJoin(RegroupTrack track, MbRelease edition) =>
        SameId(track.Tags.ReleaseMbid, edition.Id) || (track.InCohort || string.IsNullOrEmpty(track.Tags.ReleaseMbid)) && FitsAlbum(track, edition);

    private static bool FitsAlbum(RegroupTrack track, MbRelease edition) => SaysNothing(track.Tags.Album) || AlbumAgrees(track.Tags.Album, edition.Title)
        || edition.Group is { } group && AlbumAgrees(track.Tags.Album, group.Title) || NamesTheArtist(track.Tags.Album!, edition);

    private static bool NamesTheArtist(string album, MbRelease edition) =>
        NameNormalizer.Normalize(album) == NameNormalizer.Normalize(MbCreditText.Join(edition.Credits));

    private static long? LengthOf(MbTrack slot) => slot.LengthMs ?? slot.RecordingLengthMs;

    private static bool FitsLength(RegroupTrack track, MbTrack slot)
    {
        bool Close(long? length) => length is { } known && Math.Abs(known - track.DurationMs!.Value) <= TidyFixes.DurationLimitMs;
        return track.DurationMs is null || LengthOf(slot) is null || Close(slot.LengthMs) || Close(slot.RecordingLengthMs);
    }

    private static bool TitleFits(RegroupTrack track, MbTrack slot)
    {
        var title = track.Tags.Title is { Length: > 0 } written ? written : Path.GetFileNameWithoutExtension(track.Path);
        return new[] { title, TagNoise.WithoutNoise(title), FileNumber().Replace(title, string.Empty) }
            .Any(t => RecordingMatcher.TitleSimilarity(t, slot.Title) >= SameTitle);
    }

    private static bool AtPosition(RegroupTrack track, MbRelease edition, MbMedium disc, MbTrack slot)
    {
        var several = edition.Media.Count > 1;
        bool Is(int? number, int? onDisc) => number == slot.Position && (!several || (onDisc ?? 1) == disc.Position);
        if (Is(track.Tags.TrackNumber, track.Tags.DiscNumber))
        {
            return true;
        }

        var name = FileNumber().Match(Path.GetFileNameWithoutExtension(track.Path));
        return track.Tags.TrackNumber is null && name.Success
            && Is(int.Parse(name.Groups["number"].Value, CultureInfo.InvariantCulture), name.Groups["disc"] is { Success: true } d
                ? int.Parse(d.Value, CultureInfo.InvariantCulture) : track.Tags.DiscNumber);
    }

    private static bool SameId(string? a, string? b) => a is { Length: > 0 } && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static string WithoutNotes(string title)
    {
        var cut = title.IndexOfAny(['(', '[']);
        return NameNormalizer.Normalize(cut > 0 ? title[..cut] : title);
    }

    private static string Numbers(string text) => string.Concat(text.Where(char.IsDigit));

    [GeneratedRegex(@"^(?:cd|disc|disk|диск)\s*\d{1,2}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DiscOnly();

    [GeneratedRegex(@"^\s*(?:(?<disc>[1-9])-)?(?<number>[0-9]{1,3})(?:\s*[-._)]\s*|\s+)(?=\S)")]
    private static partial Regex FileNumber();
}

/// <summary>
/// Turns a decided album into the tags of its files.
/// </summary>
internal static class RegroupTags
{
    /// <summary>
    /// The tags of the album for one file. The title, the artists and everything else that describes the song stay as they are.
    /// </summary>
    /// <param name="plan">
    /// The album.
    /// </param>
    /// <param name="match">
    /// The file in its place.
    /// </param>
    /// <returns>
    /// The edit.
    /// </returns>
    public static TagEdit Of(RegroupPlan plan, RegroupMatch match)
    {
        var edition = plan.Edition;
        var tags = match.Track.Tags;
        var credit = MbCreditText.Tags(edition.Credits);
        var various = edition.Credits is [{ ArtistId: AlbumRegroupPlanner.VariousArtistsMbid }];
        var artist = tags.Artists.Count == 0 ? MbCreditText.Tags(match.Slot.Credits) : default;
        return new TagEdit
        {
            Title = TagNoise.IsGenericTitle(tags.Title) && match.Slot.Title.Length > 0 && match.Evidence == RegroupEvidence.Recording ? match.Slot.Title : null,
            Artist = artist.Text,
            ArtistMbid = artist.Mbid,
            CreditedArtists = artist.Artists,
            Album = edition.Title,
            AlbumArtist = credit.Text,
            AlbumArtistMbid = credit.Mbid,
            CreditedAlbumArtists = credit.Artists,
            Date = edition.Date,
            TrackNumber = match.Slot.Position,
            TrackTotal = match.Disc.Tracks.Count,
            DiscNumber = match.Disc.Position,
            DiscTotal = edition.Media.Count,
            Compilation = various,
            RecordingMbid = match.Evidence == RegroupEvidence.Recording ? match.Slot.RecordingId : null,
            ReleaseMbid = edition.Id,
            ReleaseGroupMbid = plan.Group.Id,
            ReleaseType = plan.Group.PrimaryType?.ToLowerInvariant(),
        };
    }
}
