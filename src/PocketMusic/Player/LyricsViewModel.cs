using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using PocketMusic.Core.Lyrics;
using PocketMusic.Core.Platform;

namespace PocketMusic.Player;

/// <summary>
/// The full-screen lyrics: the current line of synced lyrics, following it, manual scroll, selection of up to five lines.
/// </summary>
public sealed partial class LyricsViewModel : ObservableObject, IDisposable
{
    private readonly PlaybackSession _session;
    private readonly IShareText? _share;
    private readonly LyricsSelection _selection = new();

    [ObservableProperty]
    private int _currentIndex = -1;

    /// <summary>
    /// Creates the page.
    /// </summary>
    /// <param name="session">
    /// What plays.
    /// </param>
    /// <param name="text">
    /// The lyrics of the current track.
    /// </param>
    /// <param name="clock">
    /// Time source of the follow state.
    /// </param>
    /// <param name="share">
    /// The system share sheet.
    /// </param>
    /// <param name="announcer">
    /// Unused for now: kept for TalkBack announcements of the selection.
    /// </param>
    /// <param name="trackId">
    /// The track whose lyrics the library opened.
    /// </param>
    public LyricsViewModel(PlaybackSession session, LyricsText text, TimeProvider clock, IShareText? share, IAccessibilityAnnouncer? announcer = null, long? trackId = null)
    {
        _session = session;
        _share = share;
        TrackId = trackId ?? session.Queue.Current?.TrackId;
        IsSynced = text.IsSynced;
        Lines = IsSynced
            ? LrcParser.Parse(text.SyncedLrc)
            : (text.Plain ?? string.Empty).Replace("\r\n", "\n").Split('\n').Select(line => new LrcLine(TimeSpan.Zero, line)).ToList();
        Follow = new LyricsFollowState(clock);
        Follow.Changed += OnFollowChanged;
        session.PropertyChanged += OnSessionChanged;
        UpdateCurrent();
    }

    /// <summary>
    /// Gets the track the lyrics belong to.
    /// </summary>
    public long? TrackId { get; }

    /// <summary>
    /// Gets whether the lyrics have timestamps.
    /// </summary>
    public bool IsSynced { get; }

    /// <summary>
    /// Gets the lines.
    /// </summary>
    public IReadOnlyList<LrcLine> Lines { get; }

    /// <summary>
    /// Gets whether the page follows the current line.
    /// </summary>
    public LyricsFollowState Follow { get; }

    /// <summary>
    /// Gets whether the chip «Вернуться» is shown.
    /// </summary>
    public bool ShowReturn => IsSynced && !Follow.IsFollowing;

    /// <summary>
    /// Gets how many lines are selected.
    /// </summary>
    public int SelectedCount => _selection.Count;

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
    /// A touch on a synced line: seeks to its start.
    /// </summary>
    /// <param name="index">
    /// The line.
    /// </param>
    public void Tap(int index)
    {
        if (_selection.IsActive)
        {
            Extend(index);
            return;
        }

        // Lyrics of another track never seek the one playing now.
        if (IsSynced && index >= 0 && index < Lines.Count && _session.Queue.Current?.TrackId == TrackId)
        {
            _ = _session.Playback.SeekTo((long)Lines[index].Time.TotalMilliseconds);
            Follow.Return();
        }
    }

    /// <summary>
    /// The owner scrolled the lyrics by hand.
    /// </summary>
    public void ScrolledByHand()
    {
        if (IsSynced)
        {
            Follow.Touched();
        }
    }

    /// <summary>
    /// A finger went down on the lyrics: following waits until it lifts.
    /// </summary>
    public void GestureStarted()
    {
        if (IsSynced)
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
    /// A long press starts the selection.
    /// </summary>
    /// <param name="index">
    /// The line.
    /// </param>
    public void StartSelection(int index)
    {
        _selection.Start(index);
        OnPropertyChanged(nameof(SelectedCount));
    }

    /// <summary>
    /// Extends the selection to a line; no more than five lines.
    /// </summary>
    /// <param name="index">
    /// The line.
    /// </param>
    /// <returns>
    /// <see langword="false"/> when the line would make the selection longer than five lines.
    /// </returns>
    public bool Extend(int index)
    {
        var extended = _selection.ExtendTo(index);
        OnPropertyChanged(nameof(SelectedCount));
        return extended;
    }

    /// <summary>
    /// Clears the selection.
    /// </summary>
    public void ClearSelection()
    {
        _selection.Clear();
        OnPropertyChanged(nameof(SelectedCount));
    }

    /// <summary>
    /// «Поделиться»: the selected lines in the system share sheet.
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

        var text = string.Join('\n', Lines.Skip(_selection.First).Take(_selection.Count).Select(line => line.Text));
        var shared = _share.Share(text);
        ClearSelection();
        return shared;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _session.PropertyChanged -= OnSessionChanged;
        Follow.Changed -= OnFollowChanged;
        Follow.Dispose();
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
    }

    private void UpdateCurrent()
    {
        CurrentIndex = IsSynced && _session.Queue.Current?.TrackId == TrackId ? LrcParser.CurrentIndex(Lines, TimeSpan.FromMilliseconds(_session.PositionMs)) : -1;
    }
}
