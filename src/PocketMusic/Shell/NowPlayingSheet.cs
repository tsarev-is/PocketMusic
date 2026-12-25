using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.DesignSystem.Motion;
using PocketMusic.Player;

namespace PocketMusic.Shell;

/// <summary>
/// Coordinates the two gestures and the shell's navigation state. A drag only previews a change.
/// Only a committed release changes the model, just like pressing the corresponding button.
/// </summary>
internal sealed class NowPlayingSheet
{
    private const double FlingSpeed = 1000;
    private readonly ShellViewModel _model;
    private readonly Control _layer;
    private readonly Control _tabs;
    private readonly MiniPlayerView _mini;
    private readonly NowPlayingView _player;
    private readonly Canvas _overlay;
    private readonly Action _updateCovered;
    private readonly Func<bool> _fades;
    private readonly (Control Row, int Order)[] _rows;
    private SharedElementTransition? _cover;
    private IDisposable? _completion;
    private double _travel;
    private double _progress;
    private double _velocity;
    private SpringEasing? _spring;
    private long _start;
    private bool _reduced;

    internal NowPlayingSheet(ShellViewModel model, Control layer, Control tabs, MiniPlayerView mini,
        NowPlayingView player, Canvas overlay, Action updateCovered, Func<bool> fades)
    {
        _model = model;
        _layer = layer;
        _tabs = tabs;
        _mini = mini;
        _player = player;
        _overlay = overlay;
        _updateCovered = updateCovered;
        _fades = fades;
        _rows = player.CascadeRows.ToArray();
        _progress = model.IsNowPlayingOpen ? 1 : 0;
        Bind(mini.ExpandSwipe, true);
        Bind(player.CollapseSwipe, false);
        mini.AddHandler(InputElement.PointerPressedEvent, Interrupt, RoutingStrategies.Tunnel);
        player.AddHandler(InputElement.PointerPressedEvent, Interrupt, RoutingStrategies.Tunnel);
    }

    internal double SheetProgress => _spring?.At(Stopwatch.GetElapsedTime(_start)) ?? _progress;
    internal bool Active { get; private set; }
    internal TimeSpan Duration { get; private set; }

    private double MeasureTravel() =>
        _mini.TranslatePoint(default, _overlay) is { Y: > 0 } top ? top.Y : Math.Max(1, _overlay.Bounds.Height);

    private void Interrupt(object? sender, PointerPressedEventArgs e)
    {
        if (_completion != null) Finish();
    }

    private void Bind(SheetSwipe swipe, bool opening)
    {
        swipe.Started += () =>
        {
            if (Active) return;
            if (Ui.Animations) Begin();
            else _travel = MeasureTravel();
        };
        swipe.Moved += offset =>
        {
            if (!Active) return;
            var fraction = Math.Clamp(offset / _travel, 0, 1);
            Follow(opening ? fraction : 1 - fraction);
        };
        swipe.Released += (offset, speed, cancelled) =>
        {
            var commit = !cancelled && (speed >= FlingSpeed || (offset >= _travel * .3 && speed > -FlingSpeed));
            _velocity = cancelled ? 0 : (opening ? speed : -speed) / _travel;
            if (commit)
            {
                if (opening) _model.MiniPlayer!.Open();
                else _model.CloseNowPlaying();
            }

            // A cancellation (or a queue that disappeared during the drag) has no model change.
            if (Active && _completion == null) Settle();
            _velocity = 0;
        };
    }

    private void Begin()
    {
        Active = true;
        // Over the bar of a wide window nothing slides: the page takes the place of another.
        _reduced = !Ui.Animations || _fades();
        _layer.IsVisible = true;
        _updateCovered();
        _player.SyncPosition();
        _layer.UpdateLayout();
        RestoreVisuals();
        _travel = MeasureTravel();
        if (!_reduced && _mini.IsEffectivelyVisible && _player.Cover.Bounds.Width > 0)
        {
            var image = _model.NowPlaying!.Session.Cover;
            _cover = new SharedElementTransition(_overlay, _mini.Cover, _player.Cover, _player.CoverHost, image, image?.Retain());
        }
    }

    private static double Cascade(double progress, int order) =>
        24 * (1 - Math.Clamp((progress * Motion.Long.TotalMilliseconds - order * 25) / 300, 0, 1));

    private static void Translate(Control control, double y)
    {
        if (control.RenderTransform is not TranslateTransform transform)
        {
            transform = new TranslateTransform();
            control.RenderTransform = transform;
        }
        transform.Y = y;
    }

    private void Follow(double progress)
    {
        _progress = progress;
        _layer.Opacity = progress;
        Translate(_layer, _travel * (1 - progress));
        Translate(_tabs, _tabs.Bounds.Height * progress);
        foreach (var (row, order) in _rows) Translate(row, Cascade(progress, order));
        _cover?.Follow(progress);
    }

    // Navigation can take over mid-drag. Do not feed a second release back into Settle.
    private void CancelSwipes()
    {
        _mini.ExpandSwipe.Cancel(notify: false);
        _player.CollapseSwipe.Cancel(notify: false);
    }

    internal void Settle()
    {
        CancelSwipes();
        var open = _model.IsNowPlayingOpen;
        if (_completion != null)
        {
            var current = SheetProgress;
            Finish();
            _progress = current;
        }
        if (!Active) Begin();
        _layer.IsHitTestVisible = open;
        Duration = _reduced ? Motion.Reduced : open ? Motion.Long : DownwardSwipe.ExitDuration;
        var target = open ? 1d : 0d;
        var from = _progress;
        var spring = new SpringEasing(from, target, _velocity, Duration);
        _spring = spring;
        _start = Stopwatch.GetTimestamp();
        _layer.Opacity = 1;
        Motion.Animate(_layer, "Opacity", Duration, (float)from, (float)target,
            _reduced ? null : new SpringEasing(0, 1, target == from ? 0 : _velocity / (target - from), Duration));
        if (!_reduced)
        {
            var height = _travel;
            var tabHeight = _tabs.Bounds.Height;
            Slide(_layer, t => height * (1 - spring.Ease(t)));
            Slide(_tabs, t => tabHeight * spring.Ease(t));
            foreach (var (row, order) in _rows)
            {
                var delay = order * 25 / Motion.Long.TotalMilliseconds;
                var start = Cascade(from, order);
                var end = Cascade(target, order);
                Slide(row, t =>
                {
                    var local = Math.Clamp((t - (open ? delay : .25 - delay)) / .75, 0, 1);
                    return start + (end - start) * (1 - Math.Pow(1 - local, 3));
                });
            }
            _cover?.Animate(Duration, spring.Ease);
        }
        _completion = DispatcherTimer.RunOnce(Finish, Duration);
    }

    private void Slide(Control control, Func<double, double> y)
    {
        Translate(control, 0);
        var origin = control.Bounds.Position;
        Motion.AnimatePath(control, "Offset", Duration, t => new Vector3D(origin.X, origin.Y + y(t), 0));
    }

    internal void Finish()
    {
        if (!Active) return;
        var dragging = _completion == null;
        _completion?.Dispose();
        _completion = null;
        _spring = null;
        _progress = _model.IsNowPlayingOpen ? 1 : 0;
        _cover?.Dispose();
        _cover = null;
        _layer.IsHitTestVisible = true;
        RestoreVisuals();
        Active = false;
        if (dragging) CancelSwipes();
        _updateCovered();
    }

    private void RestoreVisuals()
    {
        Motion.RestoreOpacity(_layer);
        Reset(_layer);
        Reset(_tabs);
        foreach (var (row, _) in _rows) Reset(row);

        static void Reset(Control control)
        {
            Motion.RestoreOffset(control);
            if (control.RenderTransform is TranslateTransform transform) transform.Y = 0;
        }
    }
}
