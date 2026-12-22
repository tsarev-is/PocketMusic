using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Metadata.Enrichment;

namespace PocketMusic.Core.Metadata.AcoustId;

/// <summary>
/// Processes eligible verification requests in network batches and persists per-file outcomes.
/// </summary>
public sealed class AcoustIdWork(LibraryDbWriter writer, IAcoustIdLookup client, AcoustIdAccount account,
    ExternalServices services, IPlayingTracks playback, TimeProvider time, LibraryEvents events)
{
    private const string Eligible = """
        a.local_replacement=0 AND a.lookup_requested=1 AND a.state='done' AND a.fingerprint IS NOT NULL AND f.publish_state='published'
        AND a.acoustid_state IN ('none','deferred','disabled','key_required')
        """;
    private const string Waiting = """
        FROM file_analysis a JOIN file f ON f.id=a.file_id
        WHERE a.state='done' AND a.fingerprint IS NOT NULL AND f.publish_state='published'
          AND a.local_replacement=0 AND a.lookup_requested=1 AND a.acoustid_state IN ('none','deferred') AND a.lookup_tidy=@tidy
          AND NOT EXISTS (SELECT 1 FROM track_file tf WHERE tf.file_id=f.id AND tf.track_id=@playing)
        """;
    private long? Playing => playback.PlayingTrackId;
    /// <summary>
    /// Raised when a completed download needs its verification warning refreshed.
    /// </summary>
    public event Action? ResultsChanged;
    internal event Action? Identified;

    // Apply local outcomes even in airplane mode, before asking Android for a network job.
    /// <summary>
    /// Applies local service and key policies and returns the earliest eligible lookup time.
    /// </summary>
    public async Task<long?> NextDueAsync()
    {
        var result = await writer.ExecuteAsync(c =>
        {
            var keyBlock = account.Read(c).Block;
            var blocked = !services.IsEnabled(OutboundProvider.AcoustID) ? VerificationState.Disabled
                : keyBlock != null ? VerificationState.KeyRequired : null;
            string? reason = blocked == VerificationState.KeyRequired && keyBlock == AcoustIdAccount.ApplicationBlock
                ? VerificationState.UnavailableInBuild : null;
            var files = c.Query($"""
                UPDATE file_analysis AS a SET acoustid_state=@new,error_code=@reason FROM file f WHERE f.id=a.file_id AND {Eligible}
                  AND ((@blocked IS NOT NULL AND (a.acoustid_state<>@new OR a.error_code IS NOT @reason))
                    OR (@blocked IS NULL AND a.acoustid_state IN ('disabled','key_required')))
                RETURNING file_analysis.file_id
                """, r => r.GetInt64(0), ("@new", blocked ?? VerificationState.None), ("@blocked", blocked), ("@reason", reason));
            var changed = files.Count == 0 ? [] : c.Query("""
                SELECT DISTINCT track_id FROM track_file WHERE file_id IN (SELECT value FROM json_each(@files))
                """, r => r.GetInt64(0), ("@files", "[" + string.Join(',', files) + "]"));
            long? next = null;
            if (blocked == null && c.Scalar<long?>("SELECT min(CASE WHEN a.retry_at>@far THEN 0 ELSE a.retry_at END) " + Waiting,
                    ("@playing", Playing), ("@tidy", 0), ("@far", Farthest)) is { } due)
                next = Math.Max(due, PauseEnd(c));
            return (Changed: changed, Next: next);
        }).ConfigureAwait(false);
        if (result.Changed.Count > 0) events.RaiseAnalysis(result.Changed, false);
        return result.Next;
    }

    /// <summary>
    /// Verifies one batch, skipping the actively playing track.
    /// </summary>
    public async Task RunAsync(CancellationToken token)
    {
        if (await NextDueAsync().ConfigureAwait(false) is not { } due || due > Now) return;
        await LookUpAsync(tidy: false, null, null, token).ConfigureAwait(false);
    }

    /// <summary>
    /// Asks about the files the automatic pass over untidy names waits for. Nobody else asks about them: they go only while that work may go on, and
    /// only over an unmetered network.
    /// </summary>
    /// <param name="mayGoOn">
    /// Asked before every request: the switch of the work is on, the app is off the screen and no music plays.
    /// </param>
    /// <param name="token">
    /// Stops the work.
    /// </param>
    /// <returns>
    /// How many files were asked about.
    /// </returns>
    internal async Task<int> RunTidyAsync(Func<bool> mayGoOn, CancellationToken token)
    {
        await NextDueAsync().ConfigureAwait(false);
        var blocked = await writer.Database.ReadAsync(c => PauseEnd(c) > Now, token).ConfigureAwait(false);
        if (blocked || !mayGoOn()) return 0;
        var intent = new OutboundIntent(OutboundOperation.AcoustIdLookup, wifiOnly: true, automatic: true) { MayDispatch = mayGoOn };
        try
        {
            return await LookUpAsync(tidy: true, intent, mayGoOn, token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is OutboundWifiRequiredException or PlaybackDeferredException or OutboundBlockedException)
        {
            // Wi-Fi went away, music began or the app came to the screen: the files keep their turn.
            return 0;
        }
    }

    private async Task<int> LookUpAsync(bool tidy, OutboundIntent? intent, Func<bool>? mayGoOn, CancellationToken token)
    {
        var asked = 0;
        var ids = await writer.Database.ReadAsync(c => c.Query("SELECT a.file_id " + Waiting +
            " AND (a.retry_at<=@now OR a.retry_at>@far) ORDER BY EXISTS(SELECT 1 FROM health_recognize h WHERE h.file_id=a.file_id) DESC,a.file_id LIMIT 100", r => r.GetInt64(0), ("@playing", Playing), ("@now", Now), ("@far", Farthest), ("@tidy", tidy ? 1 : 0)), token).ConfigureAwait(false);
        foreach (var id in ids)
        {
            token.ThrowIfCancellationRequested();
            if (mayGoOn?.Invoke() == false) break;
            var subject = await writer.Database.ReadAsync(c => c.Query("SELECT a.fingerprint,a.fp_duration_ms,a.attempts,a.generation " + Waiting +
                " AND a.file_id=@id", r => (Fingerprint: r.GetString(0), Duration: r.GetInt64(1), Attempts: r.GetInt32(2), Generation: r.GetInt64(3)),
                ("@id", id), ("@playing", Playing), ("@tidy", tidy ? 1 : 0)).SingleOrDefault(), token).ConfigureAwait(false);
            if (subject.Fingerprint == null) continue;
            var key = await account.StatusAsync().ConfigureAwait(false);
            if (key.Block != null || !services.IsEnabled(OutboundProvider.AcoustID)) break;
            var response = await client.LookupAsync(subject.Fingerprint, subject.Duration, account.GetSecret(key), token, intent).ConfigureAwait(false);
            asked++;
            var changed = await writer.ExecuteAsync(c =>
            {
                if (key.Reference != account.Read(c).Reference ||
                    c.Scalar<string>("SELECT fingerprint FROM file_analysis WHERE state='done' AND file_id=@id AND generation=@generation",
                        ("@id", id), ("@generation", subject.Generation)) != subject.Fingerprint)
                    return (Tracks: new List<long>(), Identified: false, Mismatch: false);
                var (requested, ofPass) = c.Query("SELECT lookup_requested,lookup_tidy FROM file_analysis WHERE file_id=@id",
                    r => (r.GetBoolean(0), r.GetBoolean(1)), ("@id", id)).Single();
                // The tidy pass asked and was switched off before the answer came: nobody waits for it. The owner may have asked for the file meanwhile.
                if (tidy && !requested)
                    return (Tracks: new List<long>(), Identified: false, Mismatch: false);
                var target = c.Scalar<string>("""
                    SELECT coalesce(a.target_mbid,(SELECT r.mbid FROM track_file tf JOIN track t ON t.id=tf.track_id
                        JOIN recording r ON r.id=t.recording_id WHERE tf.file_id=a.file_id AND r.mbid IS NOT NULL
                        ORDER BY tf.is_primary DESC,tf.track_id LIMIT 1))
                    FROM file_analysis a WHERE a.file_id=@id
                    """, ("@id", id));
                var answer = response.ForTarget(target);
                bool mismatch = answer.State == VerificationState.Confirmed && target != null &&
                    !string.Equals(target, answer.Recording, StringComparison.OrdinalIgnoreCase);
                long retry = 0;
                if (answer.State == VerificationState.Deferred)
                {
                    retry = Now + (long)Backoff(subject.Attempts).TotalMilliseconds;
                    c.Execute("INSERT OR REPLACE INTO app_state(key,value) VALUES('acoustid.retry',@retry)", ("@retry", retry));
                }
                if (answer.State == VerificationState.KeyRequired)
                {
                    c.Execute("INSERT OR REPLACE INTO app_state(key,value) VALUES('acoustid.key-status',@block)",
                        ("@block", answer.ApplicationKey ? AcoustIdAccount.ApplicationBlock : answer.RejectedKey ? "rejected" : "required"));
                    if (answer.ApplicationKey)
                        c.Execute("INSERT OR REPLACE INTO app_state(key,value) VALUES('acoustid.client-id',@id)", ("@id", account.ClientId));
                }
                c.Execute("""
                    UPDATE file_analysis SET acoustid_state=@state,acoustid_recording_mbid=@recording,
                        attempts=attempts+1,retry_at=@retry,error_code=@error WHERE file_id=@id
                    """, ("@state", mismatch ? VerificationState.OtherRecording : answer.State == VerificationState.InvalidRequest ? VerificationState.Unrecognized : answer.State),
                    ("@error", answer.State == VerificationState.InvalidRequest ? VerificationState.InvalidRequest : answer.ApplicationKey ? VerificationState.UnavailableInBuild : null), ("@recording", answer.Recording), ("@retry", retry), ("@id", id));
                bool identified = !mismatch && answer.State == VerificationState.Confirmed && answer.Recording != null && Identify(c, id, answer.Recording, ofPass);
                var tracks = c.Query("SELECT track_id FROM track_file WHERE file_id=@id", r => r.GetInt64(0), ("@id", id));
                return (Tracks: tracks, Identified: identified, Mismatch: mismatch);
            }, token).ConfigureAwait(false);
            events.RaiseAnalysis(changed.Tracks, false);
            if (changed.Identified)
            {
                events.Raise(new LibraryChange(changed.Tracks, LibraryChangeKind.Updated));
                Identified?.Invoke();
            }
            if (changed.Mismatch) ResultsChanged?.Invoke();
            if (response.State == VerificationState.KeyRequired) account.NotifyChanged();
            if (response.State is VerificationState.Deferred or VerificationState.KeyRequired or VerificationState.Disabled) break;
        }

        return asked;
    }

    private long Now => time.GetUtcNow().ToUnixTimeMilliseconds();

    // No pause is set further ahead than this: one that is was set while the clock of the phone was wrong, and it is over.
    private long Farthest => Now + (long)(LongestPause + MetadataCache.ClockSkew).TotalMilliseconds;

    private long PauseEnd(SqliteConnection c) => c.Scalar<long>("SELECT value FROM app_state WHERE key='acoustid.retry'") is var end && end <= Farthest ? end : 0;

    private static readonly TimeSpan LongestPause = TimeSpan.FromHours(6);

    internal static TimeSpan Backoff(int attempts) =>
        TimeSpan.FromMinutes(Math.Min(LongestPause.TotalMinutes, 1 << Math.Clamp(attempts, 0, 9)));

    // ofPass: the tidy pass asked, and gives the names itself.
    private bool Identify(SqliteConnection c, long id, string mbid, bool ofPass)
    {
        var updated = c.Execute("""
            UPDATE recording SET mbid=@mbid WHERE mbid IS NULL AND id IN (
              SELECT t.recording_id FROM track t JOIN track_file tf ON tf.track_id=t.id WHERE tf.file_id=@id)
            """, ("@id", id), ("@mbid", mbid));
        // A file the tidy pass asked about gets its names from that pass, which keeps the tags of before for «Вернуть как было». What the owner keeps or
        // has edited by hand, also while the answer was on its way, gets no other names at all.
        if (updated > 0)
            c.Execute($"""
                UPDATE file_analysis SET identity_by_fingerprint=1 WHERE file_id=@id;
                INSERT INTO enrichment_item(file_id,outcome,created_at,updated_at)
                SELECT @id,'pending',@now,@now WHERE NOT @pass AND NOT EXISTS (SELECT 1 FROM tidy_name WHERE file_id=@id AND state='waiting')
                    AND NOT EXISTS (SELECT 1 FROM file f WHERE f.id=@id AND {AlbumChangeRules.OwnerKeeps})
                ON CONFLICT(file_id) DO UPDATE SET outcome='pending',updated_at=@now
                    WHERE enrichment_item.outcome IN ('not_found','needs_review','unavailable');
                """, ("@id", id), ("@now", Now), ("@pass", ofPass));
        if (updated > 0)
            c.Execute("UPDATE file SET enrichment_state='pending' WHERE id=@id AND EXISTS(SELECT 1 FROM enrichment_item WHERE file_id=@id AND outcome='pending')", ("@id", id));
        return updated > 0;
    }
}
