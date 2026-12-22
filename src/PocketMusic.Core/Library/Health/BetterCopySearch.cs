using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;

namespace PocketMusic.Core.Library.Health;

/// <summary>
/// What «Найти копию лучше» knows of a track before it asks the sources.
/// </summary>
/// <param name="TrackId">
/// The track.
/// </param>
/// <param name="Title">
/// Its title.
/// </param>
/// <param name="Artists">
/// Its artists.
/// </param>
/// <param name="Album">
/// Its album, if any.
/// </param>
/// <param name="ReleaseId">
/// Its release, if any.
/// </param>
/// <param name="DurationMs">
/// The duration of its primary file.
/// </param>
/// <param name="RecordingMbid">
/// The MusicBrainz recording, if known.
/// </param>
/// <param name="Quality">
/// The quality of the primary file.
/// </param>
/// <param name="FileId">
/// The primary file.
/// </param>
/// <param name="Sha256">
/// The SHA-256 of the primary file, if hashed.
/// </param>
/// <param name="ClipVideo">
/// Whether the primary file is the sound of a video (a YouTube download that is not an album track).
/// </param>
public sealed record TrackCopyFacts(long TrackId, string Title, IReadOnlyList<string> Artists, string? Album, long? ReleaseId, long? DurationMs,
    string? RecordingMbid, QualityFacts Quality, long FileId, string? Sha256, bool ClipVideo)
{
    /// <summary>
    /// The version of the recording the title names, for <see cref="BetterCopyChoices.Choose"/>.
    /// </summary>
    public string Version => BetterCopySearch.VersionName(RecordingMatcher.VersionOf(Title));

    /// <summary>
    /// The query of the sources: «Artist Title».
    /// </summary>
    public string Query => (Artists.Count > 0 ? Artists[0] + " " : "") + Title;

    /// <summary>
    /// Whether the analysis has not measured the file: it is still to come, or it could not read the file. What the container says of the
    /// bitrate is no measure, and the check of the quality does not weigh the track by it.
    /// </summary>
    public bool Unmeasured { get; init; }
}

/// <summary>
/// One snapshot of the sheet «Найти копию лучше» while the sources answer.
/// </summary>
/// <param name="Choices">
/// The weighed candidates.
/// </param>
/// <param name="Searching">
/// Whether sources still answer («Ищем ещё»).
/// </param>
/// <param name="Offline">
/// «Нет сети. Проверьте подключение и повторите».
/// </param>
/// <param name="Sources">
/// The line of the sources.
/// </param>
public sealed record BetterCopySnapshot(BetterCopyChoices Choices, bool Searching, bool Offline, IReadOnlyList<SourceState> Sources)
{
    /// <summary>
    /// The copies of the candidates by <see cref="CandidateRef.Key"/>, for «Скачать и заменить».
    /// </summary>
    public IReadOnlyDictionary<string, NormalizedCopy> Copies { get; init; } = new Dictionary<string, NormalizedCopy>();
}

/// <summary>
/// The outcome of «Скачать и заменить».
/// </summary>
public enum BetterCopyStart
{
    /// <summary>
    /// The download is queued; the copy check decides once it is in staging.
    /// </summary>
    Queued,

    /// <summary>
    /// The same candidate is already downloading or waits in «Нужна проверка».
    /// </summary>
    AlreadyQueued,

    /// <summary>
    /// The primary file of the track changed since the sheet opened, or the track is gone.
    /// </summary>
    Changed,

    /// <summary>
    /// There is no access to the collection folder: the version of the file cannot be read.
    /// </summary>
    NoAccess,

    /// <summary>
    /// The copy an offer keeps cannot be fetched now: its peer is offline or no longer shares it. The offer stays.
    /// </summary>
    Unavailable,

    /// <summary>
    /// The phone is offline: the copy an offer keeps cannot be looked at.
    /// </summary>
    NoNetwork,
}

/// <summary>
/// «Найти копию лучше» for a track: on the owner's press, asks every enabled source for copies
/// of the same recording, weighs them by «Решение о замене» and turns the chosen one into a replacement candidate that downloads into
/// staging and goes through the copy check.
/// </summary>
public sealed class BetterCopySearch(LibraryDbWriter writer, OnlineSearch search, ReplacementRejections rejections, FileSwapService swaps,
    DownloadCoordinator downloads, TimeProvider time, ILogger<BetterCopySearch> logger, QualitySettings? quality = null)
{
    /// <summary>
    /// «Достаточное качество» of the owner, which every weighing of a copy follows.
    /// </summary>
    internal QualityGoal Goal => quality?.Goal ?? QualityGoal.Standard;

    /// <summary>
    /// The version of the check that refused candidates are compared with.
    /// </summary>
    public static int VerifierVersion => Analysis.CopyVerdict.VerifierVersion;

    // Versions that make another recording; an edition mark (remaster) is for the copy check, not for the list.
    private const RecordingVersion SongVersions = RecordingVersion.Live | RecordingVersion.Remix | RecordingVersion.Cover
        | RecordingVersion.Instrumental | RecordingVersion.Karaoke | RecordingVersion.Altered | RecordingVersion.Acoustic;

    /// <summary>
    /// Reads the facts of a track.
    /// </summary>
    /// <param name="trackId">
    /// The track.
    /// </param>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// The facts, or <see langword="null"/> for a track without a published primary file.
    /// </returns>
    public Task<TrackCopyFacts?> ReadTrackAsync(long trackId, CancellationToken token = default) =>
        writer.Database.ReadAsync(c => ReadTrack(c, trackId), token);

    internal static TrackCopyFacts? ReadTrack(SqliteConnection c, long trackId) =>
        ReadTracks(c, "SELECT @t", ("@t", trackId)).SingleOrDefault();

    /// <summary>
    /// Reads several tracks with two queries, whatever their number.
    /// </summary>
    /// <param name="c">
    /// The database.
    /// </param>
    /// <param name="ids">
    /// A query of the track IDs.
    /// </param>
    /// <param name="parameters">
    /// The parameters of that query.
    /// </param>
    /// <returns>
    /// The active tracks with a published file.
    /// </returns>
    internal static List<TrackCopyFacts> ReadTracks(SqliteConnection c, string ids, params (string Name, object? Value)[] parameters)
    {
        var artists = c.Query(
            $"""
            SELECT t.id, a.name FROM track t JOIN recording_credit ra ON ra.recording_id = t.recording_id JOIN artist a ON a.id = ra.artist_id
            WHERE t.id IN ({ids}) AND a.kind <> 'unknown' ORDER BY t.id, ra.position
            """, r => (Track: r.GetInt64(0), Name: r.GetString(1)), parameters).ToLookup(row => row.Track, row => row.Name);
        return c.Query(
            $"""
            SELECT coalesce(t.title_override, rec.title), rel.title, t.release_id, coalesce(f.duration_ms, rec.duration_ms), rec.mbid,
                f.codec, a.state = 'done', a.effective_bitrate_kbps, a.bitrate_mode,
                coalesce(a.transcode_confidence = 'high' AND a.transcode_reference_cutoff_hz IS NOT NULL, 0),
                EXISTS (SELECT 1 FROM clip_counterpart k WHERE k.file_id = f.id AND k.file_sha256 = f.sha256),
                f.bitrate, f.id, f.sha256, f.size,
                EXISTS (SELECT 1 FROM provenance p WHERE p.file_id = f.id AND p.source = 'download'
                    AND p.officiality IN ('video', 'official_channel')), t.id, a.state IS NOT 'done'
            FROM track t JOIN recording rec ON rec.id = t.recording_id
            JOIN track_file tf ON tf.track_id = t.id AND tf.is_primary = 1 JOIN file f ON f.id = tf.file_id
            LEFT JOIN file_analysis a ON a.file_id = f.id
            LEFT JOIN release rel ON rel.id = t.release_id
            WHERE t.id IN ({ids}) AND +t.state = 'active' AND f.publish_state = 'published'
            """,
            r =>
            {
                var analysed = !r.IsDBNull(6) && r.GetBoolean(6);
                var quality = new QualityFacts(r.GetStringOrNull(5) ?? "", analysed ? r.GetDoubleOrNull(7) : r.GetInt32OrNull(11))
                {
                    Evidence = analysed ? QualityEvidence.Measured : r.IsDBNull(11) ? QualityEvidence.NotAnalyzed : QualityEvidence.Declared,
                    V0 = analysed && r.GetStringOrNull(8) == nameof(Analysis.AudioBitrateMode.LameV0),
                    TranscodeConfirmed = analysed && r.GetBoolean(9),
                    FromClip = r.GetBoolean(10),
                    SizeBytes = r.GetInt64(14),
                };
                var id = r.GetInt64(16);
                return new TrackCopyFacts(id, r.GetString(0), artists[id].ToList(), r.GetStringOrNull(1), r.GetInt64OrNull(2), r.GetInt64OrNull(3),
                    r.GetStringOrNull(4), quality, r.GetInt64(12), r.GetStringOrNull(13), r.GetBoolean(15)) { Unmeasured = r.GetBoolean(17) };
            }, parameters);
    }

    /// <summary>
    /// Asks the sources for copies of the track. Rows are added in the order the copies first came, so that a late answer is appended and
    /// never moves the rows already shown.
    /// </summary>
    /// <param name="track">
    /// The track (<see cref="ReadTrackAsync"/>).
    /// </param>
    /// <param name="token">
    /// Stops the search: closing the sheet does.
    /// </param>
    /// <returns>
    /// The snapshots; the last one has <see cref="BetterCopySnapshot.Searching"/> off.
    /// </returns>
    public async IAsyncEnumerable<BetterCopySnapshot> SearchAsync(TrackCopyFacts track, [EnumeratorCancellation] CancellationToken token)
    {
        if (!search.HasNetwork)
        {
            yield return new BetterCopySnapshot(new BetterCopyChoices(BetterCopyState.NoneBetter, [], [], []), false, true, []);
            yield break;
        }

        var order = new List<string>();
        var copies = new Dictionary<string, (NormalizedCopy Copy, CopyCandidate Candidate)>(StringComparer.Ordinal);
        await foreach (var results in search.SearchAsync(track.Query, OutboundIntent.FindSelectedCopies, token).ConfigureAwait(false))
        {
            foreach (var copy in results.Tracks.SelectMany(card => card.Copies))
            {
                if (!Matches(track, copy))
                {
                    continue;
                }

                var candidate = Candidate(copy, track, search.DisplayNameOf(copy.Raw.Source));
                if (copies.TryAdd(candidate.Ref.Key, (copy, candidate)))
                {
                    order.Add(candidate.Ref.Key);
                }
            }

            var candidates = order.Select(key => copies[key].Candidate).ToList();
            var reasons = await rejections.ReasonsAsync(track.TrackId, candidates.Select(candidate => candidate.Ref).ToList(), VerifierVersion)
                .ConfigureAwait(false);
            var refused = reasons.Keys.ToHashSet(StringComparer.Ordinal);

            // The album track of the clip: linked by the source, the same version of the song (an official live is another recording)
            // and not refused by the owner as another recording.
            var album = order.Select(key => copies[key]).FirstOrDefault(entry => entry.Candidate.Quality.LinkedAlbumTrack
                && BetterCopyChoices.SameVersion(track.Version, entry.Candidate.Version) && !refused.Contains(entry.Candidate.Ref.Key));
            if (album.Copy is not null && track.ClipVideo && !track.Quality.FromClip)
            {
                // The search learnt that the file is the sound of a clip whose album track is known: «Ниже цели качества» lists it with
                // «звук из клипа», and the album track is a fix of the source.
                await RecordClipAsync(track, album.Copy.Raw.Id).ConfigureAwait(false);
                track = track with { Quality = track.Quality with { FromClip = true } };
            }

            var choices = BetterCopyChoices.Choose(track.Quality, track.Version, candidates, refused, Goal, track.DurationMs).With(reasons);
            yield return new BetterCopySnapshot(choices, results.Searching, false, results.Sources)
            {
                Copies = order.ToDictionary(key => key, key => copies[key].Copy, StringComparer.Ordinal),
            };
        }
    }

    /// <summary>
    /// «Скачать и заменить»: queues the copy as a replacement candidate of the track against the version of its primary file now.
    /// </summary>
    /// <param name="track">
    /// The track.
    /// </param>
    /// <param name="choice">
    /// The row.
    /// </param>
    /// <param name="copy">
    /// The copy of the row (<see cref="BetterCopySnapshot.Copies"/>).
    /// </param>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <param name="automatic">
    /// «Заменять автоматически» for a copy nobody pressed for, or <see langword="null"/>.
    /// </param>
    /// <param name="holds">
    /// What the copy was chosen for still holds (an offer as it was shown), asked in the transaction that would queue it, or
    /// <see langword="null"/>.
    /// </param>
    /// <param name="started">
    /// Runs in the transaction that creates the download, with its ID, or <see langword="null"/>.
    /// </param>
    /// <returns>
    /// What happened.
    /// </returns>
    public async Task<BetterCopyStart> ReplaceAsync(TrackCopyFacts track, CopyChoice choice, NormalizedCopy copy, CancellationToken token = default,
        AutomaticStart? automatic = null, Func<SqliteConnection, bool>? holds = null, Action<SqliteConnection, long>? started = null)
    {
        var version = await swaps.GetVersionAsync(track.TrackId, token).ConfigureAwait(false);
        if (version is null)
        {
            return await writer.Database.ReadAsync(c => ReadTrack(c, track.TrackId), token).ConfigureAwait(false) is null
                ? BetterCopyStart.Changed : BetterCopyStart.NoAccess;
        }

        if (version.FileId != track.FileId || track.Sha256 is { } sha && sha != version.Sha256)
        {
            return BetterCopyStart.Changed;
        }

        var request = NetworkDownloads.Track(copy);
        var now = time.GetUtcNow().ToUnixTimeMilliseconds();
        var created = false;
        // What the source declared is kept in the transaction of the job: the quality gate never meets the job without it.
        var job = await downloads.EnqueueReplacementAsync(track.TrackId, version, FileSwapKind.Manual, request, token, (c, job) =>
        {
            Remember(c, job, track.TrackId, choice.Candidate, null, now);
            started?.Invoke(c, job);
            automatic?.Job?.Invoke(c, job);
            created = true;
        }, automatic?.Grant, holds).ConfigureAwait(false);
        if (job is not { } id)
        {
            return BetterCopyStart.Changed;
        }

        if (!created)
        {
            return BetterCopyStart.AlreadyQueued;
        }

        logger.LogInformation("Better copy {Candidate} of track {Track} is queued as job {Job}.", choice.Candidate.Ref.Key, track.TrackId, id);
        return BetterCopyStart.Queued;
    }

    /// <summary>
    /// «Заменить» of an offer of a track: queues the copy it keeps, as «Скачать и заменить» of the sheet would, without a new search.
    /// </summary>
    /// <param name="track">
    /// The track as it is now.
    /// </param>
    /// <param name="stored">
    /// The copy the offer keeps.
    /// </param>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <param name="automatic">
    /// «Заменять автоматически» for a copy nobody pressed for, or <see langword="null"/>.
    /// </param>
    /// <param name="offer">
    /// The offer as it was shown: the copy is queued only while it holds (<see cref="AlbumQualityOffers.Holds"/>), and its download is tied
    /// to it. <see langword="null"/> for none.
    /// </param>
    /// <returns>
    /// What happened.
    /// </returns>
    public Task<BetterCopyStart> ReplaceStoredAsync(TrackCopyFacts track, StoredTrackCopy stored, CancellationToken token = default,
        AutomaticStart? automatic = null, TrackQualityOffer? offer = null)
    {
        var copy = ResultNormalizer.Normalize(stored.Raw);
        var candidate = Candidate(copy, track, stored.Source);
        return ReplaceAsync(track, new CopyChoice(candidate, Replacement.Decide(track.Quality, candidate.Quality, Goal)), copy, token, automatic,
            offer is null ? null : c => AlbumQualityOffers.Holds(c, offer), offer is null ? null : (c, job) => AlbumQualityOffers.Tie(c, offer, job));
    }

    /// <summary>
    /// The copy an offer of a track keeps, as the replacement would weigh it.
    /// </summary>
    /// <param name="track">
    /// The track as it is now.
    /// </param>
    /// <param name="stored">
    /// The copy.
    /// </param>
    /// <returns>
    /// The candidate with what the source shows of it.
    /// </returns>
    internal (CopyCandidate Candidate, NormalizedCopy Copy) StoredCandidate(TrackCopyFacts track, StoredTrackCopy stored)
    {
        var copy = ResultNormalizer.Normalize(stored.Raw);
        return (Candidate(copy, track, stored.Source), copy);
    }

    /// <summary>
    /// Reads several tracks.
    /// </summary>
    /// <param name="ids">
    /// The tracks.
    /// </param>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// The tracks with a published file, by their ID.
    /// </returns>
    internal Task<IReadOnlyDictionary<long, TrackCopyFacts>> ReadTracksAsync(IReadOnlyCollection<long> ids, CancellationToken token = default) =>
        ids.Count == 0 ? Task.FromResult<IReadOnlyDictionary<long, TrackCopyFacts>>(new Dictionary<long, TrackCopyFacts>())
            : writer.Database.ReadAsync<IReadOnlyDictionary<long, TrackCopyFacts>>(c => ReadTracks(c,
                string.Join(",", ids.Select(id => id.ToString(System.Globalization.CultureInfo.InvariantCulture)))).ToDictionary(track => track.TrackId), token);

    /// <summary>
    /// Whether the phone is online.
    /// </summary>
    internal bool HasNetwork => search.HasNetwork;

    /// <summary>
    /// The current time, Unix milliseconds.
    /// </summary>
    internal long Now => time.GetUtcNow().ToUnixTimeMilliseconds();

    /// <summary>
    /// Remembers what the source declared about a queued candidate.
    /// </summary>
    /// <param name="job">
    /// The download job.
    /// </param>
    /// <param name="trackId">
    /// The track.
    /// </param>
    /// <param name="candidate">
    /// The candidate.
    /// </param>
    /// <param name="albumId">
    /// The album replacement it belongs to, if any.
    /// </param>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// A task that completes when the row is written.
    /// </returns>
    internal Task RememberAsync(long job, long trackId, CopyCandidate candidate, long? albumId, CancellationToken token = default)
    {
        var now = time.GetUtcNow().ToUnixTimeMilliseconds();
        return writer.ExecuteAsync(c => Remember(c, job, trackId, candidate, albumId, now), token);
    }

    /// <summary>
    /// Remembers what the source declared about a queued candidate, in the caller's transaction.
    /// </summary>
    /// <param name="c">
    /// The connection of the transaction.
    /// </param>
    /// <param name="job">
    /// The download job.
    /// </param>
    /// <param name="trackId">
    /// The track.
    /// </param>
    /// <param name="candidate">
    /// The candidate.
    /// </param>
    /// <param name="albumId">
    /// The album replacement it belongs to, if any.
    /// </param>
    /// <param name="now">
    /// Unix milliseconds.
    /// </param>
    internal static void Remember(SqliteConnection c, long job, long trackId, CopyCandidate candidate, long? albumId, long now) => c.Execute(
        """
        INSERT OR REPLACE INTO better_copy_job (job_id, track_id, candidate_key, source_size, source_format, codec, kbps, linked_album,
            album_id, recording_mbid, source_title, source_album, created_at, v0, nominal, edition_release, edition_disc, edition_track,
            edition_title, edition_duration_ms)
        VALUES (@job, @track, @key, @size, @format, @codec, @kbps, @linked, @album, @mbid, @title, @source_album, @now, @v0, @nominal,
            @edition, @disc, @number, @edition_title, @edition_ms)
        """,
        ("@job", job), ("@track", trackId), ("@key", candidate.Ref.Key), ("@size", candidate.Ref.Size), ("@format", candidate.Ref.Format),
        ("@codec", candidate.Quality.Codec), ("@kbps", candidate.Quality.Kbps), ("@linked", candidate.Quality.LinkedAlbumTrack ? 1 : 0),
        ("@v0", candidate.Quality.V0), ("@nominal", candidate.Quality.Nominal),
        ("@album", albumId), ("@mbid", candidate.RecordingMbid), ("@title", candidate.SourceTitle), ("@source_album", candidate.SourceAlbum),
        ("@now", now), ("@edition", candidate.Edition?.ReleaseMbid), ("@disc", candidate.Edition?.Disc), ("@number", candidate.Edition?.Track),
        ("@edition_title", candidate.Edition?.Title), ("@edition_ms", candidate.Edition?.DurationMs));

    /// <summary>
    /// The candidate of a queued copy as the copy check takes it: what the source showed (its title with the version labels it names, the
    /// recording it names) and whether YouTube Music links it to the clip the track is the sound of. Nothing is added for a job that is not
    /// a copy of «Найти копию лучше».
    /// </summary>
    /// <param name="c">
    /// The connection.
    /// </param>
    /// <param name="job">
    /// The download job.
    /// </param>
    /// <param name="candidate">
    /// The candidate of the staged file.
    /// </param>
    /// <returns>
    /// The candidate with the facts of its source.
    /// </returns>
    internal static FileSwapCandidate WithSource(SqliteConnection c, long job, FileSwapCandidate candidate)
    {
        var row = c.Query(
            """
            SELECT b.source_title, b.source_album, d.source, b.recording_mbid, b.linked_album, b.edition_release, b.edition_disc,
                b.edition_track, b.edition_title, b.edition_duration_ms
            FROM better_copy_job b JOIN download_job d ON d.id = b.job_id WHERE b.job_id = @j
            """,
            r => (Found: true, Title: r.GetStringOrNull(0), Album: r.GetStringOrNull(1), Source: r.GetStringOrNull(2), Mbid: r.GetStringOrNull(3),
                Linked: r.GetBoolean(4), Edition: r.GetStringOrNull(5) is { } release && r.GetInt32OrNull(6) is { } disc
                    && r.GetInt32OrNull(7) is { } number && r.GetStringOrNull(8) is { } title
                    ? new EditionPlace(release, disc, number, title, r.GetInt64OrNull(9)) : null),
            ("@j", job)).FirstOrDefault();
        if (!row.Found)
            return candidate;
        // The library's track holds this place of the verified edition; the copy has to show it in its own tags (FileSwapService.WithTags).
        var place = row.Edition;
        return candidate with
        {
            CurrentIdentity = place is null ? candidate.CurrentIdentity : (candidate.CurrentIdentity ?? new()) with
            {
                ReleaseId = place.ReleaseMbid,
                Position = new(place.Disc, place.Track, Analysis.PositionSource.ReleaseTracklist),
            },
            CandidateIdentity = new Analysis.CopyIdentity
            {
                Title = row.Title,
                Source = row.Source,
                RecordingId = row.Mbid,
                ReliableRecordingId = row.Mbid is not null,
                Labels = FileSwapService.LabelsOf(row.Title, row.Album),
                Mixes = RecordingMatcher.MixesOf(row.Title, row.Album),
                Tracklist = place is null ? null
                    : new(place.Disc, place.Track, Analysis.PositionSource.FileTags, place.Title, place.DurationMs),
            },
            YouTubeCounterpart = row.Linked,
            SourceJobId = job,
        };
    }

    /// <summary>
    /// Tells whether a copy of a source is the recording of the track: the title, an artist and the duration agree, and a known
    /// MusicBrainz recording of the copy is the track's.
    /// </summary>
    /// <param name="track">
    /// The track.
    /// </param>
    /// <param name="copy">
    /// The copy.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the copy is offered for the track.
    /// </returns>
    public static bool Matches(TrackCopyFacts track, NormalizedCopy copy)
    {
        if (copy.Mbid is not null && track.RecordingMbid is not null && copy.Mbid != track.RecordingMbid)
        {
            return false;
        }

        if (RecordingMatcher.TitleSimilarity(track.Title, copy.Title) < RecordingClusterer.TitleThreshold)
        {
            return false;
        }

        if (track.Artists.Count > 0 && (copy.Artists.Count == 0
            || RecordingMatcher.ArtistSimilarity(track.Artists, copy.Artists) < RecordingClusterer.ArtistThreshold))
        {
            return false;
        }

        return track.DurationMs is not { } wanted || copy.Raw.DurationMs is not { } found
            || Math.Abs(wanted - found) <= CollectionMatcher.DurationToleranceMs;
    }

    /// <summary>
    /// The candidate of a copy: its key for refusals, the label of its source, the quality it declares and the version it names.
    /// </summary>
    /// <param name="copy">
    /// The copy.
    /// </param>
    /// <param name="track">
    /// The track the copy is weighed for.
    /// </param>
    /// <param name="source">
    /// The label of the source.
    /// </param>
    /// <returns>
    /// The candidate.
    /// </returns>
    public static CopyCandidate Candidate(NormalizedCopy copy, TrackCopyFacts track, string source)
    {
        var raw = copy.Raw;
        var format = FormatOf(raw);
        var quality = new QualityFacts(format?.Codec ?? "", format?.BitrateKbps)
        {
            Evidence = QualityEvidence.Declared,
            // YouTube Music tells no format: «Opus 160» is its rule, not a fact of the copy.
            Nominal = raw is { Format: null, Soulseek: null },
            V0 = format?.Codec == "mp3" && QualityTarget.NamesV0(raw.Soulseek?.Hit.File.Path, raw.Title),
            Officiality = raw.Officiality,
            SizeBytes = raw.Soulseek?.Hit.File.Size,
            // The album track of YouTube Music is the fix of the sound of a clip.
            LinkedAlbumTrack = (track.ClipVideo || track.Quality.FromClip) && raw.Source == "YouTubeMusic" && raw.Officiality >= 1,
        };
        var caption = format is null ? null : quality.Caption;
        var reference = raw.Soulseek is { } soulseek
            ? CandidateRef.FromPeer(soulseek.Hit.Peer.Name, soulseek.Hit.File.Path, soulseek.Hit.File.Size, caption)
            : CandidateRef.FromSource(raw.Source, raw.Id, null, caption);
        return new CopyCandidate(reference, source, quality, VersionName(copy.Version))
        {
            RecordingMbid = copy.Mbid, SourceTitle = raw.Title, SourceAlbum = raw.Album,
            SizeBytes = raw.Soulseek?.Hit.File.Size, Peer = raw.Soulseek?.Hit.Peer.State,
        };
    }

    /// <summary>
    /// The name of the version of a recording that tells another recording: «original», «live», «remix»...
    /// </summary>
    /// <param name="version">
    /// The flags.
    /// </param>
    /// <returns>
    /// The name.
    /// </returns>
    public static string VersionName(RecordingVersion version)
    {
        var song = version & SongVersions;
        return song == RecordingVersion.Original ? "original" : song.ToString().ToLowerInvariant();
    }

    // The profile of the audio the source gives when its result names none: a Soulseek file by its name and bitrate, YouTube Music by
    // what its downloads are.
    internal static AudioFormat? FormatOf(RawResult raw) => raw.Format ?? (raw.Soulseek is { } soulseek
        ? new AudioFormat(Path.GetExtension(soulseek.Hit.File.Path).TrimStart('.').ToLowerInvariant(), soulseek.Hit.File.Bitrate)
        : raw.Source == "YouTubeMusic" ? Acquisition.Discography.AlbumSourcePolicy.YouTubeMusicFormat : null);

    /// <summary>
    /// Remembers that the file of a track is the sound of a clip and which album track it has.
    /// </summary>
    internal Task RecordClipAsync(TrackCopyFacts track, string albumVideo) => writer.ExecuteAsync(c =>
    {
        if (track.Sha256 is not { } sha)
        {
            return;
        }

        c.Execute(
            """
            INSERT INTO clip_counterpart (file_id, file_sha256, album_video_id, found_at) VALUES (@f, @sha, @video, @now)
            ON CONFLICT (file_id) DO UPDATE SET file_sha256 = excluded.file_sha256, album_video_id = excluded.album_video_id, found_at = excluded.found_at
            """,
            ("@f", track.FileId), ("@sha", sha), ("@video", albumVideo), ("@now", time.GetUtcNow().ToUnixTimeMilliseconds()));
    });
}
