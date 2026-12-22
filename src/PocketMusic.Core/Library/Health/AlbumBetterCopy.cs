using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Search.Online;

namespace PocketMusic.Core.Library.Health;

/// <summary>
/// An album of the library as «Найти копию лучше» weighs it: its tracks in the album's order.
/// </summary>
/// <param name="ReleaseId">
/// The album.
/// </param>
/// <param name="Title">
/// Its title.
/// </param>
/// <param name="Artist">
/// The artist of the album.
/// </param>
/// <param name="ArtistMbid">
/// The MusicBrainz ID of the artist, when known.
/// </param>
/// <param name="Mbid">
/// The MusicBrainz ID of the release, when known.
/// </param>
/// <param name="Tracks">
/// The tracks, by disc and number.
/// </param>
public sealed record AlbumCopyFacts(long ReleaseId, string Title, string Artist, string? ArtistMbid, string? Mbid, IReadOnlyList<TrackCopyFacts> Tracks)
{
    /// <summary>
    /// The artist of the album in the library.
    /// </summary>
    public long? ArtistId { get; init; }

    /// <summary>
    /// The MusicBrainz release group of the album, where its verified edition is looked up.
    /// </summary>
    public string? GroupMbid { get; init; }

    /// <summary>
    /// The disc and the number of each track as its file tells them, in the order of <see cref="Tracks"/>; a number may be unknown.
    /// </summary>
    public IReadOnlyList<(int Disc, int? Number)> Positions { get; init; } = [];

    /// <summary>
    /// The quality of the album: that of its weakest measured track, whatever the goal.
    /// </summary>
    public QualityFacts Quality => Tracks.Select(track => track.Quality)
        .OrderBy(quality => QualityTarget.Of(quality) == TargetState.Undetermined)
        .ThenBy(QualityTarget.Level)
        .FirstOrDefault() ?? new QualityFacts("", null);

    /// <summary>
    /// The quality the album is weighed by under a goal: of its measured tracks, the one furthest below the goal; while none is below, the
    /// weakest. An Opus 130 next to an AAC 230 is weighed by the AAC under «Обычное».
    /// </summary>
    /// <param name="goal">
    /// «Достаточное качество».
    /// </param>
    /// <returns>
    /// The quality.
    /// </returns>
    public QualityFacts QualityFor(QualityGoal goal) => Tracks.Select(track => track.Quality)
        .OrderBy(quality => QualityTarget.Of(quality, goal) == TargetState.Undetermined)
        .ThenBy(quality => AlbumQualityCheck.CanSoundBetter(quality, goal) ? 0 : 1)
        .ThenBy(quality => QualityTarget.Share(quality, goal))
        .ThenBy(QualityTarget.Level)
        .FirstOrDefault() ?? new QualityFacts("", null);

    /// <summary>
    /// The length of the album, when every track tells it.
    /// </summary>
    internal long? DurationMs => Tracks.All(track => track.DurationMs is not null) ? Tracks.Sum(track => track.DurationMs!.Value) : null;

    /// <summary>
    /// The tracklist of the album as an edition, whose copies the album sources look for: the discs and the numbers of the files, when
    /// the album has no verified edition.
    /// </summary>
    public DiscographyEdition Edition => new("library:" + ReleaseId, Mbid ?? "library:" + ReleaseId, Title, Artist, null, null, true,
        Tracks.Select((track, index) =>
        {
            var (disc, number) = Positions.Count == Tracks.Count ? Positions[index] : (1, index + 1);
            return new DiscographyTrack(index + 1, disc, number ?? index + 1, track.Title, track.DurationMs, track.RecordingMbid);
        }).ToList(),
        ArtistMbid, ReleaseTypes.Album, DiscCount: Positions.Count == Tracks.Count && Tracks.Count > 0 ? Positions.Max(p => p.Disc) : 1);
}

/// <summary>
/// What the sheet «Найти копию лучше» of an album knows: the candidates for the whole album, and the copies they were made of.
/// </summary>
/// <param name="Choices">
/// The weighed candidates.
/// </param>
/// <param name="Prepared">
/// The copies of the album the sources found.
/// </param>
public sealed record AlbumCopyChoices(BetterCopyChoices Choices, PreparedAlbum? Prepared)
{
    /// <summary>
    /// The track of the library at each position of the edition, one to one.
    /// </summary>
    public IReadOnlyDictionary<int, long> Pairs { get; init; } = new Dictionary<int, long>();
}

/// <summary>
/// «Найти копию лучше» of an album, also of one the library has without some of its tracks: a copy names how many of them it has («33/34»),
/// and «Скачать и заменить» queues those it makes better, which <see cref="AlbumReplacement"/> replaces together.
/// </summary>
public sealed class AlbumBetterCopy(LibraryDbWriter writer, DiscographyDownloads discography, ReplacementRejections rejections, AlbumReplacement albums,
    BetterCopySearch tracks, DownloadCoordinator downloads, ILogger<AlbumBetterCopy> logger, DiscographyCatalog? catalog = null)
{
    /// <summary>
    /// «Достаточное качество» of the owner.
    /// </summary>
    internal QualityGoal Goal => tracks.Goal;

    /// <summary>
    /// The search of the copies of a track, for the single tracks of the check.
    /// </summary>
    internal BetterCopySearch Tracks => tracks;

    /// <summary>
    /// The replacement of whole albums the copies go through.
    /// </summary>
    internal AlbumReplacement WholeAlbums => albums;

    /// <summary>
    /// Reads the album.
    /// </summary>
    /// <param name="releaseId">
    /// The album.
    /// </param>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// The album, or <see langword="null"/> when it has no published track.
    /// </returns>
    public Task<AlbumCopyFacts?> ReadAlbumAsync(long releaseId, CancellationToken token = default) =>
        writer.Database.ReadAsync(c => ReadAlbum(c, releaseId), token);

    internal static AlbumCopyFacts? ReadAlbum(SqliteConnection c, long releaseId)
    {
        var head = c.Query(
            """
            SELECT r.title, a.name, a.mbid, r.mbid, a.id, g.mbid FROM release r JOIN artist a ON a.id = r.album_artist_id
            LEFT JOIN release_group g ON g.id = r.release_group_id WHERE r.id = @r
            """,
            r => (Title: r.GetString(0), Artist: r.GetString(1), ArtistMbid: r.GetStringOrNull(2), Mbid: r.GetStringOrNull(3), ArtistId: r.GetInt64(4),
                GroupMbid: r.GetStringOrNull(5)),
            ("@r", releaseId)).FirstOrDefault();
        if (head.Title is null)
        {
            return null;
        }

        var rows = c.Query(
            "SELECT id, coalesce(disc_no, 1), track_no FROM track WHERE release_id = @r AND +state = 'active' AND hidden_at IS NULL ORDER BY coalesce(disc_no, 1), coalesce(track_no, 1 << 20), id",
            r => (Id: r.GetInt64(0), Disc: r.GetInt32(1), Number: r.GetInt32OrNull(2)), ("@r", releaseId));
        var read = rows.Select(row => (Facts: BetterCopySearch.ReadTrack(c, row.Id), row.Disc, row.Number)).Where(row => row.Facts is not null).ToList();
        return read.Count == 0 ? null : new AlbumCopyFacts(releaseId, head.Title, head.Artist, head.ArtistMbid, head.Mbid, read.Select(row => row.Facts!).ToList())
        {
            ArtistId = head.ArtistId,
            GroupMbid = head.GroupMbid,
            Positions = read.Select(row => (row.Disc, row.Number)).ToList(),
        };
    }

    /// <summary>
    /// Asks the album sources for copies of the album and weighs them.
    /// </summary>
    /// <param name="album">
    /// The album.
    /// </param>
    /// <param name="token">
    /// Closing the sheet.
    /// </param>
    /// <returns>
    /// The candidates.
    /// </returns>
    public async Task<AlbumCopyChoices> SearchAsync(AlbumCopyFacts album, CancellationToken token)
    {
        var (edition, pairs) = await EditionAsync(album, token).ConfigureAwait(false);
        var prepared = (await discography.PrepareBatchAsync(album.Artist, [(edition, album.Title)], token, owned: true).ConfigureAwait(false))[edition.Id];
        var candidates = Candidates(edition, prepared.Candidates);
        var refusals = new Dictionary<string, List<RejectionReason>>(StringComparer.Ordinal);
        foreach (var track in album.Tracks)
        {
            foreach (var (key, reason) in await rejections.ReasonsAsync(track.TrackId, candidates.Select(candidate => candidate.Ref).ToList(),
                BetterCopySearch.VerifierVersion).ConfigureAwait(false))
            {
                if (!refusals.TryGetValue(key, out var known))
                {
                    refusals[key] = known = [];
                }

                known.Add(reason);
            }
        }

        // One track that did not fit does not refuse the copy of the album.
        var reasons = refusals.Where(entry => entry.Value.Count * 2 >= album.Tracks.Count)
            .ToDictionary(entry => entry.Key, entry => entry.Value.GroupBy(reason => reason).MaxBy(group => group.Count())!.Key, StringComparer.Ordinal);
        var refused = reasons.Keys.ToHashSet(StringComparer.Ordinal);

        return new AlbumCopyChoices(BetterCopyChoices.Choose(album.QualityFor(Goal), null, Shown(candidates, refused), refused, Goal, album.DurationMs).With(reasons), prepared)
        {
            Pairs = pairs,
        };
    }

    /// <summary>
    /// The tracks of the album at the positions of an edition, one to one: a track of the edition is the track of the library with its
    /// MusicBrainz recording, or the one at its disc and number with its title and duration. Every track of the edition has exactly
    /// one track of the library and the album has no other.
    /// </summary>
    /// <param name="album">
    /// The album.
    /// </param>
    /// <param name="edition">
    /// The verified edition.
    /// </param>
    /// <returns>
    /// The track of the library at each position, or <see langword="null"/> when the album is not that whole edition.
    /// </returns>
    public static IReadOnlyDictionary<int, long>? Pair(AlbumCopyFacts album, DiscographyEdition edition)
    {
        if (edition.Tracks.Count != album.Tracks.Count || edition.Tracks.Count == 0)
        {
            return null;
        }

        var pairs = new Dictionary<int, long>();
        var used = new HashSet<int>();
        foreach (var track in edition.Tracks)
        {
            var index = Enumerable.Range(0, album.Tracks.Count).Where(i => !used.Contains(i))
                .OrderByDescending(i => Same(album.Tracks[i].RecordingMbid, track.RecordingMbid))
                .Where(i => Same(album.Tracks[i].RecordingMbid, track.RecordingMbid) || SamePlace(album, i, track))
                .Select(i => (int?)i).FirstOrDefault();
            if (index is not { } found)
            {
                return null;
            }

            used.Add(found);
            pairs[track.Position] = album.Tracks[found].TrackId;
        }

        return pairs;
    }

    // The verified edition when MusicBrainz gives it and the library has all of it; otherwise the tracks the library has.
    private async Task<(DiscographyEdition Edition, IReadOnlyDictionary<int, long> Pairs)> EditionAsync(AlbumCopyFacts album, CancellationToken token)
    {
        if (catalog is not null && album.Mbid is { } mbid && album.GroupMbid is { } group)
        {
            try
            {
                var editions = await catalog.EditionsAsync(new DiscographyArtist(album.Artist, album.ArtistId), new CatalogRelease(group, album.Title, ReleaseTypes.Album),
                    album.ArtistMbid, true, token).ConfigureAwait(false);
                if (editions.FirstOrDefault(edition => edition.Id == mbid) is { } verified && Pair(album, verified) is { } pairs)
                {
                    return (verified, pairs);
                }
            }
            catch (Exception exception) when (DiscographyDownloads.IsSourceFailure(exception))
            {
                logger.LogInformation("The edition of album {Release} could not be read ({Error}).", album.ReleaseId, exception.GetType().Name);
            }
        }

        var local = album.Edition;
        return (local, local.Tracks.ToDictionary(track => track.Position, track => album.Tracks[track.Position - 1].TrackId));
    }

    private static bool Same(string? a, string? b) => a is not null && b is not null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static bool SamePlace(AlbumCopyFacts album, int index, DiscographyTrack track)
    {
        var local = album.Tracks[index];
        if (album.Positions.Count != album.Tracks.Count || album.Positions[index] != (track.Disc, track.Number))
        {
            return false;
        }

        if (local.RecordingMbid is not null && track.RecordingMbid is not null)
        {
            return false;
        }

        return RecordingMatcher.TitleSimilarity(local.Title, track.Title) >= RecordingClusterer.TitleThreshold
            && (local.DurationMs is not { } ms || track.DurationMs is not { } edition || Math.Abs(ms - edition) <= DiscographyMatching.DurationToleranceMs);
    }

    /// <summary>
    /// The candidates of an album: only the copies that have every track of it, with «12/12».
    /// </summary>
    /// <param name="edition">
    /// The edition of the album.
    /// </param>
    /// <param name="copies">
    /// The copies the sources found, matched to the edition's tracklist.
    /// </param>
    /// <returns>
    /// The candidates, in the order of the copies.
    /// </returns>
    public static IReadOnlyList<CopyCandidate> Candidates(DiscographyEdition edition, IReadOnlyList<AlbumCandidate> copies)
    {
        return copies
            .Where(OneToOne)
            // A copy with nearly all the tracks first. Then an MP3 320 goes before a FLAC, which takes more space; of equal ones the copy with
            // more tracks, then the one that comes faster.
            .OrderBy(IsPartial)
            .ThenBy(copy => AlbumSourcePolicy.FormatOf(copy.Copy) is { } format && new QualityFacts(format.Codec, null).Lossless)
            .ThenByDescending(copy => copy.Matches.Count)
            .ThenByDescending(copy => copy.Copy.Availability)
            .Select(copy =>
            {
                var format = AlbumSourcePolicy.FormatOf(copy.Copy);
                var quality = new QualityFacts(format?.Codec ?? "", format?.BitrateKbps)
                {
                    Evidence = QualityEvidence.Declared, Officiality = copy.Copy.Officiality,
                    // Without a format of its own or of its files the copy has the rule of its source.
                    Nominal = copy.Copy.Format is null && AlbumFormats.Uniform(copy.Copy) is null,
                    V0 = format?.Codec == "mp3" && NamesV0(copy),
                };
                return new CopyCandidate(KeyOf(copy.Copy), SourceName(copy.Copy.Source), quality)
                {
                    Coverage = $"{copy.Matches.Count}/{edition.Tracks.Count}",
                    IsPartial = IsPartial(copy),
                    SizeBytes = copy.Copy.Peer is null ? null : copy.Size,
                    Peer = copy.Copy.Peer?.State,
                };
            })
            .ToList();
    }

    private static bool IsPartial(AlbumCandidate copy) => copy.Matches.Count * 10 < copy.Total * 9;

    // A copy its source calls V0. Of a peer of Soulseek the folder says so, or the path of every one of its files: their references are encoded,
    // so the paths are read out of them. Another source names the copy itself.
    private static bool NamesV0(AlbumCandidate copy) => copy.Copy.Source == Sources.SourceIds.Soulseek
        ? QualityTarget.NamesV0(Sources.Soulseek.SoulseekReference.ReadId(copy.Copy.Id)?.Path)
            || copy.Matches.Count > 0 && copy.Matches.Values.All(track => QualityTarget.NamesV0(Sources.Soulseek.SoulseekReference.Read(track.Url)?.File.Path))
        : QualityTarget.NamesV0(copy.Copy.Id, copy.Copy.Title);

    /// <summary>
    /// The copies worth showing: of those with a part of the album only the fullest of each quality, and none where a whole one sounds the same.
    /// </summary>
    internal static IReadOnlyList<CopyCandidate> Shown(IReadOnlyList<CopyCandidate> copies, IReadOnlySet<string> refused)
    {
        var open = copies.Where(copy => !refused.Contains(copy.Ref.Key)).ToList();
        var seen = open.Where(copy => !copy.IsPartial).Select(copy => (copy.Source, copy.Quality.Caption)).ToHashSet();
        return [.. copies.Where(copy => !copy.IsPartial || refused.Contains(copy.Ref.Key) || seen.Add((copy.Source, copy.Quality.Caption)))];
    }

    // Every track the copy has is one of its own.
    private static bool OneToOne(AlbumCandidate copy) =>
        copy.Matches.Count > 0 && copy.Matches.Values.Select(track => track.Index).Distinct().Count() == copy.Matches.Count;

    /// <summary>
    /// «Скачать и заменить» of an album: queues the copy of every track against the version of its file now.
    /// </summary>
    /// <param name="album">
    /// The album.
    /// </param>
    /// <param name="found">
    /// What the search found: the copies and the tracks of the library at the positions of the edition.
    /// </param>
    /// <param name="choice">
    /// The row.
    /// </param>
    /// <param name="automatic">
    /// «Заменять автоматически» for a copy nobody pressed for, or <see langword="null"/>: then every track of the album is replaced or none.
    /// </param>
    /// <param name="files">
    /// The primary file of each track the copy was weighed against, or <see langword="null"/> for the files of <paramref name="album"/>.
    /// </param>
    /// <param name="holds">
    /// What the copy was chosen for still holds (an offer as it was shown), asked in the transactions that record the album and queue its
    /// tracks, or <see langword="null"/>.
    /// </param>
    /// <returns>
    /// What happened.
    /// </returns>
    public async Task<BetterCopyStart> ReplaceAsync(AlbumCopyFacts album, AlbumCopyChoices found, CopyChoice choice, AutomaticStart? automatic = null,
        IReadOnlyDictionary<long, long>? files = null, Func<SqliteConnection, bool>? holds = null)
    {
        if (found.Prepared is not { } prepared)
        {
            return BetterCopyStart.Changed;
        }

        var index = prepared.Candidates.ToList().FindIndex(copy => KeyOf(copy.Copy).Key == choice.Candidate.Ref.Key);
        if (index < 0)
        {
            return BetterCopyStart.Changed;
        }

        var request = DiscographyDownloads.Request(prepared with { Selected = index }, wifiOnly: false);
        var copies = new List<AlbumTrackCopy>();
        var children = (request.Children ?? []).Where(child => child.Item is { SourceId: not null, Discography.Position: not null })
            .ToDictionary(child => child.Item.Discography!.Position!.Value);
        var edition = prepared.Edition.Tracks;
        // The edition MusicBrainz verified for the album (not the library's own tracklist): the copy check may find the same release in the
        // tags of a copy.
        var verified = album.Mbid is { } mbid && string.Equals(prepared.Edition.Id, mbid, StringComparison.OrdinalIgnoreCase) ? mbid : null;
        // A copy the owner took from «Показать другие» replaces every track it has.
        var improves = choice.Decision.Outcome > ReplacementOutcome.Tie;

        for (var i = 0; i < edition.Count; i++)
        {
            var position = edition[i].Position;
            if (!prepared.Candidates[index].Matches.ContainsKey(position) || !children.TryGetValue(position, out var child)
                || !found.Pairs.TryGetValue(position, out var trackId) || album.Tracks.FirstOrDefault(track => track.TrackId == trackId) is not { } track
                || improves && Replacement.Decide(track.Quality, choice.Candidate.Quality, Goal).Outcome <= ReplacementOutcome.Tie)
            {
                continue;
            }

            // The track of a replacement is the album's own: no discography position, no «уже в коллекции».
            var item = child.Item with { Discography = null, InitialReason = DownloadReason.None, ExistingTrackId = null };
            // What the source shows for this track goes to the copy check of its file, against the file it was weighed for.
            copies.Add(new AlbumTrackCopy(track.TrackId, child with { Item = item },
                choice.Candidate with
                {
                    SourceTitle = child.Item.Title, SourceAlbum = child.Item.Album,
                    Edition = verified is null ? null : new(verified, edition[i].Disc, edition[i].Number, edition[i].Title, edition[i].DurationMs),
                })
            {
                FileId = files?.GetValueOrDefault(track.TrackId) ?? track.FileId,
            });
        }

        // An automatic replacement takes the whole album: a track the copy lacks or does not improve leaves the album an offer.
        if (copies.Count == 0 || automatic is not null && copies.Count != album.Tracks.Count)
        {
            return BetterCopyStart.Changed;
        }

        // An automatic replacement never takes the place of another one.
        if (automatic is not null && await albums.IsOnItsWayAsync(album.ReleaseId).ConfigureAwait(false))
            return BetterCopyStart.AlreadyQueued;
        var now = tracks.Now;
        var id = await albums.StartAsync(album.ReleaseId, choice.Candidate.Ref.Key, copies,
            (track, version, request, created, guard) => downloads.EnqueueReplacementAsync(track, version, FileSwapKind.Manual, request, created: created,
                automatic: automatic?.Grant, guard: guard,
                // The owner chose this copy over the one still waiting for its peer.
                overtaken: automatic is null ? c => AlbumReplacement.Overtaken(c, album.ReleaseId, choice.Candidate.Ref.Key, track) : null),
            (c, job, copy, albumId) =>
            {
                BetterCopySearch.Remember(c, job, copy.TrackId, copy.Candidate, albumId, now);
                automatic?.Job?.Invoke(c, job);
            }, automatic: automatic, holds: holds).ConfigureAwait(false);
        logger.LogInformation("Album {Release}: replacement by {Candidate} {Started}.", album.ReleaseId, choice.Candidate.Ref.Key,
            id is null ? "not started" : "started");
        if (id is not null)
        {
            return BetterCopyStart.Queued;
        }

        return await albums.IsOnItsWayAsync(album.ReleaseId).ConfigureAwait(false) ? BetterCopyStart.AlreadyQueued : BetterCopyStart.Changed;
    }

    /// <summary>
    /// The copy of a row as an offer keeps it.
    /// </summary>
    /// <param name="found">
    /// What the search found.
    /// </param>
    /// <param name="chosen">
    /// The row.
    /// </param>
    /// <returns>
    /// The copy with its tracklist and the tracks of the library, or <see langword="null"/> when the search kept no copy for the row.
    /// </returns>
    internal static StoredAlbumCopy? Keep(AlbumCopyChoices found, CopyCandidate chosen) =>
        found.Prepared is { } prepared && found.Pairs.Count > 0
            && prepared.Candidates.FirstOrDefault(copy => KeyOf(copy.Copy).Key == chosen.Ref.Key) is { } kept
            ? new StoredAlbumCopy(prepared.Edition, kept, found.Pairs) : null;

    /// <summary>
    /// «Заменить» of an offer: queues the copy it keeps, as «Скачать и заменить» of the sheet would, without a new search.
    /// </summary>
    /// <param name="album">
    /// The album as it is now.
    /// </param>
    /// <param name="stored">
    /// The copy the offer keeps.
    /// </param>
    /// <param name="automatic">
    /// «Заменять автоматически» for a copy nobody pressed for, or <see langword="null"/>.
    /// </param>
    /// <param name="files">
    /// The primary file of each track the offer was made for, or <see langword="null"/> for the files of <paramref name="album"/>.
    /// </param>
    /// <param name="holds">
    /// Whether the offer is still the one that was shown (<see cref="AlbumQualityOffers.Holds"/>), asked in the transactions that queue it.
    /// </param>
    /// <returns>
    /// What happened.
    /// </returns>
    public Task<BetterCopyStart> ReplaceStoredAsync(AlbumCopyFacts album, StoredAlbumCopy stored, AutomaticStart? automatic = null,
        IReadOnlyDictionary<long, long>? files = null, Func<SqliteConnection, bool>? holds = null)
    {
        if (Candidates(stored.Edition, [stored.Candidate]).FirstOrDefault() is not { } candidate)
            return Task.FromResult(BetterCopyStart.Changed);
        var choice = new CopyChoice(candidate, Replacement.Decide(album.QualityFor(Goal), candidate.Quality, Goal));
        var prepared = new PreparedAlbum(stored.Edition, new EditionPresence(new Dictionary<int, OwnedTrack>(), stored.Edition.Tracks.Count), [stored.Candidate]);
        var found = new AlbumCopyChoices(new BetterCopyChoices(BetterCopyState.Offered, [choice], [], []), prepared) { Pairs = stored.Pairs };
        return ReplaceAsync(album, found, choice, automatic, files, holds);
    }

    private static CandidateRef KeyOf(AlbumCopy copy) => CandidateRef.FromSource(copy.Source, copy.Id, null,
        AlbumSourcePolicy.FormatOf(copy) is { } format ? new QualityFacts(format.Codec, format.BitrateKbps).Caption : null);

    private static string SourceName(string source) => source switch
    {
        "YouTubeMusic" => "YouTube Music",
        _ => source,
    };
}
