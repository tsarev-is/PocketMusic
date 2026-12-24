using System.Globalization;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Playback.Journal;

namespace PocketMusic.Desktop.Playback;

/// <summary>
/// One item of a deck.
/// </summary>
/// <param name="EntryId">
/// The entry of the queue, or <c>null</c> for a preview or a stream.
/// </param>
/// <param name="Address">
/// The path of the file or the address of the stream.
/// </param>
/// <param name="LyricsOffsetMs">
/// The shift of the lyrics of the track.
/// </param>
internal sealed record DeckItem(long? EntryId, string Address, long? LyricsOffsetMs = null);

/// <summary>
/// The reports of one deck, raised on the thread of the application.
/// </summary>
internal interface IDeckObserver
{
    /// <summary>
    /// The state, the wish to play or the readiness changed.
    /// </summary>
    /// <param name="pause">
    /// Why the playback was paused, when it was.
    /// </param>
    void StateChanged(PauseReason? pause);

    /// <summary>
    /// The player went on to another item, or began the same one again.
    /// </summary>
    /// <param name="from">
    /// The entry that ended.
    /// </param>
    /// <param name="fromPositionMs">
    /// Where it ended.
    /// </param>
    /// <param name="to">
    /// The entry that plays now.
    /// </param>
    void Advanced(long? from, long fromPositionMs, long? to);

    /// <summary>
    /// The position within the item was changed by a seek.
    /// </summary>
    /// <param name="entry">
    /// The entry.
    /// </param>
    /// <param name="fromPositionMs">
    /// The position before.
    /// </param>
    /// <param name="toPositionMs">
    /// The position after.
    /// </param>
    void Sought(long? entry, long fromPositionMs, long toPositionMs);

    /// <summary>
    /// The last item has ended.
    /// </summary>
    void Ended();

    /// <summary>
    /// The item has ended and the player waits, as it was asked to.
    /// </summary>
    void PausedAtEnd();

    /// <summary>
    /// An item could not be opened or decoded.
    /// </summary>
    /// <param name="item">
    /// The item.
    /// </param>
    /// <param name="error">
    /// The words of the player.
    /// </param>
    void Failed(DeckItem item, string? error);
}

/// <summary>
/// The list of items of one player. The media library holds only the playing item and the one after it, so that the change between
/// them has no gap; the rest of the list stays here and may change at any time.
/// </summary>
internal sealed class MpvDeck : IDeckPlayer, IDisposable
{
    private static readonly TimeSpan LongestGuess = TimeSpan.FromSeconds(1);

    // How much of a track from the network the player reads ahead: a skipped track must not be received to its end.
    private const string ReadAheadSeconds = "60";

    private readonly IMpvCore _core;
    private readonly TimeProvider _clock;
    private readonly List<DeckItem> _items = [];
    private IReadOnlyDictionary<long, LoudnessInfo> _gains = new Dictionary<long, LoudnessInfo>();
    private long? _currentId;
    private long? _nextId;
    private DeckItem? _next;
    private string _currentFilter = "";
    private string _nextFilter = "";
    private bool _loaded;
    private bool _loadedFromStart;
    private bool _waits;
    private bool _atEnd;
    private bool _repeatOne;
    private bool _pauseAtEnd;
    private bool _disposed;
    private long? _expected;
    private long? _brokenAt;
    private long? _duration;
    private float _volume = 1;
    private double _speed = 1;

    /// <summary>
    /// Creates a deck.
    /// </summary>
    /// <param name="core">
    /// Its player.
    /// </param>
    /// <param name="post">
    /// Runs an action on the thread of the application.
    /// </param>
    /// <param name="clock">
    /// The clock of the positions.
    /// </param>
    public MpvDeck(IMpvCore core, Action<Action> post, TimeProvider clock)
    {
        _core = core;
        _clock = clock;
        core.Reported += report => post(() => OnReport(report));
        core.Set("pause", "yes");
    }

    /// <summary>
    /// Hears the reports of the deck.
    /// </summary>
    public IDeckObserver? Observer { get; set; }

    /// <inheritdoc />
    public int ItemCount => _items.Count;

    /// <inheritdoc />
    public int CurrentIndex { get; private set; }

    /// <summary>
    /// The playing item.
    /// </summary>
    public DeckItem? Current => CurrentIndex >= 0 && CurrentIndex < _items.Count ? _items[CurrentIndex] : null;

    /// <inheritdoc />
    public long PositionMs
    {
        get
        {
            if (_expected is { } expected)
                return expected;
            if (_atEnd || State == DeckPlayerState.Ended)
                return DurationMs ?? 0;
            // The player may be ahead of its reports: the place of the next item is not the place of this one.
            if (_core.Place is not { } place || place.Id != _currentId)
                return _currentId is null ? 0 : DurationMs ?? 0;
            if (place.PositionMs is not { } position)
                return 0;
            if (IsPlaying)
            {
                var passed = _clock.GetElapsedTime(place.Stamp);
                position += (long)((passed < LongestGuess ? passed : LongestGuess).TotalMilliseconds * _speed);
            }

            return place.DurationMs is { } duration ? Math.Min(position, duration) : position;
        }
    }

    /// <inheritdoc />
    public long? DurationMs
    {
        get
        {
            if (_core.Place is { } place && place.Id == _currentId && place.DurationMs is > 0 and var duration)
                _duration = duration;
            return _duration;
        }
    }

    /// <inheritdoc />
    public bool PlayWhenReady { get; private set; }

    /// <inheritdoc />
    public DeckPlayerState State { get; private set; }

    /// <summary>
    /// Whether sound comes out now.
    /// </summary>
    public bool IsPlaying => PlayWhenReady && State == DeckPlayerState.Ready;

    /// <inheritdoc />
    public bool Suppressed => false;

    /// <inheritdoc />
    public bool RepeatOne
    {
        get => _repeatOne;
        set
        {
            if (_repeatOne == value)
                return;
            _repeatOne = value;
            Follow();
        }
    }

    /// <inheritdoc />
    public bool PauseAtEnd
    {
        get => _pauseAtEnd;
        set
        {
            if (_pauseAtEnd == value)
                return;
            _pauseAtEnd = value;
            Follow();
        }
    }

    /// <inheritdoc />
    public long? EntryAt(int index) => index >= 0 && index < _items.Count ? _items[index].EntryId : null;

    /// <inheritdoc />
    public void SetVolume(float volume)
    {
        if (_volume.Equals(volume))
            return;
        _volume = volume;
        // The volume of the player is a cube: a half of it is an eighth of the amplitude.
        _core.Set("volume", (100 * Math.Cbrt(Math.Clamp(volume, 0, 1))).ToString("0.###", CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// Changes the speed without changing the pitch.
    /// </summary>
    /// <param name="speed">
    /// The speed, 1 is the usual one.
    /// </param>
    public void SetSpeed(double speed)
    {
        _speed = speed;
        _core.Set("speed", speed.ToString("0.##", CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// Takes the gains of the entries. The playing item is changed at once, the next one before it begins.
    /// </summary>
    /// <param name="gains">
    /// The gains by the entry.
    /// </param>
    public void SetGains(IReadOnlyDictionary<long, LoudnessInfo> gains)
    {
        _gains = gains;
        if (_loaded && Current is { } current && FilterOf(current) is var filter && filter != _currentFilter)
        {
            _currentFilter = filter;
            _core.Set("af", filter);
        }

        Follow();
    }

    /// <summary>
    /// Replaces the list and opens one of its items.
    /// </summary>
    /// <param name="items">
    /// The items.
    /// </param>
    /// <param name="index">
    /// The item to open.
    /// </param>
    /// <param name="positionMs">
    /// Where it starts.
    /// </param>
    public void SetItems(IEnumerable<DeckItem> items, int index, long positionMs)
    {
        _items.Clear();
        _items.AddRange(items);
        if (_items.Count == 0)
            StopAndClear();
        else
            Open(Math.Clamp(index, 0, _items.Count - 1), positionMs);
    }

    /// <summary>
    /// Adds items; the playing one goes on.
    /// </summary>
    /// <param name="at">
    /// The place of the first of them.
    /// </param>
    /// <param name="items">
    /// The items.
    /// </param>
    public void Insert(int at, IReadOnlyList<DeckItem> items)
    {
        if (items.Count == 0)
            return;
        var wasEmpty = _items.Count == 0;
        at = Math.Clamp(at, 0, _items.Count);
        _items.InsertRange(at, items);
        if (!wasEmpty && at <= CurrentIndex)
            CurrentIndex += items.Count;
        Follow();
    }

    /// <summary>
    /// Replaces the description of an item that keeps its address.
    /// </summary>
    /// <param name="index">
    /// The place of the item.
    /// </param>
    /// <param name="item">
    /// The new description.
    /// </param>
    public void Update(int index, DeckItem item)
    {
        if (index < 0 || index >= _items.Count || _items[index].Address != item.Address)
            return;
        if (ReferenceEquals(_next, _items[index]))
            _next = item;
        _items[index] = item;
    }

    /// <inheritdoc />
    public void RemoveItems(int start, int end)
    {
        end = Math.Min(end, _items.Count);
        if (start < 0 || start >= end)
            return;
        var current = CurrentIndex;
        _items.RemoveRange(start, end - start);
        if (_items.Count == 0)
        {
            StopAndClear();
            return;
        }

        if (current >= end)
            CurrentIndex = current - (end - start);
        else if (current >= start)
        {
            // The playing item is gone: the one that took its place goes on.
            Open(Math.Min(start, _items.Count - 1), 0);
            return;
        }

        Follow();
    }

    /// <summary>
    /// Moves to a position, of the playing item or of another one.
    /// </summary>
    /// <param name="index">
    /// The item.
    /// </param>
    /// <param name="positionMs">
    /// The position.
    /// </param>
    public void Seek(int index, long positionMs)
    {
        if (index < 0 || index >= _items.Count)
            return;
        positionMs = Math.Max(0, positionMs);
        // A stream that broke gives nothing more at any place: it is opened anew.
        if (index != CurrentIndex || !_loaded || _atEnd || _brokenAt is not null || State is DeckPlayerState.Ended or DeckPlayerState.Idle)
        {
            Open(index, positionMs);
            return;
        }

        var from = PositionMs;
        // The player may already be in the next item while its report is on the way: the item the owner sees is opened again there.
        if (_currentId is { } id && _core.Seek(id, positionMs))
            _expected = positionMs;
        else
            Open(index, positionMs);
        Observer?.Sought(Current?.EntryId, from, positionMs);
    }

    /// <summary>
    /// Opens the playing item again after an error or a stop.
    /// </summary>
    public void Prepare()
    {
        if (State == DeckPlayerState.Idle && Current is not null)
            Open(CurrentIndex, _expected ?? 0);
    }

    /// <inheritdoc />
    public void Play()
    {
        if (_atEnd && CurrentIndex + 1 < _items.Count)
        {
            PlayWhenReady = true;
            Open(CurrentIndex + 1, 0);
            return;
        }

        SetPlayWhenReady(true, null);
    }

    /// <inheritdoc />
    public void Pause() => SetPlayWhenReady(false, PauseReason.User);

    /// <inheritdoc />
    public void PrepareFrom(IDeckPlayer source, int index, long positionMs)
    {
        SetPlayWhenReady(false, null);
        SetItems([((MpvDeck)source)._items[index]], 0, positionMs);
    }

    /// <inheritdoc />
    public void InsertFrom(int at, IDeckPlayer source, int start, int end) =>
        Insert(at, ((MpvDeck)source)._items[start..Math.Max(start, end)]);

    /// <inheritdoc />
    public void StopAndClear()
    {
        _items.Clear();
        CurrentIndex = 0;
        _currentId = _nextId = null;
        _next = null;
        _duration = null;
        _expected = null;
        _brokenAt = null;
        _loaded = _waits = _atEnd = false;
        _core.Stop();
        SetState(DeckPlayerState.Idle);
    }

    /// <inheritdoc />
    public void HandleAudioFocus(bool enabled)
    {
        // A desktop mixes the sound of every app: nothing asks for silence.
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _disposed = true;
        _core.Dispose();
    }

    private void Open(int index, long positionMs)
    {
        CurrentIndex = index;
        var item = _items[index];
        _next = null;
        _nextId = null;
        _duration = null;
        _brokenAt = null;
        _loaded = _waits = _atEnd = false;
        _expected = Math.Max(0, positionMs);
        _loadedFromStart = _expected == 0;
        _currentFilter = FilterOf(item);
        _currentId = _core.Load(item.Address, Options(item, _currentFilter, positionMs));
        _core.Set("pause", PlayWhenReady ? "no" : "yes");
        SetState(DeckPlayerState.Buffering);
    }

    // Tells the player what comes after the playing item. Only once that is open: a file that cannot be opened must not start the next one.
    private void Follow()
    {
        if (!_loaded || _currentId is null)
            return;
        // Behind a stream that broke nothing may begin by itself: its end is a failure.
        var next = PauseAtEnd || _brokenAt is not null ? null : RepeatOne ? Current : CurrentIndex + 1 < _items.Count ? _items[CurrentIndex + 1] : null;
        var filter = next is null ? "" : FilterOf(next);
        if (ReferenceEquals(next, _next) && filter == _nextFilter && (next is null || _nextId is not null))
            return;
        _nextId = _core.Follow(next?.Address, Options(next, filter, 0));
        _next = _nextId is null ? null : next;
        _nextFilter = filter;
    }

    private void OnReport(MpvEvent report)
    {
        if (_disposed)
            return;
        switch (report.Kind)
        {
            case MpvEventKind.Started when report.Id != _currentId:
                OnStarted(report.Id);
                break;
            case MpvEventKind.Loaded when report.Id == _currentId:
                _loaded = true;
                Follow();
                break;
            case MpvEventKind.Restarted when report.Id == _currentId:
                _expected = null;
                SetState(_waits ? DeckPlayerState.Buffering : DeckPlayerState.Ready);
                break;
            case MpvEventKind.Waiting when report.Id == _currentId && _loaded:
                _waits = report.Waits;
                if (State is DeckPlayerState.Ready or DeckPlayerState.Buffering)
                    SetState(_waits || _expected is not null ? DeckPlayerState.Buffering : DeckPlayerState.Ready);
                break;
            case MpvEventKind.Finished when report.Id == _currentId && _nextId is null:
                OnFinished();
                break;
            case MpvEventKind.Failed when report.Id == _currentId:
                OnFailed(report.Error);
                break;
            case MpvEventKind.Broken when Current is { EntryId: not null } current && current.Address == report.Address:
                // What the player has read still sounds.
                _brokenAt ??= PositionMs;
                Follow();
                break;
        }
    }

    private void OnStarted(long id)
    {
        if (_currentId is null || id < _currentId)
            return;
        if (_brokenAt is { } broken)
        {
            // The player had gone on before it heard that the stream was not at its end.
            _expected = broken;
            OnFailed(BrokenStream);
            return;
        }

        if (id != _nextId || _next is null)
        {
            // The player had already begun an item that was taken out of the list in that very moment: the right one is opened in its place.
            Advance();
            return;
        }

        var from = Current;
        var position = DurationMs ?? 0;
        var repeats = ReferenceEquals(_next, from);
        if (!repeats)
            CurrentIndex = _items.FindIndex(item => ReferenceEquals(item, _next));
        _currentId = id;
        _currentFilter = _nextFilter;
        _nextId = null;
        _next = null;
        _duration = null;
        _expected = null;
        _loaded = false;
        _loadedFromStart = true;
        Observer?.Advanced(from?.EntryId, position, Current?.EntryId);
    }

    private void OnFinished()
    {
        if (_brokenAt is not null)
        {
            OnFailed(BrokenStream);
            return;
        }

        if (PauseAtEnd)
        {
            _atEnd = true;
            _core.Set("pause", "yes");
            PlayWhenReady = false;
            Observer?.PausedAtEnd();
            Observer?.StateChanged(PauseReason.SleepTimer);
            return;
        }

        if (RepeatOne || CurrentIndex + 1 < _items.Count)
        {
            Advance();
            return;
        }

        SetState(DeckPlayerState.Ended);
        Observer?.Ended();
    }

    // The change the player could not make by itself: a very short item, or a list that changed at the last moment.
    private void Advance()
    {
        var from = Current;
        var position = DurationMs ?? 0;
        if (!RepeatOne && CurrentIndex + 1 >= _items.Count)
        {
            _core.Stop();
            SetState(DeckPlayerState.Ended);
            Observer?.Ended();
            return;
        }

        Open(RepeatOne ? CurrentIndex : CurrentIndex + 1, 0);
        Observer?.Advanced(from?.EntryId, position, Current?.EntryId);
    }

    private void OnFailed(string? error)
    {
        // A saved place at the very end, or past it in a file that became shorter, has no sound: the item is played from its beginning.
        if (Current is not null && !_loadedFromStart && _brokenAt is null)
        {
            Open(CurrentIndex, 0);
            return;
        }

        var item = Current;
        _nextId = null;
        _next = null;
        _loaded = false;
        _core.Stop();
        SetState(DeckPlayerState.Idle);
        if (item is not null)
            Observer?.Failed(item, error);
    }

    private void SetPlayWhenReady(bool play, PauseReason? reason)
    {
        if (PlayWhenReady == play)
            return;
        PlayWhenReady = play;
        _core.Set("pause", play ? "no" : "yes");
        Observer?.StateChanged(play ? null : reason);
    }

    private void SetState(DeckPlayerState state)
    {
        if (State == state)
            return;
        State = state;
        Observer?.StateChanged(null);
    }

    private const string BrokenStream = "the stream broke";

    private static Dictionary<string, string> Options(DeckItem? item, string filter, long positionMs)
    {
        var options = new Dictionary<string, string>();
        // The player takes a stream of the app for a file: with these it reads ahead, and says so when it has to wait.
        if (NetworkTrackIds.IdOf(item?.Address) is not null)
            (options["cache"], options["cache-secs"]) = ("yes", ReadAheadSeconds);
        if (positionMs > 0)
            options["start"] = IMpvCore.Seconds(positionMs);
        if (filter.Length > 0)
            options["af"] = filter;
        return options;
    }

    private string FilterOf(DeckItem item) =>
        item.EntryId is { } entry && _gains.TryGetValue(entry, out var gain) ? Filter(gain) : "";

    /// <summary>
    /// The filter that applies the gain of a track inside the player, so that it changes exactly between two tracks.
    /// </summary>
    /// <param name="gain">
    /// The gain.
    /// </param>
    /// <returns>
    /// The filter, empty for no change.
    /// </returns>
    internal static string Filter(LoudnessInfo gain)
    {
        if (gain.GainDb == 0)
            return "";
        var volume = string.Create(CultureInfo.InvariantCulture, $"volume={gain.GainDb:0.00}dB");
        return gain.RequiresLimiter
            ? string.Create(CultureInfo.InvariantCulture, $"lavfi=[{volume},alimiter=limit={LoudnessPlanner.Ceiling:0.0000}:level=disabled]")
            : $"lavfi=[{volume}]";
    }
}
