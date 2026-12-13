using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Indexing;

namespace PocketMusic.Core.Metadata.Enrichment;

/// <summary>
/// The state of the enrichment of files in the library database: which files wait, how each stands, the candidates that need the
/// owner's choice.
/// </summary>
public sealed class EnrichmentStore(LibraryDbWriter writer, TimeProvider time, MetadataCache cache)
{
    private const string CandidatesProvider = "enrichment";
    private const string RetryAfterKey = "retry-after";

    /// <summary>
    /// Puts a file that has just been indexed into the enrichment: the files imported by a download, «Поделиться» or Inbox are
    /// identified on their own, and every imported file gets its lyrics and credits steps; what the scanner found, and what was added
    /// before this version, is left as it is until the owner asks. Called inside the transaction that indexes the file.
    /// </summary>
    /// <param name="c">
    /// The connection of the transaction.
    /// </param>
    /// <param name="fileId">
    /// The new file.
    /// </param>
    /// <param name="source">
    /// Where the file came from.
    /// </param>
    /// <param name="now">
    /// The current time.
    /// </param>
    internal static void Mark(SqliteConnection c, long fileId, ProvenanceSource source, long now)
    {
        // Lyrics and credits: every file that is imported from now on, by whatever import path. What the scanner finds in the
        // collection folder is not an import (the first scan of an old collection finds everything).
        if (source != ProvenanceSource.LocalScan)
        {
            c.Execute(
                "INSERT OR IGNORE INTO enrichment_step (file_id, lyrics_step, credits_step, created_at, updated_at) VALUES (@f, 'pending', 'pending', @now, @now)",
                ("@f", fileId), ("@now", now));
        }

        // Identification in MusicBrainz, which rewrites tags: only what a download, «Поделиться» or Inbox brought.
        if (source is not (ProvenanceSource.Download or ProvenanceSource.Share or ProvenanceSource.Inbox))
        {
            return;
        }

        c.Execute(
            "INSERT OR IGNORE INTO enrichment_item (file_id, outcome, created_at, updated_at) VALUES (@f, 'pending', @now, @now)",
            ("@f", fileId), ("@now", now));
    }

    /// <summary>
    /// Indexes the tags of an enriched file inside the caller's transaction: the track keeps the file, its playlists and its history,
    /// and the ♥ and the other feedback follow the track when identification gives it another recording.
    /// </summary>
    /// <param name="c">
    /// The connection of the transaction.
    /// </param>
    /// <param name="request">
    /// The file with its new tags.
    /// </param>
    /// <param name="fileId">
    /// The file row.
    /// </param>
    /// <param name="now">
    /// The current time.
    /// </param>
    /// <returns>
    /// What indexing did, and the tracks of the compilations that were assembled.
    /// </returns>
    internal static (IndexOutcome Outcome, IReadOnlyList<long> Assembled) Reindex(SqliteConnection c, IndexRequest request, long fileId, long now)
    {
        var before = c.Query(
            "SELECT t.id, t.recording_id FROM track t JOIN track_file tf ON tf.track_id = t.id WHERE tf.file_id = @f",
            r => (TrackId: r.GetInt64(0), RecordingId: r.GetInt64(1)), ("@f", fileId));
        var keep = request with { KeepTrack = true };
        var albums = CompilationAssembly.AlbumsOf(c, [keep]);
        var outcome = LibraryIndexer.Index(c, keep, now);
        foreach (var (trackId, oldRecording) in before)
        {
            var newRecording = c.Scalar<long?>("SELECT recording_id FROM track WHERE id = @t", ("@t", trackId));
            if (newRecording is { } recording && recording != oldRecording)
            {
                CarryFeedback(c, trackId, oldRecording, recording);
            }
        }

        return (outcome, CompilationAssembly.Assemble(c, albums, now));
    }

    private static void CarryFeedback(SqliteConnection c, long trackId, long oldRecording, long newRecording)
    {
        // The ♥ of a recording is the owner's mark on that song; identification found that the track is another recording, and the mark goes with the track.
        var orphan = c.Scalar<long>("SELECT count(*) FROM track WHERE recording_id = @r", ("@r", oldRecording)) == 0;
        c.Execute(
            """
            INSERT OR IGNORE INTO feedback (target_type, target_id, kind, created_at_utc, surface, context_track_id)
            SELECT 'recording', @new, kind, created_at_utc, surface, context_track_id FROM feedback WHERE target_type = 'recording' AND target_id = @old
            """,
            ("@new", newRecording), ("@old", oldRecording));
        if (orphan)
        {
            c.Execute("DELETE FROM feedback WHERE target_type = 'recording' AND target_id = @old", ("@old", oldRecording));
            c.Execute("UPDATE play_event SET recording_id = @new WHERE track_id = @t AND recording_id = @old", ("@new", newRecording), ("@t", trackId), ("@old", oldRecording));
        }
    }

    /// <summary>
    /// Tells whether any file waits for a portion.
    /// </summary>
    /// <param name="cancellationToken">
    /// Gives up.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when a file is pending.
    /// </returns>
    public async Task<bool> HasPendingAsync(CancellationToken cancellationToken = default)
    {
        await writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        return await writer.Database.ReadAsync(c => c.Scalar<long>(
            """
            SELECT EXISTS (SELECT 1 FROM enrichment_item WHERE outcome = 'pending')
                OR EXISTS (SELECT 1 FROM enrichment_step WHERE lyrics_step = 'pending' OR credits_step = 'pending')
            """) == 1, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads the next pending files after a cursor.
    /// </summary>
    /// <param name="after">
    /// The last file of the earlier portion, or <see langword="null"/> from the start.
    /// </param>
    /// <param name="count">
    /// The size of the portion.
    /// </param>
    /// <param name="cancellationToken">
    /// Gives up.
    /// </param>
    /// <returns>
    /// The file IDs in order.
    /// </returns>
    public async Task<IReadOnlyList<long>> NextPendingAsync(long? after, int count, CancellationToken cancellationToken = default)
    {
        await writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        return await writer.Database.ReadAsync(c => c.Query(
            """
            SELECT f.id FROM file f
            WHERE f.id > @after AND (
                EXISTS (SELECT 1 FROM enrichment_item i WHERE i.file_id = f.id AND i.outcome = 'pending')
                OR EXISTS (SELECT 1 FROM enrichment_step s WHERE s.file_id = f.id AND (s.lyrics_step = 'pending' OR s.credits_step = 'pending')))
            ORDER BY f.id LIMIT @n
            """,
            r => r.GetInt64(0), ("@after", after ?? 0), ("@n", count)), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads a file of the enrichment.
    /// </summary>
    /// <param name="fileId">
    /// The file.
    /// </param>
    /// <param name="cancellationToken">
    /// Gives up.
    /// </param>
    /// <returns>
    /// The file, or <see langword="null"/> when it is not part of the enrichment.
    /// </returns>
    public async Task<EnrichmentSubject?> LoadAsync(long fileId, CancellationToken cancellationToken = default)
    {
        await writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        var rows = await writer.Database.ReadAsync(c => c.Query(
            """
            SELECT f.id, f.path, i.outcome, i.known_release_mbid,
                (SELECT tf.track_id FROM track_file tf WHERE tf.file_id = f.id ORDER BY tf.is_primary DESC, tf.track_id LIMIT 1),
                s.lyrics_step, s.credits_step, coalesce(i.cover_pending, 0)
            FROM file f LEFT JOIN enrichment_item i ON i.file_id = f.id LEFT JOIN enrichment_step s ON s.file_id = f.id
            WHERE f.id = @f AND (i.file_id IS NOT NULL OR s.file_id IS NOT NULL)
            """,
            r => new EnrichmentSubject(r.GetInt64(0), r.GetInt64OrNull(4), r.GetString(1),
                r.IsDBNull(2) ? EnrichmentOutcome.Kept : EnrichmentOutcomes.Parse(r.GetString(2)), r.GetStringOrNull(3),
                EnrichmentSteps.Parse(r.GetStringOrNull(5)), EnrichmentSteps.Parse(r.GetStringOrNull(6)), !r.IsDBNull(2), r.GetBoolean(7)),
            ("@f", fileId)), cancellationToken).ConfigureAwait(false);
        return rows.Count == 0 ? null : rows[0];
    }

    /// <summary>
    /// Records how a file stands. The outcome is mirrored into the coarse <c>file.enrichment_state</c>.
    /// </summary>
    /// <param name="fileId">
    /// The file.
    /// </param>
    /// <param name="outcome">
    /// The outcome.
    /// </param>
    /// <param name="summary">
    /// The album and year of the identified edition.
    /// </param>
    /// <param name="coverPending">
    /// Whether the cover step was left out because Cover Art Archive is switched off.
    /// </param>
    /// <returns>
    /// A task that completes when the outcome is stored.
    /// </returns>
    public Task SetOutcomeAsync(long fileId, EnrichmentOutcome outcome, string? summary = null, bool coverPending = false)
    {
        var now = time.GetUtcNow().ToUnixTimeMilliseconds();
        return writer.ExecuteAsync(c => SetOutcome(c, fileId, outcome, summary, coverPending, now));
    }

    internal static void SetOutcome(SqliteConnection c, long fileId, EnrichmentOutcome outcome, string? summary, bool coverPending, long now)
    {
        c.Execute(
            """
            UPDATE enrichment_item SET outcome = @o, summary = CASE WHEN @o = 'found' THEN coalesce(@s, summary) ELSE summary END,
                cover_pending = @cp, attempts = attempts + 1, updated_at = @now
            WHERE file_id = @f
            """,
            ("@o", EnrichmentOutcomes.Name(outcome)), ("@s", summary), ("@cp", coverPending ? 1 : 0), ("@now", now), ("@f", fileId));
        c.Execute("UPDATE file SET enrichment_state = @s WHERE id = @f", ("@s", EnrichmentOutcomes.CoarseState(outcome)), ("@f", fileId));
    }

    /// <summary>
    /// Puts the files with the given outcomes back into the queue.
    /// </summary>
    /// <param name="outcomes">
    /// The outcomes to queue again.
    /// </param>
    /// <returns>
    /// How many files were queued.
    /// </returns>
    public Task<int> RequeueAsync(params EnrichmentOutcome[] outcomes)
    {
        var names = outcomes.Select(EnrichmentOutcomes.Name).ToList();
        var now = time.GetUtcNow().ToUnixTimeMilliseconds();
        return writer.ExecuteAsync(c =>
        {
            var (list, parameters) = Sql.InList(names, "o");
            c.Execute($"UPDATE file SET enrichment_state = 'pending' WHERE id IN (SELECT file_id FROM enrichment_item WHERE outcome IN {list})", parameters);
            return c.Execute($"UPDATE enrichment_item SET outcome = 'pending', updated_at = @now WHERE outcome IN {list}", [.. parameters, ("@now", now)]);
        });
    }

    /// <summary>
    /// Queues the files whose cover step waits for Cover Art Archive to be switched on.
    /// </summary>
    /// <returns>
    /// How many files were queued.
    /// </returns>
    public Task<int> RequeueCoversAsync()
    {
        var now = time.GetUtcNow().ToUnixTimeMilliseconds();
        return writer.ExecuteAsync(c =>
        {
            c.Execute("UPDATE file SET enrichment_state = 'pending' WHERE id IN (SELECT file_id FROM enrichment_item WHERE cover_pending = 1)");
            return c.Execute("UPDATE enrichment_item SET outcome = 'pending', cover_pending = CASE WHEN known_release_mbid IS NOT NULL THEN 1 ELSE 0 END, updated_at = @now WHERE cover_pending = 1", ("@now", now));
        });
    }

    /// <summary>
    /// Queues one file again («Искать снова»).
    /// </summary>
    /// <param name="fileId">
    /// The file.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the file is part of the enrichment and is queued.
    /// </returns>
    public Task<bool> RequeueFileAsync(long fileId)
    {
        var now = time.GetUtcNow().ToUnixTimeMilliseconds();
        return writer.ExecuteAsync(c =>
        {
            var changed = c.Execute("UPDATE enrichment_item SET outcome = 'pending', updated_at = @now WHERE file_id = @f", ("@now", now), ("@f", fileId)) > 0;
            if (changed)
            {
                c.Execute("UPDATE file SET enrichment_state = 'pending' WHERE id = @f", ("@f", fileId));
            }

            return changed;
        });
    }

    /// <summary>
    /// Records how the lyrics step of a file stands.
    /// </summary>
    /// <param name="fileId">
    /// The file.
    /// </param>
    /// <param name="step">
    /// The state of the step.
    /// </param>
    /// <returns>
    /// A task that completes when the state is stored.
    /// </returns>
    public Task SetLyricsStepAsync(long fileId, EnrichmentStep step) => SetStepAsync("lyrics_step", fileId, step);

    /// <summary>
    /// Records how the credits step of a file stands.
    /// </summary>
    /// <param name="fileId">
    /// The file.
    /// </param>
    /// <param name="step">
    /// The state of the step.
    /// </param>
    /// <returns>
    /// A task that completes when the state is stored.
    /// </returns>
    public Task SetCreditsStepAsync(long fileId, EnrichmentStep step) => SetStepAsync("credits_step", fileId, step);

    private Task SetStepAsync(string column, long fileId, EnrichmentStep step)
    {
        var now = time.GetUtcNow().ToUnixTimeMilliseconds();

        // A file without a row (imported before this version, or found by the scanner) gets none: only the owner asks for its
        // lyrics and credits.
        return writer.ExecuteAsync(c => c.Execute(
            $"UPDATE enrichment_step SET {column} = @s, updated_at = @now WHERE file_id = @f",
            ("@s", EnrichmentSteps.Name(step)), ("@now", now), ("@f", fileId)));
    }

    /// <summary>
    /// Queues the lyrics step of the files whose wait is over: a recording that has no outcome yet (its tags gave it another
    /// recording, the text of a tag is gone), «текста нет» whose recheck period passed, and «сервис недоступен» whose pause passed.
    /// </summary>
    /// <param name="all">
    /// <see langword="true"/> to queue every file that waits (LRCLIB was switched on); otherwise only those whose time has come.
    /// </param>
    /// <returns>
    /// How many files were queued.
    /// </returns>
    public Task<int> RequeueLyricsAsync(bool all = false)
    {
        var now = time.GetUtcNow().ToUnixTimeMilliseconds();
        return writer.ExecuteAsync(c => c.Execute(
            $"""
            UPDATE enrichment_step SET lyrics_step = 'pending', updated_at = @now
            WHERE lyrics_step IN ('waiting', 'done') AND ({(all ? "lyrics_step = 'waiting' OR " : string.Empty)}NOT EXISTS (
                    SELECT 1 FROM track_file tf JOIN track t ON t.id = tf.track_id JOIN lyrics l ON l.recording_id = t.recording_id
                    WHERE tf.file_id = enrichment_step.file_id)
                OR EXISTS (
                    SELECT 1 FROM track_file tf JOIN track t ON t.id = tf.track_id JOIN lyrics l ON l.recording_id = t.recording_id
                    WHERE tf.file_id = enrichment_step.file_id AND l.outcome IN ('none', 'unavailable') AND coalesce(l.retry_at, 0) <= @now))
                AND EXISTS (SELECT 1 FROM track_file tf WHERE tf.file_id = enrichment_step.file_id)
            """,
            ("@now", now)));
    }

    /// <summary>
    /// Queues the lyrics step of the files of tracks whose tags changed and whose recording has «текста нет»: the step asks LRCLIB
    /// again when the tags give another query.
    /// </summary>
    /// <param name="trackIds">
    /// The tracks that changed.
    /// </param>
    /// <returns>
    /// How many files were queued.
    /// </returns>
    public Task<int> RequeueLyricsOfTracksAsync(IReadOnlyList<long> trackIds)
    {
        if (trackIds.Count == 0)
        {
            return Task.FromResult(0);
        }

        var now = time.GetUtcNow().ToUnixTimeMilliseconds();
        return writer.ExecuteAsync(c =>
        {
            var queued = 0;
            foreach (var part in trackIds.Chunk(400))
            {
                var (list, parameters) = Sql.InList(part);
                queued += c.Execute(
                    $"""
                    UPDATE enrichment_step SET lyrics_step = 'pending', updated_at = @now
                    WHERE lyrics_step = 'done' AND file_id IN (
                        SELECT tf.file_id FROM track_file tf JOIN track t ON t.id = tf.track_id JOIN lyrics l ON l.recording_id = t.recording_id
                        WHERE tf.track_id IN {list} AND l.outcome = 'none')
                    """,
                    [.. parameters, ("@now", now)]);
            }

            return queued;
        });
    }

    /// <summary>
    /// Reads the earliest time a file that waits for LRCLIB is tried again.
    /// </summary>
    /// <returns>
    /// The time, or <see langword="null"/> when no file waits for a pause.
    /// </returns>
    public async Task<DateTimeOffset?> NextLyricsRetryAsync()
    {
        await writer.Ready.ConfigureAwait(false);
        var at = await writer.Database.ReadAsync(c => c.Scalar<long?>(
            """
            SELECT min(l.retry_at) FROM enrichment_step i JOIN track_file tf ON tf.file_id = i.file_id JOIN track t ON t.id = tf.track_id
            JOIN lyrics l ON l.recording_id = t.recording_id
            WHERE i.lyrics_step = 'waiting' AND l.outcome = 'unavailable' AND l.retry_at IS NOT NULL
            """)).ConfigureAwait(false);
        return at is { } ms ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : null;
    }

    /// <summary>
    /// Queues the credits step of the files whose wait is over: every file that waited for MusicBrainz, a recording whose credits
    /// are older than their time, and a recording that got its MBID after the step had nothing to ask.
    /// </summary>
    /// <returns>
    /// How many files were queued.
    /// </returns>
    /// <param name="waiting">
    /// <see langword="false"/> to leave the files that wait for MusicBrainz alone (it is switched off, or its pause still lasts).
    /// </param>
    public Task<int> RequeueCreditsAsync(bool waiting = true)
    {
        var now = time.GetUtcNow().ToUnixTimeMilliseconds();
        return writer.ExecuteAsync(c => c.Execute(
            $"""
            UPDATE enrichment_step SET credits_step = 'pending', updated_at = @now
            WHERE {(waiting ? "credits_step = 'waiting' OR " : string.Empty)}(credits_step = 'done' AND EXISTS (
                SELECT 1 FROM track_file tf JOIN track t ON t.id = tf.track_id JOIN recording r ON r.id = t.recording_id
                LEFT JOIN metadata_cache m ON m.provider = @provider AND m.key = r.mbid
                WHERE tf.file_id = enrichment_step.file_id AND r.mbid IS NOT NULL AND r.mbid <> ''
                    AND (m.key IS NULL OR (m.ttl IS NOT NULL AND m.fetched_at + m.ttl * 1000 <= @now))))
            """,
            ("@now", now), ("@provider", MusicBrainz.MusicBrainzClient.CreditsProvider)));
    }

    /// <summary>
    /// Queues the credits step of one file again (its recording was identified by the owner's choice).
    /// </summary>
    /// <param name="fileId">
    /// The file.
    /// </param>
    /// <returns>
    /// A task that completes when the step is queued.
    /// </returns>
    public Task RequeueCreditsOfFileAsync(long fileId) => SetCreditsStepAsync(fileId, EnrichmentStep.Pending);

    /// <summary>
    /// Reads the time before which MusicBrainz is not asked again (it did not answer a moment ago).
    /// </summary>
    /// <returns>
    /// The time, or <see cref="DateTimeOffset.MinValue"/> when no pause is set.
    /// </returns>
    public async Task<DateTimeOffset> GetRetryAfterAsync()
    {
        var stored = await cache.TryGetAsync(CandidatesProvider, RetryAfterKey).ConfigureAwait(false);
        return stored is { } found && long.TryParse(found.Payload, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var ms)
            ? DateTimeOffset.FromUnixTimeMilliseconds(ms)
            : DateTimeOffset.MinValue;
    }

    /// <summary>
    /// Stores the time before which MusicBrainz is not asked again; it survives the end of the process.
    /// </summary>
    /// <param name="at">
    /// The time.
    /// </param>
    /// <returns>
    /// A task that completes when the time is stored.
    /// </returns>
    public Task SetRetryAfterAsync(DateTimeOffset at)
    {
        return cache.PutAsync(CandidatesProvider, RetryAfterKey, at.ToUnixTimeMilliseconds().ToString(System.Globalization.CultureInfo.InvariantCulture), null);
    }

    /// <summary>
    /// Remembers the edition a file was downloaded from: identification takes the tags from it without a search.
    /// </summary>
    /// <param name="fileId">
    /// The file.
    /// </param>
    /// <param name="releaseMbid">
    /// The MBID of the edition.
    /// </param>
    /// <returns>
    /// A task that completes when the edition is stored.
    /// </returns>
    public Task SetKnownEditionAsync(long fileId, string releaseMbid)
    {
        return writer.ExecuteAsync(c => c.Execute("UPDATE enrichment_item SET known_release_mbid = @m WHERE file_id = @f", ("@m", releaseMbid), ("@f", fileId)));
    }

    /// <summary>
    /// Stores the candidates the owner chooses from.
    /// </summary>
    /// <param name="fileId">
    /// The file.
    /// </param>
    /// <param name="candidates">
    /// The candidates.
    /// </param>
    /// <returns>
    /// A task that completes when they are stored.
    /// </returns>
    public Task SaveCandidatesAsync(long fileId, IReadOnlyList<EnrichmentCandidate> candidates)
    {
        return cache.PutAsync(CandidatesProvider, "candidates:" + fileId.ToString(System.Globalization.CultureInfo.InvariantCulture), EnrichmentCandidate.ToJson(candidates), null);
    }

    /// <summary>
    /// Reads the candidates of a file.
    /// </summary>
    /// <param name="fileId">
    /// The file.
    /// </param>
    /// <returns>
    /// The candidates; empty when there are none.
    /// </returns>
    public async Task<IReadOnlyList<EnrichmentCandidate>> LoadCandidatesAsync(long fileId)
    {
        var stored = await cache.TryGetAsync(CandidatesProvider, "candidates:" + fileId.ToString(System.Globalization.CultureInfo.InvariantCulture)).ConfigureAwait(false);
        return stored is { } found ? EnrichmentCandidate.FromJson(found.Payload) : [];
    }

    /// <summary>
    /// Reads what «Подробнее о треке» shows for a track.
    /// </summary>
    /// <param name="trackId">
    /// The track.
    /// </param>
    /// <returns>
    /// The status; <see langword="null"/> for a track that is not part of the enrichment and carries no MusicBrainz identifier.
    /// </returns>
    public async Task<EnrichmentStatus?> GetStatusAsync(long trackId)
    {
        await writer.Ready.ConfigureAwait(false);
        var row = await writer.Database.ReadAsync(c =>
        {
            var item = c.Query(
                """
                SELECT i.file_id, i.outcome, i.summary, i.cover_pending FROM track_file tf JOIN enrichment_item i ON i.file_id = tf.file_id
                WHERE tf.track_id = @t ORDER BY tf.is_primary DESC, tf.file_id LIMIT 1
                """,
                r => (FileId: r.GetInt64(0), Outcome: EnrichmentOutcomes.Parse(r.GetString(1)), Summary: r.GetStringOrNull(2), CoverPending: r.GetInt64(3) == 1), ("@t", trackId));
            var recording = c.Query("SELECT r.mbid, r.title FROM track t JOIN recording r ON r.id = t.recording_id WHERE t.id = @t", r => (Mbid: r.GetStringOrNull(0), Title: r.GetString(1)), ("@t", trackId));
            var mbid = recording.Count > 0 ? recording[0].Mbid : null;
            var title = recording.Count > 0 ? recording[0].Title : null;
            if (item.Count > 0)
            {
                return ((long, EnrichmentOutcome, string?, bool, string?, string?)?)(item[0].FileId, item[0].Outcome, item[0].Summary, item[0].CoverPending, mbid, title);
            }

            // A track outside the enrichment that already carries a MusicBrainz identifier (tagged by another program) is «найдено».
            var known = c.Query(
                """
                SELECT tf.file_id, rel.title, rel.date FROM track t JOIN recording r ON r.id = t.recording_id
                JOIN track_file tf ON tf.track_id = t.id LEFT JOIN release rel ON rel.id = t.release_id
                WHERE t.id = @t AND r.mbid IS NOT NULL ORDER BY tf.is_primary DESC, tf.file_id LIMIT 1
                """,
                r => (FileId: r.GetInt64(0), Summary: Summary(r.GetStringOrNull(1), r.GetStringOrNull(2))), ("@t", trackId));
            return known.Count > 0 ? (known[0].FileId, EnrichmentOutcome.Found, known[0].Summary, false, mbid, title) : null;
        }).ConfigureAwait(false);
        if (row is not var (fileId, outcome, summary, coverPending, recordingMbid, recordingTitle))
        {
            return null;
        }

        var candidates = outcome == EnrichmentOutcome.NeedsReview ? await LoadCandidatesAsync(fileId).ConfigureAwait(false) : [];
        return new EnrichmentStatus(fileId, outcome, summary, candidates, coverPending, outcome == EnrichmentOutcome.Found ? recordingMbid : null, outcome == EnrichmentOutcome.Found ? recordingTitle : null);
    }

    /// <summary>
    /// Makes the line <c>OK Computer (1997)</c> from an album and a date.
    /// </summary>
    /// <param name="album">
    /// The album.
    /// </param>
    /// <param name="date">
    /// The release date.
    /// </param>
    /// <returns>
    /// The line, or <see langword="null"/> without an album.
    /// </returns>
    public static string? Summary(string? album, string? date)
    {
        if (string.IsNullOrWhiteSpace(album))
        {
            return null;
        }

        return date is { Length: >= 4 } && int.TryParse(date.AsSpan(0, 4), out var year) && year > 0 ? $"{album} ({year})" : album;
    }
}
