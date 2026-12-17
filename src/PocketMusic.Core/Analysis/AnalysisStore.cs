using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;

namespace PocketMusic.Core.Analysis;

/// <summary>
/// Stores measurements, edition aggregates and durable pending work.
/// </summary>
public sealed class AnalysisStore(LibraryDbWriter writer, TimeProvider time, Library.LibraryEvents events, DecodeGuard? guard = null)
{
    private const string Waiting = """
        ((a.state='pending' AND a.priority=@priority) OR (a.state='done' AND a.transition_pending=1 AND @priority=0))
        AND a.waiting_file=0 AND f.publish_state='published'
        """;

    internal Task<List<(long Id, string Path, long Generation, bool TransitionsOnly)>> PendingAsync(bool priority, int limit) =>
        writer.Database.ReadAsync(c => c.Query($"""
            WITH upcoming AS (
                SELECT track_id FROM queue_entry
                UNION
                SELECT coalesce(i.track_id,t.id) FROM generated_issue g JOIN generated_issue_item i ON i.issue_id=g.id
                LEFT JOIN track t ON i.track_id IS NULL AND t.recording_id=i.recording_id
                WHERE g.state='ready' AND g.visible_utc BETWEEN @now AND @now+86400000
            )
            SELECT a.file_id,f.path,a.generation,a.transition_pending
            FROM file_analysis a JOIN file f ON f.id=a.file_id
            LEFT JOIN track_file tf ON tf.file_id=f.id LEFT JOIN track t ON t.id=tf.track_id
            WHERE {Waiting} AND a.decode_after<=@now
            GROUP BY a.file_id
            ORDER BY max(CASE WHEN t.id IN upcoming THEN 1 ELSE 0 END) DESC,max(t.added_at) DESC,a.file_id
            LIMIT @limit
            """, r => (r.GetInt64(0), r.GetString(1), r.GetInt64(2), r.GetBoolean(3)), ("@priority", priority), ("@limit", limit),
            ("@now", time.GetUtcNow().ToUnixTimeMilliseconds())));

    internal Task<long?> NextDueAsync(bool priority) => writer.Database.ReadAsync(c => c.Scalar<long?>($"""
        SELECT min(a.decode_after) FROM file_analysis a JOIN file f ON f.id=a.file_id WHERE {Waiting}
        """, ("@priority", priority)));

    internal Task<int> BeginAsync(long file, long generation) => writer.ExecuteAsync(c => c.Scalar<int>("""
        UPDATE file_analysis SET decode_attempts=decode_attempts+1
        WHERE file_id=@id AND generation=@generation AND (state='pending' OR transition_pending=1) RETURNING decode_attempts
        """, ("@id", file), ("@generation", generation)));

    private const int FailureLimit = 5;

    internal async Task RetryAsync(long file, long generation, bool countFailure, bool delay)
    {
        var tracks = await writer.ExecuteAsync(c =>
        {
            var failures = c.Scalar<int>("""
                UPDATE file_analysis SET decode_attempts=0,transient_failures=transient_failures+@failed,
                    decode_after=CASE WHEN @delay=0 THEN 0 ELSE @now+60000*min(360,1<<min(transient_failures,9)) END
                WHERE file_id=@id AND generation=@generation AND (state='pending' OR transition_pending=1) RETURNING transient_failures
                """, ("@id", file), ("@generation", generation), ("@failed", countFailure), ("@delay", delay),
                ("@now", time.GetUtcNow().ToUnixTimeMilliseconds()));
            if (!countFailure || failures < FailureLimit) return null;
            return Complete(c, file, generation, null, AnalysisState.Failed, "decoder_error");
        }).ConfigureAwait(false);
        if (tracks != null) events.RaiseAnalysis(tracks, true);
    }

    internal async Task CompleteAsync(long file, long generation, AudioMeasurements? result, string state, CancellationToken token, string? error = null)
    {
        var tracks = await writer.ExecuteAsync(c => Complete(c, file, generation, result, state, error), token).ConfigureAwait(false);
        if (tracks != null) events.RaiseAnalysis(tracks, true);
    }

    private List<long>? Complete(SqliteConnection c, long file, long generation, AudioMeasurements? result, string state, string? error)
    {
        var committed = Save(c, file, generation, result, state, time.GetUtcNow().ToUnixTimeMilliseconds(), error);
        return committed == 0 ? null : MeasurementTracks(c, file);
    }

    internal static int Save(SqliteConnection c, long file, long generation, AudioMeasurements? result,
        string state, long now, string? error = null)
    {
        // An upgrade must never replace prior measurements, even if the new pass fails.
        if (c.Execute("""
            UPDATE file_analysis SET transition_pending=0,decode_attempts=0,transient_failures=0,decode_after=0,
                analyzer_version=coalesce(@version,analyzer_version)
            WHERE file_id=@id AND generation=@generation AND transition_pending=1 AND state='done'
                AND EXISTS(SELECT 1 FROM file WHERE id=@id AND publish_state='published')
            """, ("@version", result?.AnalyzerVersion), ("@id", file), ("@generation", generation)) != 0)
        {
            SaveTransition(c, file, result);
            return 1;
        }

        int committed = c.Execute("""
            UPDATE file_analysis SET state=@state,analyzer_version=@version,decode_attempts=0,transient_failures=0,decode_after=0,loudness_lufs=@lufs,true_peak=@peak,
                rg_track_gain_calc=@gain,r128_hist=@hist,fingerprint=CASE WHEN local_replacement=1 THEN NULL ELSE @fp END,
                fp_duration_ms=@duration,band_limit_hz=@band,analyzed_at=@now,error_code=@error,retry_at=0
            WHERE file_id=@id AND generation=@generation AND state='pending' AND EXISTS(SELECT 1 FROM file WHERE id=@id AND publish_state='published')
            """, ("@state", state), ("@lufs", result?.LoudnessLufs), ("@peak", result?.TruePeak), ("@gain", result?.TrackGain),
                ("@hist", result == null ? null : AlbumHistogram.Pack(result.Histogram)), ("@fp", result?.Fingerprint),
                ("@duration", result?.DurationMs), ("@band", result?.BandLimitHz), ("@now", now),
                ("@error", error), ("@version", result?.AnalyzerVersion), ("@id", file), ("@generation", generation));
        if (committed != 0)
        {
            if (result?.Profile is { } profile) SaveProfile(c, file, profile);
            SaveTransition(c, file, result);
        }
        return committed;
    }

    private static void SaveTransition(SqliteConnection c, long file, AudioMeasurements? result)
    {
        if (result?.Transition is not { } transition) return;
        c.Execute("""
            INSERT OR REPLACE INTO track_transition
                (file_id,key,mode,key_confidence,audible_start_ms,audible_end_ms,outro_start_ms,analyzer_version)
            VALUES (@file,@key,@mode,@confidence,@start,@end,@outro,@version)
            """, ("@file", file), ("@key", transition.Key), ("@mode", transition.Minor ? "minor" : "major"),
            ("@confidence", transition.Confidence), ("@start", transition.AudibleStartMs), ("@end", transition.AudibleEndMs),
            ("@outro", transition.OutroStartMs), ("@version", result.AnalyzerVersion));
    }

    internal static void SaveProfile(SqliteConnection c, long file, AudioFileProfile profile)
    {
        c.Execute("""
            UPDATE file_analysis SET effective_bitrate_kbps=@bitrate,nominal_codec=@codec,
                nominal_bitrate_kbps=coalesce(@nominal,(SELECT bitrate FROM file WHERE id=@id)),bitrate_mode=CASE WHEN @mode<>'Constant' AND nominal_codec=@codec AND bitrate_mode='LameV0'
                    THEN bitrate_mode ELSE @mode END WHERE file_id=@id
            """, ("@bitrate", profile.EffectiveBitrateKbps), ("@codec", profile.Nominal.Codec),
            ("@nominal", profile.Nominal.BitrateKbps), ("@mode", profile.Nominal.Mode.ToString()), ("@id", file));
    }

    internal static void SaveBand(SqliteConnection c, long file, BandObservation observation, int? referenceCutoffHz = null)
    {
        if (observation.CutoffHz is null) return;
        c.Execute("""
            UPDATE file_analysis SET transcode_cutoff_hz=@hz,transcode_confidence=@confidence,
                transcode_reference_cutoff_hz=CASE
                    WHEN @reference IS NOT NULL THEN @reference
                    WHEN @confidence='high' AND transcode_cutoff_hz=@hz THEN transcode_reference_cutoff_hz
                END
            WHERE file_id=@id
            """, ("@hz", observation.CutoffHz), ("@confidence", observation.ConfidenceName),
            ("@reference", referenceCutoffHz), ("@id", file));
    }

    private static List<long> MeasurementTracks(SqliteConnection c, long file) => c.Query("""
        SELECT t.id FROM track t WHERE t.id IN (SELECT track_id FROM track_file WHERE file_id=@id)
           OR t.release_id IN (SELECT id FROM release WHERE analysis_dirty=1)
        """, r => r.GetInt64(0), ("@id", file));

    /// <summary>
    /// Counts processed and published files for the library progress row.
    /// </summary>
    public Task<(long Done, long Total)> ProgressAsync() => writer.Database.ReadAsync(c => c.Query("""
        SELECT count(CASE WHEN state<>'pending' THEN 1 END),count(*) FROM file_analysis a
        JOIN file f ON f.id=a.file_id WHERE f.publish_state='published'
        """, r => (r.GetInt64(0), r.GetInt64(1))).Single());

    internal Task WaitForScannerAsync(long file, string path, long generation) => writer.ExecuteAsync(c => c.Execute("""
        UPDATE file_analysis SET waiting_file=1,decode_attempts=0 WHERE file_id=@id AND (state='pending' OR transition_pending=1) AND generation=@generation
          AND EXISTS(SELECT 1 FROM file WHERE id=@id AND path=@path)
        """, ("@id", file), ("@path", path), ("@generation", generation)));

    /// <summary>
    /// Gives pending files that are held back after a crash the state «Анализ прервался: приложение закрылось».
    /// </summary>
    /// <returns>
    /// The held paths the library has no file for.
    /// </returns>
    internal async Task<IReadOnlyList<string>> ApplyHeldAsync(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0) return [];
        await writer.Ready.ConfigureAwait(false);
        var (tracks, unknown) = await writer.ExecuteAsync(c =>
        {
            var changed = new List<long>();
            var missing = new List<string>();
            var now = time.GetUtcNow().ToUnixTimeMilliseconds();
            foreach (var path in paths)
            {
                var files = c.Query("SELECT id FROM file WHERE path=@path", r => r.GetInt64(0), ("@path", path));
                if (files.Count == 0) missing.Add(path);
                foreach (var file in files)
                {
                    c.Execute("UPDATE file_analysis SET transition_pending=0,decode_attempts=0 WHERE file_id=@id AND transition_pending=1", ("@id", file));
                    if (c.Execute("""
                        UPDATE file_analysis SET state='failed',error_code=@error,decode_attempts=0,transient_failures=0,decode_after=0,
                            analyzed_at=@now,retry_at=0
                        WHERE file_id=@id AND state='pending'
                        """, ("@error", AnalysisState.AppExited), ("@now", now), ("@id", file)) != 0)
                        changed.AddRange(MeasurementTracks(c, file));
                }
            }
            return (changed, missing);
        }).ConfigureAwait(false);
        if (tracks.Count > 0) events.RaiseAnalysis(tracks.Distinct().ToList(), true);
        return unknown;
    }

    /// <summary>
    /// Raised after an explicit analysis or recognition request commits.
    /// </summary>
    public event Action? WorkAdded;
    /// <summary>
    /// Invalidates the previous generation and queues a fresh measurement, also for a file held back after a crash.
    /// </summary>
    public async Task CheckAgainAsync(long file)
    {
        string? path = null;
        var tracks = await writer.ExecuteAsync(c =>
        {
            path = c.Scalar<string>("SELECT path FROM file WHERE id=@id", ("@id", file));
            var updated = c.Execute("""
                UPDATE file_analysis SET state='pending',generation=generation+1,decode_attempts=0,transient_failures=0,
                    decode_after=0,waiting_file=0,priority=1,acoustid_state='none',error_code=NULL,attempts=0,retry_at=0
                WHERE file_id=@id
                """, ("@id", file));
            return updated == 0 ? null : MeasurementTracks(c, file);
        }).ConfigureAwait(false);
        if (tracks == null) return;
        // The owner's retry is the only way back for a file the previous process died on.
        if (path is not null) guard?.Release(path);
        events.RaiseAnalysis(tracks, true);
        WorkAdded?.Invoke();
    }

    /// <summary>
    /// Authorizes an AcoustID lookup for a specific file.
    /// </summary>
    public async Task RecognizeAsync(long file)
    {
        var tracks = await writer.ExecuteAsync(c => Authorize(c, file)).ConfigureAwait(false);
        if (tracks == null) return;
        Announce(tracks);
    }

    /// <summary>
    /// Authorizes an AcoustID lookup inside the caller's transaction, so that it commits with what the caller records about it.
    /// </summary>
    /// <param name="c">
    /// The open transaction of the writer.
    /// </param>
    /// <param name="file">
    /// The file.
    /// </param>
    /// <param name="tidy">
    /// Whether the automatic pass asks, not the owner: the lookup then runs in that pass alone, with its conditions.
    /// </param>
    /// <returns>
    /// The tracks of the file to pass to <see cref="Announce"/> after the commit, or <see langword="null"/> when the file cannot be asked about.
    /// </returns>
    internal static IReadOnlyList<long>? Authorize(SqliteConnection c, long file, bool tidy = false)
    {
        var updated = c.Execute("""
            UPDATE file_analysis SET lookup_requested=1,acoustid_state='none',retry_at=0,attempts=0,lookup_tidy=@tidy WHERE file_id=@id AND local_replacement=0
            """, ("@id", file), ("@tidy", tidy ? 1 : 0));
        return updated == 0 ? null : c.Query("SELECT track_id FROM track_file WHERE file_id=@id", r => r.GetInt64(0), ("@id", file));
    }

    /// <summary>
    /// Tells the screens and the worker of an authorization committed by <see cref="Authorize"/>.
    /// </summary>
    /// <param name="tracks">
    /// The tracks of the file.
    /// </param>
    internal void Announce(IReadOnlyList<long> tracks)
    {
        events.RaiseAnalysis(tracks, false);
        WorkAdded?.Invoke();
    }
}
