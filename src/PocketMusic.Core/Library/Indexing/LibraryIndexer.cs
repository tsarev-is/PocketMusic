using Microsoft.Data.Sqlite;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Search.Text;
using PocketMusic.Core.Text;

namespace PocketMusic.Core.Library.Indexing;

/// <summary>
/// Puts files into the library: one writer transaction per call, shared by the scanner and the publication,
/// so that album assembly and stable IDs follow the same rules everywhere.
/// </summary>
public interface ILibraryIndexer
{
    /// <summary>
    /// Indexes one file.
    /// </summary>
    /// <param name="facts">
    /// File-system facts.
    /// </param>
    /// <param name="tags">
    /// Tags read from the file.
    /// </param>
    /// <param name="sha256">
    /// SHA-256 of the content when known; a match with a missing file brings that file and its track back.
    /// </param>
    /// <param name="provenance">
    /// Where the file came from.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels while the operation waits for the writer.
    /// </param>
    /// <returns>
    /// What was done.
    /// </returns>
    Task<IndexOutcome> IndexAsync(FileFacts facts, TagSnapshot tags, string? sha256, Provenance provenance, CancellationToken cancellationToken = default);

    /// <summary>
    /// Indexes several files in one transaction.
    /// </summary>
    /// <param name="requests">
    /// The files.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels while the operation waits for the writer.
    /// </param>
    /// <returns>
    /// What was done, in the order of <paramref name="requests"/>.
    /// </returns>
    Task<IReadOnlyList<IndexOutcome>> IndexBatchAsync(IReadOnlyList<IndexRequest> requests, CancellationToken cancellationToken = default);
}

/// <inheritdoc cref="ILibraryIndexer" />
public sealed class LibraryIndexer : ILibraryIndexer
{
    private const long SameAudioMs = 1500;

    // More than an intro, a fade or a silence that one copy of a recording has and another has not.
    private const long OtherLengthMs = 10_000;

    private readonly LibraryDbWriter _writer;
    private readonly IStorageAccess _storage;
    private readonly LibraryEvents _events;
    private readonly TimeProvider _time;

    public LibraryIndexer(LibraryDbWriter writer, IStorageAccess storage, LibraryEvents events, TimeProvider time)
    {
        _writer = writer;
        _storage = storage;
        _events = events;
        _time = time;
    }

    /// <inheritdoc />
    public async Task<IndexOutcome> IndexAsync(FileFacts facts, TagSnapshot tags, string? sha256, Provenance provenance, CancellationToken cancellationToken = default)
    {
        var outcomes = await IndexBatchAsync([new IndexRequest(facts, tags, sha256, provenance)], cancellationToken).ConfigureAwait(false);
        return outcomes[0];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<IndexOutcome>> IndexBatchAsync(IReadOnlyList<IndexRequest> requests, CancellationToken cancellationToken = default)
    {
        var libraryRoot = _storage.LibraryRoot;
        if (requests.FirstOrDefault(r => !CollectionPaths.IsInLibrary(r.Facts.Path, libraryRoot, checkLinks: true)) is { } outside)
        {
            throw new ArgumentException("Only plain paths inside Library/ are indexed: " + outside.Facts.Path, nameof(requests));
        }

        var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
        var (outcomes, assembled) = await _writer.ExecuteAsync(
            c =>
            {
                var albums = CompilationAssembly.AlbumsOf(c, requests);
                var indexed = requests.Select(r => Index(c, r, now)).ToList();
                return (indexed, CompilationAssembly.Assemble(c, albums, now));
            },
            cancellationToken).ConfigureAwait(false);
        RaiseEvents(_events, outcomes);
        RaiseAssembled(_events, assembled);
        return outcomes;
    }

    /// <summary>
    /// Tells the library that tracks changed their album by <see cref="CompilationAssembly"/>.
    /// </summary>
    /// <param name="events">
    /// The events of the library.
    /// </param>
    /// <param name="tracks">
    /// The tracks that moved.
    /// </param>
    internal static void RaiseAssembled(LibraryEvents events, IReadOnlyList<long> tracks)
    {
        if (tracks.Count > 0)
        {
            events.Raise(new LibraryChange(tracks, LibraryChangeKind.Updated));
        }
    }

    internal static void RaiseEvents(LibraryEvents events, IEnumerable<IndexOutcome> outcomes)
    {
        var list = outcomes.Where(o => o.TrackId is not null).ToList();
        events.Raise(new LibraryChange(
            list.Where(o => o.Kind != IndexOutcomeKind.Updated).Select(o => o.TrackId!.Value).Distinct().ToList(),
            LibraryChangeKind.Added));
        events.Raise(new LibraryChange(
            list.Where(o => o.Kind == IndexOutcomeKind.Updated).Select(o => o.TrackId!.Value).Distinct().ToList(),
            LibraryChangeKind.Updated));
        events.Raise(new LibraryChange(list.SelectMany(o => o.Displaced).Distinct().ToList(), LibraryChangeKind.Missing));
        events.Raise(new LibraryChange(list.SelectMany(o => o.Restored).Distinct().ToList(), LibraryChangeKind.Restored));
    }

    /// <summary>
    /// Indexes one file inside the caller's write transaction.
    /// </summary>
    internal static IndexOutcome Index(SqliteConnection c, IndexRequest request, long now)
    {
        var outcome = IndexFile(c, request, now, out var otherCopy, out var otherFile);
        if (otherFile)
        {
            // Somebody changed the file of a track in the trash, or brought it to another place: these are not the bytes that were sent there, and
            // emptying the trash must not take them. The song comes back with its marks, lists and listens, instead of becoming a second one.
            outcome = outcome with
            {
                Restored = c.Query(
                    """
                    UPDATE track SET state = 'active', trashed_at = NULL
                    WHERE state = 'trashed' AND id IN (SELECT track_id FROM track_file WHERE file_id = @f) RETURNING id
                    """, r => r.GetInt64(0), ("@f", outcome.FileId)),
            };
        }

        // The lyrics of the tags are stored with the file, so the track has them the moment its import or rescan ends.
        if (request.Tags.LyricsRead)
        {
            Lyrics.LyricsRepository.ApplyTags(c, outcome.FileId, request.Tags.Lyrics, otherCopy, request.Facts.MtimeMs, now);
        }

        return outcome;
    }

    // otherFile: the bytes or the place are not those the library had for the file, and it was not the app that changed them.
    private static IndexOutcome IndexFile(SqliteConnection c, IndexRequest request, long now, out bool otherCopy, out bool otherFile)
    {
        otherCopy = false;
        otherFile = false;
        var facts = request.Facts;
        var tags = request.Tags;
        var descriptor = TrackDescriptor.From(facts.Path, tags);
        var tagFacts = TagFacts.From(facts.Path, tags);
        var digest = tags.Digest();

        var existing = FindFile(c, "path = @v", facts.Path);
        var redirected = false;

        // Identity by content first: the bytes of another known file (moved, or returned where a different missing file
        // used to be) keep that file's row and tracks. A published file at the path is never displaced.
        if (existing is null || existing.PublishState == "missing")
        {
            var byContent = request.ReplacesFileId is { } replaced && replaced != existing?.Id
                ? FindFile(c, "id = @v", replaced)
                : request.Sha256 is { } sha && sha != existing?.Sha256
                    ? FindFile(c, "sha256 = @v AND publish_state = 'missing'", sha)
                    : null;
            if (byContent is not null && byContent.Id != existing?.Id)
            {
                if (existing is not null)
                {
                    // The missing file that used to live here keeps its row and hash, so it can still come back.
                    c.Execute("UPDATE file SET path = path || char(0) || 'detached:' || id WHERE id = @id", ("@id", existing.Id));
                }

                existing = byContent;
                redirected = true;
            }
        }

        IReadOnlyList<long> displaced = [];
        if (existing is not null && !redirected && IsOtherRecording(c, existing, request, descriptor, out var left))
        {
            // Another song was put under the name of this one: the track keeps its marks, its listens and the row of its file, which may
            // still come back, and the song that is there now is a track of its own.
            c.Execute(
                """
                UPDATE file SET path = path || char(0) || 'detached:' || id, publish_state = 'missing', missing_since = coalesce(missing_since, @now)
                WHERE id = @id
                """, ("@id", existing.Id), ("@now", now));
            existing = null;
            displaced = left;
        }

        var artworkId = tags.Artwork is { } artwork ? TakeArtwork(c, artwork, "embedded", facts.Path) : null;
        var folderArtworkId = facts.FolderArtwork is { } folder && !IsManagedFolderCopy(c, folder.Path, folder.Artwork.Sha256)
            ? TakeArtwork(c, folder.Artwork, "folder", folder.Path) : null;
        if (existing is null)
        {
            var fileId = c.Insert(
                """
                INSERT INTO file (path, size, mtime, sha256, container, codec, bitrate, sample_rate, bit_depth, channels,
                    duration_ms, publish_state, rg_track_gain, rg_track_peak, rg_album_gain, rg_album_peak, artwork_id,
                    folder_artwork_id, tag_digest, tags_read_at, fact_album, fact_album_norm, fact_year, fact_disc, fact_track, fact_artist,
                    fact_album_artist, fact_compilation, fact_release_mbid, facts_read_at, fact_title, fact_legacy_tags, fact_watermark)
                VALUES (@path, @size, @mtime, @sha, @container, @codec, @bitrate, @rate, @depth, @channels, @duration,
                    'published', @tg, @tp, @ag, @ap, @art, @fart, @digest, @now, @fa, @fan, @fy, @fd, @ft, @far, @faa, @fc, @fm, @fat, @fti, @flt, @fwm)
                """,
                [.. FileParameters(facts, tags, request.Sha256, artworkId, folderArtworkId, digest, now), .. tagFacts.Parameters(now)]);
            c.Execute(
                "INSERT INTO provenance (file_id, source, source_id, url, fetched_at) VALUES (@f, @s, @sid, @url, @now)",
                ("@f", fileId), ("@s", request.Provenance.SourceName), ("@sid", request.Provenance.SourceId),
                ("@url", request.Provenance.Url), ("@now", now));
            Metadata.Enrichment.EnrichmentStore.Mark(c, fileId, request.Provenance.Source, now);
            var (trackId, kind) = Attach(c, fileId, descriptor, tags, tagFacts, now, request.VanishedFileIds, request.ReleaseSourceKey, request.IsOwnTrack);
            return new IndexOutcome(fileId, trackId, kind) { Displaced = displaced };
        }

        // Another copy took the place of the file (a better copy, a returned file): its audio is not the audio indexed before.
        // Editing the tags of a file changes neither its codec nor its duration.
        otherCopy = redirected || request.ReplacesFileId is not null
            || !string.Equals(existing.Codec, facts.Container.Codec, StringComparison.OrdinalIgnoreCase)
            || (existing.DurationMs is { } oldDuration && tags.DurationMs is { } newDuration && Math.Abs(oldDuration - newDuration) > SameAudioMs)
            || IsOtherBitrate(existing.Bitrate, tags.Bitrate);
        var sameContent = existing.Size == facts.Size && existing.Mtime == facts.MtimeMs;
        var newSha = request.Sha256 ?? (sameContent ? existing.Sha256 : null);
        otherFile = !request.KeepTrack && (redirected || !sameContent && (request.Sha256 is null || request.Sha256 != existing.Sha256));
        // A tagless WebM scan cannot reconstruct the download's names, album identity or numbering.
        // Refresh the file and any artwork the scan actually found, keeping the catalogue hints.
        if (!request.KeepTrack && request.Provenance.Source == ProvenanceSource.LocalScan && facts.Container.Container == ContainerKind.WebM &&
            c.Scalar<long>("""
                SELECT t.id FROM provenance p JOIN track_file tf ON tf.file_id=p.file_id
                JOIN track t ON t.id=tf.track_id
                WHERE p.file_id=@id AND p.source='download'
                ORDER BY tf.is_primary DESC,t.id LIMIT 1
                """, ("@id", existing.Id)) is > 0 and var downloadedTrack)
        {
            c.Execute($"""
                UPDATE file SET path=@path,size=@size,mtime=@mtime,sha256=@sha,container=@container,codec=@codec,
                    bitrate=@bitrate,sample_rate=@rate,bit_depth=@depth,channels=@channels,duration_ms=@duration,
                    rg_track_gain=coalesce(@tg,rg_track_gain),rg_track_peak=coalesce(@tp,rg_track_peak),
                    rg_album_gain=coalesce(@ag,rg_album_gain),rg_album_peak=coalesce(@ap,rg_album_peak),
                    artwork_id=coalesce(@art,artwork_id),folder_artwork_id=coalesce(@fart,folder_artwork_id),
                    publish_state='published',missing_since=NULL,tags_read_at={ReadAt(otherFile)} WHERE id=@id
                """, [.. FileParameters(facts, tags, newSha, artworkId, folderArtworkId, digest, now), ("@id", existing.Id)]);
            if (artworkId is not null || folderArtworkId is not null)
            {
                foreach (var releaseId in c.Query("""
                    SELECT DISTINCT t.release_id FROM track t JOIN track_file tf ON tf.track_id=t.id
                    WHERE tf.file_id=@id AND t.release_id IS NOT NULL
                    """, r => r.GetInt64(0), ("@id", existing.Id)))
                    RecomputeReleaseArtwork(c, releaseId);
            }
            return new(existing.Id, downloadedTrack, redirected ? IndexOutcomeKind.Redirected : IndexOutcomeKind.Updated);
        }

        c.Execute(
            $"""
            UPDATE file SET path = @path, size = @size, mtime = @mtime, sha256 = @sha, container = @container, codec = @codec,
                bitrate = @bitrate, sample_rate = @rate, bit_depth = @depth, channels = @channels, duration_ms = @duration,
                publish_state = 'published', missing_since = NULL, rg_track_gain = @tg, rg_track_peak = @tp,
                rg_album_gain = @ag, rg_album_peak = @ap, artwork_id = @art, folder_artwork_id = @fart,
                tag_digest = @digest, tags_read_at = {ReadAt(otherFile)}, {TagFacts.SetColumns}
            WHERE id = @id
            """,
            [.. FileParameters(facts, tags, newSha, artworkId, folderArtworkId, digest, now), .. tagFacts.Parameters(now), ("@id", existing.Id)]);

        var links = c.Query(
            "SELECT tf.track_id, t.release_id FROM track_file tf JOIN track t ON t.id = tf.track_id WHERE tf.file_id = @f ORDER BY tf.is_primary DESC, tf.track_id",
            r => (TrackId: r.GetInt64(0), ReleaseId: r.GetInt64OrNull(1)),
            ("@f", existing.Id));
        var unchangedKind = redirected ? IndexOutcomeKind.Redirected : IndexOutcomeKind.Updated;
        if (links.Count == 0)
        {
            var (trackId, kind) = Attach(c, existing.Id, descriptor, tags, tagFacts, now, request.VanishedFileIds, request.ReleaseSourceKey);
            return new IndexOutcome(existing.Id, trackId, redirected ? IndexOutcomeKind.Redirected : kind);
        }

        if (existing.TagDigest == digest || links.Count > 1)
        {
            // Same tags (or a file shared by tracks of several editions): only the facts and covers change.
            foreach (var releaseId in links.Select(l => l.ReleaseId).Distinct())
            {
                RecomputeReleaseArtwork(c, releaseId);
            }

            return new IndexOutcome(existing.Id, links[0].TrackId, unchangedKind);
        }

        var link = links[0];
        var copies = c.Scalar<long>("SELECT count(*) FROM track_file WHERE track_id = @t", ("@t", link.TrackId));
        if (copies == 1 || request.KeepTrack)
        {
            var keepAlbum = tags.SourceEdition is null && (request.KeepTrack || !redirected) &&
                link.ReleaseId is not null && IsDownload(c, existing.Id);
            UpdateTrackInPlace(c, link.TrackId, descriptor, tags, tagFacts, now, keepAlbum, request.KeepTrack, facts.Path);
            return new IndexOutcome(existing.Id, link.TrackId, unchangedKind);
        }

        Unlink(c, link.TrackId, existing.Id);
        var (newTrackId, newKind) = Attach(c, existing.Id, descriptor, tags, tagFacts, now, request.VanishedFileIds, request.ReleaseSourceKey);
        RecomputeReleaseArtwork(c, link.ReleaseId);
        return new IndexOutcome(existing.Id, newTrackId, redirected ? IndexOutcomeKind.Redirected : newKind);
    }

    // The file of a track in the trash that was read after the track went there is not deleted with it (TrashPurger): the time moves only for another file.
    private static string ReadAt(bool otherFile) => otherFile ? "@now" : """
        CASE WHEN EXISTS (SELECT 1 FROM track_file tf JOIN track t ON t.id = tf.track_id WHERE tf.file_id = file.id AND t.state = 'trashed')
            THEN tags_read_at ELSE @now END
        """;

    // A file changed outside the app is the song of before with other tags or a better copy of it, unless everything says otherwise: the audio
    // is another one, and so is the recording by its identifier, or the name together with the length. In doubt the track keeps the file.
    private static bool IsOtherRecording(SqliteConnection c, FileRow existing, IndexRequest request, TrackDescriptor descriptor, out IReadOnlyList<long> left)
    {
        left = [];
        if (request.KeepTrack || request.ReplacesFileId is not null || request.Provenance.Source != ProvenanceSource.LocalScan
            || existing.Sha256 is { } sha && sha == request.Sha256)
        {
            return false;
        }

        var tags = request.Tags;
        var known = c.Query(
            $"""
            SELECT t.id, rec.mbid, rec.title, t.title_override, f.fact_title, f.fact_artist, a.name_norm, f.tech_recheck,
                EXISTS (SELECT 1 FROM track_file o JOIN file other ON other.id = o.file_id WHERE o.track_id = t.id AND o.file_id <> f.id AND other.publish_state = 'published')
            FROM file f JOIN track_file tf ON tf.file_id = f.id JOIN track t ON t.id = tf.track_id JOIN recording rec ON rec.id = t.recording_id
            LEFT JOIN artist a ON a.kind = 'normal' AND a.id = (SELECT ra.artist_id FROM {JointCredits.WrittenCredits(c)} ra WHERE ra.recording_id = rec.id ORDER BY ra.position LIMIT 1)
            WHERE f.id = @f ORDER BY tf.is_primary DESC, t.id
            """,
            r => new
            {
                Track = r.GetInt64(0), Mbid = r.GetStringOrNull(1), Titles = new[] { r.GetStringOrNull(2), r.GetStringOrNull(3), r.GetStringOrNull(4) },
                Artists = new[] { r.GetStringOrNull(5), r.GetStringOrNull(6) }, Unmeasured = r.GetBoolean(7), HasCopy = r.GetBoolean(8),
            }, ("@f", existing.Id));
        if (known.Count == 0)
        {
            return false;
        }

        var song = known[0];
        // The length and the bitrate of an MP3 from before the exact measurement say nothing.
        var difference = !song.Unmeasured && existing.DurationMs is { } before && tags.DurationMs is { } now ? Math.Abs(before - now) : 0;
        var otherLength = difference > OtherLengthMs;
        var otherName = IsOtherName(tags.Title, song.Titles) || tags.Artists.Count > 0 && IsOtherName(descriptor.Artists[0].Name, song.Artists);
        bool other;
        if (tags.RecordingMbid is { } mbid && song.Mbid is { } old)
        {
            var otherAudio = difference > SameAudioMs || !string.Equals(existing.Codec, request.Facts.Container.Codec, StringComparison.OrdinalIgnoreCase)
                || !song.Unmeasured && IsOtherBitrate(existing.Bitrate, tags.Bitrate);
            other = mbid != old && otherAudio && (otherName || otherLength);
        }
        else
        {
            other = otherName && otherLength;
        }

        left = other ? known.Where(track => !track.HasCopy).Select(track => track.Track).ToList() : [];
        return other;
    }

    private static bool IsOtherName(string? written, IReadOnlyList<string?> known)
    {
        var name = NameNormalizer.Normalize(written);
        var names = known.Select(NameNormalizer.Normalize).Where(n => n.Length > 0).ToList();
        return name.Length > 0 && names.Count > 0 && names.TrueForAll(n => !n.Contains(name, StringComparison.Ordinal) && !name.Contains(n, StringComparison.Ordinal)
            && TranslitKey.Compute(n) != TranslitKey.Compute(name));
    }

    private static bool IsOtherBitrate(int? before, int? now) => before is > 0 && now is not null && Math.Abs(before.Value - now.Value) > before.Value * 0.05;

    internal static string LocalReleaseGroupKey(long artistId, string titleNorm) => $"{artistId}:{titleNorm}";

    internal static long? FindOrCreateRelease(SqliteConnection c, TrackDescriptor descriptor, TagSnapshot tags, long now,
        string? sourceKey = null, long? downloadAlbum = null, bool correctAlbumName = false)
    {
        if (descriptor.Album is null || downloadAlbum is { } retained && c.Scalar<long>("""
            SELECT EXISTS(SELECT 1 FROM release WHERE id=@id AND mbid IS NOT NULL AND mbid<>@mbid)
            """, ("@id", retained), ("@mbid", tags.ReleaseMbid)) != 0)
        {
            return downloadAlbum;
        }

        // A multi-track download keeps its shared album name when a single track is identified.
        var (artistId, album, albumNorm) = !correctAlbumName && downloadAlbum is { } retainedId
            ? c.Query("SELECT album_artist_id,title,title_norm FROM release WHERE id=@id",
                row => (row.GetInt64(0), row.GetString(1), row.GetString(2)), ("@id", retainedId)).Single()
            : (FindOrCreateArtist(c, descriptor.AlbumArtist), descriptor.Album, descriptor.AlbumNorm!);
        var mbid = tags.ReleaseMbid ?? "";
        var named = sourceKey == TagHints.NamedAlbumKey;
        if (mbid.Length > 0 || named) sourceKey = null;
        var discCount = Math.Max(1, Math.Max(tags.DiscTotal ?? 0, tags.DiscNumber ?? 0));
        var id = downloadAlbum ?? (tags.SourceEdition is { } sourceEdition
            ? c.Scalar<long?>("""
                SELECT id FROM release WHERE source_edition IN (@key,@previous) OR
                    (source_edition IS NULL AND mbid IS NULL AND album_artist_id=@a AND title_norm=@t
                        AND (download_source_key IS NULL OR download_source_key IN (@source,@key,@previous)))
                ORDER BY source_edition=@key DESC, source_edition IS NULL, id LIMIT 1
                """, ("@key", sourceEdition), ("@previous", tags.PreviousSourceEdition), ("@a", artistId),
                ("@t", albumNorm), ("@source", sourceKey))
            : named ? FindNamedAlbum(c, artistId, albumNorm, mbid) : c.Scalar<long?>(
                """
                SELECT id FROM release WHERE album_artist_id=@a AND title_norm=@t AND coalesce(mbid,'')=@m
                AND (@source IS NULL OR download_source_key=@source OR source_edition=@source OR
                    (download_source_key IS NULL AND source_edition IS NULL AND @source NOT GLOB 'track:*'))
                ORDER BY (@source IS NOT NULL AND (download_source_key=@source OR source_edition=@source)) DESC, id LIMIT 1
                """, ("@a", artistId), ("@t", albumNorm), ("@m", mbid), ("@source", sourceKey)));
        var localKey = LocalReleaseGroupKey(artistId, albumNorm);
        long? groupId;
        if (tags.ReleaseGroupMbid is { } groupMbid)
        {
            groupId = ReconcileOrCreateReleaseGroup(c, groupMbid, localKey, album, albumNorm, tags.Date, artistId, id);
            if (tags.ReleaseType != null)
                c.Execute("UPDATE release_group SET primary_type=@type WHERE id=@id",
                    ("@type", tags.ReleaseType), ("@id", groupId));
        }
        else
        {
            groupId = c.Scalar<long?>(
                """
                SELECT release_group_id FROM release
                WHERE album_artist_id = @a AND title_norm = @t AND release_group_id IS NOT NULL
                ORDER BY id LIMIT 1
                """,
                ("@a", artistId), ("@t", albumNorm))
                ?? (HasLocalKeyColumn(c)
                    ? c.Scalar<long?>("SELECT id FROM release_group WHERE local_key = @lk", ("@lk", localKey))
                    : null);
        }

        if (id is { } existing)
        {
            c.Execute(
                """
                UPDATE release SET disc_count = max(disc_count, @dc),
                    mbid = coalesce(mbid, @mbid),
                    download_source_key=coalesce(download_source_key,@source),
                    title = CASE WHEN @correctName THEN @title ELSE title END,
                    title_norm = CASE WHEN @correctName THEN @titleNorm ELSE title_norm END,
                    album_artist_id = CASE WHEN @correctName THEN @artist ELSE album_artist_id END,
                    date = CASE WHEN @download=1 AND length(@date)=10 AND length(coalesce(date,''))<10
                        THEN @date ELSE coalesce(date, @date) END,
                    release_group_id = CASE
                        WHEN @hasRealGroup = 1 THEN @g
                        ELSE coalesce(release_group_id, @g)
                    END
                WHERE id = @id
                """,
                ("@dc", discCount),
                ("@date", tags.Date),
                ("@mbid", tags.ReleaseMbid),
                ("@correctName", correctAlbumName), ("@title", album), ("@titleNorm", albumNorm), ("@artist", artistId),
                ("@download", downloadAlbum is not null),
                ("@hasRealGroup", tags.ReleaseGroupMbid is not null ? 1 : 0),
                ("@g", groupId), ("@source", sourceKey),
                ("@id", existing));
            SaveEdition(existing);
            return existing;
        }

        var release = c.Insert(
            """
            INSERT INTO release (mbid, release_group_id, title, title_norm, album_artist_id, date, disc_count, created_at, download_source_key)
            VALUES (@m, @g, @t, @tn, @a, @date, @dc, @now, @source)
            """,
            ("@m", tags.ReleaseMbid), ("@g", groupId), ("@t", album), ("@tn", albumNorm),
            ("@a", artistId), ("@date", tags.Date), ("@dc", discCount), ("@now", now), ("@source", sourceKey));
        SaveEdition(release);
        return release;

        void SaveEdition(long releaseId)
        {
            if ((id is null || correctAlbumName) && ArtistMerge.Available(c))
                c.Execute("UPDATE release SET album_credit_norm=@n WHERE id=@id", ("@n", descriptor.AlbumArtist.NameNorm), ("@id", releaseId));
            if (tags.SourceEdition is { } key)
                c.Execute("UPDATE release SET source_edition=@key WHERE id=@id", ("@key", key), ("@id", releaseId));
            if (tags.Label != null)
                c.Execute("UPDATE release SET label=@label WHERE id=@id", ("@id",releaseId), ("@label",tags.Label));
        }
    }

    // Two pages of a source with one name are two editions: nobody can tell to which one the song belongs.
    private static long? FindNamedAlbum(SqliteConnection c, long artist, string title, string mbid)
    {
        var albums = c.Query(
            """
            SELECT id, download_source_key IS NULL AND source_edition IS NULL FROM release
            WHERE album_artist_id=@a AND title_norm=@t AND coalesce(mbid,'')=@m AND coalesce(download_source_key,'') NOT GLOB 'track:*'
            ORDER BY 2 DESC, id LIMIT 2
            """, r => (Id: r.GetInt64(0), IsPlain: r.GetBoolean(1)), ("@a", artist), ("@t", title), ("@m", mbid));
        return albums.Count == 1 || albums is [{ IsPlain: true }, _] ? albums[0].Id : null;
    }

    private static bool HasLocalKeyColumn(SqliteConnection c)
    {
        return c.Scalar<long>("SELECT count(*) FROM pragma_table_info('release_group') WHERE name = 'local_key'") > 0;
    }

    private static long ReconcileOrCreateReleaseGroup(
        SqliteConnection c,
        string groupMbid,
        string localKey,
        string albumTitle,
        string albumTitleNorm,
        string? date,
        long artistId,
        long? existingReleaseId)
    {
        if (!HasLocalKeyColumn(c))
        {
            c.Execute(
                "INSERT INTO release_group (mbid, title, first_release_date, artist_id) VALUES (@m, @t, @d, @a) ON CONFLICT (mbid) DO NOTHING",
                ("@m", groupMbid), ("@t", albumTitle), ("@d", date), ("@a", artistId));
            return c.Scalar<long>("SELECT id FROM release_group WHERE mbid = @m", ("@m", groupMbid));
        }

        var realId = c.Scalar<long?>("SELECT id FROM release_group WHERE mbid = @m", ("@m", groupMbid));
        var localIds = c.Query(
            "SELECT id FROM release_group WHERE local_key = @lk",
            r => r.GetInt64(0),
            ("@lk", localKey)).ToHashSet();

        if (existingReleaseId is { } relId)
        {
            var attachedLocal = c.Scalar<long?>(
                """
                SELECT g.id FROM release r
                JOIN release_group g ON g.id = r.release_group_id
                WHERE r.id = @r AND g.local_key IS NOT NULL
                """,
                ("@r", relId));
            if (attachedLocal is { } locId)
            {
                localIds.Add(locId);
            }
        }

        if (realId is null && localIds.Count == 1)
        {
            var promotedId = localIds.First();
            c.Execute(
                """
                UPDATE release_group
                SET mbid = @m,
                    local_key = NULL,
                    first_release_date = coalesce(first_release_date, @d)
                WHERE id = @id
                """,
                ("@m", groupMbid), ("@d", date), ("@id", promotedId));
            c.Execute(
                """
                UPDATE release SET release_group_id = @g
                WHERE album_artist_id = @a AND title_norm = @tn AND release_group_id IS NULL
                """,
                ("@g", promotedId), ("@a", artistId), ("@tn", albumTitleNorm));
            return promotedId;
        }

        if (realId is null)
        {
            c.Execute(
                """
                INSERT INTO release_group (mbid, local_key, title, first_release_date, artist_id)
                VALUES (@m, NULL, @t, @d, @a)
                ON CONFLICT (mbid) DO NOTHING
                """,
                ("@m", groupMbid), ("@t", albumTitle), ("@d", date), ("@a", artistId));
            realId = c.Scalar<long>("SELECT id FROM release_group WHERE mbid = @m", ("@m", groupMbid));
        }

        var targetGroupId = realId.Value;
        var hasFeedbackTable = HasFeedback(c);
        foreach (var localId in localIds)
        {
            if (localId == targetGroupId)
            {
                continue;
            }

            c.Execute("UPDATE release SET release_group_id = @target WHERE release_group_id = @local",
                ("@target", targetGroupId), ("@local", localId));
            MoveReactions(c, localId, targetGroupId, hasFeedbackTable);
            c.Execute("DELETE FROM release_group WHERE id = @local", ("@local", localId));
        }

        c.Execute(
            """
            UPDATE release SET release_group_id = @g
            WHERE album_artist_id = @a AND title_norm = @tn AND release_group_id IS NULL
            """,
            ("@g", targetGroupId), ("@a", artistId), ("@tn", albumTitleNorm));

        return targetGroupId;
    }

    /// <summary>
    /// Moves the reactions (♥ and the others) of one release group to another; a reaction of a kind the target already has keeps
    /// the earlier time.
    /// </summary>
    internal static void MoveReactions(SqliteConnection c, long fromGroupId, long toGroupId, bool? hasFeedbackTable = null)
    {
        if (!(hasFeedbackTable ?? HasFeedback(c)))
        {
            return;
        }

        var reactions = c.Query(
            "SELECT id, kind, created_at_utc FROM feedback WHERE target_type = 'release_group' AND target_id = @from",
            r => (Id: r.GetInt64(0), Kind: r.GetString(1), CreatedAtUtc: r.GetInt64(2)),
            ("@from", fromGroupId));
        foreach (var reaction in reactions)
        {
            var existingTargetReactionId = c.Scalar<long?>(
                "SELECT id FROM feedback WHERE target_type = 'release_group' AND target_id = @target AND kind = @kind",
                ("@target", toGroupId), ("@kind", reaction.Kind));
            if (existingTargetReactionId is { } targetFbId)
            {
                c.Execute(
                    "UPDATE feedback SET created_at_utc = min(created_at_utc, @created) WHERE id = @id",
                    ("@created", reaction.CreatedAtUtc), ("@id", targetFbId));
                Sync.SyncChanges.Carry(c, Sync.SyncChanges.Feedback, $"release_group:{reaction.Kind}:{fromGroupId}", $"release_group:{reaction.Kind}:{toGroupId}");
                c.Execute("DELETE FROM feedback WHERE id = @id", ("@id", reaction.Id));
            }
            else
            {
                c.Execute("UPDATE feedback SET target_id = @target WHERE id = @id", ("@target", toGroupId), ("@id", reaction.Id));
            }
        }
    }

    internal static long FindOrCreateArtist(SqliteConnection c, ArtistRef artist)
    {
        if (artist.Kind == ArtistKind.Normal)
        {
            if (ArtistMerge.Available(c))
            {
                return JointCredits.Available(c) ? JointCredits.Resolve(c, artist) : ArtistMerge.Resolve(c, artist);
            }

            if (artist.Mbid is { } mbid && c.Scalar<long?>("SELECT id FROM artist WHERE mbid=@m ORDER BY id LIMIT 1", ("@m", mbid)) is { } known)
                return known;
        }

        // The unknown artist is one row whatever its name: the name follows the interface language (LocalizedNames).
        var byName = artist.Kind == ArtistKind.Unknown
            ? c.Scalar<long?>("SELECT id FROM artist WHERE kind = 'unknown' ORDER BY id LIMIT 1")
            : c.Scalar<long?>(
                "SELECT id FROM artist WHERE kind = @k AND name_norm = @n ORDER BY id LIMIT 1",
                ("@k", artist.KindName), ("@n", artist.NameNorm));
        if (byName is { } id)
        {
            if (artist.Mbid is not null)
                c.Execute("UPDATE artist SET mbid=@m WHERE id=@id AND mbid IS NULL", ("@m", artist.Mbid), ("@id", id));
            return id;
        }

        return c.Insert(
            "INSERT INTO artist (mbid, name, name_norm, sort_name, kind) VALUES (@m, @name, @n, @s, @k)",
            ("@m", artist.Mbid), ("@name", artist.Name), ("@n", artist.NameNorm), ("@s", SortName.Compute(artist.Name)),
            ("@k", artist.KindName));
    }

    internal const string FilesOfFolderSql =
        "SELECT id FROM file WHERE publish_state = 'published' AND path > @p AND path < @end AND instr(substr(path, length(@p) + 1), @sep) = 0 AND folder_artwork_id IS NOT @a";

    /// <summary>
    /// Gives the files already indexed in <paramref name="folder"/> the cover image that was put into the folder, and refreshes
    /// the cover of their editions (an import adds the cover of an archive after its tracks).
    /// </summary>
    /// <param name="c">
    /// The writer's connection, inside a transaction.
    /// </param>
    /// <param name="folder">
    /// Absolute path of the folder inside <c>Library/</c>.
    /// </param>
    /// <param name="cover">
    /// The image that lies in the folder.
    /// </param>
    /// <returns>
    /// The tracks of the files whose cover changed.
    /// </returns>
    internal static IReadOnlyList<long> AttachFolderArtwork(SqliteConnection c, string folder, FolderArtwork cover)
    {
        var artworkId = IsManagedFolderCopy(c, cover.Path, cover.Artwork.Sha256)
            ? null : TakeArtwork(c, cover.Artwork, "folder", cover.Path);
        var prefix = folder.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        // The range over the unique path replaces a pass over every file: the first scan asks this for each folder with a cover.
        var end = prefix[..^1] + (char)(prefix[^1] + 1);
        var files = c.Query(FilesOfFolderSql, r => r.GetInt64(0), ("@p", prefix), ("@end", end), ("@sep", Path.DirectorySeparatorChar.ToString()), ("@a", artworkId));
        var tracks = new List<long>();
        var releases = new HashSet<long>();
        foreach (var fileId in files)
        {
            c.Execute("UPDATE file SET folder_artwork_id = @a WHERE id = @f", ("@a", artworkId), ("@f", fileId));
            foreach (var row in c.Query(
                "SELECT t.id, t.release_id FROM track_file tf JOIN track t ON t.id = tf.track_id WHERE tf.file_id = @f",
                r => (Track: r.GetInt64(0), Release: r.GetInt64OrNull(1)), ("@f", fileId)))
            {
                tracks.Add(row.Track);
                if (row.Release is { } release)
                {
                    releases.Add(release);
                }
            }
        }

        foreach (var release in releases)
        {
            RecomputeReleaseArtwork(c, release);
        }

        return tracks.Distinct().ToList();
    }

    internal static bool IsManagedFolderCopy(SqliteConnection c, string path, string hash) =>
        c.Scalar<long>(
            """
            SELECT EXISTS (SELECT 1 FROM cover_origin WHERE app_managed=1 AND
                ((folder_file=@path AND folder_sha256=@sha) OR (copy_target=@path AND sha256=@sha)))
            """, ("@path", path), ("@sha", hash)) != 0;

    internal static void RecomputeReleaseArtwork(SqliteConnection c, long? releaseId)
    {
        if (releaseId is not { } id)
        {
            return;
        }

        var rows = c.Query(
            """
            SELECT f.artwork_id, f.folder_artwork_id, t.id
            FROM track t
            JOIN track_file tf ON tf.track_id = t.id
            JOIN file f ON f.id = tf.file_id
            WHERE t.release_id = @r AND t.state <> 'deleted'
            ORDER BY coalesce(t.disc_no, 1), t.track_no IS NULL, t.track_no, tf.is_primary DESC, f.path
            """,
            r => (Embedded: r.GetInt64OrNull(0), Folder: r.GetInt64OrNull(1), Track: r.GetInt64(2)),
            ("@r", id));
        var chosen = rows.Select(r => r.Embedded).FirstOrDefault(a => a is not null)
            ?? rows.Select(r => r.Folder).FirstOrDefault(a => a is not null);
        var managed = c.Query(
            """
            SELECT artwork_id, replaced_artwork_id, folder_sha256, provider = 'download-thumbnail' AND coalesce(ref, '') NOT LIKE 'SoundCloud:%'
            FROM cover_origin WHERE release_id = @r AND app_managed = 1 AND available = 1
            """,
            r => (Artwork: r.GetInt64OrNull(0), Replaced: r.GetInt64OrNull(1), FolderHash: r.GetStringOrNull(2), IsOfOneTrack: r.GetBoolean(3)), ("@r", id)).SingleOrDefault();
        if (managed.Artwork is { } own &&
            (!managed.IsOfOneTrack || rows.Select(row => row.Track).Distinct().Take(2).Count() == 1) &&
            (chosen is null || chosen == own || chosen == managed.Replaced ||
             managed.FolderHash is not null && rows.All(r => r.Embedded is null) &&
             c.Scalar<string>("SELECT sha256 FROM artwork WHERE id = @id", ("@id", chosen)) == managed.FolderHash))
            chosen = own;
        c.Execute("UPDATE release SET artwork_id = coalesce(@a, edition_artwork_id) WHERE id = @r", ("@a", chosen), ("@r", id));
        if (chosen is { } local && chosen != managed.Artwork)
        {
            var embeddedTrack = rows.Where(r => r.Embedded == local).Select(r => (long?)r.Track).FirstOrDefault();
            c.Execute(
                """
                INSERT INTO cover_origin (release_id, artwork_id, track_id, provider, width, height, sha256, requested_size)
                SELECT @id, a.id, @track, @provider, a.width, a.height, a.sha256, 0 FROM artwork a WHERE a.id=@art
                ON CONFLICT (release_id) DO UPDATE SET artwork_id=excluded.artwork_id, track_id=excluded.track_id, provider=excluded.provider,
                    width=excluded.width, height=excluded.height, sha256=excluded.sha256, requested_size=excluded.requested_size,
                    ref=NULL, phash=NULL, small=0, app_managed=0, available=1, copy_target=NULL, replaced_artwork_id=NULL,
                    folder_file=NULL, folder_sha256=NULL
                WHERE cover_origin.app_managed=1 OR cover_origin.artwork_id IS NOT excluded.artwork_id
                    OR cover_origin.track_id IS NOT excluded.track_id
                """, ("@id", id), ("@art", local), ("@track", embeddedTrack), ("@provider", embeddedTrack is not null ? "embedded" : "folder"));
        }
        else if (chosen is null)
        {
            c.Execute("DELETE FROM cover_origin WHERE release_id=@id AND app_managed=0", ("@id", id));
        }
    }

    /// <summary>
    /// Removes an edition without tracks (unless hidden) and artists and recordings nothing refers to.
    /// </summary>
    internal static void Cleanup(SqliteConnection c, long? releaseId)
    {
        if (releaseId is { } id)
        {
            c.Execute(
                "DELETE FROM release WHERE id = @r AND hidden_at IS NULL AND NOT EXISTS (SELECT 1 FROM track WHERE release_id = @r)",
                ("@r", id));
        }

        // «Никогда» outlives the files: a recording or an artist that returns is still excluded. So does what the owner joined to an artist.
        var reactions = HasFeedback(c);
        string Kept(string type) => reactions
            ? $" AND NOT EXISTS (SELECT 1 FROM feedback WHERE kind = 'never' AND target_type = '{type}' AND target_id = {type}.id)" : string.Empty;
        var unused = "FROM recording WHERE NOT EXISTS (SELECT 1 FROM track WHERE recording_id = recording.id)" + Kept("recording");
        if (reactions)
        {
            // A track may have left the recording while another one still stood on it, and its listens stayed there. The next recording can get
            // the ID of the one that goes.
            c.Execute(
                $"""
                UPDATE play_event SET recording_id = (SELECT recording_id FROM track WHERE id = play_event.track_id)
                WHERE recording_id IN (SELECT id {unused}) AND EXISTS (SELECT 1 FROM track WHERE id = play_event.track_id)
                """);
        }

        c.Execute("DELETE " + unused);
        if (HasLocalKeyColumn(c))
        {
            c.Execute(
                reactions
                    ? """
                      DELETE FROM release_group
                      WHERE local_key IS NOT NULL
                        AND NOT EXISTS (SELECT 1 FROM release WHERE release_group_id = release_group.id)
                        AND NOT EXISTS (SELECT 1 FROM feedback WHERE target_type = 'release_group' AND target_id = release_group.id)
                      """
                    : """
                      DELETE FROM release_group
                      WHERE local_key IS NOT NULL
                        AND NOT EXISTS (SELECT 1 FROM release WHERE release_group_id = release_group.id)
                      """);
        }

        var removedArtists = c.Execute(
            $"""
            DELETE FROM artist WHERE followed = 0
                AND NOT EXISTS (SELECT 1 FROM release WHERE album_artist_id = artist.id)
                AND NOT EXISTS (SELECT 1 FROM recording_artist WHERE artist_id = artist.id)
                AND NOT EXISTS (SELECT 1 FROM release_group WHERE artist_id = artist.id)
                {(JointCredits.Available(c) ? "AND NOT EXISTS (SELECT 1 FROM recording_artist WHERE credit_id = artist.id) AND NOT EXISTS (SELECT 1 FROM credit_part WHERE artist_id = artist.id)" : "")}
                {Kept("artist")}{(Sync.SyncChanges.IsNoted(c) ? " AND NOT EXISTS (SELECT 1 FROM sync_change WHERE kind = 'feedback' AND gone = 1 AND key = 'artist:never:' || artist.id)" : "")}
                {(ArtistMerge.Joins(c) ? "AND NOT EXISTS (SELECT 1 FROM artist_name WHERE artist_id = artist.id AND (joined_at IS NOT NULL OR separated_at IS NOT NULL))" : "")}
            """);

        // Artist IDs can be reused by the next insert: the next artist must not get what belonged to the one that is gone.
        if (removedArtists > 0)
            Acquisition.Discography.DiscographyStore.RemoveOrphanPreferences(c);
        if (removedArtists > 0 && JointCredits.Available(c))
        {
            const string gone = "LIKE 'local:%' AND NOT EXISTS (SELECT 1 FROM artist WHERE id=CAST(substr({0},7) AS INTEGER))";
            string Gone(string column) => column + " " + gone.Replace("{0}", column, StringComparison.Ordinal);
            c.Execute($"""
                UPDATE network_artist SET artist_id=NULL WHERE artist_id IS NOT NULL AND NOT EXISTS (SELECT 1 FROM artist WHERE id=network_artist.artist_id);
                DELETE FROM artist_edge WHERE {Gone("a")} OR {Gone("b")};
                DELETE FROM graph_artist WHERE {Gone("key")};
                """);
        }

        // Clear the transfer links in this transaction, including links kept for undo. Earlier schemas can run cleanup before account transfers exist.
        if (removedArtists > 0 && c.Scalar<long>("SELECT count(*) FROM sqlite_master WHERE type='table' AND name='transfer_item'") != 0)
            c.Execute("""
                UPDATE transfer_item SET local_ref=NULL
                WHERE kind='artist' AND local_ref IS NOT NULL AND NOT EXISTS (SELECT 1 FROM artist WHERE id=local_ref);
                UPDATE transfer_item SET related_artist_id=NULL
                WHERE kind='artist' AND related_artist_id IS NOT NULL AND NOT EXISTS (SELECT 1 FROM artist WHERE id=related_artist_id);
                """);
    }

    private static bool IsDownload(SqliteConnection c, long fileId) => c.Scalar<long>(
        "SELECT EXISTS(SELECT 1 FROM provenance WHERE file_id=@id AND source='download')", ("@id", fileId)) != 0;

    private sealed record DownloadOrigin(string Folder, long Artist, string Title)
    {
        public void Save(SqliteConnection c, long releaseId) => c.Execute("""
            INSERT OR IGNORE INTO release_download_origin(folder,album_artist_id,title_norm,release_id)
            VALUES(@folder,@artist,@title,@release)
            """, ("@folder", Folder), ("@artist", Artist), ("@title", Title), ("@release", releaseId));

        public long? FindRelease(SqliteConnection c, string? mbid, string? sourceKey) => c.Scalar<long?>("""
            WITH candidates AS (
              SELECT o.release_id FROM release_download_origin o
              WHERE o.folder=@folder AND o.album_artist_id=@artist AND o.title_norm=@title
                AND EXISTS (SELECT 1 FROM track t WHERE t.release_id=o.release_id AND t.state='active')
              UNION
              SELECT r.id FROM release r WHERE r.album_artist_id=@artist AND r.title_norm=@title AND EXISTS (
                  SELECT 1 FROM track t JOIN track_file tf ON tf.track_id=t.id AND tf.is_primary=1
                  JOIN file f ON f.id=tf.file_id JOIN provenance p ON p.file_id=f.id AND p.source='download'
                  WHERE t.release_id=r.id AND t.state='active' AND substr(f.path,1,length(@folder))=@folder
                    AND instr(substr(f.path,length(@folder)+1),@separator)=0
              )
            )
            SELECT min(r.id) FROM candidates a JOIN release r ON r.id=a.release_id
            WHERE r.hidden_at IS NULL AND (@mbid IS NULL OR r.mbid IS NULL OR r.mbid=@mbid)
                AND (@key IS NULL OR r.download_source_key=@key OR r.source_edition=@key OR
                    (r.download_source_key IS NULL AND r.source_edition IS NULL AND @key NOT GLOB 'track:*') OR
                    (@key=@named AND coalesce(r.download_source_key,'') NOT GLOB 'track:*'))
            HAVING count(*)=1
            """, ("@folder", Folder), ("@artist", Artist), ("@title", Title), ("@mbid", mbid), ("@key", sourceKey), ("@named", TagHints.NamedAlbumKey),
            ("@separator", Path.DirectorySeparatorChar.ToString()));

        public static string? FolderOf(string? path) => Path.GetDirectoryName(path) is { Length: > 0 } folder
            ? Path.EndsInDirectorySeparator(folder) ? folder : folder + Path.DirectorySeparatorChar
            : null;
    }

    internal static long AttachEditionCopy(SqliteConnection c, long file, string path, TagSnapshot tags, long now, string? sourceKey)
    {
        var descriptor = TrackDescriptor.From(path, tags);
        var release = FindOrCreateRelease(c, descriptor, tags, now, sourceKey);
        var linked = c.Scalar<long?>("""
            SELECT t.id FROM track t JOIN track_file tf ON tf.track_id=t.id
            WHERE tf.file_id=@file AND t.release_id=@release AND t.disc_no IS @disc AND t.track_no IS @number AND t.state='active'
            """, ("@file", file), ("@release", release), ("@disc", descriptor.DiscNo), ("@number", descriptor.TrackNo));
        return linked ?? Attach(c, file, descriptor, tags, TagFacts.From(path, tags), now, null, sourceKey).TrackId;
    }

    private static (long TrackId, IndexOutcomeKind Kind) Attach(
        SqliteConnection c, long fileId, TrackDescriptor descriptor, TagSnapshot tags, TagFacts facts, long now, IReadOnlyCollection<long>? vanished, string? sourceKey, bool own = false)
    {
        if (!own && sourceKey?.StartsWith("track:", StringComparison.Ordinal) is not true && facts.IsCandidate &&
            FindTrackByFacts(c, descriptor, tags, facts, fileId, vanished) is { } copyOf)
        {
            // Another copy of a track of the rule, wherever the rule has put it: the album is not looked up by the file's own tags.
            c.Execute("INSERT INTO track_file (track_id, file_id, is_primary) VALUES (@t, @f, 0)", ("@t", copyOf), ("@f", fileId));
            LinkPrimaryIfNone(c, copyOf, fileId);
            RecomputeReleaseArtwork(c, c.Scalar<long?>("SELECT release_id FROM track WHERE id = @t", ("@t", copyOf)));
            return (copyOf, IndexOutcomeKind.Copy);
        }

        var origin = descriptor.AlbumNorm is { } album && IsDownload(c, fileId) &&
            DownloadOrigin.FolderOf(c.Scalar<string>("SELECT path FROM file WHERE id=@id", ("@id", fileId))) is { } folder
            ? new DownloadOrigin(folder, FindOrCreateArtist(c, descriptor.AlbumArtist), album) : null;
        // A source edition identifies the download across folders. The folder resolves albums with no explicit edition.
        var sibling = tags.SourceEdition is null ? origin?.FindRelease(c, tags.ReleaseMbid, sourceKey) : null;
        var releaseId = FindOrCreateRelease(c, descriptor, tags, now, sourceKey, downloadAlbum: sibling);
        if (releaseId is { } release)
            origin?.Save(c, release);
        var trackId = own ? null : FindTrack(c, releaseId, descriptor, tags, fileId, vanished);
        IndexOutcomeKind kind;
        if (trackId is { } existing)
        {
            var hasPrimary = c.Scalar<long>("SELECT count(*) FROM track_file WHERE track_id = @t AND is_primary = 1", ("@t", existing)) > 0;
            c.Execute(
                "INSERT INTO track_file (track_id, file_id, is_primary) VALUES (@t, @f, @p)",
                ("@t", existing), ("@f", fileId), ("@p", hasPrimary ? 0 : 1));
            kind = IndexOutcomeKind.Copy;
        }
        else
        {
            var recordingId = FindOrCreateRecording(c, descriptor, tags);
            trackId = c.Insert(
                """
                INSERT INTO track (recording_id, release_id, disc_no, track_no, title_norm, added_at, state)
                VALUES (@rec, @rel, @disc, @no, @tn, @now, 'active')
                """,
                ("@rec", recordingId), ("@rel", releaseId), ("@disc", descriptor.DiscNo), ("@no", descriptor.TrackNo),
                ("@tn", descriptor.TitleNorm), ("@now", now));
            c.Execute("INSERT INTO track_file (track_id, file_id, is_primary) VALUES (@t, @f, 1)", ("@t", trackId), ("@f", fileId));
            SaveAlbumCredit(c, trackId.Value, descriptor);
            ReplaceGenres(c, trackId.Value, tags.Genres);
            kind = IndexOutcomeKind.NewTrack;
        }

        RecomputeReleaseArtwork(c, releaseId);
        return (trackId.Value, kind);
    }

    private static void SaveAlbumCredit(SqliteConnection c, long track, TrackDescriptor descriptor)
    {
        if (ArtistMerge.Available(c))
            c.Execute("UPDATE track SET album_credit_norm=@n WHERE id=@t", ("@n", descriptor.AlbumArtist.NameNorm), ("@t", track));
    }

    // The recordings whose first credit is the one the tags write: an artist, or a joint credit the first artist stands in.
    private static string OfFirstArtist(SqliteConnection c)
    {
        var ids = $"({ArtistLookup(c)} = @a)";
        const string first = "SELECT recording_id FROM recording_artist WHERE role = 'primary' AND position = 0 AND";
        return JointCredits.Available(c)
            ? $"t.recording_id IN ({first} credit_id IS NULL AND artist_id IN {ids} UNION ALL {first} credit_id IN {ids})"
            : $"t.recording_id IN ({first} artist_id IN {ids})";
    }

    // Recovery can index interrupted publications before the spelling table is installed.
    private static string ArtistLookup(SqliteConnection c) => ArtistMerge.Available(c)
        ? "SELECT artist_id FROM artist_spelling WHERE name_norm"
        : "SELECT id FROM artist WHERE name_norm";

    /// <summary>
    /// The track a new file is another copy of: same key and at least one copy still available. A track whose every
    /// file is missing, or vanished in the running scan, is not a copy target: a non-identical file with its key is a
    /// new track (the old one keeps «файл отсутствует»). A hidden track is: the owner hid this place of the album, and a
    /// new file must not bring it back to the lists.
    /// </summary>
    private static long? FindTrack(SqliteConnection c, long? releaseId, TrackDescriptor descriptor, TagSnapshot tags, long fileId, IReadOnlyCollection<long>? vanished)
    {
        if (releaseId is { } release)
        {
            return Attachable(c,
                CopyTargets(c, "t.release_id = @r AND coalesce(t.disc_no, 1) = @d AND t.track_no IS @n AND t.title_norm = @t", fileId, vanished,
                    ("@r", release), ("@d", descriptor.DiscNo ?? 1), ("@n", descriptor.TrackNo), ("@t", descriptor.TitleNorm)),
                targets => targets.Select(t => (long?)t.Track).FirstOrDefault());
        }

        return Attachable(c,
            CopyTargets(c, $"t.release_id IS NULL AND t.title_norm = @t AND {OfFirstArtist(c)}", fileId, vanished,
                ("@t", descriptor.TitleNorm), ("@a", descriptor.Artists[0].NameNorm)),
            targets => SameSong(targets, descriptor, tags));
    }

    /// <summary>
    /// The track a new file of the rule is another copy of, by the facts of its tags: same album, disc, number, title and artist,
    /// whatever album the track is in now.
    /// </summary>
    private static long? FindTrackByFacts(SqliteConnection c, TrackDescriptor descriptor, TagSnapshot tags, TagFacts facts, long fileId, IReadOnlyCollection<long>? vanished)
    {
        return Attachable(c,
            CopyTargets(c,
                $"""
                coalesce(t.disc_no, 1) = @d AND t.track_no IS @n AND t.title_norm = @t AND {OfFirstArtist(c)}
                AND EXISTS (
                    SELECT 1 FROM track_file tf JOIN file f ON f.id = tf.file_id
                    WHERE tf.track_id = t.id AND f.id <> @f AND f.fact_album_norm = @al AND {CompilationAssembly.CandidateFile})
                """, fileId, vanished,
                ("@d", descriptor.DiscNo ?? 1), ("@n", descriptor.TrackNo), ("@t", descriptor.TitleNorm), ("@a", descriptor.Artists[0].NameNorm),
                ("@al", facts.AlbumNorm)),
            targets => SameSong(targets, descriptor, tags));
    }

    // A track with the key of a new file, with the identifiers of the song and of its first artist.
    private sealed record CopyTarget(long Track, string? Recording, string? Artist, bool Available, bool Hidden);

    private static List<CopyTarget> CopyTargets(
        SqliteConnection c, string condition, long fileId, IReadOnlyCollection<long>? vanished, params (string, object?)[] parameters) =>
        c.Query(
            $"""
            SELECT t.id, rec.mbid, a.mbid, t.hidden_at IS NOT NULL, cf.id FROM track t
            JOIN recording rec ON rec.id = t.recording_id
            LEFT JOIN recording_artist ra ON ra.recording_id = t.recording_id AND ra.role = 'primary' AND ra.position = 0
            LEFT JOIN artist a ON a.id = ra.artist_id
            LEFT JOIN track_file ctf ON ctf.track_id = t.id AND ctf.file_id <> @f
            LEFT JOIN file cf ON cf.id = ctf.file_id AND cf.publish_state = 'published'
            WHERE t.state = 'active' AND {condition}
            ORDER BY t.id
            """,
            r => (Track: r.GetInt64(0), Recording: r.GetStringOrNull(1), Artist: r.GetStringOrNull(2), Hidden: r.GetBoolean(3), File: r.GetInt64OrNull(4)),
            [.. parameters, ("@f", fileId)])
            .GroupBy(t => t.Track)
            .Select(g => new CopyTarget(g.Key, g.First().Recording, g.First().Artist, g.Any(t => t.File is { } file && vanished?.Contains(file) != true), g.First().Hidden))
            .ToList();

    // A track that still has a file, else a hidden one. Which of several fits is chosen by the caller.
    private static long? Attachable(SqliteConnection c, List<CopyTarget> targets, Func<IReadOnlyList<CopyTarget>, long?> choose)
    {
        if (choose(targets.Where(t => t.Available).ToList()) is { } available)
        {
            return available;
        }

        if (choose(targets.Where(t => t.Hidden).ToList()) is not { } hidden)
        {
            return null;
        }

        // Its own files are gone: the new one takes their place.
        c.Execute("UPDATE track_file SET is_primary = 0 WHERE track_id = @t", ("@t", hidden));
        return hidden;
    }

    // The name of an artist and of a song is no identity: two groups of one name may have songs of one name. A known identifier decides,
    // and a file that fits several artists of the name is a track of its own.
    private static long? SameSong(IReadOnlyList<CopyTarget> targets, TrackDescriptor descriptor, TagSnapshot tags)
    {
        static bool Conflict(string? a, string? b) => a is not null && b is not null && a != b;
        var artist = descriptor.Artists[0].Mbid;
        var fitting = targets.Where(t => !Conflict(t.Recording, tags.RecordingMbid) && !Conflict(t.Artist, artist)).ToList();
        if (fitting.Where(t => t.Recording is not null && t.Recording == tags.RecordingMbid).Concat(fitting.Where(t => t.Artist is not null && t.Artist == artist))
            .Select(t => (long?)t.Track).FirstOrDefault() is { } exact)
        {
            return exact;
        }

        return fitting.Select(t => t.Artist).OfType<string>().Distinct().Count() > 1 ? null : fitting.Select(t => (long?)t.Track).FirstOrDefault();
    }

    private static void LinkPrimaryIfNone(SqliteConnection c, long trackId, long fileId)
    {
        c.Execute(
            """
            UPDATE track_file SET is_primary = 1
            WHERE track_id = @t AND file_id = @f AND NOT EXISTS (SELECT 1 FROM track_file WHERE track_id = @t AND is_primary = 1)
            """,
            ("@t", trackId), ("@f", fileId));
    }

    private static long FindOrCreateRecording(SqliteConnection c, TrackDescriptor descriptor, TagSnapshot tags)
    {
        if (tags.RecordingMbid is { } mbid)
        {
            var found = c.Scalar<long?>("SELECT id FROM recording WHERE mbid = @m ORDER BY id LIMIT 1", ("@m", mbid));
            if (found is { } id)
            {
                return id;
            }
        }

        var recordingId = c.Insert(
            "INSERT INTO recording (mbid, isrc, title, duration_ms) VALUES (@m, @isrc, @t, @d)",
            ("@m", tags.RecordingMbid), ("@isrc", tags.Isrc), ("@t", descriptor.Title), ("@d", tags.DurationMs));
        WriteRecordingArtists(c, recordingId, descriptor);
        return recordingId;
    }

    private static void WriteRecordingArtists(SqliteConnection c, long recordingId, TrackDescriptor descriptor)
    {
        if (JointCredits.Available(c))
        {
            JointCredits.Write(c, recordingId, descriptor.Artists.Select(artist => (FindOrCreateArtist(c, artist), artist.NameNorm)).ToList());
            return;
        }

        c.Execute("DELETE FROM recording_artist WHERE recording_id = @r", ("@r", recordingId));
        var seen = new HashSet<long>();
        var position = 0;
        var insert = ArtistMerge.Available(c)
            ? "INSERT INTO recording_artist (recording_id,artist_id,role,position,credit_norm) VALUES (@r,@a,'primary',@p,@credit)"
            : "INSERT INTO recording_artist (recording_id,artist_id,role,position) VALUES (@r,@a,'primary',@p)";
        foreach (var artist in descriptor.Artists)
        {
            var artistId = FindOrCreateArtist(c, artist);
            if (seen.Add(artistId))
            {
                c.Execute(insert, ("@r", recordingId), ("@a", artistId), ("@p", position++), ("@credit", artist.NameNorm));
            }
        }
    }

    private static void UpdateTrackInPlace(SqliteConnection c, long trackId, TrackDescriptor descriptor, TagSnapshot tags,
        TagFacts facts, long now, bool keepAlbum, bool identifying, string path)
    {
        var (oldRecordingId, oldReleaseId) = c.Query(
            "SELECT recording_id, release_id FROM track WHERE id = @t",
            r => (r.GetInt64(0), r.GetInt64OrNull(1)),
            ("@t", trackId)).Single();
        var oldKeys = c.Query($"""
            SELECT al.source_edition, al.download_source_key FROM release al JOIN artist a ON a.id=al.album_artist_id
            WHERE al.id=@id AND al.title_norm=@title AND a.id IN ({ArtistLookup(c)}=@artist)
            """, r => (Edition: r.GetStringOrNull(0), Download: r.GetStringOrNull(1)),
            ("@id", oldReleaseId), ("@title", descriptor.AlbumNorm), ("@artist", descriptor.AlbumArtist.NameNorm)).SingleOrDefault();
        if (!keepAlbum && tags.SourceEdition is null && tags.ReleaseMbid is null)
            tags = tags with { SourceEdition = oldKeys.Edition };

        // A song downloaded by itself has no album in its tags, and the name of its folder is not one: «2012 - Song».
        if (keepAlbum && string.IsNullOrWhiteSpace(tags.Album))
            descriptor = descriptor with { Album = c.Scalar<string>("SELECT title FROM release WHERE id=@id", ("@id", oldReleaseId)) ?? descriptor.Album };
        var correctAlbumName = keepAlbum && identifying && oldReleaseId is { } && c.Scalar<long>(
            "SELECT EXISTS(SELECT 1 FROM track WHERE release_id=@release AND id<>@track)",
            ("@release", oldReleaseId), ("@track", trackId)) == 0;
        if (correctAlbumName && DownloadOrigin.FolderOf(path) is { } folder)
        {
            c.Execute("""
                INSERT OR IGNORE INTO release_download_origin(folder,album_artist_id,title_norm,release_id)
                SELECT @folder,album_artist_id,title_norm,id FROM release WHERE id=@release
                """, ("@folder", folder), ("@release", oldReleaseId));
        }
        var releaseId = !keepAlbum && CompilationAssembly.FitsRuleRelease(c, oldReleaseId, facts)
            ? oldReleaseId : FindOrCreateRelease(c, descriptor, tags, now, oldKeys.Download,
                downloadAlbum: keepAlbum ? oldReleaseId : null, correctAlbumName: correctAlbumName);
        var recordingMbid = c.Scalar<string>("SELECT mbid FROM recording WHERE id = @r", ("@r", oldRecordingId));
        var shared = c.Scalar<long>("SELECT count(*) FROM track WHERE recording_id = @r", ("@r", oldRecordingId)) > 1;
        var recordingId = oldRecordingId;
        if ((tags.RecordingMbid is { } mbid && mbid != recordingMbid) || (shared && tags.RecordingMbid is null))
        {
            recordingId = FindOrCreateRecording(c, descriptor, tags);
        }
        else if (!shared)
        {
            c.Execute(
                "UPDATE recording SET title = @t, isrc = @isrc, duration_ms = @d, mbid = coalesce(@m, mbid) WHERE id = @r",
                ("@t", descriptor.Title), ("@isrc", tags.Isrc), ("@d", tags.DurationMs), ("@m", tags.RecordingMbid), ("@r", recordingId));
            WriteRecordingArtists(c, recordingId, descriptor);
        }

        c.Execute(
            """
            UPDATE track SET recording_id = @rec, release_id = @rel,
                disc_no = CASE WHEN @keepAlbum THEN coalesce(@disc,disc_no) ELSE @disc END,
                track_no = CASE WHEN @keepAlbum THEN coalesce(@no,track_no) ELSE @no END, title_norm = @tn,
                title_override = NULL
            WHERE id = @t
            """,
            ("@rec", recordingId), ("@rel", releaseId), ("@disc", descriptor.DiscNo), ("@no", descriptor.TrackNo),
            ("@tn", descriptor.TitleNorm), ("@t", trackId), ("@keepAlbum", keepAlbum));
        if (recordingId != oldRecordingId)
        {
            // The track is the same song under its real recording: what belongs to the song goes with it, before the old recording may be removed.
            Lyrics.LyricsRepository.Carry(c, oldRecordingId, recordingId);
            CarryFeedback(c, trackId, oldRecordingId, recordingId);
        }

        if (!keepAlbum || correctAlbumName) SaveAlbumCredit(c, trackId, descriptor);
        ReplaceGenres(c, trackId, tags.Genres);
        RecomputeReleaseArtwork(c, releaseId);
        if (oldReleaseId != releaseId)
        {
            RecomputeReleaseArtwork(c, oldReleaseId);
        }

        Cleanup(c, oldReleaseId != releaseId ? oldReleaseId : null);
    }

    /// <summary>
    /// Gives the ♥, the «Никогда» and the listens of a track to the recording it belongs to now. Another track may still stand on the
    /// old recording: then both recordings have the marks, and the listens stay where they were.
    /// </summary>
    private static void CarryFeedback(SqliteConnection c, long trackId, long oldRecording, long newRecording)
    {
        if (!HasFeedback(c))
        {
            return;
        }

        c.Execute(
            """
            INSERT INTO feedback (target_type, target_id, kind, created_at_utc, surface, context_track_id)
            SELECT 'recording', @new, kind, created_at_utc, surface, context_track_id FROM feedback WHERE target_type = 'recording' AND target_id = @old
            ON CONFLICT (target_type, target_id, kind) DO UPDATE SET created_at_utc = min(created_at_utc, excluded.created_at_utc)
            """,
            ("@new", newRecording), ("@old", oldRecording));
        if (c.Scalar<long>("SELECT EXISTS (SELECT 1 FROM track WHERE recording_id = @r)", ("@r", oldRecording)) == 0)
        {
            c.Execute("DELETE FROM feedback WHERE target_type = 'recording' AND target_id = @old", ("@old", oldRecording));
            c.Execute("UPDATE play_event SET recording_id = @new WHERE track_id = @t AND recording_id = @old", ("@new", newRecording), ("@t", trackId), ("@old", oldRecording));
        }
    }

    private static bool HasFeedback(SqliteConnection c) =>
        c.Scalar<long>("SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = 'feedback'") > 0;

    private static void Unlink(SqliteConnection c, long trackId, long fileId)
    {
        var wasPrimary = c.Scalar<long>("SELECT is_primary FROM track_file WHERE track_id = @t AND file_id = @f", ("@t", trackId), ("@f", fileId)) == 1;
        c.Execute("DELETE FROM track_file WHERE track_id = @t AND file_id = @f", ("@t", trackId), ("@f", fileId));
        if (wasPrimary)
        {
            c.Execute(
                """
                UPDATE track_file SET is_primary = 1
                WHERE track_id = @t AND file_id = (
                    SELECT tf.file_id FROM track_file tf JOIN file f ON f.id = tf.file_id
                    WHERE tf.track_id = @t ORDER BY f.publish_state = 'published' DESC, f.id LIMIT 1)
                """,
                ("@t", trackId));
        }
    }

    private static void ReplaceGenres(SqliteConnection c, long trackId, IReadOnlyList<string> genres)
    {
        c.Execute("DELETE FROM track_genre WHERE track_id = @t", ("@t", trackId));
        foreach (var genre in genres.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            c.Execute("INSERT OR IGNORE INTO track_genre (track_id, genre) VALUES (@t, @g)", ("@t", trackId), ("@g", genre));
        }
    }

    // The cover a file brings, unless it is known not to decode.
    private static long? TakeArtwork(SqliteConnection c, ArtworkFacts artwork, string kind, string sourcePath)
    {
        return c.Scalar<long>("SELECT EXISTS (SELECT 1 FROM app_state WHERE key = @k)", ("@k", AppStateStore.RejectedCover + artwork.Sha256)) != 0
            ? null : EnsureArtwork(c, artwork, kind, sourcePath);
    }

    internal static long EnsureArtwork(SqliteConnection c, ArtworkFacts artwork, string kind, string sourcePath)
    {
        c.Execute(
            """
            INSERT INTO artwork (sha256, source_kind, source_path, width, height, mime) VALUES (@s, @k, @p, @w, @h, @m)
            ON CONFLICT (sha256) DO UPDATE SET source_path = excluded.source_path, source_kind = excluded.source_kind
            WHERE NOT EXISTS (SELECT 1 FROM file WHERE path = artwork.source_path AND publish_state = 'published')
              AND NOT EXISTS (SELECT 1 FROM cover_origin WHERE artwork_id = artwork.id AND app_managed = 1)
            """,
            ("@s", artwork.Sha256), ("@k", kind), ("@p", sourcePath), ("@w", artwork.Width), ("@h", artwork.Height), ("@m", artwork.Mime));
        return c.Scalar<long>("SELECT id FROM artwork WHERE sha256 = @s", ("@s", artwork.Sha256));
    }

    private static (string, object?)[] FileParameters(FileFacts facts, TagSnapshot tags, string? sha, long? artworkId, long? folderArtworkId, string digest, long now)
    {
        return
        [
            ("@path", facts.Path), ("@size", facts.Size), ("@mtime", facts.MtimeMs), ("@sha", sha),
            ("@container", facts.Container.ContainerName), ("@codec", facts.Container.Codec), ("@bitrate", tags.Bitrate),
            ("@rate", tags.SampleRate), ("@depth", tags.BitDepth), ("@channels", tags.Channels), ("@duration", tags.DurationMs),
            ("@tg", tags.RgTrackGain), ("@tp", tags.RgTrackPeak), ("@ag", tags.RgAlbumGain), ("@ap", tags.RgAlbumPeak),
            ("@art", artworkId), ("@fart", folderArtworkId), ("@digest", digest), ("@now", now),
        ];
    }

    private static FileRow? FindFile(SqliteConnection c, string where, object value)
    {
        return c.Query(
            $"SELECT id, size, mtime, sha256, tag_digest, publish_state, codec, duration_ms, bitrate FROM file WHERE {where} ORDER BY id LIMIT 1",
            r => new FileRow(r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.GetStringOrNull(3), r.GetStringOrNull(4), r.GetString(5),
                r.GetString(6), r.GetInt64OrNull(7), r.GetInt32OrNull(8)),
            ("@v", value)).FirstOrDefault();
    }

    private sealed record FileRow(long Id, long Size, long Mtime, string? Sha256, string? TagDigest, string PublishState,
        string Codec, long? DurationMs, int? Bitrate);
}
