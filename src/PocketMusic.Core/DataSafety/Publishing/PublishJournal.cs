using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Import;
using PocketMusic.Core.Library.Layout;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.DataSafety.Publishing;

/// <summary>
/// The publication journal (<c>publish_job</c>): reserves target paths, records the state of every publication and tells
/// the scanner which paths belong to a publication that has not finished.
/// </summary>
public sealed class PublishJournal : IPathReservations
{
    private const string Columns =
        "id, kind, source_path, source_sha256, source_size, source_mtime, staging, remove_source_after_publish, target_path, part_sha256, " +
        "state, error_code, media_scanned, cleaned, file_id, provenance_source_id, provenance_url, hint_title, hint_artist, hint_album, hint_track, hint_year, hint_album_artist, edition_tags_json, cover_json, release_source_key, into_file_id, is_own_track";

    private const string Unfinished = "('copying', 'copied', 'renamed')";

    private readonly LibraryDbWriter _writer;
    private readonly IPublishFileSystem _files;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<string, byte> _reserved = new(StringComparer.Ordinal);

    // Paths a job is moving to while its row still names the old one.
    private readonly ConcurrentDictionary<string, long> _moving = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Creates the journal over the library database.
    /// </summary>
    /// <param name="writer">
    /// The single writer of the library database.
    /// </param>
    /// <param name="files">
    /// File system used to look for files that occupy a path.
    /// </param>
    /// <param name="time">
    /// Clock of the journal's time stamps.
    /// </param>
    public PublishJournal(LibraryDbWriter writer, IPublishFileSystem files, TimeProvider time)
    {
        _writer = writer;
        _files = files;
        _time = time;
    }

    /// <inheritdoc />
    public bool IsReserved(string path)
    {
        return _reserved.ContainsKey(path);
    }

    internal bool TryReserveTemporary(string path) => _reserved.TryAdd(path, 0);

    internal void ReleaseTemporary(string path) => _reserved.TryRemove(path, out _);

    /// <summary>
    /// Fills the set of reserved paths from the unfinished journal rows; the scanner and a new publication see them.
    /// </summary>
    /// <param name="cancellationToken">
    /// Stops the load.
    /// </param>
    /// <returns>
    /// A task that completes when the set is loaded.
    /// </returns>
    public async Task LoadReservationsAsync(CancellationToken cancellationToken = default)
    {
        await _writer.Ready.ConfigureAwait(false);
        var jobs = await GetUnfinishedAsync(cancellationToken).ConfigureAwait(false);
        foreach (var job in jobs)
        {
            Reserve(job.TargetPath);
        }
    }

    /// <summary>
    /// Replaces the reserved paths with those of the unfinished jobs of the database that is open now (after a restore put
    /// another database in place).
    /// </summary>
    /// <param name="cancellationToken">
    /// Stops the load.
    /// </param>
    /// <returns>
    /// A task that completes when the set is loaded.
    /// </returns>
    public async Task ReloadReservationsAsync(CancellationToken cancellationToken = default)
    {
        var jobs = await GetUnfinishedAsync(cancellationToken).ConfigureAwait(false);
        _reserved.Clear();
        foreach (var job in jobs)
        {
            Reserve(job.TargetPath);
        }
    }

    /// <summary>
    /// Records a new job and reserves its target path in one transaction; a taken path gets a suffix.
    /// </summary>
    /// <param name="request">
    /// The file to publish.
    /// </param>
    /// <param name="sha256">
    /// SHA-256 of the source.
    /// </param>
    /// <param name="size">
    /// Size of the source.
    /// </param>
    /// <param name="mtimeMs">
    /// Modification time of the source.
    /// </param>
    /// <param name="desiredTarget">
    /// The path the layout wants.
    /// </param>
    /// <returns>
    /// The job in <see cref="PublishState.Copying"/>.
    /// </returns>
    public async Task<PublishJob> CreateAsync(PublishRequest request, string sha256, long size, long? mtimeMs, string desiredTarget)
    {
        await _writer.Ready.ConfigureAwait(false);
        var now = Now();
        return await _writer.ExecuteAsync(c =>
        {
            var target = LibraryLayout.NextFreePath(desiredTarget, p => IsTaken(c, p, null));
            Reserve(target);
            try
            {
                var id = c.Insert(
                    "INSERT INTO publish_job (kind, source_path, source_sha256, source_size, source_mtime, staging, remove_source_after_publish, target_path, state, " +
                    "provenance_source_id, provenance_url, hint_title, hint_artist, hint_album, hint_track, hint_year, hint_album_artist, edition_tags_json, cover_json, release_source_key, into_file_id, is_own_track, created_at, updated_at) " +
                    "VALUES (@k, @sp, @sh, @sz, @mt, @st, @rm, @tp, 'copying', @ps, @pu, @ht, @ha, @hl, @hn, @hy, @haa, @edition, @cover, @releaseSource, @into, @own, @now, @now)",
                    ("@k", KindName(request.Kind)), ("@sp", request.SourcePath), ("@sh", sha256), ("@sz", size), ("@mt", mtimeMs),
                    ("@st", request.Staging ? 1 : 0), ("@rm", request.RemoveSourceAfterPublish ? 1 : 0), ("@tp", target),
                    ("@ps", request.ProvenanceSourceId), ("@pu", request.ProvenanceUrl), ("@ht", request.Hints?.Title),
                    ("@ha", request.Hints?.Artist), ("@hl", request.Hints?.Album), ("@hn", request.Hints?.TrackNumber), ("@hy", request.Hints?.Year), ("@haa", request.Hints?.AlbumArtist),
                    ("@edition", request.Hints?.Edition is { } edition ? JsonSerializer.Serialize(edition, TagEditJson.Default.TagEdit) : null),
                    ("@cover", request.Hints?.Cover is { } cover ? JsonSerializer.Serialize(cover, DownloadJson.Default.CoverSource) : null),
                    ("@releaseSource", request.Hints?.ReleaseSourceKey), ("@into", request.IntoFileId), ("@own", request.IsOwnTrack ? 1 : 0), ("@now", now));
                return Load(c, id)!;
            }
            catch
            {
                Release(target);
                throw;
            }
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Records a job for content that is already in the collection: it is <see cref="PublishState.Published"/> at once.
    /// </summary>
    /// <param name="request">
    /// The file.
    /// </param>
    /// <param name="sha256">
    /// SHA-256 of the source.
    /// </param>
    /// <param name="size">
    /// Size of the source.
    /// </param>
    /// <param name="mtimeMs">
    /// Modification time of the source.
    /// </param>
    /// <param name="existingFileId">
    /// The published file with the same content.
    /// </param>
    /// <param name="existingPath">
    /// Path of that file.
    /// </param>
    /// <param name="editionTags">
    /// The edition metadata for the additional track linked to the file.
    /// </param>
    /// <returns>
    /// The published job; its staging and source are still to be cleaned. <see langword="null"/> when the library has given up that file meanwhile.
    /// </returns>
    /// <remarks>
    /// When every track of the file is in the trash, they come back: the owner has just added the song again.
    /// </remarks>
    public async Task<PublishJob?> CreateDuplicateAsync(PublishRequest request, string sha256, long size, long? mtimeMs, long existingFileId, string existingPath,
        Library.Tags.TagSnapshot? editionTags = null)
    {
        await _writer.Ready.ConfigureAwait(false);
        var now = Now();
        return await _writer.ExecuteAsync(c =>
        {
            // The emptying of the trash is a transaction of this writer too: either it was here first, or it finds the track in the library again.
            if (c.Scalar<long>($"SELECT EXISTS (SELECT 1 FROM file f WHERE f.id = @f AND f.path = @p AND {Holds})",
                ("@f", existingFileId), ("@p", existingPath), ("@s", sha256)) == 0)
            {
                return null;
            }

            var id = c.Insert(
                "INSERT INTO publish_job (kind, source_path, source_sha256, source_size, source_mtime, staging, remove_source_after_publish, target_path, state, " +
                "media_scanned, file_id, provenance_source_id, provenance_url, created_at, updated_at) VALUES (@k, @sp, @sh, @sz, @mt, @st, @rm, @tp, 'published', 1, @fi, @ps, @pu, @now, @now)",
                ("@k", KindName(request.Kind)), ("@sp", request.SourcePath), ("@sh", sha256), ("@sz", size), ("@mt", mtimeMs),
                ("@st", request.Staging ? 1 : 0), ("@rm", request.RemoveSourceAfterPublish ? 1 : 0), ("@tp", existingPath),
                ("@fi", existingFileId), ("@ps", request.ProvenanceSourceId), ("@pu", request.ProvenanceUrl), ("@now", now));
            if (request.Kind == PublishKind.Download && request.ProvenanceSourceId is { Length: > 0 } sourceId)
            {
                // The same bytes from another source: the file gets this origin too, so the next request for it finds the track.
                c.Execute(
                    """
                    INSERT INTO provenance (file_id, source, source_id, url, fetched_at)
                    SELECT @f, 'download', @sid, @url, @now
                    WHERE NOT EXISTS (SELECT 1 FROM provenance WHERE file_id = @f AND source = 'download' AND source_id = @sid)
                    """,
                    ("@f", existingFileId), ("@sid", sourceId), ("@url", request.ProvenanceUrl), ("@now", now));
            }

            var job = Load(c, id)!;
            if (editionTags is not null)
            {
                var track = Library.Indexing.LibraryIndexer.AttachEditionCopy(c, existingFileId, existingPath, editionTags, now,
                    request.Hints?.ReleaseKeyFor(editionTags));
                var cover = request.Hints?.Cover;
                var hash = AlbumCoverPublisher.AttachDownloadArtwork(c, track, cover, _files) ? cover?.Image.Sha256 : null;
                c.Execute("UPDATE publish_job SET edition_track_id=@track WHERE id=@id", ("@track", track), ("@id", id));
                job = Load(c, id)! with { EditionTrackId = track, AttachedArtworkHash = hash };
            }

            return job with
            {
                RestoredTracks = c.Query(
                    """
                    UPDATE track SET state = 'active', trashed_at = NULL
                    WHERE state = 'trashed' AND id IN (SELECT track_id FROM track_file WHERE file_id = @f)
                        AND NOT EXISTS (SELECT 1 FROM track_file tf JOIN track t ON t.id = tf.track_id WHERE tf.file_id = @f AND t.state = 'active')
                    RETURNING id
                    """, r => r.GetInt64(0), ("@f", existingFileId)),
            };
        }).ConfigureAwait(false);
    }

    // A file of the library with the hash @s that a track, also one in the trash, still has.
    internal const string Holds = """
        f.sha256 = @s AND f.publish_state = 'published'
            AND EXISTS (SELECT 1 FROM track_file tf JOIN track t ON t.id = tf.track_id WHERE tf.file_id = f.id AND t.state <> 'deleted')
        """;

    /// <summary>
    /// Finds the published files with the given content.
    /// </summary>
    /// <param name="sha256">
    /// SHA-256 of the content.
    /// </param>
    /// <returns>
    /// ID and path of each, the ones of tracks outside the trash first. Nothing here says that the files can be reached.
    /// </returns>
    public async Task<IReadOnlyList<(long FileId, string Path)>> FindPublishedFilesAsync(string sha256)
    {
        await _writer.Ready.ConfigureAwait(false);
        return await _writer.Database.ReadAsync(c => c.Query(
            $"""
            SELECT f.id, f.path FROM file f WHERE {Holds}
            ORDER BY EXISTS (SELECT 1 FROM track_file tf JOIN track t ON t.id = tf.track_id WHERE tf.file_id = f.id AND t.state = 'active') DESC, f.id
            """,
            r => (r.GetInt64(0), r.GetString(1)),
            ("@s", sha256))).ConfigureAwait(false);
    }

    /// <summary>
    /// Links a track to an existing file; the file becomes the track's primary file when the track has none.
    /// </summary>
    /// <param name="trackId">
    /// The track.
    /// </param>
    /// <param name="fileId">
    /// The file.
    /// </param>
    /// <returns>
    /// A task that completes after the commit.
    /// </returns>
    public Task LinkTrackAsync(long trackId, long fileId)
    {
        return _writer.ExecuteAsync(c => LinkTrack(c, trackId, fileId));
    }

    /// <summary>
    /// Reads one job.
    /// </summary>
    /// <param name="id">
    /// Job ID.
    /// </param>
    /// <returns>
    /// The job, or <see langword="null"/>.
    /// </returns>
    public async Task<PublishJob?> GetAsync(long id)
    {
        await _writer.Ready.ConfigureAwait(false);
        return await _writer.Database.ReadAsync(c => Load(c, id)).ConfigureAwait(false);
    }

    /// <summary>
    /// Jobs that have not reached <see cref="PublishState.Published"/> or <see cref="PublishState.Failed"/>.
    /// </summary>
    /// <param name="cancellationToken">
    /// Cancels the read.
    /// </param>
    /// <returns>
    /// The jobs in the order they were created.
    /// </returns>
    public async Task<IReadOnlyList<PublishJob>> GetUnfinishedAsync(CancellationToken cancellationToken = default)
    {
        await _writer.Ready.ConfigureAwait(false);
        return await _writer.Database.ReadAsync(
            c => (IReadOnlyList<PublishJob>)c.Query($"SELECT {Columns} FROM publish_job WHERE state IN {Unfinished} ORDER BY id", Map),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Published jobs whose staging, moved source or media index notification may still be pending.
    /// </summary>
    /// <param name="cancellationToken">
    /// Cancels the read.
    /// </param>
    /// <returns>
    /// The jobs in the order they were created.
    /// </returns>
    public async Task<IReadOnlyList<PublishJob>> GetUncleanAsync(CancellationToken cancellationToken = default)
    {
        await _writer.Ready.ConfigureAwait(false);
        return await _writer.Database.ReadAsync(
            c => (IReadOnlyList<PublishJob>)c.Query($"SELECT {Columns} FROM publish_job WHERE state = 'published' AND (cleaned = 0 OR media_scanned = 0) ORDER BY id", Map),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Failed jobs of a kind that can be retried by the owner («Повторить»).
    /// </summary>
    /// <returns>
    /// The failed jobs in the order they were created.
    /// </returns>
    public async Task<IReadOnlyList<PublishJob>> GetFailedAsync()
    {
        await _writer.Ready.ConfigureAwait(false);
        return await _writer.Database.ReadAsync(
            c => (IReadOnlyList<PublishJob>)c.Query($"SELECT {Columns} FROM publish_job WHERE state = 'failed' ORDER BY id", Map)).ConfigureAwait(false);
    }

    /// <summary>
    /// Changes the state of a job.
    /// </summary>
    /// <param name="id">
    /// Job ID.
    /// </param>
    /// <param name="state">
    /// The new state.
    /// </param>
    /// <param name="partSha256">
    /// Hash of <c>.part</c> to record (with <see cref="PublishState.Copied"/>).
    /// </param>
    /// <param name="errorCode">
    /// Error of a <see cref="PublishState.Failed"/> job.
    /// </param>
    /// <returns>
    /// A task that completes after the commit.
    /// </returns>
    public async Task SetStateAsync(long id, PublishState state, string? partSha256 = null, string? errorCode = null)
    {
        var now = Now();
        var target = await _writer.ExecuteAsync(c =>
        {
            c.Execute(
                "UPDATE publish_job SET state = @s, part_sha256 = COALESCE(@h, part_sha256), error_code = @e, updated_at = @now WHERE id = @id",
                ("@s", StateName(state)), ("@h", partSha256), ("@e", errorCode), ("@now", now), ("@id", id));
            return c.Scalar<string>("SELECT target_path FROM publish_job WHERE id = @id", ("@id", id));
        }).ConfigureAwait(false);
        if (target is not null && state is PublishState.Published or PublishState.Failed)
        {
            Release(target);
        }
    }

    /// <summary>
    /// Moves a job to another reserved path (the planned one is occupied by a file the app does not know), keeping its state.
    /// </summary>
    /// <param name="job">
    /// The job.
    /// </param>
    /// <param name="directoryCorrectedTarget">
    /// The target with the actual directory spelling, when it differs from the original reservation.
    /// </param>
    /// <returns>
    /// The job with its new target path.
    /// </returns>
    public async Task<PublishJob> RereserveAsync(PublishJob job, string? directoryCorrectedTarget = null)
    {
        var now = Now();
        var updated = await _writer.ExecuteAsync(c =>
        {
            var target = LibraryLayout.NextFreePath(directoryCorrectedTarget ?? job.TargetPath, p => IsTaken(c, p, job.Id));
            Reserve(target);
            c.Execute("UPDATE publish_job SET target_path = @t, updated_at = @now WHERE id = @id", ("@t", target), ("@now", now), ("@id", job.Id));
            return Load(c, job.Id)!;
        }).ConfigureAwait(false);
        if (!string.Equals(updated.TargetPath, job.TargetPath, StringComparison.Ordinal))
        {
            Release(job.TargetPath);
        }

        return updated;
    }

    /// <summary>
    /// Takes the next free path for a job whose final path is occupied. Only this process knows of it: the row changes in
    /// <see cref="SetRenamedAsync"/>, when the file is there.
    /// </summary>
    /// <param name="job">
    /// The job.
    /// </param>
    /// <returns>
    /// The reserved path; the caller releases it when the job does not move there.
    /// </returns>
    internal Task<string> ReserveNextAsync(PublishJob job)
    {
        return _writer.ExecuteAsync(c =>
        {
            var target = LibraryLayout.NextFreePath(job.TargetPath, p => IsTaken(c, p, job.Id));
            _moving[target] = job.Id;
            Reserve(target);
            return target;
        });
    }

    /// <summary>
    /// Records that the <c>.part</c> of a job became its final file.
    /// </summary>
    /// <param name="job">
    /// The job.
    /// </param>
    /// <param name="target">
    /// Where the file is: the path of the job or one from <see cref="ReserveNextAsync"/>.
    /// </param>
    /// <returns>
    /// The job as it is now.
    /// </returns>
    internal async Task<PublishJob> SetRenamedAsync(PublishJob job, string target)
    {
        var now = Now();
        await _writer.ExecuteAsync(c => c.Execute(
            "UPDATE publish_job SET state = @s, target_path = @t, error_code = NULL, updated_at = @now WHERE id = @id",
            ("@s", StateName(PublishState.Renamed)), ("@t", target), ("@now", now), ("@id", job.Id))).ConfigureAwait(false);
        _moving.TryRemove(target, out _);
        if (target != job.TargetPath)
        {
            Release(job.TargetPath);
        }

        return job with { State = PublishState.Renamed, TargetPath = target };
    }

    /// <summary>
    /// Puts a failed job back to <see cref="PublishState.Copying"/> with a freshly reserved path («Повторить»).
    /// </summary>
    /// <param name="job">
    /// The failed job.
    /// </param>
    /// <returns>
    /// The job ready to be copied again.
    /// </returns>
    public async Task<PublishJob> ReopenAsync(PublishJob job)
    {
        var now = Now();
        return await _writer.ExecuteAsync(c =>
        {
            var target = LibraryLayout.NextFreePath(job.TargetPath, p => IsTaken(c, p, job.Id));
            Reserve(target);
            c.Execute(
                "UPDATE publish_job SET state = 'copying', error_code = NULL, part_sha256 = NULL, target_path = @t, updated_at = @now WHERE id = @id",
                ("@t", target), ("@now", now), ("@id", job.Id));
            return Load(c, job.Id)!;
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Records that the media index was told about the file.
    /// </summary>
    /// <param name="id">
    /// Job ID.
    /// </param>
    /// <returns>
    /// A task that completes after the commit.
    /// </returns>
    public Task MarkMediaScannedAsync(long id)
    {
        return _writer.ExecuteAsync(c => c.Execute("UPDATE publish_job SET media_scanned = 1 WHERE id = @id", ("@id", id)));
    }

    /// <summary>
    /// Records that staging and the moved source are dealt with.
    /// </summary>
    /// <param name="id">
    /// Job ID.
    /// </param>
    /// <returns>
    /// A task that completes after the commit.
    /// </returns>
    public Task MarkCleanedAsync(long id)
    {
        return _writer.ExecuteAsync(c => c.Execute("UPDATE publish_job SET cleaned = 1 WHERE id = @id", ("@id", id)));
    }

    /// <summary>
    /// Removes a job row (the source changed and waits for a new attempt).
    /// </summary>
    /// <param name="job">
    /// The job.
    /// </param>
    /// <returns>
    /// A task that completes after the commit.
    /// </returns>
    public async Task DeleteAsync(PublishJob job)
    {
        await _writer.ExecuteAsync(c => c.Execute("DELETE FROM publish_job WHERE id = @id", ("@id", job.Id))).ConfigureAwait(false);
        Release(job.TargetPath);
    }

    internal static void LinkTrack(SqliteConnection c, long trackId, long fileId)
    {
        c.Execute(
            "INSERT OR IGNORE INTO track_file (track_id, file_id, is_primary) " +
            "VALUES (@t, @f, NOT EXISTS (SELECT 1 FROM track_file WHERE track_id = @t AND is_primary = 1))",
            ("@t", trackId), ("@f", fileId));
    }

    private bool IsTaken(SqliteConnection c, string path, long? ownJobId)
    {
        if (_moving.TryGetValue(path, out var mover) && mover != ownJobId)
        {
            return true;
        }

        if (c.Scalar<long>("SELECT COUNT(*) FROM file WHERE path = @p", ("@p", path)) > 0)
        {
            return true;
        }

        // A storage that ignores the case of letters gives two such names one temporary file. SQLite compares only Latin letters without case.
        if (c.Query(
                $"""
                SELECT target_path FROM publish_job WHERE state IN {Unfinished} AND id <> @id
                UNION ALL SELECT target_path FROM file_swap WHERE target_path IS NOT NULL AND state IN ('pending', 'cancelled')
                """,
                r => r.GetString(0), ("@id", ownJobId ?? 0)).Exists(taken => string.Equals(taken, path, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        // The name of the temporary file has to be free too, unless it is the job's own.
        return FileSwapService.ReservesPath(c, path) || _files.FileExists(path)
            || _files.FileExists(PublishJob.PartPathOf(path))
                && (ownJobId is null || c.Scalar<string>("SELECT target_path FROM publish_job WHERE id = @id", ("@id", ownJobId)) != path);
    }

    private void Reserve(string target)
    {
        _reserved[target] = 0;
        _reserved[PublishJob.PartPathOf(target)] = 0;
    }

    internal void Release(string target)
    {
        _moving.TryRemove(target, out _);
        _reserved.TryRemove(target, out _);
        _reserved.TryRemove(PublishJob.PartPathOf(target), out _);
    }

    private long Now()
    {
        return _time.GetUtcNow().ToUnixTimeMilliseconds();
    }

    private static PublishJob? Load(SqliteConnection c, long id)
    {
        var rows = c.Query($"SELECT {Columns} FROM publish_job WHERE id = @id", Map, ("@id", id));
        return rows.Count == 0 ? null : rows[0];
    }

    private static PublishJob Map(SqliteDataReader r)
    {
        return new PublishJob(
            r.GetInt64(0),
            ParseKind(r.GetString(1)),
            r.GetString(2),
            r.GetString(3),
            r.GetInt64(4),
            r.GetInt64OrNull(5),
            r.GetInt64(6) == 1,
            r.GetInt64(7) == 1,
            r.GetString(8),
            r.GetStringOrNull(9),
            ParseState(r.GetString(10)),
            r.GetStringOrNull(11),
            r.GetInt64(12) == 1,
            r.GetInt64(13) == 1,
            r.GetInt64OrNull(14),
            r.GetStringOrNull(15),
            r.GetStringOrNull(16))
        {
            IntoFileId = r.GetInt64OrNull(26),
            IsOwnTrack = r.GetBoolean(27),
            Hints = r.IsDBNull(17) && r.IsDBNull(18) && r.IsDBNull(19) && r.IsDBNull(20)
                && r.IsDBNull(21) && r.IsDBNull(22) && r.IsDBNull(23) && r.IsDBNull(24) && r.IsDBNull(25)
                ? null
                : new TagHints(r.GetStringOrNull(17), r.GetStringOrNull(18), r.GetStringOrNull(19), r.GetInt32OrNull(20), r.GetInt32OrNull(21), r.GetStringOrNull(22))
                {
                    Edition = r.GetStringOrNull(23) is { } json ? JsonSerializer.Deserialize(json, TagEditJson.Default.TagEdit) : null,
                    Cover = r.GetStringOrNull(24) is { } cover ? JsonSerializer.Deserialize(cover, DownloadJson.Default.CoverSource) : null,
                    ReleaseSourceKey = r.GetStringOrNull(25),
                },
        };
    }

    internal static string KindName(PublishKind kind)
    {
        return kind switch
        {
            PublishKind.Share => "share",
            PublishKind.Picker => "picker",
            PublishKind.Inbox => "inbox",
            PublishKind.Move => "move",
            PublishKind.Copy => "copy",
            _ => "download",
        };
    }

    private static PublishKind ParseKind(string name)
    {
        return name switch
        {
            "share" => PublishKind.Share,
            "picker" => PublishKind.Picker,
            "inbox" => PublishKind.Inbox,
            "move" => PublishKind.Move,
            "copy" => PublishKind.Copy,
            _ => PublishKind.Download,
        };
    }

    internal static string StateName(PublishState state)
    {
        return state switch
        {
            PublishState.Copying => "copying",
            PublishState.Copied => "copied",
            PublishState.Renamed => "renamed",
            PublishState.Published => "published",
            _ => "failed",
        };
    }

    private static PublishState ParseState(string name)
    {
        return name switch
        {
            "copying" => PublishState.Copying,
            "copied" => PublishState.Copied,
            "renamed" => PublishState.Renamed,
            "published" => PublishState.Published,
            _ => PublishState.Failed,
        };
    }
}
