using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Presentation;
using PocketMusic.Core.Recommendations;
using PocketMusic.Core.Recommendations.Endless;
using PocketMusic.DesignSystem;
using PocketMusic.Texts;

namespace PocketMusic.Player;

/// <summary>
/// Kinds of rows in the queue sheet.
/// </summary>
public enum QueueRowKind
{
    /// <summary>
    /// The header «Было»; a touch expands the last 20 tracks.
    /// </summary>
    HistoryHeader,

    /// <summary>
    /// A track already played.
    /// </summary>
    History,

    /// <summary>
    /// The header «Сейчас играет».
    /// </summary>
    CurrentHeader,

    /// <summary>
    /// The current track.
    /// </summary>
    Current,

    /// <summary>
    /// The header «Далее».
    /// </summary>
    UpcomingHeader,

    /// <summary>
    /// A track added by hand.
    /// </summary>
    Manual,

    /// <summary>
    /// The subheading «Из альбома "..."».
    /// </summary>
    SourceHeader,

    /// <summary>
    /// The rest of the source.
    /// </summary>
    Source,

    /// <summary>
    /// «Автопродолжение» with its switch.
    /// </summary>
    AutoplayHeader,

    /// <summary>
    /// A track «Автопродолжение» plays after the end of the queue.
    /// </summary>
    Autoplay,

    /// <summary>
    /// «Дальше ничего нет» with the hint.
    /// </summary>
    Empty,
}

/// <summary>
/// One row of the queue sheet.
/// </summary>
/// <param name="Kind">
/// The kind.
/// </param>
/// <param name="Text">
/// Title of a track or text of a header.
/// </param>
/// <param name="Secondary">
/// Artist of a track or the hint.
/// </param>
/// <param name="EntryId">
/// Queue entry of a track row.
/// </param>
public sealed record QueueRow(QueueRowKind Kind, string Text, string? Secondary = null, long EntryId = 0)
{
    /// <summary>
    /// Gets or sets the position in «Далее», or -1; it follows the queue while the row keeps its control.
    /// </summary>
    public int UpcomingIndex { get; set; } = -1;

    /// <summary>
    /// Gets or sets whether «Выше» is shown.
    /// </summary>
    public bool CanMoveUp { get; set; }

    /// <summary>
    /// Gets or sets whether «Ниже» is shown.
    /// </summary>
    public bool CanMoveDown { get; set; }

    /// <summary>
    /// Gets what the row is, whatever it shows.
    /// </summary>
    internal (QueueRowKind Kind, long EntryId) Key => (Kind, EntryId);

    /// <summary>
    /// Gets what the row shows and which track its buttons work on, without its position: a downloaded track keeps its entry and its
    /// title, and still is another track without the mark and the buttons of the network.
    /// </summary>
    private (string Text, string? Secondary, long? TrackId, bool IsNetwork, bool IsInserted, bool IsPassedOver, string? Cover, PlaceholderArt? Placeholder) Content =>
        (Text, Secondary, Entry?.TrackId, IsNetwork, IsInserted, IsPassedOver, Cover, Placeholder);

    /// <summary>
    /// Gets whether one control can show both rows, wherever they stand.
    /// </summary>
    /// <param name="other">
    /// The other row.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the rows look the same.
    /// </returns>
    internal bool LooksLike(QueueRow other) => Content == other.Content;

    /// <summary>
    /// Takes over the place of a row that looks the same.
    /// </summary>
    /// <param name="other">
    /// The new row.
    /// </param>
    internal void TakePlaceOf(QueueRow other)
    {
        Entry = other.Entry;
        UpcomingIndex = other.UpcomingIndex;
        CanMoveUp = other.CanMoveUp;
        CanMoveDown = other.CanMoveDown;
    }

    /// <summary>
    /// Gets the hash of the cover of a track row, if its album has one.
    /// </summary>
    internal string? Cover { get; init; }

    /// <summary>
    /// The app had chosen the track, and the owner answered with «Меньше такого»: the queue passes over it, a press plays it.
    /// </summary>
    internal bool IsPassedOver { get; init; }

    /// <summary>
    /// Gets the picture that stands in for the cover.
    /// </summary>
    internal PlaceholderArt? Placeholder { get; init; }

    /// <summary>
    /// Gets whether the row is a track.
    /// </summary>
    public bool IsTrack => Kind is QueueRowKind.History or QueueRowKind.Current or QueueRowKind.Manual or QueueRowKind.Source or QueueRowKind.Autoplay;

    /// <summary>
    /// Gets whether the row can be dragged and has the menu «⋮».
    /// </summary>
    public bool IsUpcoming => Kind is QueueRowKind.Manual or QueueRowKind.Source or QueueRowKind.Autoplay;

    /// <summary>
    /// The entry of a track row, for the reason the app chose it.
    /// </summary>
    internal QueueEntry? Entry { get; set; }

    /// <summary>
    /// Gets whether the track is outside the collection and plays by a stream.
    /// </summary>
    public bool IsNetwork => Entry?.IsNetwork == true;

    /// <summary>
    /// Whether «Умное перемешивание» put the track between the tracks of the owner.
    /// </summary>
    public bool IsInserted => Entry?.EffectiveOrigin.SurfaceType == RecommendationSurfaces.SmartShuffle;

    /// <summary>
    /// Whether the app chose the track and can say why.
    /// </summary>
    public bool HasReason => Entry?.EffectiveOrigin.ExposureId is not null;
}

/// <summary>
/// The queue sheet: «Было», «Сейчас играет», «Далее» with the manual part and the source, the total, «Очистить» and
/// «Сохранить как плейлист».
/// </summary>
public sealed partial class QueueSheetViewModel : ObservableObject, IDisposable
{
    /// <summary>
    /// How many played tracks «Было» shows.
    /// </summary>
    public const int HistoryLimit = 20;

    private readonly PlaybackSession _session;
    private readonly IAccessibilityAnnouncer? _announcer;
    private readonly IHaptics? _haptics;
    private long? _announceEntry;
    private (long Removed, long Neighbour)? _focusAfterRemove;
    private List<long>? _dragOrder;
    private NetworkTrackRefusal _refusal;
    private readonly Dictionary<long, PlaybackTrack> _seen = [];
    private PlaybackQueue? _shown;
    private System.Collections.Immutable.ImmutableHashSet<long> _passed = [];
    private System.Collections.Immutable.ImmutableHashSet<long> _excluded = [];
    private object? _viewer;
    private bool _loading;
    private bool _loadAgain;
    private bool _factsChanged;

    [ObservableProperty]
    private bool _isHistoryExpanded;

    [ObservableProperty]
    private string _totalText = string.Empty;

    [ObservableProperty]
    private bool _canClear;

    /// <summary>
    /// Whether the queue goes on with similar tracks after its end.
    /// </summary>
    [ObservableProperty]
    private bool _isAutoplayOn;

    /// <summary>
    /// Creates the queue sheet.
    /// </summary>
    /// <param name="session">
    /// What plays.
    /// </param>
    /// <param name="announcer">
    /// TalkBack announcements of new positions.
    /// </param>
    /// <param name="haptics">
    /// Feedback of the drag.
    /// </param>
    /// <param name="save">
    /// The sheet «Сохранить как плейлист», when playlists exist.
    /// </param>
    public QueueSheetViewModel(PlaybackSession session, IAccessibilityAnnouncer? announcer = null, IHaptics? haptics = null,
        SaveQueueViewModel? save = null, NetworkTracks.NetworkTrackActions? network = null)
    {
        Network = network;
        _session = session;
        _announcer = announcer;
        _haptics = haptics;
        Save = save;
    }

    /// <summary>
    /// Raised to scroll the sheet to the current row (on opening).
    /// </summary>
    public event Action<int>? ScrollToRequested;

    /// <summary>
    /// Raised after a confirmed move of a row: the focus goes back to that row (its entry); after a removal, to the row that took
    /// the place of the removed one.
    /// </summary>
    public event Action<long>? FocusRequested;

    /// <summary>
    /// Gets the rows in order.
    /// </summary>
    public ObservableCollection<QueueRow> Rows { get; } = new ResettableRows<QueueRow>();

    /// <summary>
    /// Gets the sheet «Сохранить как плейлист», if the app has playlists.
    /// </summary>
    public SaveQueueViewModel? Save { get; }

    /// <summary>
    /// Gets the actions of the tracks outside the collection.
    /// </summary>
    internal NetworkTracks.NetworkTrackActions? Network { get; }

    /// <summary>
    /// Gets whether «Сохранить как плейлист» is shown.
    /// </summary>
    public bool CanSave => Save is not null && _session.Queue.CanSave;

    /// <summary>
    /// Gets the index of the current row.
    /// </summary>
    public int CurrentRowIndex => Rows.Select((row, index) => (row, index)).FirstOrDefault(pair => pair.row.Kind == QueueRowKind.Current, (null!, 0)).Item2;

    /// <summary>
    /// Gets the source of the covers of the rows.
    /// </summary>
    internal ITrackInfoSource Covers => _session.Tracks;

    /// <summary>
    /// A list of the queue came on the screen: collapse «Было», show the current row and follow the queue until <see cref="Closed"/>.
    /// </summary>
    /// <param name="viewer">
    /// The list.
    /// </param>
    internal void Opened(object viewer)
    {
        if (_viewer is null)
        {
            _session.PropertyChanged += OnSessionChanged;
            _session.TracksChanged += OnTracksChanged;
            if (Network is not null)
            {
                Network.Changed += OnNetworkChanged;
            }
        }

        _viewer = viewer;
        IsHistoryExpanded = false;
        Rebuild();
        _ = LoadTracksAsync();
        ScrollToRequested?.Invoke(CurrentRowIndex);
    }

    /// <summary>
    /// The list left the screen: nobody looks at the rows, so the queue is not followed any more and the next opening builds them anew.
    /// </summary>
    /// <param name="viewer">
    /// The list; one that a newer list replaced changes nothing.
    /// </param>
    internal void Closed(object viewer)
    {
        if (ReferenceEquals(_viewer, viewer))
        {
            Dispose();
        }
    }

    /// <summary>
    /// A touch on a row.
    /// </summary>
    /// <param name="row">
    /// The row.
    /// </param>
    public void Tap(QueueRow row)
    {
        switch (row.Kind)
        {
            case QueueRowKind.HistoryHeader:
                IsHistoryExpanded = !IsHistoryExpanded;
                Rebuild();
                _ = LoadTracksAsync();
                break;
            case QueueRowKind.AutoplayHeader:
                _ = _session.Playback.SetAutoplay(!_session.Queue.Autoplay);
                break;
            case QueueRowKind.History or QueueRowKind.Manual or QueueRowKind.Source or QueueRowKind.Autoplay:
                _ = _session.Playback.JumpTo(row.EntryId);
                break;
        }
    }

    /// <summary>
    /// «Убрать»; the snackbar with «Отменить» comes from the playback message.
    /// </summary>
    /// <param name="row">
    /// The row.
    /// </param>
    public void Remove(QueueRow row)
    {
        // The focus was on the «⋮» of the removed row: it goes to the row that takes its place, or to the one above at the end.
        var upcoming = Rows.Where(r => r.IsUpcoming).ToList();
        var index = upcoming.FindIndex(r => r.EntryId == row.EntryId);
        var neighbour = index < 0 ? null : upcoming.ElementAtOrDefault(index + 1) ?? upcoming.ElementAtOrDefault(index - 1);
        _focusAfterRemove = neighbour is null ? null : (row.EntryId, neighbour.EntryId);
        _ = _session.Playback.Remove(row.EntryId);
    }

    /// <summary>
    /// «Выше».
    /// </summary>
    /// <param name="row">
    /// The row.
    /// </param>
    public void MoveUp(QueueRow row)
    {
        _announceEntry = row.EntryId;
        _ = _session.Playback.MoveUp(row.EntryId);
    }

    /// <summary>
    /// «Ниже».
    /// </summary>
    /// <param name="row">
    /// The row.
    /// </param>
    public void MoveDown(QueueRow row)
    {
        _announceEntry = row.EntryId;
        _ = _session.Playback.MoveDown(row.EntryId);
    }

    /// <summary>
    /// A row was picked up by its handle.
    /// </summary>
    public void DragStarted()
    {
        // The drop is resolved by entries, not by positions: the queue may change under the finger.
        _dragOrder = _session.Queue.Upcoming.Select(e => e.EntryId).ToList();
        _haptics?.Perform(Haptic.LongPress);
    }

    /// <summary>
    /// The dragged row passed neighbours.
    /// </summary>
    /// <param name="count">
    /// How many.
    /// </param>
    public void DragPassed(int count)
    {
        for (var i = 0; i < count; i++)
        {
            _haptics?.Perform(Haptic.Tick);
        }
    }

    /// <summary>
    /// The dragged row was released.
    /// </summary>
    /// <param name="from">
    /// Its position in «Далее».
    /// </param>
    /// <param name="to">
    /// The new position in «Далее».
    /// </param>
    public void DragCommitted(int from, int to)
    {
        var order = _dragOrder ?? _session.Queue.Upcoming.Select(e => e.EntryId).ToList();
        _dragOrder = null;
        if (from == to || from < 0 || from >= order.Count || to < 0 || to >= order.Count)
        {
            return;
        }

        // The dragged entry lands where the entry it was dropped on is now; gone entries make the drop a no-op.
        var upcoming = _session.Queue.Upcoming.Select(e => e.EntryId).ToList();
        var entry = order[from];
        var now = upcoming.IndexOf(entry);
        var target = upcoming.IndexOf(order[to]);
        if (now < 0)
        {
            return;
        }

        target = target < 0 ? Math.Clamp(to, 0, upcoming.Count - 1) : target;
        if (target == now)
        {
            return;
        }

        _announceEntry = entry;
        _ = _session.Playback.Move(entry, target);
    }

    /// <summary>
    /// The drag was cancelled: the order stays.
    /// </summary>
    public void DragCancelled()
    {
        _dragOrder = null;
    }

    /// <summary>
    /// «Очистить»: «Далее» empties, the current track plays on.
    /// </summary>
    public void Clear()
    {
        _ = _session.Playback.Clear();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _viewer = null;
        _session.PropertyChanged -= OnSessionChanged;
        _session.TracksChanged -= OnTracksChanged;
        if (Network is not null)
        {
            Network.Changed -= OnNetworkChanged;
        }

        _seen.Clear();
        _announceEntry = null;
        _focusAfterRemove = null;
    }

    // Only a lost or returned network changes the rows; their buttons follow ♥ and the downloads themselves.
    private void OnNetworkChanged()
    {
        if (Network!.Refusal != _refusal)
        {
            Rebuild();
        }
    }

    private static QueueRow Header(QueueRowKind kind, string text) => new(kind, text);

    private void OnSessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        // The state comes with every tick of the position; the rows show only the queue.
        if (e.PropertyName == nameof(PlaybackSession.State) && (!ReferenceEquals(_shown, _session.Queue) || !ReferenceEquals(_passed, _session.State.PassedOver) || !ReferenceEquals(_excluded, _session.State.Excluded)))
        {
            Rebuild();
            AnnounceMove(_session.Queue.Upcoming.ToList());
            FocusAfterRemove();
            _ = LoadTracksAsync();
        }
        else if (e.PropertyName == nameof(PlaybackSession.Mixes))
        {
            // The heading of a mix the queue plays takes the number its card has now.
            Rebuild();
        }
    }

    // New tags or a cover of a track: the row keeps what it shows until the new facts are read.
    private void OnTracksChanged(IReadOnlyCollection<long> tracks)
    {
        if (tracks.Any(_seen.ContainsKey))
        {
            _factsChanged = true;
            _ = LoadTracksAsync();
        }
    }

    private async Task LoadTracksAsync()
    {
        // One read at a time: what changed meanwhile is read after it.
        _loadAgain = true;
        if (_loading)
        {
            return;
        }

        _loading = true;
        try
        {
            while (_loadAgain && _viewer is not null)
            {
                _loadAgain = false;
                var changed = _factsChanged;
                _factsChanged = false;
                var queue = _session.Queue;
                var ids = queue.History.TakeLast(IsHistoryExpanded ? HistoryLimit : 0).Concat(queue.Entries.Skip(Math.Max(0, queue.CurrentIndex)))
                    .Select(entry => entry.TrackId).Where(id => _session.Track(id) is null).ToList();
                if (ids.Count == 0 && !changed)
                {
                    continue;
                }

                await _session.EnsureTracksAsync(ids);
                if (_viewer is not null)
                {
                    Rebuild();
                }
            }
        }
        finally
        {
            _loading = false;
        }
    }

    private PlaybackTrack? Facts(long trackId)
    {
        if (_session.Track(trackId) is not { } track)
        {
            return _seen.GetValueOrDefault(trackId);
        }

        _seen[trackId] = track;
        return track;
    }

    private QueueRow Track(QueueEntry entry, QueueRowKind kind, int upcomingIndex = -1, bool up = false, bool down = false)
    {
        var track = Facts(entry.TrackId);
        var artist = track?.Artist;
        if (entry.IsNetwork && kind != QueueRowKind.History && NetworkTrackTexts.Refusal(_refusal) is { } refusal && !(_refusal == NetworkTrackRefusal.NoNetwork && track?.NetworkId is { } id && Network?.IsReady(id) == true))
        {
            artist = string.IsNullOrEmpty(artist) ? refusal : artist + " · " + refusal;
        }

        // The one that plays was pressed, or plays to its end.
        var passed = kind != QueueRowKind.Current && _passed.Contains(entry.EntryId);
        if (passed)
        {
            var said = _session.State.Excluded.Contains(entry.EntryId) ? RecommendationTexts.ExcludedMark : RecommendationTexts.Disliked;
            artist = string.IsNullOrEmpty(artist) ? said : said + " · " + artist;
        }

        return new(kind, track?.Title ?? string.Empty, artist, entry.EntryId)
        {
            IsPassedOver = passed,
            Entry = entry, UpcomingIndex = upcomingIndex, CanMoveUp = up, CanMoveDown = down,
            Cover = track?.ArtworkHash, Placeholder = track is null ? null : ArtworkPlaceholders.ForTrack(entry.TrackId, track.ReleaseId),
        };
    }

    private void Rebuild()
    {
        _refusal = Network?.Refusal ?? NetworkTrackRefusal.None;
        var queue = _shown = _session.Queue;
        _passed = _session.State.PassedOver;
        _excluded = _session.State.Excluded;
        var rows = new List<QueueRow>();
        var history = queue.History.ToList();
        if (history.Count > 0)
        {
            rows.Add(Header(QueueRowKind.HistoryHeader, ShellTexts.History));
            if (IsHistoryExpanded)
            {
                rows.AddRange(history.TakeLast(HistoryLimit).Select(entry => Track(entry, QueueRowKind.History)));
            }
        }

        if (queue.Current is { } current)
        {
            rows.Add(Header(QueueRowKind.CurrentHeader, ShellTexts.NowPlaying));
            rows.Add(Track(current, QueueRowKind.Current));
        }

        rows.Add(Header(QueueRowKind.UpcomingHeader, ShellTexts.Upcoming));
        var upcoming = queue.Upcoming.ToList();
        var sourceShown = false;
        for (var i = 0; i < upcoming.Count; i++)
        {
            var entry = upcoming[i];
            var index = queue.CurrentIndex + 1 + i;
            if (entry.Part == QueuePart.Autoplay)
            {
                break;
            }

            if (entry.Part == QueuePart.Source && !sourceShown)
            {
                sourceShown = true;
                rows.Add(Header(QueueRowKind.SourceHeader, ShellTexts.FromSource(queue.Source, _session.Mixes)));
            }

            rows.Add(Track(entry, entry.Part == QueuePart.Manual ? QueueRowKind.Manual : QueueRowKind.Source, i,
                queue.CanMoveUp(index), queue.CanMoveDown(index)));
        }

        if (upcoming.Count == 0)
        {
            rows.Add(new(QueueRowKind.Empty, ShellTexts.NothingNext, ShellTexts.NothingNextHint));
        }

        // A radio goes on by itself: it has nothing to continue.
        var own = upcoming.TakeWhile(entry => entry.Part != QueuePart.Autoplay).Count();
        if (queue.Current is not null && RadioSeed.Of(queue.Source) is null)
        {
            rows.Add(Header(QueueRowKind.AutoplayHeader, EditionTexts.Autoplay));
            rows.AddRange(upcoming.Skip(own).Select((entry, i) => Track(entry, QueueRowKind.Autoplay, own + i,
                queue.CanMoveUp(queue.CurrentIndex + 1 + own + i), queue.CanMoveDown(queue.CurrentIndex + 1 + own + i))));
        }

        // A row that still shows the same thing keeps its control; a move touches one row, not the whole tail.
        KeyedRows.Apply(Rows, rows, row => row.Key, (shown, next) => shown.LooksLike(next), (shown, next) => shown.TakePlaceOf(next));
        IsAutoplayOn = queue.Autoplay;
        CanClear = own > 0;
        var passed = _session.State.PassedOver;
        var remaining = queue.Entries.Skip(Math.Max(0, queue.CurrentIndex)).Take(queue.Current is null ? 0 : own + 1)
            .Where((entry, i) => i == 0 || !passed.Contains(entry.EntryId)).ToList();
        var duration = TimeSpan.FromMilliseconds(remaining.Sum(entry => Facts(entry.TrackId)?.DurationMs ?? 0));
        TotalText = remaining.Count == 0 ? string.Empty : ShellTexts.QueueTotal(remaining.Count, duration);
        OnPropertyChanged(nameof(CanSave));
    }

    private void FocusAfterRemove()
    {
        if (_focusAfterRemove is not { } focus || _session.Queue.Entries.Any(entry => entry.EntryId == focus.Removed))
        {
            return;
        }

        _focusAfterRemove = null;
        FocusRequested?.Invoke(focus.Neighbour);
    }

    private void AnnounceMove(IReadOnlyList<QueueEntry> upcoming)
    {
        if (_announceEntry is not { } entryId)
        {
            return;
        }

        var position = upcoming.Select(entry => entry.EntryId).ToList().IndexOf(entryId);
        if (position < 0)
        {
            return;
        }

        _announceEntry = null;
        _announcer?.Announce(ShellTexts.QueuePosition(position + 1, upcoming.Count));
        FocusRequested?.Invoke(entryId);
    }
}
