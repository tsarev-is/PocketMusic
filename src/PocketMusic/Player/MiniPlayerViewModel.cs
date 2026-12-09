using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using PocketMusic.Core.Platform;
using PocketMusic.Texts;

namespace PocketMusic.Player;

/// <summary>
/// The mini player over the bottom bar: what plays, play/pause and next, the swipe over the title, «+N в очереди».
/// </summary>
public sealed partial class MiniPlayerViewModel : ObservableObject, IDisposable
{
    private readonly IHaptics? _haptics;
    private readonly ITrackMenuPresenter? _menu;
    private readonly TimeProvider _clock;
    private ITimer? _incrementTimer;
    private long _incrementGeneration;

    [ObservableProperty]
    private bool _isVisible;

    [ObservableProperty]
    private string? _incrementText;

    /// <summary>
    /// Creates the mini player.
    /// </summary>
    /// <param name="session">
    /// What plays.
    /// </param>
    /// <param name="clock">
    /// Time source of «+N в очереди».
    /// </param>
    /// <param name="haptics">
    /// Tactile feedback of the swipe.
    /// </param>
    /// <param name="menu">
    /// The track menu of a long press.
    /// </param>
    public MiniPlayerViewModel(PlaybackSession session, TimeProvider clock, IHaptics? haptics = null, ITrackMenuPresenter? menu = null)
    {
        Session = session;
        _clock = clock;
        _haptics = haptics;
        _menu = menu;
        _isVisible = session.HasCurrent;
        session.PropertyChanged += OnSessionChanged;
    }

    /// <summary>
    /// Raised when the mini player appears after an empty queue (it slides in from below).
    /// </summary>
    public event Action? Appeared;

    /// <summary>
    /// Raised by a touch outside the buttons: «Сейчас играет» opens.
    /// </summary>
    public event Action? OpenRequested;

    /// <summary>
    /// Gets what plays.
    /// </summary>
    public PlaybackSession Session { get; }

    /// <summary>
    /// Gets whether a track menu can open.
    /// </summary>
    public bool HasMenu => _menu is not null;

    /// <summary>
    /// Gets the name TalkBack reads for the mini player.
    /// </summary>
    public string AccessibleName => ShellTexts.MiniPlayerName(Session.Title, Session.Artist, Session.IsPlaying);

    /// <summary>
    /// Plays or pauses.
    /// </summary>
    public void PlayPause()
    {
        _ = Session.IsPlaying ? Session.Playback.Pause() : Session.Playback.Play();
    }

    /// <summary>
    /// The button «следующий».
    /// </summary>
    public void Next()
    {
        Session.ManualChangePending = true;
        _ = Session.Playback.Next();
    }

    /// <summary>
    /// A swipe over the title past the threshold.
    /// </summary>
    /// <param name="next">
    /// <see langword="true"/> for a swipe to the left.
    /// </param>
    public void Swiped(bool next)
    {
        _haptics?.Perform(Haptic.Confirm);
        Session.ManualChangePending = true;
        _ = next ? Session.Playback.Next() : Session.Playback.Previous();
    }

    /// <summary>
    /// A touch outside the buttons.
    /// </summary>
    public void Open()
    {
        OpenRequested?.Invoke();
    }

    /// <summary>
    /// A long press: the menu of the current track.
    /// </summary>
    public void ShowMenu()
    {
        if (_menu is not null && Session.Queue.Current is { } current)
        {
            _haptics?.Perform(Haptic.LongPress);
            _menu.Show(current.TrackId, TrackMenuContext.NowPlaying);
        }
    }

    /// <summary>
    /// Shows «+N в очереди» for one second.
    /// </summary>
    /// <param name="count">
    /// Number of tracks added.
    /// </param>
    public void ShowIncrement(int count)
    {
        if (count <= 0)
        {
            return;
        }

        var generation = Interlocked.Increment(ref _incrementGeneration);
        IncrementText = ShellTexts.QueueIncrement(count);
        _incrementTimer?.Dispose();
        _incrementTimer = _clock.CreateTimer(
            _ => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (Interlocked.Read(ref _incrementGeneration) == generation)
                {
                    IncrementText = null;
                }
            }),
            null,
            DesignSystem.Motion.Motion.Queue,
            Timeout.InfiniteTimeSpan);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Session.PropertyChanged -= OnSessionChanged;
        _incrementTimer?.Dispose();
    }

    private void OnSessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PlaybackSession.State) or nameof(PlaybackSession.Current))
        {
            var was = IsVisible;
            IsVisible = Session.HasCurrent;
            OnPropertyChanged(nameof(AccessibleName));
            if (!was && IsVisible)
            {
                Appeared?.Invoke();
            }
        }
    }
}
