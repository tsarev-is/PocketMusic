using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Lyrics;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Metadata.Lrclib;

/// <summary>
/// How «Найти текст» ended.
/// </summary>
public enum LyricsFindResult
{
    /// <summary>
    /// Lyrics are stored now.
    /// </summary>
    Found,

    /// <summary>
    /// LRCLIB marks the recording as instrumental.
    /// </summary>
    Instrumental,

    /// <summary>
    /// LRCLIB does not know the recording.
    /// </summary>
    NotFound,

    /// <summary>
    /// The phone has no network.
    /// </summary>
    Offline,

    /// <summary>
    /// LRCLIB did not answer.
    /// </summary>
    Unavailable,

    /// <summary>
    /// LRCLIB is switched off in the settings.
    /// </summary>
    Disabled,
}

/// <summary>
/// What the lyrics screen does about lyrics that are not there: «Найти текст» and «Включить».
/// </summary>
public interface ILyricsFinder
{
    /// <summary>
    /// Gets whether LRCLIB is switched on.
    /// </summary>
    bool IsEnabled { get; }

    /// <summary>
    /// «Включить»: switches LRCLIB on.
    /// </summary>
    void Enable();

    /// <summary>
    /// «Найти текст»: asks LRCLIB about one track at once, whether it plays or not, and stores the answer.
    /// </summary>
    /// <param name="trackId">
    /// The track.
    /// </param>
    /// <param name="cancellationToken">
    /// Gives up.
    /// </param>
    /// <returns>
    /// How the search ended.
    /// </returns>
    Task<LyricsFindResult> FindAsync(long trackId, CancellationToken cancellationToken = default);
}

/// <summary>
/// How the lyrics step of a file ended.
/// </summary>
/// <param name="IsDone">
/// Whether the step is over; otherwise the file waits (a service that is switched off or did not answer).
/// </param>
/// <param name="RetryAt">
/// When a file that waits for the service is tried again.
/// </param>
/// <param name="IsDeferred">
/// Whether nothing was asked because music started to play: the step stays queued for the next portion.
/// </param>
public readonly record struct LyricsStepResult(bool IsDone, DateTimeOffset? RetryAt = null, bool IsDeferred = false)
{
    /// <summary>
    /// Gets the result of a step that did not ask because music plays.
    /// </summary>
    public static LyricsStepResult Deferred => new(false, null, true);

    /// <summary>
    /// Gets the result of a step that is over.
    /// </summary>
    public static LyricsStepResult Done => new(true);

    /// <summary>
    /// Gets the result of a step that waits for a switch.
    /// </summary>
    public static LyricsStepResult Waiting => new(false);
}

/// <summary>
/// Finds the lyrics of a track: the tags of its file first (they win and cost no request), then LRCLIB. The portions of the
/// enrichment call <see cref="RunStepAsync"/> for the files imported after this version; «Найти текст» calls
/// <see cref="FindAsync"/>. Nothing here is started by the player.
/// </summary>
public sealed class LyricsFinder : ILyricsFinder
{
    private readonly LibraryDbWriter _writer;
    private readonly LrclibClient _client;
    private readonly LyricsTagReader _tags;
    private readonly LyricsRepository _repository;
    private readonly ExternalServices _services;
    private readonly INetworkStatus? _network;
    private readonly MetadataTuning _tuning;
    private readonly TimeProvider _time;
    private readonly ILogger<LyricsFinder> _logger;
    private readonly Dictionary<long, Task<LyricsOutcome?>> _lookups = [];
    private long _pausedUntil;

    /// <summary>
    /// Runs the step that forgets an ended lookup; tests hold it back.
    /// </summary>
    internal TaskScheduler Forgetting { get; set; } = TaskScheduler.Default;

    /// <summary>
    /// Creates the finder.
    /// </summary>
    /// <param name="writer">
    /// The writer of the library database.
    /// </param>
    /// <param name="client">
    /// The client of LRCLIB.
    /// </param>
    /// <param name="tags">
    /// Reads the lyrics fields of a file.
    /// </param>
    /// <param name="repository">
    /// Told when lyrics change.
    /// </param>
    /// <param name="services">
    /// The switches of the external services.
    /// </param>
    /// <param name="network">
    /// The state of the network.
    /// </param>
    /// <param name="tuning">
    /// The recheck period and the pauses.
    /// </param>
    /// <param name="time">
    /// The clock.
    /// </param>
    /// <param name="logger">
    /// Log.
    /// </param>
    public LyricsFinder(LibraryDbWriter writer, LrclibClient client, LyricsTagReader tags, LyricsRepository repository, ExternalServices services,
        INetworkStatus? network, MetadataTuning tuning, TimeProvider time, ILogger<LyricsFinder> logger)
    {
        _writer = writer;
        _client = client;
        _tags = tags;
        _repository = repository;
        _services = services;
        _network = network;
        _tuning = tuning;
        _time = time;
        _logger = logger;
    }

    /// <inheritdoc />
    public bool IsEnabled => _services.IsEnabled(OutboundProvider.Lrclib);

    /// <inheritdoc />
    public void Enable() => _services.SetEnabled(OutboundProvider.Lrclib, true);

    /// <inheritdoc />
    public async Task<LyricsFindResult> FindAsync(long trackId, CancellationToken cancellationToken = default)
    {
        await _writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        if (await _writer.Database.ReadAsync(c => Load(c, "t.id = @id", trackId), cancellationToken).ConfigureAwait(false) is not { } subject)
        {
            return LyricsFindResult.NotFound;
        }

        if (subject.HasText || await TakeFromTagsAsync(subject, cancellationToken).ConfigureAwait(false))
        {
            return LyricsFindResult.Found;
        }

        if (!IsEnabled)
        {
            return LyricsFindResult.Disabled;
        }

        if (_network is { IsConnected: false })
        {
            return LyricsFindResult.Offline;
        }

        var outcome = await LookupAsync(subject, OutboundIntent.TrackDetails, cancellationToken).ConfigureAwait(false);
        if (outcome is null && IsEnabled)
        {
            // The tags or the recording of the track changed while LRCLIB answered: the track is asked about once more as it is now.
            subject = await _writer.Database.ReadAsync(c => Load(c, "t.id = @id", trackId), cancellationToken).ConfigureAwait(false);
            outcome = subject is null ? LyricsOutcome.None
                : subject.HasText ? subject.Outcome
                : await LookupAsync(subject, OutboundIntent.TrackDetails, cancellationToken).ConfigureAwait(false) ?? LyricsOutcome.Unavailable;
        }

        return outcome switch
        {
            LyricsOutcome.Synced or LyricsOutcome.Plain => LyricsFindResult.Found,
            LyricsOutcome.Instrumental => LyricsFindResult.Instrumental,
            LyricsOutcome.None => LyricsFindResult.NotFound,
            LyricsOutcome.Unavailable => _network is { IsConnected: false } ? LyricsFindResult.Offline : LyricsFindResult.Unavailable,
            _ => LyricsFindResult.Disabled,
        };
    }

    /// <summary>
    /// Tells which of the tracks that changed would be asked about differently now: their recording has «текста нет», and their
    /// tags give LRCLIB another query than the one that was answered. A rescan that changes nothing about a track names none.
    /// </summary>
    /// <param name="trackIds">
    /// The tracks that changed.
    /// </param>
    /// <param name="cancellationToken">
    /// Gives up.
    /// </param>
    /// <returns>
    /// The tracks whose lyrics step has to run again.
    /// </returns>
    public async Task<IReadOnlyList<long>> ChangedQueriesAsync(IReadOnlyList<long> trackIds, CancellationToken cancellationToken = default)
    {
        await _writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        return await _writer.Database.ReadAsync(c => trackIds.Chunk(400)
            .SelectMany(part => WithoutLyrics(c, part))
            .Where(id => Load(c, "t.id = @id", id) is { Outcome: LyricsOutcome.None } subject && subject.StoredQuery != subject.Query.Key)
            .ToList(), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs the lyrics step of a file in a portion of the enrichment.
    /// </summary>
    /// <param name="fileId">
    /// The file.
    /// </param>
    /// <param name="intent">
    /// The purpose of the requests of the portion.
    /// </param>
    /// <param name="cancellationToken">
    /// Stops the work.
    /// </param>
    /// <param name="mayAsk">
    /// Asked again right before each request leaves; when it says no (music plays), nothing is sent and the step is deferred.
    /// </param>
    /// <returns>
    /// Whether the step is over, or what the file waits for.
    /// </returns>
    public async Task<LyricsStepResult> RunStepAsync(long fileId, OutboundIntent intent, CancellationToken cancellationToken, Func<bool>? mayAsk = null)
    {
        if (await _writer.Database.ReadAsync(c => Load(c, "tf.file_id = @id", fileId), cancellationToken).ConfigureAwait(false) is not { } subject)
        {
            return LyricsStepResult.Done;
        }

        // A text that is stored (from the tags, or found for another track of the recording) needs no request.
        if (subject.HasText || await TakeFromTagsAsync(subject, cancellationToken).ConfigureAwait(false))
        {
            return LyricsStepResult.Done;
        }

        var now = _time.GetUtcNow();
        var sameQuery = subject.StoredQuery == subject.Query.Key;
        switch (subject.Outcome)
        {
            case LyricsOutcome.Instrumental when sameQuery:
            case LyricsOutcome.None when sameQuery && subject.RetryAt is { } recheck && now < recheck:
                return LyricsStepResult.Done;
        }

        if (!IsEnabled)
        {
            return LyricsStepResult.Waiting;
        }

        if (subject is { Outcome: LyricsOutcome.Unavailable, RetryAt: { } retry } && now < retry)
        {
            return new LyricsStepResult(false, retry);
        }

        // LRCLIB did not answer a moment ago: the rest of the portion does not wait for it again.
        var paused = DateTimeOffset.FromUnixTimeMilliseconds(Interlocked.Read(ref _pausedUntil));
        if (now < paused)
        {
            return new LyricsStepResult(false, paused);
        }

        LyricsOutcome? outcome;
        try
        {
            // An automatic lookup is not shared with a lookup of the owner: what it was not allowed to ask is asked by the owner's.
            outcome = mayAsk is null
                ? await LookupAsync(subject, intent, cancellationToken).ConfigureAwait(false)
                : await LookupOnceAsync(subject, intent, mayAsk).WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (PlaybackDeferredException)
        {
            return LyricsStepResult.Deferred;
        }

        return outcome switch
        {
            LyricsOutcome.Unavailable => new LyricsStepResult(false, await RetryAtAsync(subject.RecordingId, cancellationToken).ConfigureAwait(false)),
            null or LyricsOutcome.Unchecked => LyricsStepResult.Waiting,
            _ => LyricsStepResult.Done,
        };
    }

    // Only these can have a changed question, and they are few: the whole question is not built for every track of a large change.
    private static IReadOnlyList<long> WithoutLyrics(SqliteConnection c, IReadOnlyList<long> trackIds)
    {
        var (list, parameters) = Sql.InList(trackIds);
        return c.Query(
            $"SELECT t.id FROM track t JOIN lyrics l ON l.recording_id = t.recording_id WHERE t.id IN {list} AND l.outcome = 'none' ORDER BY t.id",
            r => r.GetInt64(0), parameters);
    }

    /// <summary>
    /// Asks LRCLIB about a recording and stores the answer. Two lookups of one recording at the same time (a portion and «Найти
    /// текст», two tracks of the recording) are one request.
    /// </summary>
    /// <returns>
    /// The outcome the recording has after the lookup, as it is stored: when another writer stored lyrics meanwhile (the tags of
    /// a file, another lookup), theirs. <see langword="null"/> when nothing was asked or stored: the service is switched off, or
    /// the track got other tags or another recording while LRCLIB answered.
    /// </returns>
    private async Task<LyricsOutcome?> LookupAsync(Subject subject, OutboundIntent intent, CancellationToken cancellationToken)
    {
        Task<LyricsOutcome?> lookup;
        lock (_lookups)
        {
            // One that has ended is not shared: a caller that asks again after it wants a new answer.
            if (!_lookups.TryGetValue(subject.RecordingId, out lookup!) || lookup.IsCompleted)
            {
                // The request has its own time-out; it is not tied to the caller that happened to start it.
                lookup = Task.Run(() => LookupOnceAsync(subject, intent), CancellationToken.None);
                _lookups[subject.RecordingId] = lookup;
                _ = lookup.ContinueWith(
                    ended =>
                    {
                        lock (_lookups)
                        {
                            if (_lookups.GetValueOrDefault(subject.RecordingId) == ended)
                            {
                                _lookups.Remove(subject.RecordingId);
                            }
                        }
                    },
                    Forgetting);
            }
        }

        return await lookup.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<LyricsOutcome?> LookupOnceAsync(Subject subject, OutboundIntent intent, Func<bool>? mayAsk = null)
    {
        LrclibAnswer? answer;
        try
        {
            // A deferral (music started) leaves here: nothing was asked, so nothing is stored.
            answer = await _client.FindAsync(subject.Query, intent, mayAsk, CancellationToken.None).ConfigureAwait(false);
        }
        catch (OutboundServiceDisabledException)
        {
            return null;
        }
        catch (MetadataUnavailableException exception)
        {
            _logger.LogInformation("LRCLIB is not available ({Reason}); the lyrics are looked for later.", exception.Message);
            answer = null;
        }

        var now = _time.GetUtcNow();
        var (outcome, text) = answer switch
        {
            null => (LyricsOutcome.Unavailable, (LyricsText?)null),
            { Kind: LrclibAnswerKind.Synced } => (LyricsOutcome.Synced, new LyricsText(answer.Plain, answer.SyncedLrc)),
            { Kind: LrclibAnswerKind.Plain } => (LyricsOutcome.Plain, new LyricsText(answer.Plain, null)),
            { Kind: LrclibAnswerKind.Instrumental } => (LyricsOutcome.Instrumental, null),
            _ => (LyricsOutcome.None, null),
        };
        if (outcome == LyricsOutcome.Unavailable)
        {
            Interlocked.Exchange(ref _pausedUntil, (now + _tuning.UnavailableBackoff).ToUnixTimeMilliseconds());
        }

        var stored = await _writer.ExecuteAsync(c =>
        {
            // The answer belongs to the question that was asked. Identification may have given the track another recording, or its
            // tags may have changed, while LRCLIB answered: then the answer is dropped and the track is asked about again.
            if (Load(c, "t.id = @id", subject.TrackId) is not { } current || current.RecordingId != subject.RecordingId || current.Query.Key != subject.Query.Key)
            {
                return (LyricsOutcome?)null;
            }

            long? retryAt = outcome switch
            {
                LyricsOutcome.None => (now + _tuning.LyricsRecheckAfter).ToUnixTimeMilliseconds(),
                LyricsOutcome.Unavailable => (now + Pause(c.Scalar<long?>("SELECT attempts FROM lyrics WHERE recording_id = @r", ("@r", subject.RecordingId)) ?? 0)).ToUnixTimeMilliseconds(),
                _ => null,
            };
            LyricsRepository.SaveLookup(c, subject.RecordingId, outcome, text, subject.Query.Key, now.ToUnixTimeMilliseconds(), retryAt);

            // What is stored now speaks for the recording: a text another writer stored meanwhile is not overwritten by an answer
            // without one, and the caller hears of that text, not of «текста нет».
            return LyricsOutcomes.Parse(c.Scalar<string?>("SELECT outcome FROM lyrics WHERE recording_id = @r", ("@r", subject.RecordingId)));
        }).ConfigureAwait(false);
        if (stored is not null)
        {
            _repository.NotifyChanged();
        }

        return stored;
    }

    /// <summary>
    /// Gets the pause after one more «сервис недоступен»: one hour, doubled with every failure in a row, a day at most.
    /// </summary>
    private TimeSpan Pause(long failuresBefore)
    {
        var pause = _tuning.LyricsRetryPause.TotalSeconds * Math.Pow(2, Math.Min(failuresBefore, 16));
        return TimeSpan.FromSeconds(Math.Min(pause, _tuning.LyricsRetryPauseLimit.TotalSeconds));
    }

    private async Task<DateTimeOffset?> RetryAtAsync(long recordingId, CancellationToken cancellationToken)
    {
        var at = await _writer.Database.ReadAsync(c => c.Scalar<long?>("SELECT retry_at FROM lyrics WHERE recording_id = @r", ("@r", recordingId)), cancellationToken).ConfigureAwait(false);
        return at is { } ms ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : null;
    }

    /// <summary>
    /// Reads the lyrics fields of the file of the track: a text found there is stored and no request is made.
    /// </summary>
    private async Task<bool> TakeFromTagsAsync(Subject subject, CancellationToken cancellationToken)
    {
        if (subject.Path is null || _tags.TryRead(subject.Path) is not { Readable: true, Lyrics: { } lyrics })
        {
            return false;
        }

        var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
        var saved = await _writer.ExecuteAsync(c =>
            c.Scalar<long?>("SELECT recording_id FROM track WHERE id = @t", ("@t", subject.TrackId)) == subject.RecordingId
            && (subject.FileId is { } file ? LyricsRepository.SaveFromTags(c, subject.RecordingId, lyrics, file, now) : false), cancellationToken).ConfigureAwait(false);
        if (saved)
        {
            _repository.NotifyChanged();
        }

        return saved;
    }

    private static Subject? Load(SqliteConnection c, string where, long id)
    {
        var rows = c.Query(
            $"""
            SELECT t.id, t.recording_id, coalesce(t.title_override, rec.title),
                coalesce((SELECT a.name FROM recording_credit ra JOIN artist a ON a.id = ra.artist_id
                    WHERE ra.recording_id = t.recording_id AND a.kind = 'normal' ORDER BY ra.role <> 'primary', ra.position, a.id LIMIT 1),
                    CASE WHEN aa.kind = 'normal' THEN aa.name END, ''),
                r.title,
                coalesce(rec.duration_ms, (SELECT f.duration_ms FROM track_file df JOIN file f ON f.id = df.file_id
                    WHERE df.track_id = t.id ORDER BY df.is_primary DESC, f.id LIMIT 1)),
                (SELECT f.path FROM track_file pf JOIN file f ON f.id = pf.file_id
                    WHERE pf.track_id = t.id AND f.publish_state = 'published' ORDER BY pf.is_primary DESC, f.id LIMIT 1),
                l.outcome, l.retry_at, l.query,
                (SELECT f.id FROM track_file pf JOIN file f ON f.id = pf.file_id
                    WHERE pf.track_id = t.id AND f.publish_state = 'published' ORDER BY pf.is_primary DESC, f.id LIMIT 1)
            FROM track t JOIN recording rec ON rec.id = t.recording_id
            LEFT JOIN release r ON r.id = t.release_id LEFT JOIN artist aa ON aa.id = r.album_artist_id
            LEFT JOIN lyrics l ON l.recording_id = t.recording_id
            {(where.StartsWith("tf.", StringComparison.Ordinal) ? "JOIN track_file tf ON tf.track_id = t.id" : string.Empty)}
            WHERE {where} AND t.state <> 'deleted'
            ORDER BY t.id LIMIT 1
            """,
            r => new Subject(r.GetInt64(0), r.GetInt64(1),
                new LyricsQuery(r.GetString(2), r.GetString(3), r.GetStringOrNull(4), r.GetInt64OrNull(5)), r.GetStringOrNull(6),
                LyricsOutcomes.Parse(r.GetStringOrNull(7)), r.GetInt64OrNull(8) is { } retry ? DateTimeOffset.FromUnixTimeMilliseconds(retry) : null, r.GetStringOrNull(9),
                r.GetInt64OrNull(10)),
            ("@id", id));
        return rows.Count == 0 ? null : rows[0];
    }

    private sealed record Subject(long TrackId, long RecordingId, LyricsQuery Query, string? Path, LyricsOutcome Outcome, DateTimeOffset? RetryAt, string? StoredQuery,
        long? FileId)
    {
        public bool HasText => Outcome is LyricsOutcome.Synced or LyricsOutcome.Plain;
    }
}
