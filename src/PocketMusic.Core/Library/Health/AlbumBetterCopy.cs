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
    /// Whether the tracks of the library make an edition by themselves: every track numbered, each disc numbered from 1 without a gap
    /// or a repeat. Only then the album is weighed without its verified edition.
    /// </summary>
    public bool NumberedWithoutGaps => Positions.Count == Tracks.Count && Tracks.Count > 0 && Positions.All(p => p.Number is > 0)
        && Positions.GroupBy(p => p.Disc).All(disc => disc.Select(p => p.Number!.Value).Order().SequenceEqual(Enumerable.Range(1, disc.Count())))
        && Positions.Select(p => p.Disc).Distinct().Order().SequenceEqual(Enumerable.Range(1, Positions.Select(p => p.Disc).Distinct().Count()));

    /// <summary>
    /// The quality of the album: that of its weakest track, which a copy of the whole album has to improve.
    /// </summary>
    public QualityFacts Quality => Tracks.Select(track => track.Quality)
        .OrderBy(quality => QualityTarget.Of(quality) == TargetState.Undetermined)
        .ThenBy(QualityTarget.Share)
        .FirstOrDefault() ?? new QualityFacts("", null);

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

    /// <summary>
    /// Whether the tracks of the library are not the whole edition (one is missing, or one is of another edition): nothing is offered,
    /// the album is completed first.
    /// </summary>
    public bool Incomplete { get; init; }
}

/// <summary>
/// «Найти копию лучше» of an album: a copy is offered only when it has every track of the album («12/12»), and «Скачать и заменить»
/// queues the replacement of all of them, which <see cref="AlbumReplacement"/> applies whole or not at all.
/// </summary>
public sealed class AlbumBetterCopy(LibraryDbWriter writer, DiscographyDownloads discography, ReplacementRejections rejections, AlbumReplacement albums,
    BetterCopySearch tracks, DownloadCoordinator downloads, ILogger<AlbumBetterCopy> logger, DiscographyCatalog? catalog = null)
{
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
            "SELECT id, coalesce(disc_no, 1), track_no FROM track WHERE release_id = @r AND state = 'active' ORDER BY coalesce(disc_no, 1), coalesce(track_no, 1 << 20), id",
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
        if (pairs is null)
        {
            logger.LogInformation("Album {Release}: its tracks are not the whole edition, no copy of the album is looked for.", album.ReleaseId);
            return new AlbumCopyChoices(new BetterCopyChoices(BetterCopyState.NoneBetter, [], [], []), null) { Incomplete = true };
        }

        var prepared = (await discography.PrepareBatchAsync(album.Artist, [(edition, album.Title)], token, owned: true).ConfigureAwait(false))[edition.Id];
        var candidates = Candidates(edition, prepared.Candidates);
        var refused = new HashSet<string>(StringComparer.Ordinal);
        foreach (var track in album.Tracks)
        {
            refused.UnionWith(await rejections.RejectedAsync(track.TrackId, candidates.Select(candidate => candidate.Ref).ToList(),
                BetterCopySearch.VerifierVersion).ConfigureAwait(false));
        }

        return new AlbumCopyChoices(BetterCopyChoices.Choose(album.Quality, null, candidates, refused), prepared) { Pairs = pairs };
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

    // The verified edition when MusicBrainz gives it; otherwise the tracks of the library, when their numbers have no gap.
    private async Task<(DiscographyEdition Edition, IReadOnlyDictionary<int, long>? Pairs)> EditionAsync(AlbumCopyFacts album, CancellationToken token)
    {
        if (catalog is not null && album.Mbid is { } mbid && album.GroupMbid is { } group)
        {
            try
            {
                var editions = await catalog.EditionsAsync(new DiscographyArtist(album.Artist, album.ArtistId), new CatalogRelease(group, album.Title, ReleaseTypes.Album),
                    album.ArtistMbid, true, token).ConfigureAwait(false);
                if (editions.FirstOrDefault(edition => edition.Id == mbid) is { } verified)
                {
                    return (verified, Pair(album, verified));
                }
            }
            catch (Exception exception) when (DiscographyDownloads.IsSourceFailure(exception))
            {
                logger.LogInformation("The edition of album {Release} could not be read ({Error}).", album.ReleaseId, exception.GetType().Name);
            }
        }

        var local = album.Edition;
        return (local, album.NumberedWithoutGaps ? local.Tracks.ToDictionary(track => track.Position, track => album.Tracks[track.Position - 1].TrackId) : null);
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
        var positions = edition.Tracks.Select(track => (long)track.Position).ToList();
        return copies
            .Where(copy => OneToOne(edition, copy, positions))
            .Select(copy =>
            {
                var format = AlbumSourcePolicy.FormatOf(copy.Copy);
                return new CopyCandidate(KeyOf(copy.Copy), SourceName(copy.Copy.Source),
                    new QualityFacts(format?.Codec ?? "", format?.BitrateKbps) { Evidence = QualityEvidence.Declared, Officiality = copy.Copy.Officiality })
                {
                    Coverage = $"{copy.Matches.Count}/{edition.Tracks.Count}",
                };
            })
            .ToList();
    }

    // Every track of the edition has its own track of the copy, and the copy has no other: a copy with more tracks is another edition.
    private static bool OneToOne(DiscographyEdition edition, AlbumCandidate copy, IReadOnlyList<long> positions) =>
        AlbumReplacement.IsComplete(positions, copy.Matches.Keys.Select(position => (long)position).ToList())
        && copy.Matches.Values.Select(track => track.Index).Distinct().Count() == copy.Matches.Count
        && (copy.Copy.Tracks.Count == 0 || copy.Copy.Tracks.Count == edition.Tracks.Count);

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
    /// <returns>
    /// What happened.
    /// </returns>
    public async Task<BetterCopyStart> ReplaceAsync(AlbumCopyFacts album, AlbumCopyChoices found, CopyChoice choice)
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
        var children = request.Children ?? [];
        var edition = prepared.Edition.Tracks;
        if (children.Count != edition.Count || found.Pairs.Count != edition.Count)
        {
            return BetterCopyStart.Changed;
        }

        for (var i = 0; i < edition.Count; i++)
        {
            var child = children[i];
            if (!found.Pairs.TryGetValue(edition[i].Position, out var trackId) || album.Tracks.FirstOrDefault(track => track.TrackId == trackId) is not { } track)
            {
                return BetterCopyStart.Changed;
            }

            // The track of a replacement is the album's own: no discography position, no «уже в коллекции».
            var item = child.Item with { Discography = null, InitialReason = DownloadReason.None, ExistingTrackId = null };
            // What the source shows for this track goes to the copy check of its file.
            copies.Add(new AlbumTrackCopy(track.TrackId, child with { Item = item },
                choice.Candidate with { SourceTitle = child.Item.Title, SourceAlbum = child.Item.Album }));
        }

        var now = tracks.Now;
        var id = await albums.StartAsync(album.ReleaseId, choice.Candidate.Ref.Key, copies,
            (track, version, request, created) => downloads.EnqueueReplacementAsync(track, version, FileSwapKind.Manual, request, created: created),
            (c, job, copy, albumId) => BetterCopySearch.Remember(c, job, copy.TrackId, copy.Candidate, albumId, now)).ConfigureAwait(false);
        logger.LogInformation("Album {Release}: replacement by {Candidate} {Started}.", album.ReleaseId, choice.Candidate.Ref.Key,
            id is null ? "not started" : "started");
        return id is null ? BetterCopyStart.Changed : BetterCopyStart.Queued;
    }

    private static CandidateRef KeyOf(AlbumCopy copy) => CandidateRef.FromSource(copy.Source, copy.Id, null,
        AlbumSourcePolicy.FormatOf(copy) is { } format ? new QualityFacts(format.Codec, format.BitrateKbps).Caption : null);

    private static string SourceName(string source) => source switch
    {
        "YouTubeMusic" => "YouTube Music",
        _ => source,
    };
}
