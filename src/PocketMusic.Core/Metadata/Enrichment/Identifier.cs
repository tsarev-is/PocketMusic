using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Metadata.MusicBrainz;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Search.Matching;

namespace PocketMusic.Core.Metadata.Enrichment;

/// <summary>
/// A recording and the edition it was identified in.
/// </summary>
/// <param name="Recording">
/// The recording.
/// </param>
/// <param name="Release">
/// The edition with its tracks, or <see langword="null"/> when the recording is on no release MusicBrainz lists.
/// </param>
/// <param name="Track">
/// The track of the recording on the edition.
/// </param>
public sealed record Identification(MbRecording Recording, MbRelease? Release, MbTrack? Track)
{
    /// <summary>
    /// Gets the tags the identification gives the file.
    /// </summary>
    public TagEdit ToTagEdit()
    {
        var artist = MbCreditText.Tags(Track is { Credits.Count: > 0 } ? Track.Credits : Recording.Credits);
        var albumArtist = MbCreditText.Tags(Release?.Credits ?? []);
        var medium = Release?.Media.FirstOrDefault(m => m.Tracks.Any(t => t.Id == Track?.Id));
        return new TagEdit
        {
            Title = Track is { Title.Length: > 0 } ? Track.Title : Recording.Title,
            Artist = artist.Text,
            Album = Release?.Title,
            AlbumArtist = albumArtist.Text,
            Date = Release?.Date,
            TrackNumber = Track is { Position: > 0 } ? Track.Position : null,
            DiscNumber = medium?.Position,
            DiscTotal = Release is { Media.Count: > 0 } ? Release.Media.Count : null,
            RecordingMbid = Track is { RecordingId.Length: > 0 } ? Track.RecordingId : Recording.Id,
            ReleaseMbid = Release?.Id,
            ReleaseGroupMbid = Release?.Group?.Id,
            ReleaseType = Release?.Group?.PrimaryType?.ToLowerInvariant(),
            ArtistMbid = artist.Mbid,
            AlbumArtistMbid = albumArtist.Mbid,
            CreditedArtists = artist.Artists,
            CreditedAlbumArtists = albumArtist.Artists,
        };
    }
}

/// <summary>
/// The result of identifying a file.
/// </summary>
public abstract record IdentifyResult
{
    /// <summary>
    /// The recording and the edition are known.
    /// </summary>
    /// <param name="Identification">
    /// What was found.
    /// </param>
    public sealed record Found(Identification Identification) : IdentifyResult;

    /// <summary>
    /// Close candidates, or data that contradicts the MBID in the tags.
    /// </summary>
    /// <param name="Candidates">
    /// Up to three candidates for the owner's choice.
    /// </param>
    public sealed record NeedsReview(IReadOnlyList<EnrichmentCandidate> Candidates) : IdentifyResult;

    /// <summary>
    /// No candidate reached the threshold.
    /// </summary>
    public sealed record NotFound : IdentifyResult;
}

/// <summary>
/// Identifies a file in MusicBrainz: by the edition it was downloaded from, by the MBID in its tags, or by a search with the rules
/// of stage 1.
/// </summary>
public sealed class Identifier(MusicBrainzClient client)
{
    /// <summary>
    /// How much of the title and, separately, of the artist the data of an MBID in the tags must share with the tags before it is taken as theirs.
    /// </summary>
    public const double ContradictionLimit = 0.7;

    /// <summary>
    /// How much of the title a track of the known edition must share with the file to be offered for the owner's choice.
    /// </summary>
    public const double CloseTitleLimit = 0.6;

    /// <summary>
    /// The most candidates offered to the owner.
    /// </summary>
    public const int MaxCandidates = 3;

    /// <summary>
    /// Identifies a file.
    /// </summary>
    /// <param name="tags">
    /// The tags of the file.
    /// </param>
    /// <param name="knownReleaseMbid">
    /// The edition the file was downloaded from, or <see langword="null"/>.
    /// </param>
    /// <param name="intent">
    /// The purpose of the requests.
    /// </param>
    /// <param name="cancellationToken">
    /// Gives up.
    /// </param>
    /// <returns>
    /// The result.
    /// </returns>
    /// <exception cref="MetadataUnavailableException">
    /// MusicBrainz did not answer.
    /// </exception>
    /// <exception cref="OutboundServiceDisabledException">
    /// MusicBrainz is switched off.
    /// </exception>
    public async Task<IdentifyResult> IdentifyAsync(TagSnapshot tags, string? knownReleaseMbid, OutboundIntent intent, CancellationToken cancellationToken)
    {
        var query = new MatchQuery(tags.Title ?? string.Empty, tags.Artists, tags.DurationMs);
        if (knownReleaseMbid is not null
            && await client.GetReleaseAsync(knownReleaseMbid, intent, cancellationToken).ConfigureAwait(false) is { Value: { } edition })
        {
            var (known, close) = PickTrack(edition, query, tags);
            if (known is not null)
            {
                return new IdentifyResult.Found(new Identification(RecordingOf(known), edition, known));
            }

            // The edition the file was downloaded from is known, and the file is none of its tracks: a search over all of MusicBrainz
            // would put another edition's tags into it. The owner chooses among the closest tracks of this edition, or nothing is changed.
            return close.Count > 0
                ? new IdentifyResult.NeedsReview(close.Select(t => new EnrichmentCandidate(t.RecordingId, edition.Id, t.Title, MbCreditText.Join(t.Credits), edition.Title, edition.Year, t.LengthMs, null)).ToList())
                : new IdentifyResult.NotFound();
        }

        if (tags.RecordingMbid is { Length: > 0 } mbid
            && await client.GetRecordingAsync(mbid, intent, cancellationToken).ConfigureAwait(false) is { Value: { } recording })
        {
            return await FromMbidAsync(tags, query, recording, intent, cancellationToken).ConfigureAwait(false);
        }

        return await SearchAsync(tags, query, intent, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Builds the identification of a candidate the owner chose.
    /// </summary>
    /// <param name="candidate">
    /// The candidate.
    /// </param>
    /// <param name="tags">
    /// The tags of the file.
    /// </param>
    /// <param name="intent">
    /// The purpose of the requests.
    /// </param>
    /// <param name="cancellationToken">
    /// Gives up.
    /// </param>
    /// <returns>
    /// The identification, or <see langword="null"/> when MusicBrainz no longer knows the candidate.
    /// </returns>
    public async Task<Identification?> IdentifyCandidateAsync(EnrichmentCandidate candidate, TagSnapshot tags, OutboundIntent intent, CancellationToken cancellationToken)
    {
        var recording = (await client.GetRecordingAsync(candidate.RecordingMbid, intent, cancellationToken).ConfigureAwait(false)).Value;
        if (recording is null)
        {
            return null;
        }

        var release = candidate.ReleaseMbid is { } releaseMbid
            ? (await client.GetReleaseAsync(releaseMbid, intent, cancellationToken).ConfigureAwait(false)).Value
            : await FullReleaseAsync(ChooseRelease(recording.Releases, tags.Album), intent, cancellationToken).ConfigureAwait(false);
        return new Identification(recording, release, release is null ? null : TrackOf(release, recording.Id));
    }

    private async Task<IdentifyResult> FromMbidAsync(TagSnapshot tags, MatchQuery query, MbRecording recording, OutboundIntent intent, CancellationToken cancellationToken)
    {
        if (query.Title.Length > 0 && query.Artists.Count > 0)
        {
            // Both the title and the artist must agree: one alike field is not enough to call the tags and the identifier the same song.
            var candidate = Candidate(recording);
            var agree = Math.Min(RecordingMatcher.TitleSimilarity(query.Title, candidate.Title), candidate.ArtistSimilarity(query.Artists));
            if (agree < ContradictionLimit)
            {
                return await ConflictAsync(tags, query, recording, null, intent, cancellationToken).ConfigureAwait(false);
            }
        }

        MbRelease? release = null;
        if (tags.ReleaseMbid is { Length: > 0 } releaseMbid
            && (await client.GetReleaseAsync(releaseMbid, intent, cancellationToken).ConfigureAwait(false)).Value is { } tagged)
        {
            if (TrackOf(tagged, recording.Id) is null)
            {
                // The tags name a recording and an edition that does not hold it: one of the two is wrong, and which one is not guessed.
                return await ConflictAsync(tags, query, recording, PickTrack(tagged, query, tags).Picked is { } sameSong ? CandidateOf(RecordingOf(sameSong), tagged) : null, intent, cancellationToken)
                    .ConfigureAwait(false);
            }

            release = tagged;
        }

        release ??= await FullReleaseAsync(ChooseRelease(recording.Releases, tags.Album), intent, cancellationToken).ConfigureAwait(false);
        return new IdentifyResult.Found(new Identification(recording, release, release is null ? null : TrackOf(release, recording.Id)));
    }

    /// <summary>
    /// The tags contradict themselves or the identifier: the identifier's own recording, the song of the tagged edition and what a
    /// search finds are offered, the file is not touched.
    /// </summary>
    private async Task<IdentifyResult> ConflictAsync(TagSnapshot tags, MatchQuery query, MbRecording recording, EnrichmentCandidate? ofEdition, OutboundIntent intent,
        CancellationToken cancellationToken)
    {
        var offered = new List<EnrichmentCandidate> { CandidateOf(recording, ChooseRelease(recording.Releases, tags.Album)) };
        if (ofEdition is not null)
        {
            offered.Add(ofEdition);
        }

        switch (await SearchAsync(tags, query, intent, cancellationToken).ConfigureAwait(false))
        {
            case IdentifyResult.NeedsReview more:
                offered.AddRange(more.Candidates);
                break;
            case IdentifyResult.Found found:
                // A single sure match is an alternative too, and it must not be lost behind the identifier's recording.
                offered.Add(CandidateOf(found.Identification.Recording, found.Identification.Release));
                break;
        }

        return new IdentifyResult.NeedsReview(offered.DistinctBy(c => (c.RecordingMbid, c.ReleaseMbid)).Take(MaxCandidates).ToList());
    }

    private async Task<IdentifyResult> SearchAsync(TagSnapshot tags, MatchQuery query, OutboundIntent intent, CancellationToken cancellationToken)
    {
        if (query.Title.Length == 0 || query.Artists.Count == 0)
        {
            return new IdentifyResult.NotFound();
        }

        var searches = SearchesOf(tags);
        var decision = await DecideAsync(query, searches[0], intent, cancellationToken).ConfigureAwait(false);
        if (decision.Kind == MatchKind.NotFound && searches.Count > 1)
        {
            // A tag album that MusicBrainz does not know ("OK Computer (Remastered)") must not hide the song.
            decision = await DecideAsync(query, searches[1], intent, cancellationToken).ConfigureAwait(false);
        }

        switch (decision.Kind)
        {
            case MatchKind.Accepted:
            {
                var recording = decision.Ranked[0].Item;
                var release = await FullReleaseAsync(ChooseRelease(recording.Releases, tags.Album), intent, cancellationToken).ConfigureAwait(false);
                return new IdentifyResult.Found(new Identification(recording, release, release is null ? null : TrackOf(release, recording.Id)));
            }

            case MatchKind.NeedsReview:
                return new IdentifyResult.NeedsReview(decision.Ranked.Take(MaxCandidates).Select(s => CandidateOf(s.Item, ChooseRelease(s.Item.Releases, tags.Album))).ToList());
            default:
                return new IdentifyResult.NotFound();
        }
    }

    /// <summary>
    /// Forgets the remembered searches of one file, so that the next identification asks MusicBrainz again; the searches of other
    /// tracks are kept.
    /// </summary>
    /// <param name="tags">
    /// The tags of the file.
    /// </param>
    /// <returns>
    /// A task that completes when the searches are forgotten.
    /// </returns>
    public async Task ForgetSearchesAsync(TagSnapshot tags)
    {
        if (tags.Title is { Length: > 0 } && tags.Artists.Count > 0)
        {
            foreach (var search in SearchesOf(tags))
            {
                await client.ForgetSearchAsync(search).ConfigureAwait(false);
            }
        }
    }

    private static List<RecordingQuery> SearchesOf(TagSnapshot tags)
    {
        var artist = string.Join(' ', tags.Artists);
        var title = StripForSearch(tags.Title ?? string.Empty);
        var searches = new List<RecordingQuery> { new(title, artist, tags.Album) };
        if (!string.IsNullOrWhiteSpace(tags.Album))
        {
            searches.Add(new RecordingQuery(title, artist, null));
        }

        return searches;
    }

    private async Task<MatchDecision<MbRecording>> DecideAsync(MatchQuery query, RecordingQuery search, OutboundIntent intent, CancellationToken cancellationToken)
    {
        var found = await client.SearchRecordingsAsync(search, intent, cancellationToken).ConfigureAwait(false);
        return RecordingMatcher.Decide(query, found.Value.Select(Candidate));
    }

    private static MatchCandidate<MbRecording> Candidate(MbRecording recording)
    {
        return new MatchCandidate<MbRecording>(recording, recording.Title, NamesOf(recording.Credits), recording.LengthMs, recording.Disambiguation)
            { OtherCredits = [recording.ArtistText] };
    }

    private static List<string> NamesOf(IReadOnlyList<MbCredit> credits) => credits.Select(c => c.Name).Where(n => n.Length > 0).ToList();

    private static string StripForSearch(string title) => title.Trim();

    private static MbRecording RecordingOf(MbTrack track) => new(track.RecordingId, track.Title, track.LengthMs, null, track.Credits, [], null);

    /// <summary>
    /// Finds the track of an edition the file is: the same position when the tags say so, otherwise stage 1 over the tracks.
    /// </summary>
    private static (MbTrack? Picked, IReadOnlyList<MbTrack> Close) PickTrack(MbRelease release, MatchQuery query, TagSnapshot tags)
    {
        var tracks = release.Media.SelectMany(m => m.Tracks.Select(t => (Medium: m, Track: t))).ToList();
        var decision = RecordingMatcher.Decide(query, tracks.Select(t =>
            new MatchCandidate<MbTrack>(t.Track, t.Track.Title, NamesOf(t.Track.Credits), t.Track.LengthMs)
                { OtherCredits = [MbCreditText.Join(t.Track.Credits)] }));
        var close = decision.Ranked.Where(s => RecordingMatcher.TitleSimilarity(query.Title, s.Item.Title) >= CloseTitleLimit).Take(MaxCandidates).Select(s => s.Item).ToList();
        if (decision.Kind == MatchKind.Accepted)
        {
            return (decision.Ranked[0].Item, close);
        }

        // Two songs of one album with alike titles: the position the tags carry decides among the sure ones.
        if (decision.Kind == MatchKind.NeedsReview && tags.TrackNumber is { } number)
        {
            var sure = decision.Ranked.Where(s => s.Identity >= decision.Ranked[0].Identity - RecordingMatcher.MinGap).Select(s => s.Item).ToList();
            var disc = tags.DiscNumber ?? 1;
            var same = tracks.Where(t => sure.Contains(t.Track) && t.Track.Position == number && t.Medium.Position == disc).ToList();
            return (same.Count == 1 ? same[0].Track : null, close);
        }

        return (null, close);
    }

    private static MbTrack? TrackOf(MbRelease release, string recordingId)
    {
        return release.Media.SelectMany(m => m.Tracks).FirstOrDefault(t => t.RecordingId == recordingId);
    }

    private async Task<MbRelease?> FullReleaseAsync(MbRelease? chosen, OutboundIntent intent, CancellationToken cancellationToken)
    {
        if (chosen is null)
        {
            return null;
        }

        return (await client.GetReleaseAsync(chosen.Id, intent, cancellationToken).ConfigureAwait(false)).Value ?? chosen;
    }

    /// <summary>
    /// Chooses the edition among the releases of a recording: the one whose title is the album of the tags, then an official one of
    /// an album rather than a compilation or a live record, then the earliest.
    /// </summary>
    /// <param name="releases">
    /// The releases of the recording.
    /// </param>
    /// <param name="album">
    /// The album of the tags.
    /// </param>
    /// <returns>
    /// The release, or <see langword="null"/> when there is none.
    /// </returns>
    public static MbRelease? ChooseRelease(IReadOnlyList<MbRelease> releases, string? album)
    {
        return releases
            .OrderByDescending(r => !string.IsNullOrWhiteSpace(album) && RecordingMatcher.Similarity(StripAlbum(album), StripAlbum(r.Title)) >= 0.95)
            .ThenByDescending(r => r.IsOfficial)
            .ThenByDescending(r => r.Group is { SecondaryTypes.Count: 0 })
            .ThenBy(r => string.IsNullOrEmpty(r.Date) ? "9999" : r.Date, StringComparer.Ordinal)
            .FirstOrDefault();
    }

    private static string StripAlbum(string title)
    {
        var cut = title.IndexOfAny(['(', '[']);
        return (cut > 0 ? title[..cut] : title).Trim();
    }

    private static EnrichmentCandidate CandidateOf(MbRecording recording, MbRelease? release)
    {
        var version = RecordingMatcher.VersionOf(recording.Title) | RecordingMatcher.VersionOf(recording.Disambiguation);
        return new EnrichmentCandidate(recording.Id, release?.Id, recording.Title, recording.ArtistText, release?.Title, release?.Year, recording.LengthMs,
            // Extended and radio edit are only notes of the search; the text of MusicBrainz says them better.
            (version & ~(RecordingVersion.Extended | RecordingVersion.RadioEdit)) == RecordingVersion.Original ? recording.Disambiguation : version.ToString().ToLowerInvariant());
    }
}
