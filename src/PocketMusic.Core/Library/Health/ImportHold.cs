using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Import;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Text;

namespace PocketMusic.Core.Library.Health;

/// <summary>
/// What the owner chose for the files of a batch that wait as better copies.
/// </summary>
/// <param name="Replaced">
/// Tracks whose file was replaced.
/// </param>
/// <param name="Added">
/// Files added as new tracks.
/// </param>
/// <param name="Failed">
/// Groups the journal did not apply (a track changed since).
/// </param>
public sealed record ImportChoiceResult(int Replaced, int Added, int Failed)
{
    /// <summary>
    /// The replacements done, for «Отменить».
    /// </summary>
    public IReadOnlyList<long> Swaps { get; init; } = [];
}

/// <summary>
/// A sent file as a candidate of replacement: before the publication of an import the file is matched to the library by its tags, a
/// file that improves a track («выигрыш» or «исправление источника») waits in its own staging, the logical replace journal checks it
/// on the phone, and the owner chooses «Заменить копиями лучше (N)», «Добавить как новые» or «Решить позже». An album sent whole is
/// replaced whole. Without a choice the journal adds the files as new tracks after 30 days.
/// </summary>
public sealed class ImportHold(LibraryDbWriter writer, FileSwapService swaps, TagReader tags, IPublishFileSystem files, IAppDirectories directories,
    TimeProvider time, ILogger<ImportHold> logger, ReplacementRejections rejections, QualitySettings? quality = null) : IImportCandidates
{
    /// <inheritdoc />
    public async Task<bool> HoldAsync(ImportItem item, CancellationToken token)
    {
        await writer.Ready.ConfigureAwait(false);
        var held = await writer.Database.ReadAsync(c => c.Query(
            "SELECT staging_path, released FROM import_hold WHERE item_id = @i",
            r => (Path: r.GetString(0), Released: r.GetBoolean(1)), ("@i", item.Id)).FirstOrDefault(), token).ConfigureAwait(false);
        if (held.Path is not null)
        {
            if (held.Released)
            {
                return false;
            }

            // A kill between the row and the move: the move is done again.
            if (!files.FileExists(held.Path) && files.FileExists(item.SourcePath))
            {
                Move(item.SourcePath, held.Path);
            }

            return true;
        }

        if (await MatchAsync(item.SourcePath, token).ConfigureAwait(false) is not { } target)
        {
            return false;
        }

        var path = Path.Combine(directories.StagingDirectory, "import-hold", item.Id.ToString(CultureInfo.InvariantCulture),
            Path.GetFileName(item.SourcePath));
        await writer.ExecuteAsync(c => c.Execute(
            """
            INSERT INTO import_hold (item_id, batch_id, track_id, expected_file_id, expected_sha256, staging_path, released, created_at)
            VALUES (@i, @b, @t, @f, @s, @p, 0, @now)
            """,
            ("@i", item.Id), ("@b", item.BatchId), ("@t", target.TrackId), ("@f", target.FileId), ("@s", target.Sha256), ("@p", path),
            ("@now", time.GetUtcNow().ToUnixTimeMilliseconds())), token).ConfigureAwait(false);
        Move(item.SourcePath, path);
        logger.LogInformation("Import item {Item} is a better copy of track {Track}; it waits for the owner.", item.Id, target.TrackId);
        return true;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<(long ItemId, string Path)>> SubmitAsync(long batchId, CancellationToken token)
    {
        await writer.Ready.ConfigureAwait(false);

        // The held path is the identity of a submission: a kill after the journal took the files and before their rows heard of it
        // leaves journal rows that name the path, and the submission adopts them instead of handing the files over again.
        await writer.ExecuteAsync(c => c.Execute(
            """
            UPDATE import_hold SET swap_id = (SELECT coalesce(s.parent_id, s.id) FROM file_swap s WHERE s.staging_path = import_hold.staging_path)
            WHERE batch_id = @b AND swap_id IS NULL AND released = 0
              AND EXISTS (SELECT 1 FROM file_swap s WHERE s.staging_path = import_hold.staging_path)
            """, ("@b", batchId)), token).ConfigureAwait(false);
        var open = await writer.Database.ReadAsync(c => c.Query(
            """
            SELECT h.item_id, h.track_id, h.expected_file_id, h.expected_sha256, h.staging_path, t.release_id
            FROM import_hold h LEFT JOIN track t ON t.id = h.track_id
            WHERE h.batch_id = @b AND h.swap_id IS NULL AND h.released = 0 ORDER BY h.item_id
            """,
            r => new Held(r.GetInt64(0), r.GetInt64(1), new FileSwapVersion(r.GetInt64(2), r.GetString(3)), r.GetString(4), r.GetInt64OrNull(5)),
            ("@b", batchId)), token).ConfigureAwait(false);
        var released = new List<(long, string)>();
        foreach (var release in open.GroupBy(row => row.ReleaseId))
        {
            var rows = release.ToList();
            // The journal takes a track once: a second file of a track is a decision of its own beside the album.
            var files = rows.DistinctBy(row => row.TrackId).ToList();
            var whole = release.Key is { } album && files.Count > 1 && AlbumReplacement.IsComplete(
                await writer.Database.ReadAsync(c => c.Query("SELECT id FROM track WHERE release_id = @r AND +state = 'active'", r => r.GetInt64(0),
                    ("@r", album)), token).ConfigureAwait(false),
                files.Select(row => row.TrackId).ToList());
            if (whole)
            {
                rows = [.. await SubmitGroupAsync(files, released, token).ConfigureAwait(false), .. rows.Except(files)];
            }

            foreach (var row in rows)
            {
                await SubmitGroupAsync([row], released, token).ConfigureAwait(false);
            }
        }

        return released;
    }

    /// <inheritdoc />
    public Task<int> WaitingAsync(long batchId) => writer.Database.ReadAsync(c => (int)c.Scalar<long>(
        """
        SELECT count(DISTINCT h.track_id) FROM import_hold h JOIN file_swap s ON s.id = h.swap_id
        WHERE h.batch_id = @b AND h.released = 0 AND s.state = 'review'
        """, ("@b", batchId)));

    /// <summary>
    /// The replacements of a batch that wait for the owner.
    /// </summary>
    /// <param name="batchId">
    /// The batch.
    /// </param>
    /// <returns>
    /// The rows of the journal.
    /// </returns>
    public Task<IReadOnlyList<long>> ReviewsAsync(long batchId) => writer.Database.ReadAsync<IReadOnlyList<long>>(c => c.Query(
        """
        SELECT DISTINCT s.id FROM import_hold h JOIN file_swap s ON s.id = h.swap_id
        WHERE h.batch_id = @b AND h.released = 0 AND s.state = 'review' ORDER BY s.id
        """, r => r.GetInt64(0), ("@b", batchId)));

    /// <summary>
    /// «Заменить копиями лучше (N)» or «Добавить как новые» for every file of a batch that waits.
    /// </summary>
    /// <param name="batchId">
    /// The batch.
    /// </param>
    /// <param name="replace">
    /// <see langword="true"/> to replace, <see langword="false"/> to add the files as new tracks.
    /// </param>
    /// <param name="token">
    /// Stops the work.
    /// </param>
    /// <returns>
    /// What was done.
    /// </returns>
    public async Task<ImportChoiceResult> ChooseAsync(long batchId, bool replace, CancellationToken token = default)
    {
        int replaced = 0, added = 0, failed = 0;
        var switched = new List<long>();
        var taken = new HashSet<long>();
        foreach (var id in await ReviewsAsync(batchId).ConfigureAwait(false))
        {
            var tracks = await writer.Database.ReadAsync(c => c.Query("SELECT track_id FROM import_hold WHERE swap_id = @s", r => r.GetInt64(0), ("@s", id)),
                token).ConfigureAwait(false);
            if (replace)
            {
                // A second file of a track that is just getting the first one goes on waiting, also when the first one could not be put in
                // place yet: it would change the track under a replacement that still waits for space or access.
                if (taken.Overlaps(tracks))
                {
                    continue;
                }

                taken.UnionWith(tracks);
            }

            if (!replace)
            {
                // The owner refused the files as replacements of their tracks: the same file sent again is published at once.
                await writer.ExecuteAsync(c =>
                {
                    foreach (var (track, expected, sha) in c.Query(
                        """
                        SELECT track_id, expected_file_id, expected_sha256, new_sha256 FROM file_swap
                        WHERE (id = @g OR parent_id = @g) AND track_id IS NOT NULL AND new_sha256 IS NOT NULL
                        """,
                        r => (r.GetInt64(0), new FileSwapVersion(r.GetInt64(1), r.GetString(2)), r.GetString(3)), ("@g", id)))
                    {
                        rejections.Record(c, CandidateRef.FromFile(sha), track, expected, RejectionReason.Owner);
                    }
                }, token).ConfigureAwait(false);
            }

            var result = replace ? await ApproveAsync(id, token).ConfigureAwait(false) ?? new FileSwapResult(id, "unavailable")
                : await swaps.AddReviewAsNewAsync(id, token).ConfigureAwait(false);
            if (result.AddedAsNew)
            {
                added += tracks.Count;
            }
            else if (result.Switched)
            {
                replaced += tracks.Count;
                switched.Add(result.Id);
            }
            else
            {
                failed++;
            }
        }

        logger.LogInformation("Batch {Batch}: {Replaced} replaced, {Added} added as new, {Failed} not applied.", batchId, replaced, added, failed);
        return new ImportChoiceResult(replaced, added, failed) { Swaps = switched };
    }

    /// <summary>
    /// «Отменить» of «Заменить копиями лучше»: every replacement of the choice is undone.
    /// </summary>
    /// <param name="swapIds">
    /// The replacements (<see cref="ImportChoiceResult.Swaps"/>).
    /// </param>
    /// <returns>
    /// Whether every one was undone.
    /// </returns>
    public async Task<bool> UndoAsync(IReadOnlyList<long> swapIds)
    {
        var all = true;
        foreach (var id in swapIds)
        {
            all &= (await swaps.UndoAsync(id).ConfigureAwait(false)).Switched;
        }

        return all;
    }

    /// <summary>
    /// «Заменить» of one waiting replacement, wherever the owner presses it. When a track has another file by now (its other copy of the same
    /// import, or a change the owner has already been told about), the sent file is weighed against that file and takes its place only when it
    /// is better still; otherwise it waits on and can be added as a new track.
    /// </summary>
    /// <param name="id">
    /// The replacement in the journal.
    /// </param>
    /// <param name="token">
    /// Stops the work.
    /// </param>
    /// <returns>
    /// What the journal did, or <see langword="null"/> when the files are not held here.
    /// </returns>
    public async Task<FileSwapResult?> ApproveAsync(long id, CancellationToken token = default)
    {
        var told = (await swaps.GetStatusAsync(id, token).ConfigureAwait(false))?.Reason == FileSwapService.Changed;
        var rows = await writer.Database.ReadAsync(c => c.Query(
            """
            SELECT h.track_id, h.staging_path, EXISTS (SELECT 1 FROM import_hold o JOIN file_swap s ON s.id = o.swap_id
                WHERE o.batch_id = h.batch_id AND o.track_id = h.track_id AND o.swap_id <> h.swap_id AND s.state IN ('switched', 'retired', 'done'))
            FROM import_hold h WHERE h.swap_id = @s
            """,
            r => (Track: BetterCopySearch.ReadTrack(c, r.GetInt64(0)), Path: r.GetString(1), Replaced: r.GetBoolean(2)), ("@s", id)), token)
            .ConfigureAwait(false);
        if (rows.Count == 0)
        {
            return null;
        }

        var result = await swaps.ApproveReviewAsync(id, token: token).ConfigureAwait(false);
        if (result is not { State: "review", Reason: FileSwapService.Changed })
        {
            return result;
        }

        var goal = quality?.Goal ?? QualityGoal.Standard;
        if (rows.Any(row => !(told || row.Replaced) || row.Track is not { Sha256: not null } track || !files.FileExists(row.Path) || !Better(track, row.Path)))
        {
            return result;
        }

        return await swaps.ApproveReviewAsync(id, rows.ToDictionary(row => row.Track!.TrackId, row => new FileSwapVersion(row.Track!.FileId, row.Track.Sha256!)),
            token).ConfigureAwait(false);

        bool Better(TrackCopyFacts track, string path)
        {
            var sniff = tags.Sniff(path);
            return Improves(track.Quality, Offered(path, sniff.Codec, tags.Read(path, sniff, withArtwork: false)), goal);
        }
    }

    // Submits one request: a group, or a single track. A group with another recording in it is taken apart: that file is released and
    // the others are returned to be submitted one by one.
    private async Task<List<Held>> SubmitGroupAsync(IReadOnlyList<Held> rows, List<(long, string)> released, CancellationToken token)
    {
        var request = new FileSwapRequest(FileSwapKind.Import, rows.Select(row => new FileSwapCandidate(row.TrackId, row.Expected, row.Path, NeedsReview: true))
            .ToList());
        FileSwapResult result;
        try
        {
            result = await swaps.ReplaceAsync(request, token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            logger.LogWarning(exception, "Held import files could not be handed to the journal; they are published as new tracks.");
            await ReleaseAsync(rows, released, token).ConfigureAwait(false);
            return [];
        }

        if (result.State == "review")
        {
            await writer.ExecuteAsync(c =>
            {
                foreach (var row in rows)
                {
                    c.Execute("UPDATE import_hold SET swap_id = @s WHERE item_id = @i", ("@s", result.Id), ("@i", row.ItemId));
                }
            }, token).ConfigureAwait(false);
            return [];
        }

        if (result.Reason == FileSwapService.DifferentRecording && rows.Count > 1 && result.TrackPosition is { } position)
        {
            await ReleaseAsync([rows[position - 1]], released, token, refused: true).ConfigureAwait(false);
            return rows.Where((_, index) => index != position - 1).ToList();
        }

        // Another recording, a track changed since, or a file that is not audio: the file is the owner's and becomes a new track.
        logger.LogInformation("Held import files are released ({Reason}).", result.Reason);
        await ReleaseAsync(rows, released, token, refused: result.Reason == FileSwapService.DifferentRecording).ConfigureAwait(false);
        return [];
    }

    // The release and the return of the file to the queue commit together: a kill between them would leave a file nobody publishes.
    // A file the check found to be another recording is refused by its SHA-256 for the version of the track, with the release: the same
    // file sent again is published at once instead of being held and checked again.
    private async Task ReleaseAsync(IReadOnlyList<Held> rows, List<(long, string)> released, CancellationToken token, bool refused = false)
    {
        var existing = rows.Where(row => files.FileExists(row.Path)).ToList();
        var hashes = refused ? existing.ToDictionary(row => row.ItemId, row => files.ComputeSha256(row.Path)) : [];
        await writer.ExecuteAsync(c =>
        {
            foreach (var row in rows)
            {
                c.Execute("UPDATE import_hold SET released = 1 WHERE item_id = @i", ("@i", row.ItemId));
                if (hashes.TryGetValue(row.ItemId, out var sha))
                {
                    rejections.Record(c, CandidateRef.FromFile(sha), row.TrackId, row.Expected, RejectionReason.DifferentRecording,
                        BetterCopySearch.VerifierVersion);
                }
            }

            foreach (var row in existing)
            {
                ImportStore.Requeue(c, row.ItemId, row.Path);
            }
        }, token).ConfigureAwait(false);
        released.AddRange(existing.Select(row => (row.ItemId, row.Path)));
    }

    private void Move(string from, string to)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        File.Move(from, to, overwrite: true);
    }

    // The one track of the library the file is a better copy of, or nothing: an unknown file, several tracks that fit, or no gain.
    private async Task<Target?> MatchAsync(string path, CancellationToken token)
    {
        var sniff = tags.Sniff(path);
        if (sniff.Status != SniffStatus.Supported)
        {
            return null;
        }

        var read = tags.Read(path, sniff, withArtwork: false);
        if (string.IsNullOrWhiteSpace(read.Title))
        {
            return null;
        }

        var found = await writer.Database.ReadAsync(c => Candidates(c, read), token).ConfigureAwait(false);
        if (found.Count != 1)
        {
            return null;
        }

        var track = found[0];
        var sha = files.ComputeSha256(path);
        if (track.Sha256 == sha
            || (await rejections.RejectedAsync(track.TrackId, [CandidateRef.FromFile(sha)], BetterCopySearch.VerifierVersion).ConfigureAwait(false)).Count > 0)
        {
            // The same file, or a file refused for this version of the track: it is published as before.
            return null;
        }

        return Improves(track.Quality, Offered(path, sniff.Codec, read), quality?.Goal ?? QualityGoal.Standard)
            && track.Sha256 is { } current
            ? new Target(track.TrackId, track.FileId, current)
            : null;
    }

    // What a sent file offers, measured.
    private static QualityFacts Offered(string path, string codec, TagSnapshot read)
    {
        var size = new FileInfo(path).Length;
        double? kbps = read.Bitrate is > 0 and var bitrate ? bitrate : read.DurationMs is > 0 and var ms ? size * 8.0 / ms : null;
        return new QualityFacts(codec, kbps)
        {
            Evidence = QualityEvidence.Measured, SizeBytes = size, LinkedAlbumTrack = !string.IsNullOrWhiteSpace(read.Album),
        };
    }

    /// <summary>
    /// Tells whether a sent file improves a track: «выигрыш», or «исправление источника» (a file of an album for the sound of a clip).
    /// </summary>
    /// <param name="current">
    /// The quality of the track's file.
    /// </param>
    /// <param name="offered">
    /// The quality of the sent file, measured.
    /// </param>
    /// <param name="goal">
    /// «Достаточное качество» of the owner.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the file waits for the owner instead of being published.
    /// </returns>
    internal static bool Improves(QualityFacts current, QualityFacts offered, QualityGoal goal = QualityGoal.Standard) =>
        Replacement.Decide(current, offered, goal).Outcome is ReplacementOutcome.Gain or ReplacementOutcome.SourceFix;

    // The tracks of the library the tags name: the recording ID, the ISRC, or the title with an artist and the duration.
    private static IReadOnlyList<TrackCopyFacts> Candidates(SqliteConnection c, TagSnapshot read)
    {
        IReadOnlyList<long> ids = read.RecordingMbid is { Length: > 0 } mbid
            ? c.Query("SELECT t.id FROM track t JOIN recording r ON r.id = t.recording_id WHERE r.mbid = @m AND t.state = 'active'",
                r => r.GetInt64(0), ("@m", mbid))
            : read.Isrc is { Length: > 0 } isrc
                ? c.Query("SELECT t.id FROM track t JOIN recording r ON r.id = t.recording_id WHERE r.isrc = @i AND t.state = 'active'",
                    r => r.GetInt64(0), ("@i", isrc))
                : [];
        if (ids.Count == 0)
        {
            ids = c.Query("SELECT id FROM track WHERE title_norm = @t AND state = 'active'", r => r.GetInt64(0),
                ("@t", NameNormalizer.Normalize(read.Title!)));
        }

        return ids.Select(id => BetterCopySearch.ReadTrack(c, id)).OfType<TrackCopyFacts>()
            .Where(track => RecordingMatcher.TitleSimilarity(track.Title, read.Title!) >= RecordingClusterer.TitleThreshold)
            .Where(track => track.Artists.Count == 0 || read.Artists.Count == 0
                || RecordingMatcher.ArtistSimilarity(track.Artists, read.Artists) >= RecordingClusterer.ArtistThreshold)
            .Where(track => track.DurationMs is not { } wanted || read.DurationMs is not { } duration
                || Math.Abs(wanted - duration) <= CollectionMatcher.DurationToleranceMs)
            .ToList();
    }

    private sealed record Held(long ItemId, long TrackId, FileSwapVersion Expected, string Path, long? ReleaseId);

    private sealed record Target(long TrackId, long FileId, string Sha256);
}
