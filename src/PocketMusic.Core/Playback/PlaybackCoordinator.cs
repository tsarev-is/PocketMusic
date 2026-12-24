using System.Collections.Immutable;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library;
using PocketMusic.Core.Playback.Journal;

namespace PocketMusic.Core.Playback;

/// <summary>
/// Owns playback state on the player's application thread. The engine is driven by transport commands,
/// player callbacks, committed library changes, and regular ticks from the host.
/// </summary>
public sealed partial class PlaybackCoordinator
{
    private readonly IPlaybackPlayer _player;
    private readonly IPlaybackCatalogue _catalogue;
    private readonly IPlaylistRepository? _playlists;
    private readonly IPlaybackSnapshotStore _store;
    private readonly TimeProvider _clock;
    private readonly ILogger _log;
    private readonly ListeningJournal? _journal;
    private readonly ResumePointStore? _resumePoints;
    private readonly IPreviewMarker? _previewMarker;
    private readonly FocusPolicy _focus;
    private readonly SleepTimer _timer;
    private readonly PlaybackFileLeases? _fileLeases;
    private (long EntryId, string? Path)? _keptSuccessor;
    private int _nextRevision;
    private QueueRefill? _onSkip;
    private bool _installingWindow;
    private readonly Dictionary<long, PlaybackTrack?> _tracks = [];
    private readonly SemaphoreSlim _measurementRefresh = new(1, 1);
    private readonly Dictionary<long, bool> _fileAvailability = [];
    private IReadOnlySet<long>? _excludedTracks;
    private IReadOnlySet<long>? _dislikedTracks;
    private (ImmutableArray<QueueEntry> Entries, QueueSource? Source, IReadOnlySet<long>? Disliked) _passedFor;
    private ImmutableHashSet<long> _passed = [];
    private ImmutableHashSet<long> _excluded = [];
    private readonly HashSet<long> _reported = [];
    private readonly Queue<(long EntryId, long TargetPositionMs)> _reportedSeeks = [];

    private PlaybackWindow _window = PlaybackWindow.Empty;
    private PlaybackQueue _queue = PlaybackQueue.Empty;
    private ImmutableDictionary<long, PlaybackIssue> _issues = ImmutableDictionary<long, PlaybackIssue>.Empty;
    private (long EntryId, string Path, long PositionMs)? _repairBlocked;
    private IReadOnlyDictionary<long, LoudnessInfo> _gains = new Dictionary<long, LoudnessInfo>();
    private const int MaxUndoable = 8;
    private UndoRecord? _undo;

    // Edits of the same queue that can still be undone, newest last: a removal stays undoable after later edits.
    private readonly List<UndoRecord> _undoable = [];
    private long _position;
    private long _lastWrite;
    private bool _ended;
    private bool _advanceOnPlay;
    private bool _allMissing;
    private bool _pausedForAccess;
    private bool _wasPlaying;
    private bool _wantedPlayback;
    private bool _transientFocusLoss;
    private bool _queueHasSounded;
    private long _lastJournalTick;
    private LoudnessMode _loudnessMode;
    private double _preamp;
    private SleepState _sleep = SleepState.Off;
    private OutputDevice _output = new(OutputKind.Speaker);
    private float _volume = 1;
    private Task<bool>? _queueWrite;
    private Task<bool> _queueCheckpoint = Task.FromResult(true);
    private int _failedCheckpoints;
    private readonly Func<bool>? _autoplay;
    private long _skips;
    private int _crossfadeSeconds;
    private bool _smooth;
    private TransitionPlan _transition = TransitionPlan.None;
    // The file of the track that fades out: it stays leased until the player has let it go.
    private string? _fadingPath;
    // Entries the owner moved by hand in this queue: they never continue an album gapless.
    private readonly HashSet<long> _moved = [];

    /// <summary>
    /// Creates a coordinator for an application-thread player and its persistence ports.
    /// </summary>
    public PlaybackCoordinator(IPlaybackPlayer player, IPlaybackCatalogue catalogue, IPlaylistRepository? playlists,
        IPlaybackSnapshotStore store, TimeProvider clock, ILogger<PlaybackCoordinator> logger,
        LoudnessMode loudnessMode = LoudnessMode.Auto, double preampDb = 0,
        ListeningJournal? journal = null, ResumePointStore? resumePoints = null, IPreviewMarker? previewMarker = null,
        PlaybackFileLeases? fileLeases = null, Func<bool>? autoplay = null)
    {
        _autoplay = autoplay;
        _previewMarker = previewMarker;
        _fileLeases = fileLeases;
        _player = player;
        _catalogue = catalogue;
        _playlists = playlists;
        _store = store;
        _clock = clock;
        _log = logger;
        _journal = journal;
        _resumePoints = resumePoints;
        _focus = new(clock);
        _timer = new(clock);
        _loudnessMode = loudnessMode;
        _preamp = preampDb;
    }

    /// <summary>
    /// Gets the latest published state.
    /// </summary>
    public PlaybackState State { get; private set; } = PlaybackState.Empty;

    // A command can change the source before it publishes the next state.
    private bool IsQueueActive => PlaybackState.PlaysQueue(IsPreviewing, IsRadio, _episode is not null);

    /// <summary>
    /// Gets the current window sent to the player.
    /// </summary>
    public PlaybackWindow Window => _window;
    /// <summary>
    /// Gets the live position when the native and logical entries match.
    /// </summary>
    public long PositionMs => _episode is not null ? _episodeOpen ? Math.Max(0, _player.PositionMs) : _episodePosition
        : _radio is not null ? 0 : _preview is not null ? Math.Max(0, _player.PositionMs)
        : CurrentPlayerItem()?.Entry.EntryId == _queue.Current?.EntryId && _window.CurrentIndex >= 0
        ? Math.Max(0, _player.PositionMs) : _position;
    /// <summary>
    /// Gets how the current track hands over to the next one.
    /// </summary>
    public TransitionPlan Transition => _transition;
    /// <summary>
    /// Indicates whether playback, an active timer, or a queue write needs periodic attention.
    /// </summary>
    public bool NeedsTick => _player.WantsPlayback || _timer.Choice != SleepChoice.Off || _radio?.RetryFrom is not null || _waitsSince is not null ||
        IsQueueActive && (!_queueCheckpoint.IsCompleted || RetryCheckpoint);

    private bool RetryCheckpoint => _queueCheckpoint is { IsCompletedSuccessfully: true, Result: false };
    // A write that fails for good (a full disk) is tried less and less often, at least once a minute.
    private TimeSpan CheckpointPause => PlaybackTuning.PositionCheckpoint * Math.Min(1 << _failedCheckpoints, 12);
    private bool RetryQueueWrite => _queueWrite is { IsCompletedSuccessfully: true, Result: false };
    private bool NativeRepeatOne => !_queue.StopAfterCurrent && (_queue.Repeat == RepeatMode.One || _queue.RepeatsSingleEntry) && !LeavesRepeat;

    // «Повтор трека» does not hold a track the owner disliked: it plays to its end, once.
    private bool LeavesRepeat => _queue.Current is { } current && PassesOver(current);

    /// <summary>
    /// Indicates whether the sleep fade needs a shorter interval.
    /// </summary>
    public bool NeedsFastTick => _player.IsPlaying &&
        (_sleep.Remaining <= PlaybackTuning.FadeDuration + TimeSpan.FromSeconds(1) ||
            _sleep.Choice == SleepChoice.EndOfTrack && _player.DurationMs - PositionMs <= 11_000);
    /// <summary>
    /// Raised when the playback state changes.
    /// </summary>
    public event EventHandler<PlaybackState>? StateChanged;
    /// <summary>
    /// Raised for a playback notice.
    /// </summary>
    public event EventHandler<PlaybackMessage>? Message;

    /// <summary>
    /// Loads the saved queue and optionally prepares it on the player in a paused state.
    /// </summary>
    public void Restore(PlaybackSnapshot snapshot, bool installWindow = true)
    {
        var lastId = snapshot.Queue.Entries.Select(entry => entry.EntryId).DefaultIfEmpty().Max();
        // What was hidden while the app was closed, or while a station or an episode played, does not come back, also not as the current track.
        _queue = (snapshot.Queue with { LastEntryId = Math.Max(snapshot.Queue.LastEntryId, lastId) })
            .Remove(ExcludedTracks());
        _position = _queue.Current?.EntryId == snapshot.Queue.Current?.EntryId ? snapshot.PositionMs : 0;
        _ended = snapshot.Ended;
        if (_queue.Current?.EntryId != snapshot.Queue.Current?.EntryId)
            LeaveDisliked(ref _ended);
        _allMissing = false;
        // The timer that ended the former queue has no say in this one.
        _advanceOnPlay = false;
        _repairBlocked = null;
        _queueHasSounded = false;
        _reportedSeeks.Clear();
        PrimeWindow();
        var window = _catalogue.CanReadFiles ? PlaybackWindow.Create(_queue, Resolve, PassesOver, IsKnown) : PlaybackWindow.Empty;
        if (installWindow)
        {
            _player.Pause();
            Install(window, _position, reset: true);
        }
        else
        {
            _window = window;
            PlanGains(window);
        }

        if (_queue.Entries != snapshot.Queue.Entries)
            Save(writeQueue: true);

        // A queue none of whose files is left stays as it was, with the offer to rescan; files that cannot be read for want of
        // access are not missing.
        var missing = _catalogue.CanReadFiles && window.Items.IsEmpty && _queue.Entries.Any(entry => !entry.IsNetwork) && _queue.Entries.All(entry => Resolve(entry) is null);
        _allMissing = missing;
        Publish();
        if (missing)
            Notify(PlaybackMessageKind.QueueFilesMissing);
    }

    /// <summary>
    /// Returns the playable window and position used by media-session resumption.
    /// </summary>
    public PlaybackWindow PrepareResumption()
    {
        // A station is opened only by the owner: resumption by the system does not start its stream.
        if (!IsQueueActive || _queue.Current is null || !_catalogue.CanReadFiles)
            return PlaybackWindow.Empty;

        var old = _queue.Current;
        if (_repairBlocked?.EntryId == old.EntryId)
            return PlaybackWindow.Empty;

        if (_ended && PassesOver(old))
        {
            // As «Играть» after the end: another track begins, or none.
            if (PastDisliked(_queue, chosen: false) is not { } next)
                return PlaybackWindow.Empty;
            (_queue, old) = (next, next.Current!);
        }

        PrimeWindow();
        if (Resolve(old) is null)
        {
            foreach (var index in _queue.NextIndices(automatic: false))
            {
                if (CanFollow(_queue.Entries[index]))
                {
                    _queue = _queue with { CurrentIndex = index, UserSelectedEntryId = null };
                    _position = 0;
                    break;
                }
            }
        }

        if (_ended)
            _position = 0;
        _ended = false;
        PrimeWindow();
        _window = PlaybackWindow.Create(_queue, Resolve, PassesOver, IsKnown);
        PlanGains(_window);
        _player.SetRepeatOne(NativeRepeatOne);
        if (!_window.Items.IsEmpty)
            Save();
        Publish();
        return _window;
    }

    /// <summary>
    /// Gives the queue back for a request to play music, also over a preview, a station or an episode. These end only when the queue has
    /// something to play: a request that fails must not stop what sounds.
    /// </summary>
    /// <returns>
    /// The window to play, or an empty one.
    /// </returns>
    public PlaybackWindow ResumeQueue()
    {
        if (!IsQueueActive)
        {
            if (!CanGoOn())
                return PlaybackWindow.Empty;
            LeavePreview();
        }

        return _window.Items.IsEmpty ? PrepareResumption() : _window;
    }

    // What PrepareResumption would find, without a change of the queue.
    private bool CanGoOn()
    {
        if (_queue.Current is not { } current || !_catalogue.CanReadFiles || _repairBlocked?.EntryId == current.EntryId)
            return false;
        if ((_ended && PassesOver(current) ? PastDisliked(_queue, chosen: false) : _queue) is not { Current: { } first } queue)
            return false;

        // What was found a while ago may have gone since, so the file to begin with is asked for again. The search is as long as a window.
        var asked = 0;
        foreach (var entry in queue.NextIndices(automatic: false).Select(index => queue.Entries[index]).Where(entry => !PassesOver(entry)).Prepend(first))
        {
            if (!IsKnown(entry) && ++asked > PlaybackTuning.WindowAhead)
                return false;
            var isOld = _fileAvailability.ContainsKey(entry.TrackId);
            if (Resolve(entry) is not { } track)
                continue;
            if (track.NetworkId is not null || !isOld || _catalogue.FileExists(track.Path!))
                return true;
            _fileAvailability[entry.TrackId] = false;
            if (Resolve(entry) is not null)
                return true;
            if (++asked > PlaybackTuning.WindowAhead)
                return false;
        }

        return false;
    }

    /// <summary>
    /// Starts the selected context, optionally replacing the entire previous queue.
    /// </summary>
    public void PlayContext(QueueContext context, bool replace = false, bool play = true)
    {
        Commanded();
        DropPreview();
        OnMediaTransition();
        var next = _queue.Start(context, ExcludedTracks(), replace, Random.Shared.Next());
        if (next == _queue)
            return;

        var startsAt = next.CurrentIndex;
        if (context.Shuffle || context.AsWhole)
        {
            // A list of nothing but disliked tracks has nothing to begin with: what plays goes on.
            if (PastDisliked(next, chosen: !context.Shuffle) is not { } eligible)
                return;
            next = eligible;
        }

        var outgoingPos = PositionMs;
        if (_queueHasSounded && !_ended)
            _resumePoints?.OnSnapshotSaved(new PlaybackSnapshot(_queue, outgoingPos, _ended), PassedOver());
        if (_journal?.HasOpenEvent == true)
            _journal.Transition(next.Current, JournalTransitionIntent.SeekAway, finalPositionMs: outgoingPos);

        _undoable.Clear();
        _moved.Clear();
        Remember(replace ? UndoRecord.Replace(_queue, outgoingPos, _player.WantsPlayback, _ended) : null);
        _issues = _issues.Clear();
        _reported.Clear();
        // «Автопродолжение по умолчанию» belongs to every new queue; its switch to this one.
        _queue = next with { Autoplay = _autoplay?.Invoke() == true };
        _queueHasSounded = false;
        StartCurrent(next.CurrentIndex == startsAt ? Math.Max(0, context.StartPositionMs) : 0, play);
        Save(writeQueue: true);
        if (replace)
            Notify(PlaybackMessageKind.Replaced, token: _undo?.Token);
        Publish();
    }

    /// <summary>
    /// Adds a block of tracks to the manual part of the upcoming queue.
    /// </summary>
    public void Insert(IReadOnlyList<long> tracks, bool next, string? title = null)
    {
        LeavePreview();
        OnMediaTransition();
        var excluded = ExcludedTracks();
        var wasEmpty = _queue.Current is null;
        var previous = _queue;
        var updated = _queue.Insert(tracks.Where(id => !excluded.Contains(id)).ToArray(), next, out var added);
        if (updated == _queue)
            return;

        var undo = UndoRecord.Insert(added, previous.StopAfterCurrent);
        Remember(undo);
        _queue = updated;
        if (wasEmpty)
            StartCurrent(0, play: true);
        else
            RefreshWindow();
        Save(writeQueue: true);
        var messageTitle = title ?? (tracks.Count == 1 ? _tracks.GetValueOrDefault(tracks[0])?.Title : null);
        Notify(next ? PlaybackMessageKind.PlayNext : PlaybackMessageKind.Added, messageTitle, token: undo.Token, count: added.Length);
        Publish();
    }

    /// <summary>
    /// Removes a non-current queue entry.
    /// </summary>
    public void Remove(long entryId)
    {
        LeavePreview();
        OnMediaTransition();
        var index = _queue.IndexOf(entryId);
        var updated = _queue.RemoveAt(index);
        if (updated != _queue)
            EditQueue(updated, UndoRecord.Remove(_queue, index), PlaybackMessageKind.Removed);
    }

    /// <summary>
    /// Moves an upcoming entry by an offset in the upcoming list.
    /// </summary>
    public void MoveBy(long entryId, int offset)
    {
        LeavePreview();
        OnMediaTransition();
        var index = _queue.IndexOf(entryId);
        if (offset < 0 && index > _queue.CurrentIndex && _queue.Entries[index].Part == QueuePart.Autoplay)
        {
            // «Выше» keeps a track the app only guessed at.
            _moved.Add(entryId);
            EditQueue(_queue.Pin(index), UndoRecord.Move(_queue, index), PlaybackMessageKind.Moved);
            return;
        }

        Move(entryId, index + offset - _queue.CurrentIndex - 1);
    }

    /// <summary>
    /// Moves an entry to an index in the upcoming list.
    /// </summary>
    public void Move(long entryId, int upcomingIndex)
    {
        LeavePreview();
        OnMediaTransition();
        var from = _queue.IndexOf(entryId);
        if (upcomingIndex < 0 || upcomingIndex >= _queue.Entries.Length - _queue.CurrentIndex - 1)
            return;
        var updated = _queue.Move(from, _queue.CurrentIndex + upcomingIndex + 1);
        if (updated != _queue)
        {
            _moved.Add(entryId);
            EditQueue(updated, UndoRecord.Move(_queue, from), PlaybackMessageKind.Moved);
        }
    }

    /// <summary>
    /// Removes upcoming entries and stops playback after the current track.
    /// </summary>
    public void Clear()
    {
        LeavePreview();
        OnMediaTransition();
        var count = _queue.OwnUpcoming;
        if (count > 0)
            EditQueue(_queue.Clear(), UndoRecord.Remove(_queue, _queue.CurrentIndex + 1, count, clear: true), PlaybackMessageKind.Cleared);
    }

    /// <summary>
    /// Puts the next tracks the app chose into the queue. The track that sounds and what was added by hand stay; a preview goes on, and the
    /// refill is asked for again after it.
    /// </summary>
    public void Refill(QueueRefill refill)
    {
        if (!IsQueueActive)
            return;
        if (refill.OnSkip)
        {
            _onSkip = refill;
            return;
        }

        OnMediaTransition();
        var updated = _queue.Refill(refill, ExcludedTracks());
        if (updated == _queue)
            return;
        _queue = updated;
        if (refill.Replace)
            _onSkip = null;
        RefreshWindow();
        Save(writeQueue: true);
        GoOnAfterRefill();
        Publish();
    }

    /// <summary>
    /// Switches «Автопродолжение» of this queue.
    /// </summary>
    public void SetAutoplay(bool enabled)
    {
        LeavePreview();
        OnMediaTransition();
        var updated = _queue.SetAutoplay(enabled);
        if (updated == _queue)
            return;
        _queue = updated;
        RefreshWindow();
        Save(writeQueue: true);
        Publish();
    }

    /// <summary>
    /// Stops playback and empties the queue, live and saved (a restore replaces the database the queue refers to).
    /// </summary>
    public void Reset()
    {
        DropPreview();
        OnMediaTransition();
        // Also without an open event: the session kept out of the recommendations ends with the queue.
        _journal?.Stopped(StopReason.Stop, PositionMs);
        (_waitsForRefill, _waitsSince) = (false, null);
        _undo = null;
        _undoable.Clear();
        Restore(PlaybackSnapshot.Empty);
        // The next queue may come from another database, whose numbers mean other tracks.
        _excludedTracks = null;
        _dislikedTracks = null;
        _tracks.Clear();
        _fileAvailability.Clear();
        _issues = _issues.Clear();
        _reported.Clear();
        _onSkip = null;
        Save(writeQueue: true, skipResumePoint: true);
    }

    /// <summary>
    /// Puts another queue, that of a paired device, in the place of this one, paused at its second. Nothing is taken over while music plays or
    /// something else than the queue is open.
    /// </summary>
    /// <param name="snapshot">
    /// The other queue.
    /// </param>
    /// <returns>
    /// Whether it is there now.
    /// </returns>
    public bool TakeOver(PlaybackSnapshot snapshot)
    {
        if (_player.WantsPlayback || !IsQueueActive || snapshot.Queue.Current is null)
            return false;
        OnMediaTransition();
        _journal?.Stopped(StopReason.Stop, PositionMs);
        (_waitsForRefill, _waitsSince) = (false, null);
        _undo = null;
        _undoable.Clear();
        _moved.Clear();
        _issues = _issues.Clear();
        _reported.Clear();
        _onSkip = null;
        // An entry the player or a screen still knows by its number must not become another one; in the same queue only the place has changed.
        var (last, own) = (_queue.LastEntryId, _queue.Entries);
        var isSame = own.Select(entry => (entry.TrackId, entry.Part)).SequenceEqual(snapshot.Queue.Entries.Select(entry => (entry.TrackId, entry.Part)));
        var entries = snapshot.Queue.Entries.Select((entry, index) => entry with { EntryId = isSame ? own[index].EntryId : last + index + 1 }).ToImmutableArray();
        Restore(snapshot with { Queue = snapshot.Queue with { Entries = entries, LastEntryId = isSame ? last : last + entries.Length, UserSelectedEntryId = null } });
        Save(writeQueue: true, skipResumePoint: true);
        return true;
    }

    /// <summary>
    /// Ends whatever sounds here and leaves the queue paused at its place: the music goes on on another device.
    /// </summary>
    public void Rest()
    {
        if (_queue.Current is not null || !IsQueueActive)
            Pause();
        if (_episode is not null)
            LeaveEpisode(true);
        EndRadio();
        EndPreview();
    }

    /// <summary>
    /// Goes on with a queue of another device, whatever is played here.
    /// </summary>
    /// <param name="snapshot">
    /// The queue and the place in it.
    /// </param>
    /// <param name="play">
    /// Whether it sounds at once.
    /// </param>
    /// <returns>
    /// Whether it is there now and, when it was to sound, does.
    /// </returns>
    public bool GoOn(PlaybackSnapshot snapshot, bool play)
    {
        // A device that cannot play the track keeps what it has: the music goes on where it is.
        if (snapshot.Queue.Current is not { } current || play && !CanBegin(current))
            return false;
        Rest();
        if (!TakeOver(snapshot))
            return false;
        if (!play)
            return true;
        Play();
        return _player.WantsPlayback;
    }

    // The numbers of the entries are not those of the queue here, and a disk may have come or gone since it was asked last.
    private bool CanBegin(QueueEntry entry)
    {
        if (!_catalogue.CanReadFiles || ExcludedTracks().Contains(entry.TrackId))
            return false;
        _tracks.Remove(entry.TrackId);
        _fileAvailability.Remove(entry.TrackId);
        LoadTracks([entry]);
        return _tracks.GetValueOrDefault(entry.TrackId) is { } track && (track.NetworkId is not null ? CanPlayStream(track)
            : track.Path is { } path && _catalogue.FileExists(path) || _catalogue.FindOtherCopy(entry.TrackId) is not null);
    }

    /// <summary>
    /// Makes an edit the latest one and keeps it undoable; a few recent edits stay undoable.
    /// </summary>
    private void Remember(UndoRecord? undo)
    {
        _undo = undo;
        if (undo is null)
            return;

        _undoable.Add(undo);
        if (_undoable.Count > MaxUndoable)
            _undoable.RemoveAt(0);
    }

    /// <summary>
    /// Waits for the latest checkpoint, including skips that only change the current entry and position.
    /// </summary>
    /// <returns>
    /// Whether the checkpoint was saved.
    /// </returns>
    public Task<bool> WaitForPendingWritesAsync() => _episodeCheckpoint ?? _queueCheckpoint;

    /// <summary>
    /// Restores the edit identified by an undo token; a removal stays undoable after later edits of the same queue.
    /// </summary>
    public void Undo(Guid token)
    {
        LeavePreview();
        OnMediaTransition();
        var undo = _undoable.FindLast(record => record.Token == token);
        if (undo is null)
            return;

        var old = _queue;
        var oldPos = PositionMs;
        var (queue, position) = undo.Apply(old);
        _undoable.Remove(undo);
        if (undo.Original is not null)
            _undoable.Clear();
        if (_undo == undo)
            _undo = null;
        // A track hidden meanwhile does not come back with an edit; one in the trash that still plays goes on.
        _queue = queue.Remove(ExcludedTracks(), keep: old.Current?.EntryId);
        // The track that takes the place of a removed one is none the owner disliked; the one that played before the edit plays on.
        var ends = false;
        if (_queue.Current?.EntryId != old.Current?.EntryId && (undo.Original is null || _queue.Current?.EntryId != queue.Current?.EntryId))
            LeaveDisliked(ref ends);
        // A queue that had ended with a disliked track comes back ended: «Играть» does not go on with that track.
        ends |= undo.Ended && _queue.Current is { } restored && PassesOver(restored);
        if (position.HasValue && _queue.Current?.EntryId != queue.Current?.EntryId)
            position = 0;
        if (position.HasValue || _queue.Current?.EntryId != old.Current?.EntryId)
        {
            if (_queue.Current?.EntryId != old.Current?.EntryId)
                _journal?.Transition(ends ? null : _queue.Current, JournalTransitionIntent.SeekAway, finalPositionMs: oldPos);
            StartCurrent(position ?? 0, !ends && _queue.Current is not null && (undo.PreviousPlayIntent ?? _player.WantsPlayback));
            _ended |= ends;
        }
        else
            RefreshWindow();
        Save(writeQueue: _queue.Entries != old.Entries);
        Publish();
    }

    /// <summary>
    /// Exports the current and upcoming entries to the installed playlist repository. What «Автопродолжение» would add stays out: the owner did not put it there.
    /// </summary>
    public Task SaveQueueAsPlaylist(string name)
    {
        OnMediaTransition();
        if (_queue.Current is null || string.IsNullOrWhiteSpace(name))
            return Task.CompletedTask;

        if (_playlists is null)
            throw new NotSupportedException("The playlist repository has not been registered.");

        return _playlists.CreateAsync(name.Trim(), [.. _queue.Upcoming.Where(entry => entry.Part != QueuePart.Autoplay).Prepend(_queue.Current).Where(entry => !entry.IsNetwork).Select(entry => entry.TrackId)]);
    }

    /// <summary>
    /// Selects the entry with this ID and resets its position.
    /// </summary>
    public void JumpTo(long entryId, bool play = true)
    {
        Commanded();
        DropPreview();
        OnMediaTransition();
        var index = _queue.IndexOf(entryId);
        if (index < 0)
            return;

        SelectQueueIndex(index, play, userSelected: true, JournalTransitionIntent.SeekAway);
    }

    /// <summary>
    /// Advances according to the manual transport rules.
    /// </summary>
    public void Next()
    {
        Commanded();
        if (_episode is not null) { SeekTo(PositionMs + 30000); return; }
        if (_radio is not null)
        {
            SkipStation(1);
            return;
        }

        if (_preview is not null)
            return;
        OnMediaTransition();
        Skip(JournalTransitionIntent.SkipNext);
    }

    /// <summary>
    /// Moves on from a track the owner answered with «Не сейчас» or by excluding its artist. The skip itself is not a signal about the taste.
    /// </summary>
    /// <param name="entryId">
    /// The entry the reaction was given to; nothing happens when another one plays by now.
    /// </param>
    public void SkipForReaction(long entryId)
    {
        Commanded();
        if (!IsQueueActive || _queue.Current?.EntryId != entryId)
            return;
        OnMediaTransition();
        if (_queue.Current?.EntryId != entryId)
            return;
        Skip(JournalTransitionIntent.Reaction);

        // Nothing follows in the queue, or nothing that can play now: the answer ends the music as the last track does. A radio or
        // «Автопродолжение» may still bring a track.
        if (_queue.Current?.EntryId != entryId || !IsQueueActive)
            return;
        var goesOn = (_waitsForRefill || _player.WantsPlayback) && WaitForRefillAfterReaction();
        _journal?.Transition(null, JournalTransitionIntent.Reaction, finalPositionMs: PositionMs, goesOn: goesOn);
        _ended = true;
        _player.Pause();
        if (!goesOn)
            UpdateTimer(trackEnded: true);
        Save(skipResumePoint: true);
        Publish();
    }

    // A radio has told what follows when its track is skipped at once: the successor is chosen before the player gets it, and what the owner
    // put into the queue still goes first.
    private void Skip(JournalTransitionIntent intent)
    {
        var before = _queue;
        TakeSkipRefill();
        Advance(automatic: false, intent: intent);
        if (!_queue.Entries.Equals(before.Entries))
            Save(writeQueue: true);
    }

    private void TakeSkipRefill()
    {
        if (_onSkip is { } refill && PositionMs < Recommendations.Taste.TasteTuning.EarlySkipMs &&
            _queue.Refill(refill, ExcludedTracks()) is var updated && updated.Upcoming.Any())
            _queue = updated;
        _onSkip = null;
    }

    /// <summary>
    /// Restarts the current entry or selects the preceding playable entry.
    /// </summary>
    public void Previous()
    {
        Commanded();
        if (_episode is not null) { SeekTo(PositionMs - 15000); return; }
        if (_radio is not null)
        {
            SkipStation(-1);
            return;
        }

        if (_preview is not null)
            return;
        OnMediaTransition();
        if (_queue.Current is null)
            return;

        // During a crossfade the new track has just started: «Предыдущий» returns to its beginning.
        if (_catalogue.CanReadFiles && PositionMs <= PlaybackTuning.PreviousThresholdMs && !_player.IsCrossfading)
        {
            for (var index = _queue.CurrentIndex - 1; index >= 0; index--)
            {
                var entry = _queue.Entries[index];
                if (CanFollow(entry))
                {
                    SelectQueueIndex(index, _player.WantsPlayback, userSelected: false, JournalTransitionIntent.SkipPrev);
                    return;
                }
            }
        }

        SeekTo(0);
    }

    /// <summary>
    /// Sets the current track position in milliseconds.
    /// </summary>
    public void SeekTo(long positionMs)
    {
        if (_episode is { } item)
        {
            _episodePosition = Math.Clamp(positionMs, 0, _player.DurationMs ?? (item.Duration > 0 ? item.Duration : long.MaxValue));
            if (_episodeOpen)
                _player.Seek(0, _episodePosition);
            // At the end the player tells that the episode is over, and its end is saved together with the one that waits after it.
            if (!(_episodeOpen && _player.DurationMs is > 0 and { } end && _episodePosition >= end && _upcoming.Count > 0))
                CheckpointEpisode(true);
            Publish();
            return;
        }
        // A live stream has nothing to seek to.
        if (_radio is not null)
            return;

        if (_preview is not null)
        {
            SeekPreview(positionMs);
            return;
        }

        OnMediaTransition();
        if (_player.CurrentIndex >= 0 && !_window.Items.IsEmpty)
        {
            var fromPos = PositionMs;
            var entryId = CurrentPlayerItem()?.Entry.EntryId ?? _queue.Current?.EntryId;
            // The end stays behind a track the owner answered with «Меньше такого»: a seek does not bring it back.
            _ended = _ended && _queue.Current is { } ended && PassesOver(ended);
            _advanceOnPlay = false;
            _position = Math.Clamp(positionMs, 0, _player.DurationMs ?? long.MaxValue);
            if (_position == 0 && !_ended && PlaysReplacedCopy())
            {
                if (entryId is { } restarted)
                    _journal?.Discontinuity(fromPos, 0, DiscontinuityKind.Seek, restarted);
                StartCurrent(0, _player.WantsPlayback);
            }
            else
            {
                _player.Seek(_player.CurrentIndex, _position);
                if (entryId is { } id)
                {
                    _reportedSeeks.Enqueue((id, _position));
                    _journal?.Discontinuity(fromPos, _position, DiscontinuityKind.Seek, id);
                }
            }

            Save();
            Publish();
        }
    }

    /// <summary>
    /// Starts or resumes the current playable track.
    /// </summary>
    public void Play()
    {
        Commanded();
        if (_episode is not null)
        {
            ResumeEpisode();
            return;
        }
        if (_radio is not null)
        {
            PlayRadioState();
            return;
        }

        if (_preview is not null)
        {
            PlayPreviewState(true);
            return;
        }

        OnMediaTransition();
        if (_queue.Current is null)
            return;
        if (!_catalogue.CanReadFiles && _window.Items.IsEmpty)
            return;

        if (_repairBlocked?.EntryId == _queue.Current.EntryId)
        {
            _reported.Remove(_queue.Current.EntryId);
            Report(_queue.Current);
            return;
        }

        if (_advanceOnPlay)
        {
            _advanceOnPlay = false;
            Advance(automatic: false, play: true);
            return;
        }

        // «Играть» after the end begins the last track again, but not one the owner has just answered with «Меньше такого».
        if (_ended && PassesOver(_queue.Current))
        {
            if (PastDisliked(_queue, chosen: false) is not { } next)
                return;
            _queue = next;
        }

        if (_ended || _window.Items.IsEmpty)
            StartCurrent(_ended ? 0 : _position, play: true);
        else
        {
            _player.Play();
            SyncJournalPlaybackState();
        }
        Save();
        Publish();
    }

    /// <summary>
    /// Pauses the player and checkpoints the queue position.
    /// </summary>
    public void Pause()
    {
        if (_episode is not null)
        {
            _player.Pause();
            CheckpointEpisode(true);
            Publish();
            return;
        }
        if (_radio is not null)
        {
            PauseRadio();
            return;
        }

        if (_preview is not null)
        {
            PlayPreviewState(false);
            return;
        }

        OnMediaTransition();
        (_waitsForRefill, _waitsSince) = (false, null);
        _focus.Observe(false, false);
        _transientFocusLoss = false;
        var pausedAtPos = PositionMs;
        _player.Pause();
        _journal?.Paused(PauseReason.User, pausedAtPos);
        Save();
        Publish();
    }

    /// <summary>
    /// Stops playback while retaining the queue and its position; the native items are released, so the player holds no file.
    /// </summary>
    public void Stop()
    {
        if (_episode is not null) { Pause(); return; }
        if (_radio is not null)
        {
            PauseRadio();
            return;
        }

        if (_preview is not null)
        {
            EndPreview(restore: true);
            return;
        }

        OnMediaTransition();
        _journal?.Stopped(StopReason.Stop, PositionMs);
        // Keep the logical queue and position while releasing the native streams.
        Pause();
        _position = PositionMs;
        Install(PlaybackWindow.Empty, 0, reset: true);
        Publish();
    }

    /// <summary>
    /// Changes the shuffle mode for the source entries.
    /// </summary>
    public void SetShuffle(bool enabled)
    {
        if (!IsQueueActive)
            return;
        OnMediaTransition();
        var updated = _queue.SetShuffle(enabled, Random.Shared.Next());
        if (updated == _queue)
            return;
        _queue = updated;
        RefreshWindow();
        Save(writeQueue: true);
        Publish();
    }

    /// <summary>
    /// Changes the mode used for automatic traversal when a track ends.
    /// </summary>
    public void SetRepeat(RepeatMode repeat)
    {
        if (!IsQueueActive)
            return;
        OnMediaTransition();
        if (_queue.Repeat == repeat)
            return;
        // A queue that repeats has no end to go on from.
        _queue = (repeat == RepeatMode.Off ? _queue : _queue.WithoutAutoplay()) with { Repeat = repeat, StopAfterCurrent = false };
        RefreshWindow();
        Save(writeQueue: true);
        Publish();
    }

    /// <summary>
    /// Immediately applies the selected loudness mode and preamp.
    /// </summary>
    public void SetLoudness(LoudnessMode mode, double preampDb)
    {
        OnMediaTransition();
        if (_loudnessMode == mode && _preamp.Equals(preampDb))
            return;

        _loudnessMode = mode;
        _preamp = preampDb;
        PlanGains(_window);
        Publish();
    }

    /// <summary>
    /// Applies «Кроссфейд» from the next transition on; the track that plays goes on.
    /// </summary>
    /// <param name="seconds">
    /// 0 when the crossfade is off, otherwise from 1 to 12.
    /// </param>
    /// <param name="smooth">
    /// Whether «Плавные переходы» is enabled.
    /// </param>
    public void SetCrossfade(int seconds, bool smooth = false)
    {
        _smooth = smooth;
        _crossfadeSeconds = Math.Clamp(seconds, 0, TransitionPlanner.MaximumSeconds);
        Publish();
    }

    /// <summary>
    /// Moves the queue to the track the player has started a crossfade into. The track that fades out is completed in the journal at the
    /// end of the overlap, the new one starts sounding now.
    /// </summary>
    /// <param name="start">
    /// The crossfade that has started.
    /// </param>
    public void OnCrossfadeStarted(CrossfadeStart start)
    {
        _fadingPath = _window.Items.FirstOrDefault(item => item.Entry.EntryId == start.FromEntryId)?.Track.Path;
        if (_queue.Current?.EntryId != start.FromEntryId || CurrentPlayerItem()?.Entry.EntryId != start.ToEntryId)
        {
            OnMediaTransition();
            UpdateFileLeases();
            return;
        }

        OnMediaTransition(mediaReason: MediaTransitionReason.Auto, outgoingPositionMs: start.StartPositionMs + start.DurationMs);
    }

    /// <summary>
    /// Lets the file of the track that faded out go once the player has freed it.
    /// </summary>
    public void OnCrossfadeFinished() => UpdateFileLeases();

    /// <summary>
    /// Replaces or cancels the sleep timer.
    /// </summary>
    public void SetTimer(SleepChoice choice)
    {
        OnMediaTransition();
        if (choice == SleepChoice.EndOfTrack && (_episode is null && _queue.Current is null || _radio is not null))
            return;
        _timer.Set(choice);
        _player.SetPauseAtEnd(choice == SleepChoice.EndOfTrack);
        UpdateTimer();
        Publish();
    }

    /// <summary>
    /// Starts a timed fade with a duration supplied by the Debug playback surface.
    /// </summary>
    public void SetDebugTimer(TimeSpan duration)
    {
        OnMediaTransition();
        _timer.Set(SleepChoice.Minutes15, duration);
        _player.SetPauseAtEnd(false);
        UpdateTimer();
        Publish();
    }

    /// <summary>
    /// Publishes the current system audio route.
    /// </summary>
    public void SetOutput(OutputDevice device)
    {
        _output = device;
        _journal?.RouteChanged(device);
        Publish();
    }

    /// <summary>
    /// Publishes a message when the system could not open the route picker.
    /// </summary>
    public void OutputSwitcherUnavailable() => Notify(PlaybackMessageKind.OutputSwitcherUnavailable);

    /// <summary>
    /// Reconciles player flags, checkpoints pauses and updates the timer.
    /// </summary>
    public void ObservePlayer(bool transientFocusLoss, PauseReason? pauseReason = null)
    {
        OnMediaTransition();
        _transientFocusLoss = transientFocusLoss;
        // A gain event may have arrived just after the deadline, before the next timer tick.
        if (_focus.MustPause && _player.WantsPlayback)
            _player.Pause();
        _focus.Observe(_player.WantsPlayback, transientFocusLoss);
        if (_radio is not null)
        {
            ObserveRadio();
            _wasPlaying = _player.IsPlaying;
            _wantedPlayback = _player.WantsPlayback;
            UpdateTimer();
            Publish();
            return;
        }

        if (_episode is not null)
        {
            if (_wasPlaying && !_player.IsPlaying)
                CheckpointEpisode(true);
            _wasPlaying = _player.IsPlaying;
            UpdateTimer();
            Publish();
            return;
        }

        var measured = PositionMs;
        var stoppedPlaying = (_wasPlaying && !_player.IsPlaying) || (_wantedPlayback && !_player.WantsPlayback);
        if (stoppedPlaying)
        {
            _position = measured;
        }

        SyncJournalPlaybackState(pauseReason, measured);

        if (stoppedPlaying)
        {
            Save();
        }

        _wasPlaying = _player.IsPlaying;
        _wantedPlayback = _player.WantsPlayback;
        UpdateTimer();
        Publish();
    }

    /// <summary>
    /// Adopts native track advances and checkpoints a reported native repeat.
    /// </summary>
    public void OnMediaTransition(long? repeatedEntryId = null, MediaTransitionReason? mediaReason = null, long? outgoingPositionMs = null)
    {
        var item = CurrentPlayerItem();
        if (item is null)
            return;

        // A queue command can arrive before Media3's deferred callback. Reconcile from its live window.
        var index = _queue.Current?.EntryId == item.Entry.EntryId
            ? _queue.CurrentIndex : _queue.IndexOf(item.Entry.EntryId);
        if (index < 0)
            return;
        if (index == _queue.CurrentIndex)
        {
            if (repeatedEntryId == item.Entry.EntryId)
            {
                _journal?.Transition(item.Entry, JournalTransitionIntent.Completed, MediaTransitionReason.Repeat,
                    finalPositionMs: outgoingPositionMs ?? item.Track.DurationMs);
                _resumePoints?.OnEntryCompleted(_queue, item.Entry, NotNext());
                _queue = _queue with { UserSelectedEntryId = null };
                _reportedSeeks.Clear();
                // The player has begun the previous copy again: the new file takes its place from the start.
                if (PlaysReplacedCopy())
                    StartCurrent(0, _player.WantsPlayback);
                SyncJournalPlaybackState();
                Save();
            }
            return;
        }

        var oldEntry = _queue.Current;
        var effectiveMediaReason = mediaReason ?? MediaTransitionReason.Auto;
        var oldDuration = oldEntry is not null ? _tracks.GetValueOrDefault(oldEntry.TrackId)?.DurationMs : null;
        _journal?.Transition(
            item.Entry,
            JournalTransitionIntent.None,
            effectiveMediaReason,
            finalPositionMs: outgoingPositionMs ?? (effectiveMediaReason == MediaTransitionReason.Auto ? oldDuration : null));

        if (oldEntry is not null && effectiveMediaReason == MediaTransitionReason.Auto)
            _resumePoints?.OnEntryCompleted(_queue, oldEntry, NotNext());

        ReportSkippedUntil(index);
        _queue = _queue with { CurrentIndex = index, StopAfterCurrent = false, UserSelectedEntryId = null };
        _reportedSeeks.Clear();
        _position = 0;
        _ended = false;
        if (_catalogue.CanReadFiles)
            RefreshWindow();
        SyncJournalPlaybackState();
        Save();
        UpdateTimer();
        Publish();
    }

    /// <summary>
    /// Forwards a native player position discontinuity to the listening journal.
    /// </summary>
    public void OnPositionDiscontinuity(long? fromEntryId, long fromPositionMs, long? toEntryId, long toPositionMs, DiscontinuityKind kind)
    {
        if (kind == DiscontinuityKind.Seek)
        {
            if (fromEntryId is not { } seekEntryId || seekEntryId != toEntryId)
                return;

            while (_reportedSeeks.TryPeek(out var head) && head.EntryId != seekEntryId)
            {
                if (head.EntryId == _queue.Current?.EntryId)
                    break;
                _reportedSeeks.Dequeue();
            }

            if (_reportedSeeks.TryPeek(out var expected) && expected.EntryId == seekEntryId)
            {
                _reportedSeeks.Dequeue();
                if (toPositionMs != expected.TargetPositionMs && _journal?.OpenQueueEntryId == seekEntryId)
                {
                    _journal.AlignSeekTarget(seekEntryId, expected.TargetPositionMs, toPositionMs);
                }

                return;
            }

            if (_journal?.OpenQueueEntryId == seekEntryId)
            {
                _journal.Discontinuity(fromPositionMs, toPositionMs, DiscontinuityKind.Seek, seekEntryId);
            }
        }
        else if (kind == DiscontinuityKind.Transition && fromEntryId is { } outgoingId && outgoingId == _journal?.OpenQueueEntryId)
        {
            _journal.Discontinuity(fromPositionMs, toPositionMs, DiscontinuityKind.Transition, outgoingId);
        }
    }

    /// <summary>
    /// Handles the end of the current native timeline.
    /// </summary>
    public void OnEnded()
    {
        if (_episode is not null) { FinishEpisode(); return; }
        // A live stream that ends broke off.
        if (_radio is not null)
        {
            OnRadioError(PlaybackIssue.DecodeFailed);
            return;
        }

        if (_preview is not null)
        {
            FinishPreview();
            return;
        }

        // An emptied native timeline (Stop, a repair hold, missing files) also reports ended; no track finished.
        if (_window.Items.IsEmpty)
            return;

        OnMediaTransition();
        if (_queue.Current is null || _ended || _advanceOnPlay || _repairBlocked?.EntryId == _queue.Current.EntryId)
            return;

        if (_timer.Choice == SleepChoice.EndOfTrack)
        {
            OnPauseAtEnd();
            return;
        }

        // Media3 posts the end of a timeline even when it was prepared paused. A pause can
        // also overtake the posted callback. Only continue an existing playback request.
        Advance(automatic: true);
    }

    /// <summary>
    /// Completes a sleep timer that expires at the track boundary.
    /// </summary>
    public void OnPauseAtEnd()
    {
        if (_episode is not null) { FinishEpisode(); return; }
        OnMediaTransition();
        if (_timer.Choice != SleepChoice.EndOfTrack)
            return;
        if (_preview is not null)
        {
            FinishPreview();
            return;
        }

        if (_queueHasSounded && _queue.Current is { } completed)
            _resumePoints?.OnEntryCompleted(_queue, completed, NotNext());
        _advanceOnPlay = _queue.NextIndices(automatic: false).Any(index => !PassesOver(_queue.Entries[index]) && !HasGone(_queue.Entries[index]));
        _ended = !_advanceOnPlay;
        UpdateTimer(trackEnded: true);
        Save(skipResumePoint: true);
        Publish();
    }

    /// <summary>
    /// Marks a failed entry and recovers playback when another file is available.
    /// </summary>
    public void OnPlayerError(PlaybackIssue issue, long? entryId = null, bool play = true)
    {
        if (_episode is not null)
        {
            OnEpisodeError(issue);
            return;
        }
        if (_radio is not null)
        {
            OnRadioError(issue);
            return;
        }

        if (_preview is not null)
        {
            OnPreviewError(issue);
            return;
        }

        OnMediaTransition();
        if (!_catalogue.CanReadFiles)
        {
            _position = PositionMs;
            _pausedForAccess = true;
            Pause();
            return;
        }

        // The player may have been paused after the error was reported on the native thread.
        play &= _player.WantsPlayback;
        var index = entryId is { } id ? _queue.IndexOf(id) : _queue.CurrentIndex;
        if (index < 0)
            return;

        var entry = _queue.Entries[index];
        if (entry.IsNetwork && _tracks.GetValueOrDefault(entry.TrackId)?.NetworkId is { } stream)
        {
            _network?.Failed(stream);
            issue = PlaybackIssue.NetworkUnavailable;
        }
        if (issue == PlaybackIssue.FileMissing)
            _fileAvailability.Remove(entry.TrackId);
        Mark(entry, issue);
        if (index == _queue.CurrentIndex)
        {
            if (issue == PlaybackIssue.DecodeFailed && _tracks.GetValueOrDefault(entry.TrackId) is
                { IsDownloadedWebm: true, Path: { } path })
            {
                var position = PositionMs;
                var checkpoint = position > 0 ? position : _position;
                _repairBlocked = (entry.EntryId, path, checkpoint);
                HoldForRepair(checkpoint);
                Report(entry);
            }
            else
            {
                Report(entry);
                StartCurrent(0, play);
            }
            Save();
        }
        else
        {
            RefreshWindow();
            if (play)
                _player.Play();
        }
        Publish();
    }

    /// <summary>
    /// Reads changed gains, tempo and transition measurements on a worker and applies them on the player's application thread.
    /// </summary>
    public async Task OnMeasurementsChangedAsync(IReadOnlyList<long> tracks, CancellationToken token = default)
    {
        await _measurementRefresh.WaitAsync(token);
        try
        {
            var windowIds = _window.Items.Select(item => item.Entry.TrackId).ToHashSet();
            var cached = new Dictionary<long, PlaybackTrack>();
            foreach (var id in tracks)
            {
                if (!windowIds.Contains(id)) _tracks.Remove(id);
                else if (_tracks.GetValueOrDefault(id) is { } known) cached[id] = known;
            }
            if (cached.Count == 0) return;
            var measured = await Task.Run(() => _catalogue.GetTracks(cached.Keys.ToArray()), token);
            token.ThrowIfCancellationRequested();
            foreach (var (id, previous) in cached)
            {
                // A library edit or repair while the query ran owns the newer catalogue entry.
                if (ReferenceEquals(previous, _tracks.GetValueOrDefault(id)) &&
                    measured.TryGetValue(id, out var track) && track.Path == previous.Path)
                    _tracks[id] = previous with { Gain = track.Gain, Bpm = track.Bpm, Transition = track.Transition };
            }

            // Media3 items carry the entry ID. A gain change needs no new media URI or artwork.
            var current = _player.CurrentIndex;
            var items = _window.Items;
            var retainThrough = Math.Min(current + 1, items.Length - 1);
            for (var i = 0; i < items.Length; i++)
            {
                var item = items[i];
                if (!cached.ContainsKey(item.Entry.TrackId) || _tracks.GetValueOrDefault(item.Entry.TrackId) is not { } latest)
                    continue;
                var updated = item.Track with
                {
                    Gain = i == current ? item.Track.Gain : latest.Gain,
                    Transition = latest.Transition,
                    Bpm = latest.Bpm,
                };
                if (updated == item.Track) continue;
                items = items.SetItem(i, item with { Track = updated });
                if (i == current + 1 && updated.Gain != item.Track.Gain) retainThrough = current;
            }
            if (items == _window.Items) return;
            _window = _window with { Items = items };
            PlanGains(_window, retainThrough);
            UpdateTransition();
        }
        finally { _measurementRefresh.Release(); }
    }

    /// <summary>
    /// Invalidates catalogue data and updates the window after a committed library change.
    /// </summary>
    public void OnLibraryChange(LibraryChange change)
    {
        OnMediaTransition();
        var affected = change.TrackIds.ToHashSet();
        foreach (var id in affected)
        {
            _tracks.Remove(id);
            _fileAvailability.Remove(id);
        }
        if (change.Kind is LibraryChangeKind.Hidden or LibraryChangeKind.Unhidden or LibraryChangeKind.Trashed
            or LibraryChangeKind.Restored or LibraryChangeKind.Deleted)
            _excludedTracks = null;
        var before = _queue;
        var reopenPath = change.ReplacedPath;
        if (change.Kind is LibraryChangeKind.Trashed or LibraryChangeKind.Deleted)
            _queue = _queue.RemoveUpcoming(affected);
        else if (change.Kind == LibraryChangeKind.Hidden)
        {
            if (_queue.Current is { } current && affected.Contains(current.TrackId))
            {
                LeaveHiddenTrack(affected);
                return;
            }

            _queue = _queue.Remove(affected);
        }

        foreach (var entry in _queue.Entries.Where(entry => affected.Contains(entry.TrackId)))
        {
            if (change.Kind is LibraryChangeKind.Added or LibraryChangeKind.Updated or LibraryChangeKind.Restored)
            {
                if (_repairBlocked is { } blocked && blocked.EntryId == entry.EntryId)
                {
                    if (blocked.Path != change.ReplacedPath && blocked.Path != change.RepairedPath && !change.CopiesReplaced)
                        continue;
                    reopenPath = blocked.Path;
                    _repairBlocked = null;
                }
                _issues = _issues.Remove(entry.EntryId);
                _reported.Remove(entry.EntryId);
            }
            else if (change.Kind == LibraryChangeKind.Missing && entry.EntryId != _queue.Current?.EntryId)
            {
                Mark(entry, PlaybackIssue.FileMissing);
            }
        }

        // New tags leave the native current and next items as they are. A copy the owner put in the place of the file is heard at once, from the
        // same position; one that nobody pressed for does not break into the music. A blocked repair reopens at the saved position.
        var reopened = change.CopiesReplaced && !_ended && (change.ByOwner || !_player.WantsPlayback) ? affected : null;
        RefreshWindow(reopenPath, keepNext: change.PrimaryFilesChanged, reopened);
        if (_queue != before)
            Save(writeQueue: true);
        Publish();
    }

    // The owner hid the track that plays: the next one starts at once, and a paused queue stays paused. Nothing leads back to the hidden one.
    private void LeaveHiddenTrack(IReadOnlySet<long> hidden)
    {
        if (_episode is not null || _preview is not null || _radio is not null)
        {
            // Something else plays now: the queue comes back at the beginning of the track that takes the place.
            var over = _queue.EndsWithout(hidden);
            _queue = _queue.Remove(hidden);
            LeaveDisliked(ref over);
            if (_preview is { } preview)
                _preview = preview with { PositionMs = 0, Ended = preview.Ended || over };
            else
                _ended |= over && _queue.Current is not null;
            _position = 0;
            Publish();
            return;
        }

        var position = PositionMs;
        TakeSkipRefill();
        var ends = _queue.EndsWithout(hidden);
        _queue = _queue.Remove(hidden);
        LeaveDisliked(ref ends);
        _journal?.Transition(ends ? null : _queue.Current, JournalTransitionIntent.Reaction, finalPositionMs: position);
        _skips++;
        StartCurrent(0, !ends && _player.WantsPlayback);
        // At the end of the queue the music stops, as after its last track; «Играть» begins what is left.
        _ended |= ends && _queue.Current is not null;
        Save(writeQueue: true, skipResumePoint: ends);
        Publish();
    }

    /// <summary>
    /// Requests a rescan of the collection.
    /// </summary>
    public Task ScanLibraryAsync() => _catalogue.RescanAsync();

    /// <summary>
    /// Rechecks cached file availability after a rescan or a storage access change.
    /// </summary>
    public void RecheckFiles()
    {
        OnMediaTransition();
        if (!_catalogue.CanReadFiles)
            return;

        _tracks.Clear();
        _fileAvailability.Clear();
        _excludedTracks = null;
        _dislikedTracks = null;
        _issues = _repairBlocked is { } blocked
            ? ImmutableDictionary<long, PlaybackIssue>.Empty.Add(blocked.EntryId, PlaybackIssue.DecodeFailed)
            : _issues.Clear();
        _reported.Clear();
        _allMissing = false;
        if (_pausedForAccess)
        {
            // A preview will restore the queue itself. A later scan must not pause the music again.
            _pausedForAccess = false;
            if (IsQueueActive)
                BringBackPaused();
        }
        else if (IsQueueActive && !_player.IsPlaying && _window.Items.IsEmpty)
        {
            PrimeWindow();
            Install(PlaybackWindow.Create(_queue, Resolve, PassesOver, IsKnown), _position, reset: true);
        }
        else
        {
            RefreshWindow();
        }
        Publish();
    }

    /// <summary>
    /// Runs time-based playback, pause and persistence policies.
    /// </summary>
    public void Tick()
    {
        OnMediaTransition();
        if (_focus.MustPause && _player.WantsPlayback)
            Pause();

        TickRadio();
        TickNetwork();
        TickRefill();
        // The rest of the way to the next file, a part at a time, while the track before it plays.
        if (_player.IsPlaying && _window.HasMoreAhead)
            RefreshWindow();
        if (_player.IsPlaying) CheckpointEpisode(false);
        if (_player.IsPlaying && IsQueueActive)
        {
            if (_lastJournalTick == 0 || _clock.GetElapsedTime(_lastJournalTick) >= TimeSpan.FromMilliseconds(900))
            {
                _lastJournalTick = _clock.GetTimestamp();
                _journal?.Tick(PositionMs, _player.DurationMs);
            }
        }
        else if (IsQueueActive)
        {
            _journal?.CheckPauseTimeout();
        }

        if (IsQueueActive && (_player.IsPlaying || RetryCheckpoint) && _clock.GetElapsedTime(_lastWrite) >= CheckpointPause)
            Save();

        UpdateTimer();
        Publish();
    }

    private void SelectQueueIndex(int index, bool play, bool userSelected, JournalTransitionIntent intent)
    {
        var oldEntries = _queue.Entries;
        var oldCurrent = _queue.Current;
        var oldPos = PositionMs;
        _queue = _queue.Jump(index, userSelected);
        if (oldCurrent?.EntryId != _queue.Current?.EntryId)
        {
            _journal?.Transition(_queue.Current, intent, finalPositionMs: oldPos);
            _skips++;
        }
        StartCurrent(0, play);
        Save(writeQueue: _queue.Entries != oldEntries);
        Publish();
    }

    private void EditQueue(PlaybackQueue queue, UndoRecord undo, PlaybackMessageKind message)
    {
        _queue = queue;
        Remember(undo);
        RefreshWindow();
        Save(writeQueue: true);
        Notify(message, token: undo.Token);
        Publish();
    }

    private void Advance(bool automatic, bool? play = null, JournalTransitionIntent intent = JournalTransitionIntent.SkipNext)
    {
        if (_queue.Current is null)
            return;

        if (!_catalogue.CanReadFiles)
        {
            _pausedForAccess = true;
            Pause();
            return;
        }

        var oldEntry = _queue.Current;
        var oldPos = PositionMs;
        var go = play ?? _player.WantsPlayback;
        PrimeWindow();
        var leavesRepeat = _queue is { Repeat: RepeatMode.One, StopAfterCurrent: false } && LeavesRepeat;
        foreach (var index in _queue.NextIndices(automatic && !leavesRepeat))
        {
            var entry = _queue.Entries[index];
            // An answer leads to another track also when the queue would come back to this one.
            if (PassesOver(entry) || intent == JournalTransitionIntent.Reaction && index == _queue.CurrentIndex)
                continue;
            if (Resolve(entry) is null)
            {
                Report(entry);
                continue;
            }

            if (automatic)
            {
                var oldDuration = oldEntry is not null ? _tracks.GetValueOrDefault(oldEntry.TrackId)?.DurationMs : null;
                _journal?.Transition(entry, JournalTransitionIntent.Completed, MediaTransitionReason.Auto,
                    finalPositionMs: oldDuration ?? oldPos);
                if (oldEntry is not null)
                    _resumePoints?.OnEntryCompleted(_queue, oldEntry, NotNext());
            }
            else
            {
                _journal?.Transition(entry, intent, finalPositionMs: oldPos);
                _skips++;
            }

            _queue = _queue with { CurrentIndex = index, StopAfterCurrent = false, UserSelectedEntryId = null };
            StartCurrent(0, go);
            Save();
            Publish();
            return;
        }

        if (_repairBlocked?.EntryId == _queue.Current.EntryId)
        {
            Report(_queue.Current);
            return;
        }

        if (WaitForRefill(go, automatic ? JournalTransitionIntent.Completed : intent))
        {
            if (automatic && oldEntry is not null)
                _journal?.Transition(null, JournalTransitionIntent.Completed, MediaTransitionReason.Auto, finalPositionMs: _tracks.GetValueOrDefault(oldEntry.TrackId)?.DurationMs ?? oldPos);
            Save();
            Publish();
            return;
        }

        if (_issues.ContainsKey(_queue.Current.EntryId) || automatic && Resolve(_queue.Current) is null)
        {
            Report(_queue.Current);
            StopMissing();
        }
        else if (automatic || play == true)
        {
            if (automatic && oldEntry is not null)
            {
                var oldDuration = _tracks.GetValueOrDefault(oldEntry.TrackId)?.DurationMs;
                _journal?.Transition(null, JournalTransitionIntent.Completed, MediaTransitionReason.Auto,
                    finalPositionMs: oldDuration ?? oldPos);
                _resumePoints?.OnEntryCompleted(_queue, oldEntry, NotNext());
            }

            _ended = true;
            _player.Pause();
        }
        Save(skipResumePoint: _ended);
        Publish();
    }

    // The queue comes back paused after a station, an episode or lost access. One that had ended stays so.
    private void BringBackPaused()
    {
        var ended = _ended;
        StartCurrent(_position, play: false);
        _ended |= ended && _queue.Current is not null;
    }

    private void StartCurrent(long position, bool play)
    {
        if (_queue.Current is { } currentEntry && _repairBlocked is { } blocked && blocked.EntryId == currentEntry.EntryId)
        {
            HoldForRepair(blocked.PositionMs);
            Report(currentEntry);
            return;
        }

        _ended = false;
        _advanceOnPlay = false;
        _allMissing = false;
        (_waitsForRefill, _waitsSince) = (false, null);
        _position = position;
        _reportedSeeks.Clear();
        if (_queue.Current is null || !_catalogue.CanReadFiles)
        {
            _player.Pause();
            Install(PlaybackWindow.Empty, 0, reset: true);
            return;
        }

        PrimeWindow();
        var current = _queue.Current;
        if (Resolve(current) is null)
        {
            Report(current);
            // A broken current item overrides repeat-one. Visit each following entry at most once.
            var found = false;
            foreach (var index in _queue.NextIndices(automatic: false))
            {
                var entry = _queue.Entries[index];
                if (entry.EntryId == current.EntryId || PassesOver(entry))
                    continue;
                if (Resolve(entry) is not null)
                {
                    _queue = _queue with { CurrentIndex = index, StopAfterCurrent = false, UserSelectedEntryId = null };
                    _position = 0;
                    found = true;
                    break;
                }
                Report(entry);
            }

            if (!found)
            {
                if (WaitForRefill(play))
                    Install(PlaybackWindow.Empty, 0, reset: true);
                else
                    StopMissing();
                return;
            }
        }

        var window = PlaybackWindow.Create(_queue, Resolve, PassesOver, IsKnown);
        Install(window, _position, reset: true);
        if (play)
            _player.Play();
        else
            _player.Pause();
        SyncJournalPlaybackState();
        UpdateTimer();
    }

    private void HoldForRepair(long position)
    {
        _position = position;
        _player.Pause();
        Install(PlaybackWindow.Empty, 0, reset: true);
        SyncJournalPlaybackState(measuredPositionMs: position);
        UpdateTimer();
    }

    private void SyncJournalPlaybackState(PauseReason? pauseReason = null, long? measuredPositionMs = null)
    {
        if (_player.IsPlaying && CurrentPlayerItem() is { } live && _queue.Current is { } current && live.Entry.EntryId == current.EntryId)
        {
            var firstSoundOfQueue = !_queueHasSounded;
            _queueHasSounded = true;
            if (_journal is not null && (_journal.OpenQueueEntryId != current.EntryId || _journal.IsOpenEventPaused))
            {
                var duration = _player.DurationMs ?? live.Track.DurationMs ?? 0;
                _journal.SoundStarted(current, live.Track.RecordingId, duration, PositionMs);
                _lastJournalTick = _clock.GetTimestamp();
            }

            if (firstSoundOfQueue)
            {
                _resumePoints?.OnSnapshotSaved(new PlaybackSnapshot(_queue, PositionMs, _ended), PassedOver());
            }
        }
        else if (!_player.IsPlaying && _journal is { HasOpenEvent: true, IsOpenEventPaused: false })
        {
            if (pauseReason is not null || _transientFocusLoss || !_player.WantsPlayback)
            {
                var reason = pauseReason ?? (_transientFocusLoss ? PauseReason.FocusLoss : PauseReason.User);
                _journal.Paused(reason, measuredPositionMs ?? PositionMs);
            }
        }
    }

    private void StopMissing()
    {
        _journal?.Stopped(StopReason.Stop, PositionMs);
        _player.Pause();
        Install(PlaybackWindow.Empty, 0, reset: true);
        if (!_issues.Values.Any(issue => issue != PlaybackIssue.NetworkUnavailable))
        {
            // Only streams were left: the queue has ended, and no file is missing.
            _ended = true;
            return;
        }
        if (!_allMissing)
        {
            _allMissing = true;
            Notify(PlaybackMessageKind.QueueFilesMissing);
        }
    }

    private void RefreshWindow(string? replacedPath = null, bool keepNext = false, IReadOnlySet<long>? reopened = null)
    {
        if (!IsQueueActive || !_catalogue.CanReadFiles || _queue.Current is null)
            return;
        PrimeWindow();
        // Keep the exact current MediaItem so a catalogue change cannot replace the playing stream; what the library learnt about it
        // (a cover the album got, new tags) reaches the lock screen as a metadata update of the same item.
        var current = CurrentPlayerItem();
        // A successor buffered before a logical swap keeps its native item, and the lease on its previous copy, for as long as
        // it stays next; later unrelated catalogue changes do not rebuild it from the new path.
        var successor = NextPlayerItem();
        if (successor is not null && reopened?.Contains(successor.Entry.TrackId) == true)
        {
            // A crossfade may have prepared the previous file already.
            _nextRevision++;
            successor = null;
        }

        if (successor is null || successor.Track.Path == replacedPath
            || !keepNext && _keptSuccessor != (successor.Entry.EntryId, successor.Track.Path))
            successor = null;
        PlaybackTrack? refreshed = null;
        var next = Window(successor);
        if (successor is not null && (next.CurrentIndex + 1 >= next.Items.Length
            || next.Items[next.CurrentIndex + 1].Entry.EntryId != successor.Entry.EntryId))
        {
            successor = null;
            next = Window(null);
        }
        _keptSuccessor = successor is null ? null : (successor.Entry.EntryId, successor.Track.Path);
        if (!next.Items.IsEmpty)
        {
            Install(next, PositionMs, reset: false, replacedPath);
            if (refreshed is not null && CurrentPlayerItem() is { } live && live.Entry.EntryId == current!.Entry.EntryId)
                UpdateMetadata(_player.CurrentIndex, live with { Track = refreshed });
        }

        PlaybackWindow Window(WindowItem? kept) => PlaybackWindow.Create(_queue, entry =>
        {
            if (current?.Entry.EntryId == entry.EntryId && current.Track.Path != replacedPath)
            {
                if (Resolve(entry) is { } fresh)
                {
                    // A copy that ends before the place the track has reached is heard from the next start on.
                    if (fresh.Path != current.Track.Path && reopened?.Contains(entry.TrackId) == true
                        && (fresh.DurationMs is not { } length || PositionMs < length))
                        return fresh;
                    // The same file with new facts: the playing item stays, its metadata is updated after the install.
                    if (fresh.Path == current.Track.Path && fresh != current.Track)
                        refreshed = fresh;
                }

                return current.Track;
            }

            if (kept?.Entry.EntryId == entry.EntryId) return kept.Track;
            return Resolve(entry);
        }, PassesOver, IsKnown);
    }

    /// <summary>
    /// Shows artwork that has just become available on every queued item that uses it: a cover whose thumbnail was still rendering
    /// when the items were built, or (without a hash) the placeholder pictures once they are prepared.
    /// </summary>
    /// <param name="artworkHash">
    /// SHA-256 of the cover, or <see langword="null"/> for every item.
    /// </param>
    public void OnArtworkReady(string? artworkHash = null)
    {
        for (var index = 0; index < _window.Items.Length; index++)
        {
            if (artworkHash is null || _window.Items[index].Track.ArtworkHash == artworkHash)
                _player.UpdateMetadata(index, _window.Items[index]);
        }
    }

    private void UpdateMetadata(int index, WindowItem item)
    {
        _window = _window with { Items = _window.Items.SetItem(index, item) };
        _player.UpdateMetadata(index, item);
    }

    private void Install(PlaybackWindow next, long position, bool reset, string? replacedPath = null)
    {
        var oldCount = _window.Items.Length;
        var oldCurrent = _player.CurrentIndex;
        var edit = reset ? null : next.PortEdits(_window, oldCurrent, replacedPath);
        // Keep the gain of the stream and its buffered successor when their native items survive the edit.
        var retainThrough = edit is null ? -1 : next.CurrentIndex + (edit.RemoveAfter > oldCurrent + 1 ? 1 : 0);
        PlanGains(next, retainThrough);
        _player.SetRepeatOne(NativeRepeatOne);
        _installingWindow = true;
        if (next.CurrentIndex >= 0)
        {
            var following = next.CurrentIndex + 1;
            if (_fadingPath is not null)
                _fileLeases?.Hold(_fadingPath, null);
            _fileLeases?.Hold(next.Items[next.CurrentIndex].Track.Path,
                following < next.Items.Length ? next.Items[following].Track.Path : null);
        }
        try
        {
            _window = next;
            if (edit is null)
            {
                _player.SetWindow(next, position);
                return;
            }

            if (edit.RemoveAfter < oldCount)
                _player.RemoveItems(edit.RemoveAfter, oldCount);
            if (edit.RemoveBefore > 0)
                _player.RemoveItems(0, edit.RemoveBefore);
            if (!edit.Prepend.IsEmpty)
                _player.AddItems(0, edit.Prepend);
            if (!edit.Append.IsEmpty)
                _player.AddItems(edit.RemoveAfter - edit.RemoveBefore + edit.Prepend.Length, edit.Append);
        }
        finally
        {
            _installingWindow = false;
            UpdateFileLeases();
        }
    }

    private WindowItem? NextPlayerItem()
    {
        var index = _player.CurrentIndex;
        return index >= 0 && index + 1 < _window.Items.Length ? _window.Items[index + 1] : null;
    }

    private void UpdateFileLeases()
    {
        if (_fileLeases is null || _installingWindow) return;
        if (_fadingPath is not null && !_player.IsCrossfading) _fadingPath = null;
        if (!IsQueueActive) _fileLeases.Clear();
        else _fileLeases.Update(CurrentPlayerItem()?.Track.Path, NextPlayerItem()?.Track.Path, _fadingPath);
    }

    private void PlanGains(PlaybackWindow window, int retainThrough = -1)
    {
        var gains = new Dictionary<long, LoudnessInfo>();
        for (var index = window.CurrentIndex; index >= 0 && index <= retainThrough; index++)
        {
            var id = window.Items[index].Entry.EntryId;
            if (_gains.TryGetValue(id, out var gain))
                gains.TryAdd(id, gain);
        }

        // Prioritize the sounding and upcoming occurrences over history when an entry appears twice.
        foreach (var index in Enumerable.Range(0, window.Items.Length).OrderBy(i => i < window.CurrentIndex))
        {
            var item = window.Items[index];
            if (gains.ContainsKey(item.Entry.EntryId))
                continue;
            var left = index > 0 ? window.Items[index - 1].Track.ReleaseId : null;
            var right = index + 1 < window.Items.Length ? window.Items[index + 1].Track.ReleaseId : null;
            gains.TryAdd(item.Entry.EntryId, LoudnessPlanner.Plan(_loudnessMode, _player.LoudnessAvailable,
                item.Track.Gain, item.Track.ReleaseId, left, right, _preamp, estimate: item.Track.NetworkId is not null));
        }

        _gains = gains;
        _player.SetGains(gains);
    }

    private IReadOnlySet<long> ExcludedTracks() => _excludedTracks ??= _catalogue.ExcludedTracks();

    private IReadOnlySet<long> DislikedTracks() => _dislikedTracks ??= _catalogue.DislikedTracks();

    // Whether the queue does not come to an entry by itself. «Меньше такого» and an excluded artist hold wherever the app chose the track: in a mix, in a radio, in
    // «Автопродолжение». Only a press on its row plays it, once; an album, a playlist of the owner and what was added by hand play as they are.
    private bool PassesOver(QueueEntry entry) => IsDislikedOffer(_queue, entry);

    private bool IsDislikedOffer(PlaybackQueue queue, QueueEntry entry) => queue.IsOffer(entry) && DislikedTracks().Contains(entry.TrackId);

    private bool CanFollow(QueueEntry entry) => !PassesOver(entry) && Resolve(entry) is not null;

    // The queue at the first track that may play, when the one it stands at was not chosen by a press; null when there is none.
    private PlaybackQueue? PastDisliked(PlaybackQueue queue, bool chosen, bool wrap = true)
    {
        var count = queue.Entries.Length;
        for (var step = 0; step < (wrap ? count : count - queue.CurrentIndex); step++)
        {
            var index = (queue.CurrentIndex + step) % count;
            if (!IsDislikedOffer(queue, queue.Entries[index]))
                return step == 0 ? queue : queue.Jump(index, chosen);
        }

        return null;
    }

    // Another entry has taken the place of a removed current one: it is none the queue passes over. When only such ones follow, the queue
    // has ended, at the track before them.
    private void LeaveDisliked(ref bool ended)
    {
        if (ended || _queue.Current is null)
            return;
        if (PastDisliked(_queue, chosen: false, wrap: _queue.Repeat == RepeatMode.All) is { } next)
        {
            _queue = next;
            return;
        }

        ended = true;
        _queue = _queue.Jump(Math.Max(0, _queue.CurrentIndex - 1));
    }

    private ImmutableHashSet<long> PassedOver()
    {
        // A queue may have thousands of entries, and a step to the next one changes none of them.
        if (_passedFor.Entries != _queue.Entries || _passedFor.Source != _queue.Source || !ReferenceEquals(_passedFor.Disliked, _dislikedTracks))
        {
            var passed = _queue.PassedOver(DislikedTracks);
            _passedFor = (_queue.Entries, _queue.Source, _dislikedTracks);
            // The same entries stay the same set: a state that says nothing new is not published.
            if (!passed.SetEquals(_passed))
                _passed = passed;
            var tracks = passed.Count == 0 ? null : _catalogue.TracksOfExcludedArtists();
            var excluded = tracks is not { Count: > 0 } ? [] : _queue.Entries.Where(entry => passed.Contains(entry.EntryId) && tracks.Contains(entry.TrackId)).Select(entry => entry.EntryId).ToImmutableHashSet();
            if (!excluded.SetEquals(_excluded))
                _excluded = excluded;
        }

        return _passed;
    }

    // Whether the file of an entry was looked for and is not there. A stream that has no network now may have one by then.
    private bool HasGone(QueueEntry entry) => _issues.TryGetValue(entry.EntryId, out var issue) && issue == PlaybackIssue.FileMissing;

    // What the queue does not go on from: an entry it passes over, and one whose file has gone.
    private IReadOnlySet<long> NotNext()
    {
        var gone = _issues.Where(issue => issue.Value == PlaybackIssue.FileMissing).Select(issue => issue.Key).ToArray();
        return gone.Length == 0 ? PassedOver() : PassedOver().Union(gone);
    }

    // Whether to resolve an entry needs no request to the storage.
    private bool IsKnown(QueueEntry entry) => entry.IsNetwork || _issues.ContainsKey(entry.EntryId) || _fileAvailability.ContainsKey(entry.TrackId);

    private void PrimeWindow()
    {
        var start = Math.Max(0, _queue.CurrentIndex - PlaybackTuning.WindowBehind - 1);
        LoadTracks(_queue.Entries.Skip(start).Take(PlaybackTuning.WindowAhead + PlaybackTuning.WindowBehind + 3));
        if (_queue.Repeat == RepeatMode.All && _queue.CurrentIndex + PlaybackTuning.WindowAhead >= _queue.Entries.Length)
            LoadTracks(_queue.Entries.Take(PlaybackTuning.WindowAhead));
    }

    private void LoadTracks(IEnumerable<QueueEntry> entries)
    {
        var ids = entries.Select(entry => entry.TrackId).Distinct().Where(id => !_tracks.ContainsKey(id)).ToArray();
        if (ids.Length == 0)
            return;
        var tracks = _catalogue.GetTracks(ids);
        foreach (var id in ids)
            _tracks[id] = tracks.GetValueOrDefault(id);
    }

    private PlaybackTrack? Resolve(QueueEntry entry)
    {
        if (_issues.ContainsKey(entry.EntryId))
            return null;

        if (!_tracks.TryGetValue(entry.TrackId, out var track))
        {
            // The window looks back as well as ahead.
            LoadTracks(_queue.Entries.Skip(Math.Max(0, _queue.IndexOf(entry.EntryId) - 64)).Take(192));
            track = _tracks.GetValueOrDefault(entry.TrackId);
        }

        if (track?.NetworkId is not null || entry.IsNetwork && track is null)
        {
            if (track is not null && CanPlayStream(track))
                return track;
            Mark(entry, PlaybackIssue.NetworkUnavailable);
            return null;
        }

        if (track?.Path is { } path)
        {
            if (!_fileAvailability.TryGetValue(entry.TrackId, out var exists))
                _fileAvailability[entry.TrackId] = exists = _catalogue.FileExists(path);
            if (exists)
                return track;

            // Another copy of the same track plays while the main one is out of reach.
            if (_catalogue.CanReadFiles && _catalogue.FindOtherCopy(entry.TrackId) is { } copy)
            {
                _tracks[entry.TrackId] = copy;
                _fileAvailability[entry.TrackId] = true;
                return copy;
            }
        }

        Mark(entry, PlaybackIssue.FileMissing);
        return null;
    }

    // The player still holds the copy of the current track that a replacement nobody pressed for has retired, or the file before its tags
    // were written. It plays on to its end; a new start of the track opens the new file.
    private bool PlaysReplacedCopy() =>
        _catalogue.CanReadFiles && CurrentPlayerItem() is { Track: { NetworkId: null, Path: { } held } } item &&
        _queue.Current is { } current && current.EntryId == item.Entry.EntryId &&
        Resolve(current) is { NetworkId: null, Path: { } path } && path != held;

    private WindowItem? CurrentPlayerItem()
    {
        var index = _player.CurrentIndex;
        return index >= 0 && index < _window.Items.Length ? _window.Items[index] : null;
    }

    private void Mark(QueueEntry entry, PlaybackIssue issue)
        => _issues = _issues.SetItem(entry.EntryId, issue);

    private void Report(QueueEntry entry)
    {
        if (!_issues.TryGetValue(entry.EntryId, out var issue) || !_reported.Add(entry.EntryId))
            return;
        if (issue == PlaybackIssue.NetworkUnavailable)
        {
            NoticeOffline();
            return;
        }
        Notify(issue == PlaybackIssue.FileMissing ? PlaybackMessageKind.FileMissing : PlaybackMessageKind.DecodeFailed,
            _tracks.GetValueOrDefault(entry.TrackId)?.Title, entry.TrackId);
    }

    private void ReportSkippedUntil(int next)
    {
        for (var index = _queue.CurrentIndex + 1; index < _queue.Entries.Length && index != next; index++)
            ReportSkipped(_queue.Entries[index]);
        if (next < _queue.CurrentIndex && _queue.Repeat == RepeatMode.All)
        {
            for (var index = 0; index < next; index++)
                ReportSkipped(_queue.Entries[index]);
        }

        // A track the owner disliked is not missed.
        void ReportSkipped(QueueEntry entry)
        {
            if (!PassesOver(entry))
                Report(entry);
        }
    }

    private void UpdateTimer(bool trackEnded = false)
    {
        var update = _timer.Update(_episode is not null ? -1 : _radio is null ? _queue.Current?.EntryId : null, PositionMs, _radio is null ? _player.DurationMs : null,
            _player.IsPlaying, trackEnded);
        _sleep = update.State;
        if (update.Expired)
        {
            _journal?.Stopped(StopReason.SleepTimer, PositionMs);
            // A station that waits for its network or a reconnection is paused too, and a queue no longer waits for a track: nothing starts
            // after the timer.
            if (_player.WantsPlayback || _radio is { Wanted: true })
                Pause();
            (_waitsForRefill, _waitsSince) = (false, null);
            _player.SetPauseAtEnd(false);
        }
        if (_volume != update.Volume)
        {
            _volume = update.Volume;
            _player.SetVolume(_volume);
        }
    }

    private void Save(bool writeQueue = false, bool skipResumePoint = false)
    {
        _lastWrite = _clock.GetTimestamp();
        if (!IsQueueActive)
            return; // the saved queue is the one before the preview or the station
        var snapshot = new PlaybackSnapshot(_queue, PositionMs, _ended);
        if (_queueHasSounded && !skipResumePoint && !_ended)
            _resumePoints?.OnSnapshotSaved(snapshot, PassedOver());
        var updateQueue = writeQueue || RetryQueueWrite;
        if (_queueCheckpoint.IsCompleted)
            _failedCheckpoints = RetryCheckpoint ? Math.Min(_failedCheckpoints + 1, 4) : 0;
        // A saved index is useful only if the queue it refers to was also written.
        var write = SaveCore(() => _store.SaveAsync(snapshot, updateQueue), updateQueue ? null : _queueWrite);
        _episodeCheckpoint = null;
        _queueCheckpoint = write;
        if (updateQueue)
            _queueWrite = write;
    }

    private async Task<bool> SaveCore(Func<Task> save, Task<bool>? queueWrite = null)
    {
        // Only the result crosses threads. The coordinator reads and replaces the task on the application thread.
        try
        {
            await save().ConfigureAwait(false);
            return queueWrite is null || await queueWrite.ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _log.LogError(exception, "Could not save playback state");
            return false;
        }
    }

    private void Publish()
    {
        UpdateFileLeases();
        FollowNetwork();
        ObserveStart();
        UpdateTransition();
        var info = _gains.GetValueOrDefault(_queue.Current?.EntryId ?? 0, new(LoudnessBasis.NoData));
        if (!_player.LoudnessAvailable && _loudnessMode != LoudnessMode.Off)
            info = new(LoudnessBasis.Unavailable);
        var state = new PlaybackState(_queue, _player.IsPlaying, PositionMs, _allMissing,
            _issues, _sleep, _loudnessMode, info, _output, _undo?.Token)
        {
            Preview = _preview?.Info,
            Radio = RadioState,
            Episode = _episode,
            Skips = _skips,
            LyricsOffsetMs = IsQueueActive
                ? _player.CurrentLyricsOffsetMs ?? CurrentPlayerItem()?.Track.LyricsOffsetMs ?? 0 : 0,
            IsLoading = IsLoading,
            QueuePositionMs = IsQueueActive ? 0 : _position,
            PassedOver = PassedOver(),
            Excluded = _excluded,
        };
        if (State != state)
        {
            State = state;
            StateChanged?.Invoke(this, state);
        }
    }

    private void UpdateTransition()
    {
        var plan = PlanTransition();
        if (plan == _transition)
            return;
        _transition = plan;
        _player.SetTransition(plan);
    }

    private TransitionPlan PlanTransition()
    {
        if (!IsQueueActive || CurrentPlayerItem() is not { } current || current.Entry.EntryId != _queue.Current?.EntryId)
            return TransitionPlan.None;

        var next = NextPlayerItem();
        var plan = TransitionPlanner.Plan(new(current, next)
        {
            Shuffled = _queue.Shuffle,
            RepeatOne = NativeRepeatOne,
            StopAtEnd = _timer.Choice == SleepChoice.EndOfTrack || _queue.StopAfterCurrent,
            CurrentDurationMs = _player.DurationMs,
            // The window leaves out entries that cannot play: when one stands between the two, the current track plays out and the
            // missing one is skipped with its notice, as without a crossfade.
            NextBufferedMs = next?.Track.NetworkId is { } stream ? _network?.BufferedMs(stream, next.Track.DurationMs) ?? 0 : null,
            NextUnavailable = next is not null && LogicalNext() is { } logical && logical.EntryId != next.Entry.EntryId,
            MovedByHand = _moved.Contains(current.Entry.EntryId) || next is not null && _moved.Contains(next.Entry.EntryId),
        }, _crossfadeSeconds, _smooth);
        return plan.Style == TransitionStyle.Crossfade ? plan with { NextRevision = _nextRevision } : plan;
    }

    private QueueEntry? LogicalNext()
    {
        foreach (var index in _queue.NextIndices(automatic: false))
        {
            if (!PassesOver(_queue.Entries[index]))
                return _queue.Entries[index];
        }

        return null;
    }

    private void Notify(PlaybackMessageKind kind, string? title = null, long? trackId = null, Guid? token = null, int count = 0)
        => Message?.Invoke(this, new(kind, title, trackId, token, count));
}
