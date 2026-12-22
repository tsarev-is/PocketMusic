using Microsoft.Extensions.Logging;
using PocketMusic.Core.Recommendations.Signals;

namespace PocketMusic.Core.Playback.Journal;

/// <summary>
/// Command intent recorded by the playback coordinator prior to a track change.
/// </summary>
public enum JournalTransitionIntent
{
    /// <summary>
    /// No explicit coordinator command intent; fall back to the Media3 transition reason.
    /// </summary>
    None,

    /// <summary>
    /// Natural track completion or single-track repeat.
    /// </summary>
    Completed,

    /// <summary>
    /// Explicit Next command on any surface or external media controller.
    /// </summary>
    SkipNext,

    /// <summary>
    /// Explicit Previous command moving to a different track.
    /// </summary>
    SkipPrev,

    /// <summary>
    /// Explicit switch to another track via tap, JumpTo, PlayContext, ReplaceQueue, Continue, or Undo.
    /// </summary>
    SeekAway,

    /// <summary>
    /// «Не сейчас» on the playing track. Closes the listen like <see cref="SkipNext"/>, but the reaction is the only signal.
    /// </summary>
    Reaction,
}

/// <summary>
/// Fallback transition reason mirroring Media3 <c>Player.MEDIA_ITEM_TRANSITION_REASON_*</c> constants.
/// </summary>
public enum MediaTransitionReason
{
    /// <summary>
    /// Media item repeated (<c>MEDIA_ITEM_TRANSITION_REASON_REPEAT = 0</c>).
    /// </summary>
    Repeat = 0,

    /// <summary>
    /// Automatic playback advance (<c>MEDIA_ITEM_TRANSITION_REASON_AUTO = 1</c>).
    /// </summary>
    Auto = 1,

    /// <summary>
    /// Seek to another media item (<c>MEDIA_ITEM_TRANSITION_REASON_SEEK = 2</c>).
    /// </summary>
    Seek = 2,

    /// <summary>
    /// Timeline/playlist replacement (<c>MEDIA_ITEM_TRANSITION_REASON_PLAYLIST_CHANGED = 3</c>).
    /// </summary>
    PlaylistChanged = 3,
}

/// <summary>
/// Kind of position discontinuity reported by the player.
/// </summary>
public enum DiscontinuityKind
{
    /// <summary>
    /// Seek within the current media item (including Previous restarting the current track at 0:00).
    /// </summary>
    Seek,

    /// <summary>
    /// Boundary transition between media items or repeat loop boundary.
    /// </summary>
    Transition,
}

/// <summary>
/// Reason playback was explicitly stopped.
/// </summary>
public enum StopReason
{
    /// <summary>
    /// Explicit Stop command (for example swiping away the notification).
    /// </summary>
    Stop,

    /// <summary>
    /// Sleep timer expired.
    /// </summary>
    SleepTimer,
}

/// <summary>
/// Pure core state machine for the listening journal (<c>play_event</c>): opens an event only when sound starts,
/// tracks unique played intervals, sessions, output routes, interruptions, periodic checkpoints, and startup recovery.
/// Runs on the player's application thread without blocking; all database writes are queued sequentially onto
/// <see cref="PlayEventRepository"/>.
/// </summary>
public sealed class ListeningJournal
{
    private readonly PlayEventRepository _repository;
    private readonly TimeProvider _clock;
    private readonly ILogger<ListeningJournal> _logger;
    private readonly JournalTuning _tuning;
    private readonly ExcludedSession? _excluded;

    private ActiveEvent? _open;
    private InterruptedSnapshot? _interrupted;
    private JournalTransitionIntent _pendingIntent;
    private EventRoute _currentRoute = EventRoute.Speaker;
    private string? _currentRouteName;
    private bool _hasInitialRoute;
    private long? _lastRouteChangeTimestamp;

    private string? _sessionId;
    private long? _lastSessionTrackId;
    private long? _lastSoundEndedTimestamp;
    private long? _lastSoundEndedUtcMs;

    private readonly Lock _recoveryLock = new();
    private Task? _recoveryTask;
    private bool _recovered;
    private volatile bool _pausedForRestore;
    private Task _pendingWrites = Task.CompletedTask;

    /// <summary>
    /// Creates a listening journal state machine.
    /// </summary>
    /// <param name="repository">
    /// Persistence repository over <c>play_event</c>.
    /// </param>
    /// <param name="clock">
    /// Wall-clock, time-zone, and monotonic clock provider.
    /// </param>
    /// <param name="logger">
    /// Diagnostic logger (receives only counters and error codes, never track IDs or titles).
    /// </param>
    /// <param name="tuning">
    /// Threshold configuration, or <see cref="JournalTuning.Default"/> when <see langword="null"/>.
    /// </param>
    /// <param name="excluded">
    /// The mode «Не учитывать эту сессию»: the journal tells it when music sounds and stops, and marks the listens it covers.
    /// </param>
    public ListeningJournal(
        PlayEventRepository repository,
        TimeProvider clock,
        ILogger<ListeningJournal> logger,
        JournalTuning? tuning = null,
        ExcludedSession? excluded = null)
    {
        _excluded = excluded;
        _repository = repository;
        _clock = clock;
        _logger = logger;
        _tuning = tuning ?? JournalTuning.Default;
    }

    /// <summary>
    /// Thresholds active on this journal instance.
    /// </summary>
    public JournalTuning Tuning => _tuning;

    /// <summary>
    /// Indicates whether an event is currently open (playing or in a short pause).
    /// </summary>
    public bool HasOpenEvent => _open is not null;

    /// <summary>
    /// Indicates whether an open event is currently paused and waiting within <see cref="JournalTuning.LongPauseThreshold"/>.
    /// </summary>
    public bool IsOpenEventPaused => _open is { IsPaused: true };

    /// <summary>
    /// Queue entry ID of the currently open event, or <see langword="null"/> when no event is open.
    /// </summary>
    public long? OpenQueueEntryId => _open?.Entry.EntryId;

    /// <summary>
    /// Closes any dangling open events from a previous process run with <see cref="PlayEndReason.Killed"/> and seeds
    /// session continuity from the latest stored event. Safe to call multiple times per process; runs once.
    /// </summary>
    /// <param name="cancellationToken">
    /// Cancels while waiting for the database writer.
    /// </param>
    /// <returns>
    /// A task that completes once dangling events are closed and session state is seeded.
    /// </returns>
    public Task RecoverAsync(CancellationToken cancellationToken = default)
    {
        Task task;
        lock (_recoveryLock)
        {
            if (_recovered)
            {
                return Task.CompletedTask;
            }

            task = _recoveryTask ??= RecoverCoreAsync();
        }

        return cancellationToken.CanBeCanceled ? task.WaitAsync(cancellationToken) : task;
    }

    /// <summary>
    /// Waits for all queued journal database operations to finish.
    /// </summary>
    /// <returns>
    /// A task that completes when all pending inserts, checkpoints, and closes have committed.
    /// </returns>
    public Task FlushAsync() => _pendingWrites;

    /// <summary>
    /// Stops opening events and waits for the queued writes before a restore replaces the database. The open event is closed
    /// earlier, on the player thread, by the playback reset of the restore.
    /// </summary>
    /// <returns>
    /// A task that completes when no journal write is pending.
    /// </returns>
    internal Task BeforeRestoreSwitchAsync()
    {
        _pausedForRestore = true;
        return FlushAsync();
    }

    /// <summary>
    /// Forgets the session state of the replaced database (its track IDs mean nothing in the restored one) and recovers from
    /// the restored database.
    /// </summary>
    /// <param name="switched">
    /// Whether the restored database is in place.
    /// </param>
    /// <returns>
    /// A task that completes when the journal works again.
    /// </returns>
    internal async Task AfterRestoreSwitchAsync(bool switched)
    {
        try
        {
            if (!switched)
            {
                return;
            }

            _interrupted = null;
            _pendingIntent = JournalTransitionIntent.None;
            lock (_recoveryLock)
            {
                _sessionId = null;
                _lastSessionTrackId = null;
                _lastSoundEndedTimestamp = null;
                _lastSoundEndedUtcMs = null;
                _recovered = false;
                _recoveryTask = null;
            }

            await RecoverAsync().ConfigureAwait(false);
        }
        finally
        {
            _pausedForRestore = false;
        }
    }

    /// <summary>
    /// Sets the initial audio route at service startup without marking it as a dynamic route switch.
    /// </summary>
    /// <param name="device">
    /// Initial output device.
    /// </param>
    public void SetInitialRoute(OutputDevice device)
    {
        (_currentRoute, _currentRouteName) = JournalCodes.MapOutput(device);
        _hasInitialRoute = true;
    }

    /// <summary>
    /// Records an audio output route update from <c>AudioOutputMonitor</c>. Does not close an open event or overwrite
    /// its start route; arms the 3-second <c>route_change_skip</c> window when the route actually changed.
    /// </summary>
    /// <param name="device">
    /// New active output device.
    /// </param>
    public void RouteChanged(OutputDevice device)
    {
        var (nextRoute, nextName) = JournalCodes.MapOutput(device);
        if (!_hasInitialRoute)
        {
            _currentRoute = nextRoute;
            _currentRouteName = nextName;
            _hasInitialRoute = true;
            return;
        }

        if (nextRoute != _currentRoute || !string.Equals(nextName, _currentRouteName, StringComparison.Ordinal))
        {
            _currentRoute = nextRoute;
            _currentRouteName = nextName;
            _lastRouteChangeTimestamp = _clock.GetTimestamp();
        }
    }

    /// <summary>
    /// Records the command intent for the upcoming track transition.
    /// </summary>
    /// <param name="intent">
    /// Explicit command intent.
    /// </param>
    public void SetNextTransitionIntent(JournalTransitionIntent intent)
    {
        _pendingIntent = intent;
    }

    /// <summary>
    /// Called when audio actually starts playing for <paramref name="entry"/>.
    /// If the same queue entry was in a short pause, resumes the existing event; if paused longer than the threshold,
    /// closes the old event as <see cref="PlayEndReason.Interrupted"/> and opens a new event inheriting <see cref="QueueEntry.Origin"/>.
    /// </summary>
    /// <param name="entry">
    /// Queue entry that is now sounding.
    /// </param>
    /// <param name="recordingId">
    /// Recording ID of the track (0 to resolve from <c>track</c> in the writer transaction).
    /// </param>
    /// <param name="durationMs">
    /// Track duration in milliseconds (0 when not yet known).
    /// </param>
    /// <param name="positionMs">
    /// Track position in milliseconds where audio began.
    /// </param>
    public void SoundStarted(QueueEntry entry, long recordingId = 0, long durationMs = 0, long positionMs = 0)
    {
        CheckPauseTimeout();

        if (_open is not null)
        {
            if (_open.Entry.EntryId == entry.EntryId)
            {
                Resumed(positionMs);
                return;
            }

            var reason = ResolveReason(_pendingIntent, null);
            _pendingIntent = JournalTransitionIntent.None;
            CloseOpen(reason, ComputeCloseSignalIgnore(reason));
        }

        _interrupted = null;
        _pendingIntent = JournalTransitionIntent.None;
        OpenNew(entry, recordingId, durationMs, Math.Max(0, positionMs));
    }

    /// <summary>
    /// Called when playback pauses. Checkpoints the open event without closing it (except for a sleep timer pause,
    /// which closes the event with <see cref="PlayEndReason.Stop"/>).
    /// </summary>
    /// <param name="reason">
    /// Cause of the pause.
    /// </param>
    /// <param name="positionMs">
    /// Current track position at pause, if available.
    /// </param>
    public void Paused(PauseReason reason, long? positionMs = null)
    {
        if (reason == PauseReason.SleepTimer)
        {
            Stopped(StopReason.SleepTimer, positionMs);
            return;
        }

        if (_open is null)
        {
            return;
        }

        if (_open.IsPaused)
        {
            // Keep the original pause reason and timestamp (for example focus_loss before FocusPolicy's 5-min fallback pause).
            return;
        }

        if (positionMs.HasValue)
        {
            _open.Intervals.AdvanceTo(positionMs.Value);
            _open.LastPositionMs = Math.Max(0, positionMs.Value);
        }

        var nowTs = _clock.GetTimestamp();
        var pausedUtc = CurrentEventUtcMs(_open);
        _open.IsPaused = true;
        _open.PauseReason = reason;
        _open.PausedTimestamp = nowTs;
        _open.PausedAtUtcMs = pausedUtc;
        _open.LastCheckpointTimestamp = nowTs;

        EnqueueCheckpoint(_open, pausedUtc, reason, pausedUtc);
    }

    /// <summary>
    /// Called when the same queue entry resumes playing after a pause.
    /// </summary>
    /// <param name="positionMs">
    /// Current track position on resume, if available.
    /// </param>
    public void Resumed(long? positionMs = null)
    {
        CheckPauseTimeout();

        if (_open is not null)
        {
            var wasPaused = _open.IsPaused;
            _open.IsPaused = false;
            _open.PauseReason = null;
            _open.PausedTimestamp = null;
            _open.PausedAtUtcMs = null;
            if (positionMs.HasValue)
            {
                _open.Intervals.ResetAnchor(positionMs.Value);
                _open.LastPositionMs = Math.Max(0, positionMs.Value);
            }

            if (wasPaused)
            {
                _open.LastCheckpointTimestamp = _clock.GetTimestamp();
                EnqueueCheckpoint(_open, CurrentEventUtcMs(_open), pauseReason: null, pausedAtUtc: null);
            }

            return;
        }

        if (_interrupted is { } previous)
        {
            _interrupted = null;
            var resumePos = positionMs ?? previous.PositionMs;
            OpenNew(previous.Entry, previous.RecordingId, previous.DurationMs, Math.Max(0, resumePos));
        }
    }

    /// <summary>
    /// Checks whether a paused open event has exceeded <see cref="JournalTuning.LongPauseThreshold"/> and, if so,
    /// closes it as <see cref="PlayEndReason.Interrupted"/> at the moment the pause began.
    /// </summary>
    /// <returns>
    /// <see langword="true"/> if an open event was closed due to a long pause; otherwise <see langword="false"/>.
    /// </returns>
    public bool CheckPauseTimeout()
    {
        if (_open is not { IsPaused: true, PausedTimestamp: { } pausedTs, PausedAtUtcMs: { } pausedUtc } ev)
        {
            return false;
        }

        if (_clock.GetElapsedTime(pausedTs) <= _tuning.LongPauseThreshold)
        {
            return false;
        }

        var ignore = ev.PauseReason switch
        {
            PauseReason.FocusLoss => SignalIgnoreReason.FocusLoss,
            PauseReason.Noisy => SignalIgnoreReason.OutputDisconnected,
            _ => SignalIgnoreReason.LongPause,
        };

        _interrupted = new InterruptedSnapshot(ev.Entry, ev.RecordingId, ev.DurationMs, ev.LastPositionMs);
        CloseOpen(PlayEndReason.Interrupted, ignore, overrideEndedAtUtc: pausedUtc, overrideEndedTimestamp: pausedTs);
        return true;
    }

    /// <summary>
    /// Records a 1-second playback position tick while audio is playing and writes periodic 5-second checkpoints.
    /// </summary>
    /// <param name="positionMs">
    /// Current playback position in milliseconds.
    /// </param>
    /// <param name="durationMs">
    /// Live stream duration in milliseconds, if known.
    /// </param>
    public void Tick(long positionMs, long? durationMs = null)
    {
        if (_open is null || _open.IsPaused)
        {
            CheckPauseTimeout();
            return;
        }

        if (durationMs is > 0)
        {
            _open.DurationMs = durationMs.Value;
        }

        _excluded?.Sounded();
        if (!_open.Excluded && _excluded?.IsActive == true)
        {
            _open.Excluded = true;
            EnqueueExclusion(_open);
        }

        _open.Intervals.AdvanceTo(positionMs);
        _open.LastPositionMs = Math.Max(0, positionMs);

        var nowTs = _clock.GetTimestamp();
        if (_clock.GetElapsedTime(_open.LastCheckpointTimestamp) >= _tuning.CheckpointInterval)
        {
            _open.LastCheckpointTimestamp = nowTs;
            var checkpointUtc = CurrentEventUtcMs(_open);
            EnqueueCheckpoint(_open, checkpointUtc, null, null);
        }
    }

    /// <summary>
    /// Handles a player position discontinuity (in-track seek or media item transition boundary).
    /// </summary>
    /// <param name="fromPositionMs">
    /// Position before the discontinuity.
    /// </param>
    /// <param name="toPositionMs">
    /// Position after the discontinuity.
    /// </param>
    /// <param name="kind">
    /// Whether this discontinuity is an in-track seek or an item boundary transition.
    /// </param>
    /// <param name="entryId">
    /// Optional queue entry ID associated with the discontinuity; when supplied, ignored if it does not match <see cref="OpenQueueEntryId"/>.
    /// </param>
    public void Discontinuity(long fromPositionMs, long toPositionMs, DiscontinuityKind kind, long? entryId = null)
    {
        if (_open is null || (entryId.HasValue && _open.Entry.EntryId != entryId.Value))
        {
            return;
        }

        if (kind == DiscontinuityKind.Seek)
        {
            _open.Intervals.Seek(fromPositionMs, toPositionMs, wasPlaying: !_open.IsPaused);
            _open.LastPositionMs = Math.Max(0, toPositionMs);
        }
        else if (!_open.IsPaused)
        {
            _open.Intervals.AdvanceTo(fromPositionMs);
            _open.LastPositionMs = Math.Max(0, fromPositionMs);
        }
    }

    /// <summary>
    /// Aligns the open event's anchor when a native seek adjustment snaps a previously applied seek target to a keyframe
    /// without re-counting the pre-seek interval.
    /// </summary>
    /// <param name="entryId">
    /// Queue entry ID of the seek callback.
    /// </param>
    /// <param name="requestedPositionMs">
    /// Seek target originally requested by the coordinator.
    /// </param>
    /// <param name="adjustedPositionMs">
    /// Actual seek position reported by the native player.
    /// </param>
    public void AlignSeekTarget(long entryId, long requestedPositionMs, long adjustedPositionMs)
    {
        if (_open is null || _open.Entry.EntryId != entryId)
        {
            return;
        }

        if (_open.LastPositionMs == Math.Max(0, requestedPositionMs))
        {
            _open.Intervals.ResetAnchor(adjustedPositionMs);
            _open.LastPositionMs = Math.Max(0, adjustedPositionMs);
        }
    }

    /// <summary>
    /// Closes the currently open event upon a media item transition (or repeat-one loop), resolving the closing reason
    /// from the coordinator's command intent with fallback to <paramref name="mediaReason"/>.
    /// </summary>
    /// <param name="nextEntry">
    /// Incoming queue entry, or <see langword="null"/> when reaching the end of the queue.
    /// </param>
    /// <param name="intent">
    /// Explicit command intent, or <see cref="JournalTransitionIntent.None"/> to use any previously armed intent or <paramref name="mediaReason"/>.
    /// </param>
    /// <param name="mediaReason">
    /// Fallback Media3 transition reason when no explicit command intent is present.
    /// </param>
    /// <param name="finalPositionMs">
    /// Final playback position reached on the outgoing track before the transition, if known.
    /// </param>
    /// <param name="goesOn">
    /// The next entry is still being looked for: the session lasts.
    /// </param>
    public void Transition(
        QueueEntry? nextEntry,
        JournalTransitionIntent intent = JournalTransitionIntent.None,
        MediaTransitionReason? mediaReason = null,
        long? finalPositionMs = null,
        bool goesOn = false)
    {
        CheckPauseTimeout();
        _interrupted = null;

        var effectiveIntent = intent != JournalTransitionIntent.None ? intent : _pendingIntent;
        _pendingIntent = JournalTransitionIntent.None;

        if (_open is null)
        {
            return;
        }

        if (!_open.IsPaused && finalPositionMs.HasValue)
        {
            _open.Intervals.AdvanceTo(finalPositionMs.Value);
            _open.LastPositionMs = Math.Max(0, finalPositionMs.Value);
        }

        var endReason = ResolveReason(effectiveIntent, mediaReason);
        var ignore = ComputeCloseSignalIgnore(endReason);
        CloseOpen(endReason, ignore, reactionSkip: effectiveIntent == JournalTransitionIntent.Reaction);
        if (nextEntry is null && !goesOn)
        {
            // The queue has ended: the music stopped by itself.
            _excluded?.Stopped();
        }
    }

    /// <summary>
    /// Closes the currently open event due to an explicit Stop command or sleep timer expiration.
    /// </summary>
    /// <param name="reason">
    /// Stop cause.
    /// </param>
    /// <param name="finalPositionMs">
    /// Final playback position before stopping, if known.
    /// </param>
    public void Stopped(StopReason reason = StopReason.Stop, long? finalPositionMs = null)
    {
        _ = reason;
        CheckPauseTimeout();
        _interrupted = null;
        _pendingIntent = JournalTransitionIntent.None;

        if (_open is null)
        {
            _excluded?.Stopped();
            return;
        }

        if (!_open.IsPaused && finalPositionMs.HasValue)
        {
            _open.Intervals.AdvanceTo(finalPositionMs.Value);
            _open.LastPositionMs = Math.Max(0, finalPositionMs.Value);
        }

        CloseOpen(PlayEndReason.Stop, signalIgnore: null);
        _excluded?.Stopped();
    }

    private async Task RecoverCoreAsync()
    {
        try
        {
            var closedCount = await _repository.CloseDanglingAsKilledAsync(CancellationToken.None).ConfigureAwait(false);
            if (closedCount > 0)
            {
                _logger.LogInformation("Closed {Count} dangling listening events on startup.", closedCount);
            }

            var latest = await _repository.GetLatestAsync(CancellationToken.None).ConfigureAwait(false);
            lock (_recoveryLock)
            {
                if (latest is not null && _sessionId is null)
                {
                    _sessionId = latest.SessionId;
                    _lastSessionTrackId = latest.TrackId;
                    _lastSoundEndedUtcMs = latest.PausedAtUtc ?? latest.EndedAtUtc ?? latest.LastCheckpointAtUtc;
                }

                _recovered = true;
                _recoveryTask = Task.CompletedTask;
            }
        }
        catch (Exception exception)
        {
            lock (_recoveryLock)
            {
                _recoveryTask = null;
            }

            _logger.LogError(exception, "Journal startup recovery failed (code {Code}).", "JRN-RECOVER-FAIL");
            throw;
        }
    }

    private void OpenNew(QueueEntry entry, long recordingId, long durationMs, long startPositionMs)
    {
        if (_pausedForRestore)
        {
            return;
        }

        var startedAtUtc = _clock.GetUtcNow();
        var startedUtcMs = startedAtUtc.ToUnixTimeMilliseconds();
        var tzOffsetMin = (int)Math.Round(_clock.LocalTimeZone.GetUtcOffset(startedAtUtc).TotalMinutes);
        var startedTs = _clock.GetTimestamp();

        var (sessionId, prevTrackId) = ResolveSession(startedUtcMs);
        var origin = entry.EffectiveOrigin;
        var excluded = _excluded?.IsActive == true;
        _excluded?.Sounded();
        var route = _currentRoute;
        var routeName = _currentRouteName;

        var newRow = new NewPlayEvent(
            TrackId: entry.TrackId,
            RecordingId: recordingId,
            SessionId: sessionId,
            StartedAtUtc: startedUtcMs,
            TzOffsetMin: tzOffsetMin,
            DurationMs: Math.Max(0, durationMs),
            InitialPositionMs: startPositionMs,
            SurfaceType: origin.SurfaceType,
            SurfaceId: origin.SurfaceId,
            InitiatedBy: origin.InitiatedBy.ToCode(),
            Route: route,
            RouteName: routeName,
            PrevTrackId: prevTrackId,
            ExposureId: origin.ExposureId,
            Excluded: excluded,
            ListId: origin.ListId,
            ListRow: origin.ListRow);

        var idSource = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        _open = new ActiveEvent(
            entry,
            recordingId,
            Math.Max(0, durationMs),
            startedAtUtc,
            startedTs,
            startPositionMs,
            idSource.Task)
        {
            Excluded = excluded,
        };

        EnqueueWrite(async () =>
        {
            try
            {
                var id = await _repository.InsertOpenAsync(newRow).ConfigureAwait(false);
                idSource.TrySetResult(id);
            }
            catch (Exception exception)
            {
                idSource.TrySetResult(-1);
                _logger.LogError(exception, "Journal insert failed (code {Code}).", "JRN-INSERT-FAIL");
            }
        });
    }

    private (string SessionId, long? PrevTrackId) ResolveSession(long startedUtcMs)
    {
        if (_sessionId is not null)
        {
            bool expired;
            if (_lastSoundEndedTimestamp is { } endedTs)
            {
                expired = _clock.GetElapsedTime(endedTs) > _tuning.SessionTimeout;
            }
            else if (_lastSoundEndedUtcMs is { } endedUtc)
            {
                var gapMs = startedUtcMs - endedUtc;
                expired = gapMs > (long)_tuning.SessionTimeout.TotalMilliseconds;
            }
            else
            {
                expired = false;
            }

            if (!expired)
            {
                return (_sessionId, _lastSessionTrackId);
            }
        }

        _sessionId = Guid.NewGuid().ToString("N");
        _lastSessionTrackId = null;
        return (_sessionId, null);
    }

    private void CloseOpen(
        PlayEndReason endReason,
        SignalIgnoreReason? signalIgnore,
        long? overrideEndedAtUtc = null,
        long? overrideEndedTimestamp = null,
        bool reactionSkip = false)
    {
        if (_open is not { } ev)
        {
            return;
        }

        _open = null;
        // The mode covers a listen that it met at any moment, also when it was switched on in the middle of the track.
        var excluded = ev.Excluded || !ev.IsPaused && _excluded?.IsActive == true;
        var endedAtUtc = overrideEndedAtUtc ?? CurrentEventUtcMs(ev);
        var lastSoundUtc = overrideEndedAtUtc ?? (ev.IsPaused && ev.PausedAtUtcMs.HasValue ? ev.PausedAtUtcMs.Value : endedAtUtc);
        var soundEndedTs = overrideEndedTimestamp ?? (ev.IsPaused && ev.PausedTimestamp.HasValue ? ev.PausedTimestamp.Value : _clock.GetTimestamp());
        var closingPauseReason = ev.IsPaused ? ev.PauseReason : null;
        var closingPausedAtUtc = ev.IsPaused ? ev.PausedAtUtcMs : null;

        _lastSessionTrackId = ev.Entry.TrackId;
        _lastSoundEndedTimestamp = soundEndedTs;
        _lastSoundEndedUtcMs = lastSoundUtc;

        var playedMs = ev.Intervals.PlayedMs;
        var maxPosMs = ev.Intervals.MaxPositionMs;
        var durationMs = ev.DurationMs > 0 ? (long?)ev.DurationMs : null;
        var idTask = ev.EventIdTask;

        EnqueueWrite(async () =>
        {
            var id = await idTask.ConfigureAwait(false);
            if (id <= 0)
            {
                return;
            }

            await _repository.CloseAsync(
                id,
                endedAtUtc,
                playedMs,
                maxPosMs,
                endReason,
                signalIgnore,
                durationMs,
                closingPauseReason,
                closingPausedAtUtc,
                excluded: excluded,
                reactionSkip: reactionSkip).ConfigureAwait(false);
        });
    }

    private void EnqueueCheckpoint(ActiveEvent ev, long checkpointUtc, PauseReason? pauseReason, long? pausedAtUtc)
    {
        var playedMs = ev.Intervals.PlayedMs;
        var maxPosMs = ev.Intervals.MaxPositionMs;
        var durationMs = ev.DurationMs > 0 ? (long?)ev.DurationMs : null;
        var idTask = ev.EventIdTask;

        EnqueueWrite(async () =>
        {
            var id = await idTask.ConfigureAwait(false);
            if (id <= 0)
            {
                return;
            }

            await _repository.CheckpointAsync(id, playedMs, maxPosMs, checkpointUtc, pauseReason, pausedAtUtc, durationMs)
                .ConfigureAwait(false);
        });
    }

    private void EnqueueExclusion(ActiveEvent ev)
    {
        var idTask = ev.EventIdTask;
        EnqueueWrite(async () =>
        {
            if (await idTask.ConfigureAwait(false) is > 0 and var id)
            {
                await _repository.ExcludeAsync(id).ConfigureAwait(false);
            }
        });
    }

    private SignalIgnoreReason? ComputeCloseSignalIgnore(PlayEndReason reason)
    {
        if (reason == PlayEndReason.Killed)
        {
            return SignalIgnoreReason.ProcessKilled;
        }

        if (reason is PlayEndReason.SkipNext or PlayEndReason.SkipPrev or PlayEndReason.SeekAway
            && _lastRouteChangeTimestamp is { } routeTs
            && _clock.GetElapsedTime(routeTs) <= _tuning.RouteChangeSkipWindow)
        {
            return SignalIgnoreReason.RouteChangeSkip;
        }

        return null;
    }

    private static PlayEndReason ResolveReason(JournalTransitionIntent intent, MediaTransitionReason? mediaReason) => intent switch
    {
        JournalTransitionIntent.Completed => PlayEndReason.Completed,
        JournalTransitionIntent.SkipNext or JournalTransitionIntent.Reaction => PlayEndReason.SkipNext,
        JournalTransitionIntent.SkipPrev => PlayEndReason.SkipPrev,
        JournalTransitionIntent.SeekAway => PlayEndReason.SeekAway,
        _ => mediaReason is MediaTransitionReason.Auto or MediaTransitionReason.Repeat
            ? PlayEndReason.Completed
            : PlayEndReason.SeekAway,
    };

    private long CurrentEventUtcMs(ActiveEvent ev)
    {
        var elapsedMs = (long)Math.Max(0, _clock.GetElapsedTime(ev.StartedTimestamp).TotalMilliseconds);
        return ev.StartedAtUtc.ToUnixTimeMilliseconds() + elapsedMs;
    }

    private void EnqueueWrite(Func<Task> operation)
    {
        _pendingWrites = ChainAsync(_pendingWrites, operation);
    }

    private async Task ChainAsync(Task previous, Func<Task> operation)
    {
        try
        {
            await previous.ConfigureAwait(false);
        }
        catch
        {
            // Logged by the failing operation itself.
        }

        try
        {
            await operation().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Journal persistence failed (code {Code}).", "JRN-WRITE-FAIL");
        }
    }

    private sealed class ActiveEvent
    {
        public ActiveEvent(
            QueueEntry entry,
            long recordingId,
            long durationMs,
            DateTimeOffset startedAtUtc,
            long startedTimestamp,
            long startPositionMs,
            Task<long> eventIdTask)
        {
            Entry = entry;
            RecordingId = recordingId;
            DurationMs = durationMs;
            StartedAtUtc = startedAtUtc;
            StartedTimestamp = startedTimestamp;
            LastCheckpointTimestamp = startedTimestamp;
            LastPositionMs = startPositionMs;
            Intervals = new PlayedIntervals(startPositionMs);
            EventIdTask = eventIdTask;
        }

        public QueueEntry Entry { get; }

        public long RecordingId { get; }

        public long DurationMs { get; set; }

        public DateTimeOffset StartedAtUtc { get; }

        public long StartedTimestamp { get; }

        public long LastCheckpointTimestamp { get; set; }

        public long LastPositionMs { get; set; }

        public PlayedIntervals Intervals { get; }

        public Task<long> EventIdTask { get; }

        public bool IsPaused { get; set; }

        public bool Excluded { get; set; }

        public PauseReason? PauseReason { get; set; }

        public long? PausedTimestamp { get; set; }

        public long? PausedAtUtcMs { get; set; }
    }

    private sealed record InterruptedSnapshot(QueueEntry Entry, long RecordingId, long DurationMs, long PositionMs);
}
