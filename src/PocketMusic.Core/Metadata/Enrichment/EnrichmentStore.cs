using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Metadata.Lrclib;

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
    /// identified on their own, every file gets its lyrics step, and every imported one its credits step; the credits of what the scanner
    /// found are left until the owner asks. Called inside the transaction that indexes the file.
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
        // Lyrics and credits: every file that is imported from now on, by whatever import path. What the scanner finds in the collection
        // folder is not an import (the first scan of an old collection finds everything): only its lyrics are looked for.
        c.Execute(
            "INSERT OR IGNORE INTO enrichment_step (file_id, lyrics_step, credits_step, created_at, updated_at) VALUES (@f, 'pending', @credits, @now, @now)",
            ("@f", fileId), ("@credits", source == ProvenanceSource.LocalScan ? "off" : "pending"), ("@now", now));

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
        var keep = request with { KeepTrack = true };
        var albums = CompilationAssembly.AlbumsOf(c, [keep]);
        var outcome = LibraryIndexer.Index(c, keep, now);
        return (outcome, CompilationAssembly.Assemble(c, albums, now));
    }

    /// <summary>
    /// Both places of the files a rewrite moves or replaces now. Until its journal is closed, only the rewrite tells which of them is which: the scanner
    /// leaves them alone.
    /// </summary>
    internal const string UnfinishedSwapPaths =
        """
        SELECT write_target AS path FROM enrichment_item WHERE write_state = 'swapped' AND write_target IS NOT NULL
        UNION SELECT write_old FROM enrichment_item WHERE write_state = 'swapped' AND write_old IS NOT NULL
        """;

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
    /// Reads the next pending files: those no service was asked about first, then the ones that were tried before.
    /// </summary>
    /// <param name="count">
    /// The size of the portion.
    /// </param>
    /// <param name="cancellationToken">
    /// Gives up.
    /// </param>
    /// <returns>
    /// The file IDs in order.
    /// </returns>
    public async Task<IReadOnlyList<long>> NextPendingAsync(int count, CancellationToken cancellationToken = default)
    {
        await writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        return await writer.Database.ReadAsync(c =>
        {
            // Every selection goes along its index in the order of the files and stops at the size of the portion.
            List<(long Id, long Tries, bool IsStep)> Read(string from, bool isStep = true) =>
                c.Query(from + " LIMIT @n", r => (r.GetInt64(0), r.GetInt64(1), isStep), ("@n", count));
            string Step(string column, string tried) =>
                $"""
                SELECT s.file_id, coalesce(i.attempts, 0) FROM enrichment_step s LEFT JOIN enrichment_item i ON i.file_id = s.file_id AND i.outcome = 'pending'
                WHERE s.{column} = 'pending' AND coalesce(i.attempts, 0) {tried} ORDER BY s.file_id
                """;
            const string Item = "SELECT file_id, attempts FROM enrichment_item WHERE outcome = 'pending'";
            List<(long Id, long Tries, bool IsStep)> found = [.. Read(Item + " AND attempts = 0 ORDER BY file_id", isStep: false), .. Read(Step("lyrics_step", "= 0")), .. Read(Step("credits_step", "= 0"))];
            if (found.Select(f => f.Id).Distinct().Count() < count)
            {
                found.AddRange([.. Read(Item + " AND attempts > 0 ORDER BY file_id", isStep: false), .. Read(Step("lyrics_step", "> 0")), .. Read(Step("credits_step", "> 0"))]);
            }

            // What a file is goes before the words and the credits of it: with a service that answers seldom the names would never have their turn.
            return (IReadOnlyList<long>)[.. found.OrderBy(f => f.Tries).ThenBy(f => f.IsStep).ThenBy(f => f.Id).Select(f => f.Id).Distinct().Take(count)];
        }, cancellationToken).ConfigureAwait(false);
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

    /// <summary>
    /// Puts a file off while the pause after an outage lasts. Nothing was tried, so it does not count as an attempt: the files a service did not answer
    /// about go after the ones it was not asked about.
    /// </summary>
    /// <param name="fileId">
    /// The file.
    /// </param>
    /// <param name="coverPending">
    /// Whether only its cover is left.
    /// </param>
    /// <returns>
    /// A task that completes when the outcome is stored.
    /// </returns>
    public Task PutOffAsync(long fileId, bool coverPending = false)
    {
        var now = time.GetUtcNow().ToUnixTimeMilliseconds();
        return writer.ExecuteAsync(c =>
        {
            SetOutcome(c, fileId, EnrichmentOutcome.Unavailable, null, coverPending, now);
            c.Execute("UPDATE enrichment_item SET attempts = attempts - 1 WHERE file_id = @f", ("@f", fileId));
        });
    }

    /// <summary>
    /// «Оставить как есть» of a file whose edition was to be chosen: the tags are the owner's from now on, for every automatic change.
    /// </summary>
    /// <param name="fileId">
    /// The file.
    /// </param>
    /// <returns>
    /// A task that completes when it is stored.
    /// </returns>
    public Task KeepAsync(long fileId)
    {
        var now = time.GetUtcNow().ToUnixTimeMilliseconds();
        return writer.ExecuteAsync(c =>
        {
            SetOutcome(c, fileId, EnrichmentOutcome.Kept, null, false, now);
            OwnerEdits.Record(c, fileId, now);
        });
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

                // The owner asks for the names of MusicBrainz now: what the owner decided about the former names does not stand against them. What the owner
                // wrote and the file does not have yet still goes into it.
                OwnerEdits.Reopen(c, fileId);
                c.Execute("DELETE FROM tidy_name WHERE file_id = @f AND state IN ('kept', 'undone')", ("@f", fileId));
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

        // A file without a row (indexed before the steps were there) gets none here: RequeueLyricsAsync adds its lyrics step.
        return writer.ExecuteAsync(c => c.Execute(
            $"UPDATE enrichment_step SET {column} = @s, updated_at = @now WHERE file_id = @f",
            ("@s", EnrichmentSteps.Name(step)), ("@now", now), ("@f", fileId)));
    }

    /// <summary>
    /// Queues the lyrics step of the files whose wait is over: a recording that has no outcome yet (its tags gave it another
    /// recording, the text of a tag is gone), «текста нет» whose recheck period passed, and «сервис недоступен» whose pause passed. A file
    /// without steps (imported before 0023, found by the scanner, restored from a backup) gets the lyrics step alone.
    /// </summary>
    /// <param name="all">
    /// <see langword="true"/> to queue every file that waits (LRCLIB was switched on); otherwise only those whose time has come.
    /// </param>
    /// <param name="withYouTube">
    /// Whether YouTube Music can be asked: then «текста нет» of LRCLIB alone is not waited for, the track is asked about once more.
    /// </param>
    /// <returns>
    /// How many files were queued.
    /// </returns>
    public Task<int> RequeueLyricsAsync(bool all = false, bool withYouTube = false)
    {
        var now = time.GetUtcNow().ToUnixTimeMilliseconds();
        return writer.ExecuteAsync(c => c.Execute(
            """
            INSERT INTO enrichment_step (file_id, lyrics_step, credits_step, created_at, updated_at)
            SELECT f.id, 'pending', 'off', @now, @now FROM file f
            WHERE f.publish_state = 'published' AND NOT EXISTS (SELECT 1 FROM enrichment_step s WHERE s.file_id = f.id)
                AND EXISTS (SELECT 1 FROM track_file tf JOIN track t ON t.id = tf.track_id WHERE tf.file_id = f.id AND t.state <> 'deleted')
            """,
            ("@now", now)) + c.Execute(
            $"""
            UPDATE enrichment_step SET lyrics_step = 'pending', updated_at = @now
            WHERE lyrics_step IN ('waiting', 'done') AND ({(all ? "lyrics_step = 'waiting' OR " : string.Empty)}EXISTS (
                    SELECT 1 FROM track_file tf JOIN track t ON t.id = tf.track_id LEFT JOIN lyrics l ON l.recording_id = t.recording_id
                    WHERE tf.file_id = enrichment_step.file_id AND t.state <> 'deleted' AND (l.recording_id IS NULL
                        OR l.outcome IN ('none', 'unavailable') AND coalesce(l.retry_at, 0) <= @now
                        OR l.outcome <> 'unavailable' AND lyrics_step = 'waiting'
                        {(withYouTube ? "OR l.outcome = 'none' AND coalesce(l.query, '') NOT LIKE '%" + LyricsFinder.AskedYouTube + "%'" : string.Empty)})))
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
                    AND (m.key IS NULL OR (m.ttl IS NOT NULL AND (m.fetched_at + m.ttl * 1000 <= @now OR m.fetched_at > @ahead)))))
            """,
            ("@now", now), ("@ahead", now + (long)MetadataCache.ClockSkew.TotalMilliseconds), ("@provider", MusicBrainz.MusicBrainzClient.CreditsProvider)));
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

        // A pause stored while the clock of the phone was wrong ends with it: it would last until that far day.
        return stored is { } found && found.FetchedAt <= time.GetUtcNow() + MetadataCache.ClockSkew && long.TryParse(found.Payload, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var ms)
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
