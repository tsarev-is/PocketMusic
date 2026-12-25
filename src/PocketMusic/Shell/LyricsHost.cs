using Avalonia;
using Avalonia.Controls;
using Avalonia.Styling;
using Avalonia.Threading;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.DesignSystem.Motion;
using PocketMusic.Player;
using MotionTimes = PocketMusic.DesignSystem.Motion.Motion;

namespace PocketMusic.Shell;

/// <summary>
/// The lyrics of «Сейчас играет»: a page over the player, or a part of the player of a wide window. Owns the view and the way it comes and
/// goes, with the cover that flies between the two pages; the shell says which place it takes.
/// </summary>
internal sealed class LyricsHost
{
    private readonly ShellViewModel _shell;
    private readonly NowPlayingViewModel _model;
    private readonly NowPlayingView _player;
    private readonly NowPlayingSheet? _playerSheet;
    private readonly Canvas _covers;
    private readonly SheetHost _sheets;
    private readonly InsetsHost _insets;
    private readonly ThemeVariantScope _scope = new() { Name = "LyricsScope", RequestedThemeVariant = ThemeVariant.Dark };
    private LyricsView? _view;

    // What ends the change that runs, and the timer that calls it.
    private Action? _end;
    private IDisposable? _timer;

    /// <summary>
    /// Creates the place of the lyrics of a player.
    /// </summary>
    /// <param name="shell">
    /// Tells whether the player is open.
    /// </param>
    /// <param name="model">
    /// The model of the player.
    /// </param>
    /// <param name="player">
    /// The player.
    /// </param>
    /// <param name="playerSheet">
    /// The movement of the player, which ends before the lyrics come or go.
    /// </param>
    /// <param name="covers">
    /// The layer the cover flies in.
    /// </param>
    /// <param name="sheets">
    /// The host of the sheets the lyrics open.
    /// </param>
    /// <param name="insets">
    /// The safe area.
    /// </param>
    internal LyricsHost(ShellViewModel shell, NowPlayingViewModel model, NowPlayingView player, NowPlayingSheet? playerSheet, Canvas covers, SheetHost sheets,
        InsetsHost insets)
    {
        _shell = shell;
        _model = model;
        _player = player;
        _playerSheet = playerSheet;
        _covers = covers;
        _sheets = sheets;
        _insets = insets;
        Layer = new Grid { Name = "LyricsLayer", IsVisible = false, Children = { _scope } };
    }

    /// <summary>
    /// Gets the layer of the page over the player.
    /// </summary>
    internal Grid Layer { get; }

    /// <summary>
    /// Gets whether the lyrics are there, also while they leave.
    /// </summary>
    internal bool IsShown => _view is not null;

    /// <summary>
    /// Keeps the lyrics inside the safe area.
    /// </summary>
    internal void SetInsets(Thickness insets) => _view?.SetInsets(insets);

    /// <summary>
    /// Puts lyrics into their place, instead of those that were there.
    /// </summary>
    /// <param name="lyrics">
    /// The lyrics.
    /// </param>
    /// <param name="beside">
    /// Whether they stand beside the cover instead of on a page.
    /// </param>
    internal void Show(LyricsViewModel lyrics, bool beside)
    {
        Finish();
        _model.LyricsBeside = beside;
        _view = new LyricsView(lyrics, _model.CloseLyrics, beside) { Sheets = _sheets, Snackbars = _shell.Snackbars };
        if (beside)
        {
            _player.ShowLyrics(_view);
            return;
        }

        // Read anew: the system may have corrected the area without a notice.
        _view.SetInsets(_insets.SafeArea);
        _scope.Child = _view;
        Layer.IsVisible = true;
    }

    /// <summary>
    /// The size of the window changed the place of the open lyrics.
    /// </summary>
    /// <param name="beside">
    /// Whether they stand beside the cover now.
    /// </param>
    internal void Move(bool beside)
    {
        if (_view is null || _model.LyricsBeside == beside || _model is not { IsLyricsOpen: true, Lyrics: { } lyrics }) return;
        Finish();
        _player.ShowLyrics(null);
        HidePage();
        _player.IsVisible = true;
        Show(lyrics, beside);
        Change(opening: true);
        Finish();
    }

    /// <summary>
    /// Brings the shown page in or takes it away.
    /// </summary>
    /// <param name="opening">
    /// Whether it comes.
    /// </param>
    internal void Change(bool opening)
    {
        Finish();
        if (_view is not { } view) return;
        if (_model.LyricsBeside)
        {
            if (opening) return;
            _end = () =>
            {
                _player.ShowLyrics(null);
                _view = null;
            };
            // Without the lyrics the parts of the player would jump while it slides away.
            if (_shell.IsNowPlayingOpen) Finish();
            else _timer = DispatcherTimer.RunOnce(Finish, MotionTimes.Long);
            return;
        }

        _playerSheet?.Finish();
        _player.IsVisible = true;
        Layer.IsHitTestVisible = opening;
        Layer.UpdateLayout();
        var duration = Ui.Animations ? MotionTimes.Medium : MotionTimes.Reduced;
        SharedElementTransition? flight = null;
        if (Ui.Animations && _player.Cover.Bounds.Width > 0)
        {
            var image = _model.Session.Cover;
            flight = new SharedElementTransition(_covers, view.Cover, _player.Cover, _player.CoverHost, image, image?.Retain());
            var spring = new SpringEasing(opening ? 1 : 0, opening ? 0 : 1, 0, duration);
            flight.Animate(duration, spring.Ease);
        }
        MotionTimes.Animate(Layer, "Opacity", duration, opening ? 0 : 1, opening ? 1 : 0);
        if (!opening) (_player.LyricsButton.IsVisible ? _player.LyricsButton : _player.MenuButton).Focus();
        _end = () =>
        {
            flight?.Dispose();
            MotionTimes.RestoreOpacity(Layer);
            _player.IsVisible = !opening;
            if (!opening) HidePage();
        };
        _timer = DispatcherTimer.RunOnce(Finish, duration);
    }

    /// <summary>
    /// Ends the change that runs at once.
    /// </summary>
    internal void Finish()
    {
        var end = _end;
        _end = null;
        _timer?.Dispose();
        _timer = null;
        end?.Invoke();
    }

    private void HidePage()
    {
        Layer.IsVisible = false;
        _scope.Child = null;
        _view = null;
    }
}
