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
    /// The journal kind: <see cref="FileSwapKind.Manual"/>.
    /// </param>
    /// <param name="request">
    /// The source of the candidate (a track request).
    /// </param>
    /// <param name="token">
    /// Stops the wait for the writer.
    /// </param>
    /// <returns>
    /// The job and whether it was created now; <see langword="null"/> when the track is gone or its primary file is no longer
    /// the expected version.
    /// </returns>
    public async Task<(long Id, bool Created)?> EnqueueReplacementAsync(long trackId, FileSwapVersion expected, FileSwapKind kind,
        DownloadRequest request, CancellationToken token = default)
    {
        // Repairs are queued by the damaged-file check. An upgrade needs the privacy grant the journal verifies at the switch;
        // quality upgrades queues it together with that grant.
        if (kind != FileSwapKind.Manual)
            throw new ArgumentOutOfRangeException(nameof(kind), kind, "Only manual replacement candidates are queued here.");
        if (request.Kind != DownloadKind.Track || request.Children is { Count: > 0 })
            throw new ArgumentException("A replacement candidate is one track.", nameof(request));
        await _writer.Ready.WaitAsync(token).ConfigureAwait(false);
        var target = new DownloadReplacement(trackId, expected, kind);
        var result = await _writer.ExecuteAsync<(long Id, bool Created)?>(c =>
        {
            // An unhashed primary file cannot confirm the version: the caller reads it again (FileSwapService.GetVersionAsync).
            if (TargetState(c, target) != ReplacementTargetState.Current) return null;
            // One candidate at a time per track and version (file ID and bytes): a repeated request finds the unfinished job.
            if (c.Scalar<long?>("""
                SELECT id FROM download_job WHERE target_kind='replacement' AND target_track_id=@track AND expected_file_id=@file
                    AND expected_sha256=@sha AND superseded=0 AND state NOT IN ('imported','failed','cancelled') ORDER BY id LIMIT 1
                """, ("@track", trackId), ("@file", expected.FileId), ("@sha", expected.Sha256)) is { } existing)
                return (existing, false);
            var names = c.Query("""
                SELECT coalesce(t.title_override,r.title), a.name, rel.title FROM track t JOIN recording r ON r.id=t.recording_id
                LEFT JOIN release rel ON rel.id=t.release_id
                LEFT JOIN artist a ON a.id=(SELECT ra.artist_id FROM recording_artist ra WHERE ra.recording_id=r.id ORDER BY ra.position LIMIT 1)
                WHERE t.id=@track
                """, r => (Title: r.GetString(0), Artist: r.GetStringOrNull(1), Album: r.GetStringOrNull(2)), ("@track", trackId)).Single();
            // The row names the track it is for: «Копия лучше для: <исполнитель> - <название>».
            var item = request.Item with { Title = names.Title, Artist = names.Artist ?? request.Item.Artist, Album = names.Album };
            return (Insert(c, request with { Item = item }, null, replacement: target), true);
        }, token).ConfigureAwait(false);
        if (result is { Created: true }) Changed?.Invoke();
        return result;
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
        var cancelled = await _writer.ExecuteAsync(c =>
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
        }).ConfigureAwait(false);
        if (cancelled is not null) Changed?.Invoke();
        return cancelled;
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
