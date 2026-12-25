using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Lyrics;
using PocketMusic.Core.Metadata.Lrclib;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Presentation;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Resources;
using PocketMusic.Texts;
using PocketMusic.ViewModels;

namespace PocketMusic.Player;

/// <summary>
/// What the lyrics screen shows in place of the lines.
/// </summary>
public enum LyricsScreenState
{
    /// <summary>
    /// The lyrics of the track are being read (the track has just changed): nothing of another track is shown meanwhile.
    /// </summary>
    Loading,

    /// <summary>
    /// The lines of the lyrics.
    /// </summary>
    Text,

    /// <summary>
    /// «Текста нет» with «Найти текст».
    /// </summary>
    Empty,

    /// <summary>
    /// «Инструментальный трек», without a button.
    /// </summary>
    Instrumental,

    /// <summary>
    /// «Найти текст» is waiting for the answer: the button is unavailable, skeletons after 150 ms.
    /// </summary>
    Searching,

    /// <summary>
    /// «Текст не найден в LRCLIB», without another search button.
    /// </summary>
    NotFound,

    /// <summary>
    /// «Нет сети» with «Повторить».
    /// </summary>
    Offline,

    /// <summary>
    /// «LRCLIB недоступен» with «Повторить».
    /// </summary>
    Unavailable,

    /// <summary>
    /// «Поиск текстов выключен в настройках» with «Включить».
    /// </summary>
    Disabled,
}

/// <summary>
/// The full-screen lyrics of one track: the current line of synced lyrics and following it, manual scroll, selection of up to five
/// lines, and the states of a track without lyrics with «Найти текст». Nothing is asked from the network until the owner taps.
/// </summary>
public sealed partial class LyricsViewModel : ObservableObject, IDisposable
{
    /// <summary>
    /// How long the hint «Можно выбрать до 5 строк» stays.
    /// </summary>
    public static readonly TimeSpan HintDuration = TimeSpan.FromSeconds(3);

    private readonly PlaybackSession _session;
    private readonly IShareText? _share;
    private readonly IAccessibilityAnnouncer? _announcer;
    private readonly ILyricsFinder? _finder;
    private readonly ITrackFacts? _facts;
    private readonly Func<long, Task>? _playFrom;
    private readonly TimeProvider _clock;
    private readonly DelayedLoading _loading;
    private readonly ILogger _logger;
    private readonly LyricsSelection _selection;
    private PlaybackTrack? _track;
    private ITimer? _hintTimer;
    private bool _selecting;
    private bool _disposed;
    private long _generation;
    private (string Title, string Artist, string? Cover, PlaceholderArt? Placeholder) _header;
    private (bool Current, bool Playing) _shown;

    [ObservableProperty]
    private int _currentIndex = -1;

    [ObservableProperty]
    private LyricsScreenState _state;

    [ObservableProperty]
    private bool _showSkeleton;

    [ObservableProperty]
    private string? _hint;

    /// <summary>
    /// Creates the page of a track that has lyrics.
    /// </summary>
    /// <param name="session">
    /// What plays.
    /// </param>
    /// <param name="text">
    /// The lyrics of the track.
    /// </param>
    /// <param name="clock">
    /// Time source of the follow state.
    /// </param>
    /// <param name="share">
    /// The system share sheet.
    /// </param>
    /// <param name="announcer">
    /// TalkBack announcements of the selection.
    /// </param>
    /// <param name="trackId">
    /// The track whose lyrics the library opened; the current track of the queue otherwise.
    /// </param>
    public LyricsViewModel(PlaybackSession session, LyricsText text, TimeProvider clock, IShareText? share, IAccessibilityAnnouncer? announcer = null, long? trackId = null)
        : this(session, new LyricsState(text.IsSynced ? LyricsOutcome.Synced : LyricsOutcome.Plain, text), clock, share, announcer, trackId)
    {
    }

    /// <summary>
    /// Creates the page of a track, with or without lyrics.
    /// </summary>
    /// <param name="session">
    /// What plays.
    /// </param>
    /// <param name="lyrics">
    /// What is known about the lyrics of the track; <see langword="null"/> while they are still being read (<see cref="Show"/>
    /// brings them).
    /// </param>
    /// <param name="clock">
    /// Time source of the follow state, the hint and the skeleton delay.
    /// </param>
    /// <param name="share">
    /// The system share sheet.
    /// </param>
    /// <param name="announcer">
    /// TalkBack announcements of the selection.
    /// </param>
    /// <param name="trackId">
    /// The track whose lyrics the library opened; the current track of the queue otherwise.
    /// </param>
    /// <param name="finder">
    /// «Найти текст»; without it the page only shows what is stored.
    /// </param>
    /// <param name="facts">
    /// Reads the lyrics again after a search or when a portion of the enrichment stored them.
    /// </param>
    /// <param name="track">
    /// The title, the artist and the cover of a track that is not the current one.
    /// </param>
    /// <param name="playFrom">
    /// Starts this track from a position (a touch on a line of a track that does not play).
    /// </param>
    /// <param name="scrollToLine">
    /// The line the page opens at (the line a search found).
    /// </param>
    /// <param name="logger">
    /// Log.
    /// </param>
    public LyricsViewModel(PlaybackSession session, LyricsState? lyrics, TimeProvider clock, IShareText? share, IAccessibilityAnnouncer? announcer = null,
        long? trackId = null, ILyricsFinder? finder = null, ITrackFacts? facts = null, PlaybackTrack? track = null, Func<long, Task>? playFrom = null,
        int? scrollToLine = null, ILogger? logger = null)
    {
        _session = session;
        _share = share;
        _announcer = announcer;
        _finder = finder;
        _facts = facts;
        _track = track;
        _playFrom = playFrom;
        _clock = clock;
        _loading = new DelayedLoading(clock);
        _logger = logger ?? NullLogger.Instance;
        _selection = new LyricsSelection(index => index >= 0 && index < Lines.Count && !IsBlank(index));
        TrackId = trackId ?? session.Queue.Current?.TrackId;
        ScrollToLine = scrollToLine;
        Follow = new LyricsFollowState(clock);
        Follow.Changed += OnFollowChanged;
        _header = (Title, Artist, ArtworkHash, Placeholder);
        _shown = (IsCurrentTrack, IsPlaying);
        session.PropertyChanged += OnSessionChanged;
        if (_facts is not null)
        {
            _facts.LyricsChanged += OnLyricsChanged;
        }

        if (lyrics is not null)
        {
            Apply(lyrics);
        }
    }

    /// <summary>
    /// Shows the lyrics that were read for the track of the page.
    /// </summary>
    /// <param name="lyrics">
    /// What is known about the lyrics.
    /// </param>
    public void Show(LyricsState lyrics)
    {
        if (!_disposed)
        {
            Apply(lyrics);
        }
    }

    /// <summary>
    /// Raised when the lines were replaced (lyrics were found); the view builds them again.
    /// </summary>
    public event Action? LinesChanged;

    /// <summary>
    /// Gets the track the lyrics belong to.
    /// </summary>
    public long? TrackId { get; }

    /// <summary>
    /// Gets the title of the track.
    /// </summary>
    public string Title => IsCurrentTrack && _session.Current is { } current ? current.Title : _track?.Title ?? string.Empty;

    /// <summary>
    /// Gets the artist of the track.
    /// </summary>
    public string Artist => (IsCurrentTrack && _session.Current is { } current ? current.Artist : _track?.Artist) ?? string.Empty;

    /// <summary>
    /// Gets the hash of the cover of the track, for the 56 dp cover in the header.
    /// </summary>
    public string? ArtworkHash => IsCurrentTrack && _session.Current is { } current ? current.ArtworkHash : _track?.ArtworkHash;

    /// <summary>
    /// Gets the placeholder picture of the track's album, shown while the track has no cover.
    /// </summary>
    public PlaceholderArt? Placeholder => (IsCurrentTrack && _session.Current is { } current ? current : _track) is { } track
        ? ArtworkPlaceholders.ForTrack(track.TrackId, track.ReleaseId)
        : null;

    /// <summary>
    /// Gets whether the lyrics have timestamps.
    /// </summary>
    public bool IsSynced { get; private set; }

    /// <summary>
    /// Gets the lines.
    /// </summary>
    public IReadOnlyList<LyricsLine> Lines { get; private set; } = [];

    /// <summary>
    /// Gets the line the page opens at, or <see langword="null"/>.
    /// </summary>
    public int? ScrollToLine { get; }

    /// <summary>
    /// Gets whether the track of the page is the one the player holds: only then the lines are highlighted and followed. During a preview,
    /// a station or an episode the position of the player is not a position in the track.
    /// </summary>
    public bool IsCurrentTrack => _session.State.IsQueueActive && TrackId is { } id && _session.Queue.Current?.TrackId == id;

    /// <summary>
    /// Gets whether the track of the page sounds right now; on pause the motion of the page stops.
    /// </summary>
    public bool IsPlaying => IsCurrentTrack && _session.IsPlaying;

    /// <summary>
    /// Gets whether the page follows the current line.
    /// </summary>
    public LyricsFollowState Follow { get; }

    /// <summary>
    /// Gets whether the chip «Вернуться» is shown.
    /// </summary>
    public bool ShowReturn => State == LyricsScreenState.Text && IsSynced && IsCurrentTrack && !Follow.IsFollowing;

    /// <summary>
    /// Gets whether lines are being selected (a long press or «Выбрать строки» started it).
    /// </summary>
    public bool IsSelecting => _selecting;

    /// <summary>
    /// Gets how many lines are selected.
    /// </summary>
    public int SelectedCount => _selection.Count;

    /// <summary>
    /// Gets whether «Выбрать строки» has something to select.
    /// </summary>
    public bool CanSelect => State == LyricsScreenState.Text && Lines.Count > 0;

    /// <summary>
    /// Gets whether the button of the empty state can be pressed (not while a search runs).
    /// </summary>
    public bool CanFind => _finder is not null && State != LyricsScreenState.Searching;

    /// <summary>
    /// Gets whether a line is selected.
    /// </summary>
    /// <param name="index">
    /// The line.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when it is in the selection.
    /// </returns>
    public bool IsSelected(int index) => _selection.Contains(index);

    /// <summary>
    /// Gets whether a line is the empty line between two verses: room, not something to touch, select or count.
    /// </summary>
    /// <param name="index">
    /// The line.
    /// </param>
    /// <returns>
    /// <see langword="true"/> for a line without words.
    /// </returns>
    public bool IsBlank(int index) => index >= 0 && index < Lines.Count && string.IsNullOrWhiteSpace(Lines[index].Text);

    /// <summary>
    /// A touch on a line: selects while lines are being selected; otherwise seeks to a timed line of the playing track, or starts a
    /// track that does not play from that line. A line without a time mark does nothing.
    /// </summary>
    /// <param name="index">
    /// The line.
    /// </param>
    public void Tap(int index)
    {
        if (index < 0 || index >= Lines.Count || IsBlank(index))
        {
            return;
        }

        if (_selecting)
        {
            Extend(index);
            return;
        }

        if (!IsSynced || Lines[index].Time is not { } time)
        {
            return;
        }

        var offset = IsCurrentTrack ? _session.State.LyricsOffsetMs : _track?.LyricsOffsetMs ?? 0;
        var position = Math.Max(0, (long)time.TotalMilliseconds + offset);
        if (IsCurrentTrack)
        {
            _ = _session.Playback.SeekTo(position);
            Follow.Return();
        }
        else if (_playFrom is not null)
        {
            // Lyrics opened for a track that does not play: the track starts from this line and the page begins to follow it.
            _ = PlayFromAsync(position);
        }
    }

    /// <summary>
    /// The owner scrolled the lyrics by hand.
    /// </summary>
    public void ScrolledByHand()
    {
        if (IsSynced && IsCurrentTrack)
        {
            Follow.Touched();
        }
    }

    /// <summary>
    /// A finger went down on the lyrics: following waits until it lifts.
    /// </summary>
    public void GestureStarted()
    {
        if (IsSynced && IsCurrentTrack)
        {
            Follow.Held();
        }
    }

    /// <summary>
    /// The chip «Вернуться».
    /// </summary>
    public void Return()
    {
        Follow.Return();
    }

    /// <summary>
    /// «Выбрать строки» of the menu: the selection starts without a gesture; the next touch on a line selects it.
    /// </summary>
    public void BeginSelection()
    {
        if (!CanSelect)
        {
            return;
        }

        _selecting = true;
        RaiseSelection();
    }

    /// <summary>
    /// A long press starts the selection at a line.
    /// </summary>
    /// <param name="index">
    /// The line.
    /// </param>
    public void StartSelection(int index)
    {
        if (!CanSelect || index < 0 || index >= Lines.Count || IsBlank(index))
        {
            return;
        }

        _selecting = true;
        _selection.Start(index);
        RaiseSelection();
    }

    /// <summary>
    /// A touch while lines are being selected: the line joins the run or leaves its edge; a sixth line is refused with the hint
    /// «Можно выбрать до 5 строк».
    /// </summary>
    /// <param name="index">
    /// The line.
    /// </param>
    /// <returns>
    /// <see langword="false"/> when the line would make the selection longer than five lines.
    /// </returns>
    public bool Extend(int index)
    {
        if (IsBlank(index))
        {
            return true;
        }

        _selecting = true;
        var accepted = _selection.Touch(index);
        if (!accepted)
        {
            ShowHint(ShellTexts.SelectionLimit);
        }
        else
        {
            ClearHint();
        }

        RaiseSelection();
        return accepted;
    }

    /// <summary>
    /// Ends the selection.
    /// </summary>
    public void ClearSelection()
    {
        _selecting = false;
        _selection.Clear();
        ClearHint();
        RaiseSelection();
    }

    /// <summary>
    /// «Назад» on the page: the selection goes first, the page stays.
    /// </summary>
    /// <returns>
    /// <see langword="true"/> when «назад» was used up by the selection.
    /// </returns>
    public bool HandleBack()
    {
        if (!_selecting)
        {
            return false;
        }

        ClearSelection();
        return true;
    }

    /// <summary>
    /// «Поделиться»: the selected lines with the artist and the title in the system share sheet.
    /// </summary>
    /// <returns>
    /// <see langword="true"/> when the share sheet opened.
    /// </returns>
    public bool Share()
    {
        if (!_selection.IsActive || _share is null)
        {
            return false;
        }

        var shared = _share.Share(SelectedText());
        ClearSelection();
        return shared;
    }

    /// <summary>
    /// «Поделиться» of a computer: the selected lines go to the clipboard.
    /// </summary>
    /// <returns>
    /// What to tell the owner; <see langword="null"/> when the share sheet of the system opened instead.
    /// </returns>
    public async Task<string?> ShareOrCopyAsync()
    {
        if (!_selection.IsActive || _share is not ICopyText clipboard)
        {
            Share();
            return null;
        }

        var text = SelectedText();
        ClearSelection();
        return await clipboard.CopyAsync(text) ? Strings.Share_LyricsCopied : Strings.Share_CopyFailed;
    }

    private string SelectedText() =>
        ShellTexts.SharedLyrics(Lines.Skip(_selection.First).Take(_selection.Last - _selection.First + 1).Select(line => line.Text), Artist, Title);

    /// <summary>
    /// «Найти текст» and «Повторить»: asks LRCLIB at once and shows what came back.
    /// </summary>
    /// <returns>
    /// A task that completes when the page shows the outcome.
    /// </returns>
    public async Task FindAsync()
    {
        if (_finder is null || TrackId is not { } trackId || State == LyricsScreenState.Searching)
        {
            return;
        }

        var generation = ++_generation;
        State = LyricsScreenState.Searching;
        LyricsFindResult result;
        try
        {
            result = await _loading.RunAsync(_finder.FindAsync(trackId), show => UiThread.Run(() =>
            {
                if (generation == _generation && !_disposed)
                {
                    ShowSkeleton = show;
                }
            }));
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "The search for the lyrics of track {Track} failed.", trackId);
            result = LyricsFindResult.Unavailable;
        }

        if (generation != _generation || _disposed)
        {
            return;
        }

        ShowSkeleton = false;
        switch (result)
        {
            case LyricsFindResult.Found when _facts is not null:
                Apply(await ReadAsync(trackId));
                break;
            case LyricsFindResult.Instrumental:
                State = LyricsScreenState.Instrumental;
                break;
            case LyricsFindResult.Offline:
                State = LyricsScreenState.Offline;
                break;
            case LyricsFindResult.Unavailable:
                State = LyricsScreenState.Unavailable;
                break;
            case LyricsFindResult.Disabled:
                State = LyricsScreenState.Disabled;
                break;
            default:
                State = LyricsScreenState.NotFound;
                break;
        }
    }

    /// <summary>
    /// «Включить»: switches LRCLIB on; the page offers «Найти текст» again.
    /// </summary>
    public void EnableSearch()
    {
        if (_finder is null)
        {
            return;
        }

        _finder.Enable();
        if (State == LyricsScreenState.Disabled)
        {
            State = LyricsScreenState.Empty;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _disposed = true;
        _generation++;
        _session.PropertyChanged -= OnSessionChanged;
        if (_facts is not null)
        {
            _facts.LyricsChanged -= OnLyricsChanged;
        }

        _hintTimer?.Dispose();
        Follow.Changed -= OnFollowChanged;
        Follow.Dispose();
    }

    partial void OnStateChanged(LyricsScreenState value)
    {
        OnPropertyChanged(nameof(ShowReturn));
        OnPropertyChanged(nameof(CanSelect));
        OnPropertyChanged(nameof(CanFind));
    }

    /// <summary>
    /// Shows what is known about the lyrics: the lines, or the state that says why there are none.
    /// </summary>
    private void Apply(LyricsState lyrics)
    {
        var lines = LyricsLines.From(lyrics.Text);
        IsSynced = lyrics.Text is { IsSynced: true } && lines.Any(line => line.Time is not null);
        Lines = lines;
        _selecting = false;
        _selection.Clear();
        State = lines.Count > 0 ? LyricsScreenState.Text
            : lyrics.Outcome == LyricsOutcome.Instrumental ? LyricsScreenState.Instrumental
            : _finder is { IsEnabled: false } ? LyricsScreenState.Disabled
            : LyricsScreenState.Empty;
        UpdateCurrent();
        LinesChanged?.Invoke();
        OnPropertyChanged(nameof(ShowReturn));
        OnPropertyChanged(nameof(CanSelect));
        RaiseSelection();
    }

    private async Task<LyricsState> ReadAsync(long trackId)
    {
        try
        {
            return await _facts!.GetLyricsStateAsync(trackId);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "Lyrics of track {Track} could not be read.", trackId);
            return LyricsState.Unchecked;
        }
    }

    private async Task PlayFromAsync(long positionMs)
    {
        try
        {
            await _playFrom!(positionMs);
            Follow.Return();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "The track could not be started from a line of its lyrics.");
        }
    }

    private void ShowHint(string text)
    {
        Hint = text;
        _announcer?.Announce(text);
        _hintTimer?.Dispose();
        _hintTimer = _clock.CreateTimer(_ => UiThread.Run(ClearHint), null, HintDuration, Timeout.InfiniteTimeSpan);
    }

    private void ClearHint()
    {
        _hintTimer?.Dispose();
        _hintTimer = null;
        Hint = null;
    }

    private void RaiseSelection()
    {
        OnPropertyChanged(nameof(IsSelecting));
        OnPropertyChanged(nameof(SelectedCount));
    }

    private void OnFollowChanged()
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(() => OnPropertyChanged(nameof(ShowReturn)));
    }

    private void OnSessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PlaybackSession.PositionMs) or nameof(PlaybackSession.State))
        {
            UpdateCurrent();
        }

        if (e.PropertyName is nameof(PlaybackSession.State) or nameof(PlaybackSession.Current))
        {
            // The player tells its state on every seek, buffering and change of the queue: only what the page shows differently is told on,
            // as the view restyles all the lines and reads the cover for it.
            var shown = _shown;
            _shown = (IsCurrentTrack, IsPlaying);
            if (_shown.Current != shown.Current)
            {
                OnPropertyChanged(nameof(IsCurrentTrack));
                OnPropertyChanged(nameof(ShowReturn));
            }

            var header = (Title, Artist, ArtworkHash, Placeholder);
            if (_header != header)
            {
                _header = header;
                OnPropertyChanged(nameof(Title));
            }

            if (_shown.Playing != shown.Playing)
            {
                OnPropertyChanged(nameof(IsPlaying));
            }
        }
    }

    /// <summary>
    /// A portion of the enrichment stored lyrics while the page said there are none: the page shows them.
    /// </summary>
    private void OnLyricsChanged(object? sender, EventArgs e)
    {
        UiThread.Run(async () =>
        {
            if (_disposed || TrackId is not { } trackId || State is LyricsScreenState.Text or LyricsScreenState.Searching or LyricsScreenState.Loading)
            {
                return;
            }

            var generation = _generation;
            var lyrics = await ReadAsync(trackId);
            if (!_disposed && generation == _generation && lyrics.HasText && State != LyricsScreenState.Text)
            {
                Apply(lyrics);
            }
        });
    }

    private void UpdateCurrent()
    {
        CurrentIndex = State == LyricsScreenState.Text && IsSynced && IsCurrentTrack
            ? CurrentLine(TimeSpan.FromMilliseconds(_session.PositionMs - _session.State.LyricsOffsetMs))
            : -1;
    }

    /// <summary>
    /// Finds the line that sounds at a position: a binary search over the time marks.
    /// </summary>
    private int CurrentLine(TimeSpan position)
    {
        int low = 0, high = Lines.Count - 1, found = -1;
        while (low <= high)
        {
            var middle = (low + high) / 2;
            if (Lines[middle].Time is { } time && time <= position)
            {
                found = middle;
                low = middle + 1;
            }
            else
            {
                high = middle - 1;
            }
        }

        return found;
    }
}
