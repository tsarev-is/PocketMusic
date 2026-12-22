using Microsoft.Data.Sqlite;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library.Data;

namespace PocketMusic.Core.Acquisition;

public sealed partial class DownloadJobStore
{
    /// <summary>
    /// Queues a replacement candidate for an existing track: the job downloads into staging and hands the verified file to the
    /// logical replacement journal; it never adds a track. The expected version is checked here, before any network request.
    /// </summary>
    /// <param name="trackId">
    /// The track whose primary file the candidate may replace.
    /// </param>
    /// <param name="expected">
    /// The version of the primary file the decision was made against (<see cref="FileSwapService.GetVersionAsync"/>).
    /// </param>
    /// <param name="kind">
    /// The journal kind: <see cref="FileSwapKind.Manual"/>, or <see cref="FileSwapKind.Upgrade"/> together with
    /// <paramref name="grant"/>.
    /// </param>
    /// <param name="request">
    /// The source of the candidate (a track request).
    /// </param>
    /// <param name="created">
    /// Runs in the transaction that creates the job, so that what the caller keeps about it is there before the job can run.
    /// </param>
    /// <param name="token">
    /// Stops the wait for the writer.
    /// </param>
    /// <param name="grant">
    /// The number of the permission a candidate without a press of the owner is queued with; it must be the stored one.
    /// </param>
    /// <param name="operation">
    /// The operation of that permission: «Улучшение копий» unless it is told otherwise.
    /// </param>
    /// <param name="retired">
    /// Takes the candidates of the track this one replaces, once every check has passed: its upgrades, and for the press of the owner what
    /// waits for the night too. They end in the same transaction. <see langword="null"/> leaves them.
    /// </param>
    /// <param name="overtaken">
    /// Names further jobs this one takes the place of, asked where <paramref name="retired"/> is filled.
    /// </param>
    /// <returns>
    /// The job and whether it was created now; <see langword="null"/> when the track is gone or its primary file is no longer
    /// the expected version.
    /// </returns>
    public async Task<(long Id, bool Created)?> EnqueueReplacementAsync(long trackId, FileSwapVersion expected, FileSwapKind kind,
        DownloadRequest request, Action<SqliteConnection, long>? created = null, CancellationToken token = default, long? grant = null,
        string operation = UpgradeOperation, Func<SqliteConnection, bool>? guard = null, List<DownloadJob>? retired = null,
        Func<SqliteConnection, IReadOnlyList<long>>? overtaken = null)
    {
        // Repairs are queued by the damaged-file check. An upgrade is queued together with the privacy grant the journal verifies at
        // the switch.
        if (kind != FileSwapKind.Manual && (kind != FileSwapKind.Upgrade || grant is null))
            throw new ArgumentOutOfRangeException(nameof(kind), kind, "Only manual replacement candidates and upgrades with their grant are queued here.");
        if (request.Kind != DownloadKind.Track || request.Children is { Count: > 0 })
            throw new ArgumentException("A replacement candidate is one track.", nameof(request));
        await _writer.Ready.WaitAsync(token).ConfigureAwait(false);
        var target = new DownloadReplacement(trackId, expected, kind);
        var result = await _writer.ExecuteAsync<(long Id, bool Created)?>(c =>
        {
            // What the decision needs is asked first, so that the caller learns of its failure whatever else fails here: an album queued for
            // an offer stops whole when a file of it changed, not only the track whose file did.
            if (guard?.Invoke(c) == false) return null;
            // An unhashed primary file cannot confirm the version: the caller reads it again (FileSwapService.GetVersionAsync).
            if (TargetState(c, target) != ReplacementTargetState.Current) return null;
            if (grant is not null && c.Scalar<long>(
                "SELECT count(*) FROM operation_grant WHERE operation=@op AND enabled=1 AND grant_epoch=@epoch",
                ("@op", operation), ("@epoch", grant)) == 0) return null;
            if (retired is not null)
                retired.AddRange(Retire(c, trackId, night: grant is null, overtaken?.Invoke(c) ?? []));
            // One candidate at a time per track and version (file ID and bytes): a repeated request finds the unfinished job.
            // A candidate that waits for review in «Нужна проверка» is unfinished for this purpose too. An upgrade still on its way
            // never stands in for the copy the owner chose.
            if (c.Scalar<long?>("""
                SELECT id FROM download_job WHERE target_kind='replacement' AND target_track_id=@track AND expected_file_id=@file
                    AND expected_sha256=@sha AND superseded=0 AND (@upgrade OR swap_kind<>'upgrade' OR state='imported')
                    AND (state NOT IN ('imported','failed','cancelled') OR state='imported' AND reason=@waiting) ORDER BY id LIMIT 1
                """, ("@track", trackId), ("@file", expected.FileId), ("@sha", expected.Sha256),
                ("@upgrade", kind == FileSwapKind.Upgrade), ("@waiting", Snake(nameof(DownloadReason.AwaitingReview)))) is { } existing)
                return (existing, false);
            var names = c.Query("""
                SELECT coalesce(t.title_override,r.title), a.name, rel.title FROM track t JOIN recording r ON r.id=t.recording_id
                LEFT JOIN release rel ON rel.id=t.release_id
                LEFT JOIN artist a ON a.id=(SELECT ra.artist_id FROM recording_credit ra WHERE ra.recording_id=r.id ORDER BY ra.position LIMIT 1)
                WHERE t.id=@track
                """, r => (Title: r.GetString(0), Artist: r.GetStringOrNull(1), Album: r.GetStringOrNull(2)), ("@track", trackId)).Single();
            // The row names the track it is for: «Копия лучше для: <исполнитель> - <название>».
            var item = request.Item with { Title = names.Title, Artist = names.Artist ?? request.Item.Artist, Album = names.Album };
            // The copy that did not come before is told by its row until another one is tried.
            c.Execute("UPDATE download_job SET superseded=1 WHERE target_kind='replacement' AND target_track_id=@track AND state='cancelled' AND reason IN (@peer,@check)",
                ("@track", trackId), ("@peer", Snake(nameof(DownloadReason.PeerUnavailable))), ("@check", Snake(nameof(DownloadReason.VerificationFailed))));
            var id = Insert(c, request with { Item = item }, null, replacement: target);
            if (grant is not null)
                c.Execute("UPDATE download_job SET grant_epoch=@epoch WHERE id=@id", ("@epoch", grant), ("@id", id));
            created?.Invoke(c, id);
            return (id, true);
        }, token).ConfigureAwait(false);
        if (result is { Created: true } || retired is { Count: > 0 }) RaiseChanged();
        return result;
    }

    // Ends the candidates of a track nobody pressed for; one the replacement journal holds for the owner's review stays.
    private List<DownloadJob> Retire(SqliteConnection c, long trackId, bool night, IReadOnlyList<long> overtaken)
    {
        var open = c.Query(
            $"""
            SELECT id FROM download_job WHERE target_kind='replacement' AND target_track_id=@track AND state NOT IN ('imported','failed','cancelled')
                AND (swap_kind='upgrade' OR @night AND ({OpenAutoReplace} OR {OpenRecheck}))
                AND NOT EXISTS (SELECT 1 FROM file_swap s WHERE s.download_job_id=download_job.id AND s.state='review')
            ORDER BY id
            """, r => r.GetInt64(0), ("@track", trackId), ("@night", night));
        var ended = open.Union(overtaken).Select(id => CancelReplacement(c, id, DownloadReason.TargetRevoked, check: false)).OfType<DownloadJob>().ToList();
        if (!night)
            return ended;
        // An automatic album waits for its last track with this one downloaded already: without it the album, whole or not at all, ends too.
        var staged = c.Query(
            """
            SELECT d.id FROM better_copy_job b JOIN album_replacement a ON a.id=b.album_id JOIN download_job d ON d.id=b.job_id
            WHERE b.track_id=@track AND a.state='downloading' AND a.grant_epoch IS NOT NULL AND d.state='imported' AND d.reason=@waiting
            """, r => r.GetInt64(0), ("@track", trackId), ("@waiting", Snake(nameof(DownloadReason.AlbumWaiting))));
        foreach (var id in staged)
        {
            if (ApplyCore(c, id, DownloadTrigger.Reviewed, DownloadReason.TargetRevoked, j => j with { StagedFile = null, ErrorDetail = null })
                is { Accepted: true } transition)
                ended.Add(transition.Job);
        }

        return ended;
    }

    /// <summary>
    /// Checks the target of a replacement candidate against the library, without the network and without reading the file.
    /// </summary>
    /// <param name="job">
    /// The candidate.
    /// </param>
    /// <param name="token">
    /// Stops the read.
    /// </param>
    /// <returns>
    /// Whether the track still has the expected primary file.
    /// </returns>
    public async Task<ReplacementTargetState> GetTargetStateAsync(DownloadJob job, CancellationToken token = default)
    {
        if (job.Replacement is not { } target) return ReplacementTargetState.Current;
        await _writer.Ready.WaitAsync(token).ConfigureAwait(false);
        return await _writer.Database.ReadAsync(c => TargetState(c, target), token).ConfigureAwait(false);
    }

    /// <summary>
    /// Cancels a replacement candidate whose target is stale or was withdrawn, from whatever step it reached, as long as the
    /// journal has not taken its file: after that the journal's own check decides.
    /// </summary>
    /// <param name="id">
    /// The job.
    /// </param>
    /// <param name="reason">
    /// <see cref="DownloadReason.TargetChanged"/>, <see cref="DownloadReason.TargetRemoved"/> or
    /// <see cref="DownloadReason.TargetRevoked"/>.
    /// </param>
    /// <param name="check">
    /// Cancel only if the library still shows the stale target (the reason is checked again in the transaction).
    /// </param>
    /// <returns>
    /// The cancelled job, or <see langword="null"/> when it was not cancelled.
    /// </returns>
    internal async Task<DownloadJob?> CancelReplacementAsync(long id, DownloadReason reason, bool check = true)
    {
        var cancelled = await _writer.ExecuteAsync(c => CancelReplacement(c, id, reason, check)).ConfigureAwait(false);
        if (cancelled is not null) RaiseChanged();
        return cancelled;
    }

    private DownloadJob? CancelReplacement(SqliteConnection c, long id, DownloadReason reason, bool check)
    {
        // The journal decides once it has switched the file; a row that has not switched yet is cancelled with the job
        // (ApplyCore), and a row the journal itself cancelled for a stale version only ends the job.
        if (Load(c, id) is not { Replacement: { } target, IsFinished: false } job
            || c.Scalar<long>("""
                SELECT EXISTS(SELECT 1 FROM file_swap WHERE download_job_id=@id AND state NOT IN ('review','pending','cancelled','expired'))
                """, ("@id", id)) != 0)
            return null;
        if (check && ReasonOf(TargetState(c, target)) != reason) return null;
        // A verified candidate past the commit point of a new track is still in staging: it goes back to the queue, then stops.
        if (job.State is DownloadState.Publishing
            && ApplyCore(c, id, DownloadTrigger.Recover, DownloadReason.None, null, quiet: true) is not { Accepted: true })
            return null;
        return ApplyCore(c, id, DownloadTrigger.Cancel, reason, j => j with { StagedFile = null, StagedFrom = null, Speed = null })
            is { Accepted: true } transition ? transition.Job : null;
    }

    /// <summary>
    /// The unfinished replacement candidates of a track, for a withdrawal (<see cref="DownloadReason.TargetRevoked"/>).
    /// </summary>
    internal async Task<IReadOnlyList<long>> ReplacementsOfAsync(long trackId, CancellationToken token)
    {
        await _writer.Ready.WaitAsync(token).ConfigureAwait(false);
        return await _writer.Database.ReadAsync(c => c.Query("""
            SELECT id FROM download_job WHERE target_kind='replacement' AND target_track_id=@track AND superseded=0
                AND state NOT IN ('imported','failed','cancelled') ORDER BY id
            """, r => r.GetInt64(0), ("@track", trackId)), token).ConfigureAwait(false);
    }

    /// <summary>
    /// Updates the candidates that wait for the owner's review once their journal row is decided: «Заменено» when it switched
    /// the file, «Оставлен прежний файл» when it ended without a switch (kept, expired, or its track changed meanwhile).
    /// </summary>
    /// <param name="token">
    /// Stops the wait for the writer.
    /// </param>
    /// <returns>
    /// The jobs updated now.
    /// </returns>
    internal async Task<IReadOnlyList<DownloadJob>> SettleReviewsAsync(CancellationToken token = default)
    {
        await _writer.Ready.WaitAsync(token).ConfigureAwait(false);
        var settled = await _writer.ExecuteAsync<IReadOnlyList<DownloadJob>>(c =>
        {
            var done = new List<DownloadJob>();
            var waiting = c.Query("""
                SELECT d.id, s.state FROM download_job d LEFT JOIN file_swap s ON s.download_job_id=d.id AND s.parent_id IS NULL
                WHERE d.target_kind='replacement' AND d.state=@state AND d.reason=@reason
                """, r => (Id: r.GetInt64(0), Swap: r.GetStringOrNull(1)),
                ("@state", StateName(DownloadState.Imported)), ("@reason", Snake(nameof(DownloadReason.AwaitingReview))));
            foreach (var (id, swap) in waiting)
            {
                // The owner has not decided yet, or the switch they accepted is still under way.
                if (swap is "review" or "pending") continue;
                var reason = swap is "switched" or "retired" or "done" ? DownloadReason.ReviewReplaced : DownloadReason.ReviewKept;
                if (ApplyCore(c, id, DownloadTrigger.Reviewed, reason, j => j with { StagedFile = null, ErrorDetail = null })
                    is { Accepted: true } transition)
                    done.Add(transition.Job);
            }
            return done;
        }, token).ConfigureAwait(false);
        if (settled.Count > 0) RaiseChanged();
        return settled;
    }

    /// <summary>
    /// Ends the tracks of an album replaced whole once the album is decided: a track that waits in staging («Ждёт остальные треки
    /// альбома») shows the album's outcome, a track still downloading stops with it.
    /// </summary>
    /// <param name="ids">
    /// The jobs of the album's tracks.
    /// </param>
    /// <param name="reason">
    /// <see cref="DownloadReason.ReviewReplaced"/>, <see cref="DownloadReason.ReviewKept"/>, <see cref="DownloadReason.DifferentRecording"/>,
    /// <see cref="DownloadReason.TargetChanged"/> or <see cref="DownloadReason.AwaitingReview"/> while the album waits in «Нужна проверка».
    /// </param>
    /// <param name="also">
    /// What commits together with the rows (the end of the album itself).
    /// </param>
    /// <returns>
    /// A task that completes when the rows are updated.
    /// </returns>
    internal async Task SettleAlbumTracksAsync(IReadOnlyList<long> ids, DownloadReason reason, Action<SqliteConnection>? also = null)
    {
        await _writer.Ready.ConfigureAwait(false);
        var changed = await _writer.ExecuteAsync(c =>
        {
            var any = false;
            also?.Invoke(c);
            foreach (var id in ids)
            {
                if (Load(c, id) is not { } job)
                {
                    continue;
                }

                if (job is { State: DownloadState.Imported, Reason: DownloadReason.AlbumWaiting or DownloadReason.AwaitingReview })
                {
                    // A track of an album in «Нужна проверка» keeps «Ждёт остальные треки альбома»: the album's row is the one to open.
                    var final = reason == DownloadReason.AwaitingReview ? DownloadReason.AlbumWaiting : reason;
                    any |= final != job.Reason && ApplyCore(c, id, DownloadTrigger.Reviewed, final, j => j with { StagedFile = null, ErrorDetail = null })
                        is { Accepted: true };
                }
                else if (!job.IsFinished && reason != DownloadReason.AwaitingReview)
                {
                    if (job.State is DownloadState.Publishing)
                    {
                        ApplyCore(c, id, DownloadTrigger.Recover, DownloadReason.None, null, quiet: true);
                    }

                    any |= ApplyCore(c, id, DownloadTrigger.Cancel, reason is DownloadReason.TargetChanged or DownloadReason.TargetRemoved
                        ? reason : DownloadReason.TargetRevoked, j => j with { StagedFile = null, StagedFrom = null, Speed = null }) is { Accepted: true };
                }
            }

            return any;
        }).ConfigureAwait(false);
        if (changed) RaiseChanged();
    }

    /// <summary>
    /// Tells which of the jobs download a track of an album that is replaced whole and still waits for it.
    /// </summary>
    /// <param name="ids">
    /// The jobs.
    /// </param>
    /// <returns>
    /// Those of an album.
    /// </returns>
    internal async Task<IReadOnlySet<long>> OfAlbumReplacementsAsync(IReadOnlyCollection<long> ids)
    {
        await _writer.Ready.ConfigureAwait(false);
        return await _writer.Database.ReadAsync(c => c.Query(
            "SELECT job_id FROM better_copy_job WHERE album_id IS NOT NULL AND job_id IN (SELECT value FROM json_each(@ids))",
            r => r.GetInt64(0), ("@ids", Sql.IdArray(ids))).ToHashSet()).ConfigureAwait(false);
    }

    /// <summary>
    /// The albums still downloading that have a track which will not come on its own: it failed, was stopped, asks for another copy or gave way
    /// to one the owner chose.
    /// </summary>
    /// <returns>
    /// The album replacements.
    /// </returns>
    internal async Task<IReadOnlyList<long>> AlbumsWithLostTracksAsync()
    {
        await _writer.Ready.ConfigureAwait(false);
        return await _writer.Database.ReadAsync(c => c.Query("""
            SELECT DISTINCT a.id FROM album_replacement a JOIN better_copy_job b ON b.album_id=a.id JOIN download_job d ON d.id=b.job_id
            WHERE a.state='downloading' AND (d.state IN ('failed','cancelled') OR d.state=@user AND d.reason=@choice
                OR d.state='imported' AND d.reason IS NOT @waiting) ORDER BY a.id
            """, r => r.GetInt64(0), ("@user", StateName(DownloadState.WaitingForUser)),
            ("@choice", Snake(nameof(DownloadReason.ChoiceRequired))), ("@waiting", Snake(nameof(DownloadReason.AlbumWaiting))))).ConfigureAwait(false);
    }

    /// <summary>
    /// Forgets the staged path of a finished candidate once its staging is deleted.
    /// </summary>
    /// <param name="id">
    /// The job.
    /// </param>
    /// <returns>
    /// A task that completes when the row is updated.
    /// </returns>
    internal async Task ClearStagedFileAsync(long id)
    {
        await _writer.ExecuteAsync(c => c.Execute("UPDATE download_job SET staged_file=NULL WHERE id=@id AND state=@state",
            ("@id", id), ("@state", StateName(DownloadState.Imported)))).ConfigureAwait(false);
    }

    /// <summary>
    /// Whether the replacement journal holds the staged copy of any of these jobs (a candidate waiting for review, or a switch
    /// under way): their staging must stay.
    /// </summary>
    /// <param name="ids">
    /// The jobs.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the journal still needs a staged file of one of them.
    /// </returns>
    internal async Task<bool> JournalHoldsStagingAsync(IEnumerable<long> ids)
    {
        var list = ids.ToList();
        if (list.Count == 0) return false;
        await _writer.Ready.ConfigureAwait(false);
        return await _writer.Database.ReadAsync(c => list.Any(id => c.Scalar<long>("""
            SELECT EXISTS(SELECT 1 FROM file_swap s WHERE (s.download_job_id=@id
                    OR s.parent_id IN (SELECT p.id FROM file_swap p WHERE p.download_job_id=@id))
                AND s.staging_path IS NOT NULL AND s.state IN ('review','pending','switched','retired'))
            """, ("@id", id)) != 0)).ConfigureAwait(false);
    }

    internal static DownloadReason ReasonOf(ReplacementTargetState state) => state switch
    {
        ReplacementTargetState.Changed => DownloadReason.TargetChanged,
        ReplacementTargetState.Removed => DownloadReason.TargetRemoved,
        _ => DownloadReason.None,
    };

    // The cheap check: the track is active, and its published primary file is the expected one. A repair targets bytes the
    // index may not have hashed the same way (the damaged copy), so only its file ID is compared; the journal compares the bytes.
    // A manual candidate needs the indexed digest: when the scanner cleared it, the state is unverified until the bytes are read.
    private static ReplacementTargetState TargetState(SqliteConnection c, DownloadReplacement target)
    {
        var row = c.Query("""
            SELECT t.state, f.id, f.sha256, f.publish_state FROM track t
            LEFT JOIN track_file tf ON tf.track_id=t.id AND tf.is_primary=1 LEFT JOIN file f ON f.id=tf.file_id
            WHERE t.id=@track
            """, r => (State: r.GetString(0), File: r.GetInt64OrNull(1), Sha: r.GetStringOrNull(2), Published: r.GetStringOrNull(3)),
            ("@track", target.TrackId)).SingleOrDefault();
        if (row.State != "active") return ReplacementTargetState.Removed;
        if (row.File != target.Expected.FileId || row.Published != "published") return ReplacementTargetState.Changed;
        if (target.SwapKind == FileSwapKind.Repair) return ReplacementTargetState.Current;
        return row.Sha switch
        {
            null => ReplacementTargetState.Unverified,
            var sha when sha != target.Expected.Sha256 => ReplacementTargetState.Changed,
            _ => ReplacementTargetState.Current,
        };
    }
}
