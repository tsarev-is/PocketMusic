using System.Text.Json.Serialization;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Search.Text;

namespace PocketMusic.Core.Sources.Links;

/// <summary>
/// The local target. Only SearchText is used as the input of a source search.
/// </summary>
public sealed record LinkQuery(OutboundProvider Service, MusicLinkKind Kind, string Artist, string Title,
    string? Album = null, long? DurationMs = null, string? Isrc = null, int? TrackCount = null,
    RecordingVersion Version = RecordingVersion.Original)
{
    [JsonIgnore]
    public string SearchText => Kind == MusicLinkKind.Artist ? Artist : (Artist + " " + Title).Trim();

    public bool CountMatches(int? count) => TrackCount is null || count > 0 && Math.Abs((long)count.Value - TrackCount.Value) <= 2;

    public IEnumerable<RawResult> AlbumCandidates(OnlineResults results)
    {
        static string Key(string value) => TextNormalizer.Normalize(RecordingMatcher.CleanEdition(value));
        var title = Key(Title);
        var artist = Key(Artist);
        return results.Albums.SelectMany(card => card.AllSources).Where(raw =>
            raw.ReleaseType != "Playlist" && artist.Length > 0 && title.Length > 0 &&
            Key(raw.Title) == title && (raw.Artists.Any(a => Key(a) == artist) || Key(string.Join(' ', raw.Artists)) == artist) &&
            (raw.TrackCount is null || CountMatches(raw.TrackCount)));
    }

    public OnlineResults MarkTrack(OnlineResults results)
    {
        // Cards are already clustered by recording. Score one candidate per card, never reorder the source snapshots.
        static MatchCandidate<TrackCard> Candidate(TrackCard card)
        {
            var copy = card.Primary;
            var artists = copy.AllArtistNames;
            if (copy.Artists.Count > 1)
                artists = [.. artists, string.Join(' ', copy.Artists)];
            var title = copy.Version == RecordingVersion.Original ? copy.Title : copy.Raw.Title;
            return new(card, title, artists, copy.Raw.DurationMs);
        }

        var decision = RecordingMatcher.Decide(new(Title, [Artist], DurationMs),
            results.Tracks.Where(card => RecordingMatcher.PreservesQualifiers(Title, card.Primary.Raw.Title)).Select(Candidate));
        if (decision.Kind == MatchKind.NotFound)
            return results;
        var winner = decision.Ranked[0];
        if (decision.Kind == MatchKind.NeedsReview)
        {
            // A version can break a close tie, but two close copies of that version are still ambiguous.
            var same = decision.Ranked.Where(c => c.Item.Primary.Version == Version).Take(2).ToList();
            if (same.Count == 0 || same[0].Identity < RecordingMatcher.AcceptThreshold ||
                !RecordingMatcher.WithinGap(winner.Identity, same[0].Identity) ||
                same.Count > 1 && RecordingMatcher.WithinGap(same[0].Identity, same[1].Identity))
                return results;
            winner = same[0];
        }
        var match = winner.Item;
        NormalizedCopy Mark(NormalizedCopy copy) => copy with { MatchesMusicLink = true, TargetIsrc = Isrc };
        return results with
        {
            Tracks = results.Tracks.Select(card => card == match ? card with
            {
                Primary = Mark(card.Primary),
                Alternatives = card.Alternatives.Select(Mark).ToList(),
            } : card).ToList(),
        };
    }
}
