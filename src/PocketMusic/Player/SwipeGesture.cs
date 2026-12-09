using System.Diagnostics;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Presentation;
using PocketMusic.DesignSystem.Controls;

namespace PocketMusic.Player;

/// <summary>
/// A horizontal swipe over the mini player's title or the cover: the content follows the finger, springs back below the
/// threshold, and reports «следующий» or «предыдущий» past it. A vertical movement does nothing.
/// </summary>
internal sealed class SwipeGesture
{
    private readonly Control _surface;
    private readonly TrackSwipeTracker _tracker;
    private readonly TranslateTransform _translate = new();
    private bool _suppressClick;

    /// <summary>
    /// Attaches the gesture.
    /// </summary>
    /// <param name="surface">
    /// What the finger touches.
    /// </param>
    /// <param name="moving">
    /// What follows the finger.
    /// </param>
    /// <param name="threshold">
    /// The share of the width that switches the track.
    /// </param>
    /// <param name="flingDpPerSecond">
    /// The speed of a fling that switches the track below the threshold, or <see langword="null"/>.
    /// </param>
    public SwipeGesture(Control surface, Visual moving, double threshold = .3, double? flingDpPerSecond = null)
    {
        _surface = surface;
        _tracker = new TrackSwipeTracker(threshold, flingDpPerSecond);
        moving.RenderTransform = _translate;
        surface.AddHandler(InputElement.PointerPressedEvent, OnPressed, RoutingStrategies.Tunnel);
        surface.AddHandler(InputElement.PointerMovedEvent, OnMoved, RoutingStrategies.Tunnel);
        surface.AddHandler(InputElement.PointerReleasedEvent, OnReleased, RoutingStrategies.Tunnel);
        surface.AddHandler(InputElement.PointerCaptureLostEvent, (_, _) => Cancel(), RoutingStrategies.Bubble | RoutingStrategies.Direct);
    }

    /// <summary>
    /// Raised past the threshold.
    /// </summary>
    public event Action<TrackSwipe>? Swiped;

    /// <summary>
    /// Raised when the pointer sequence became a horizontal swipe: no other gesture may win it any more.
    /// </summary>
    public event Action? Engaged;

    /// <summary>
    /// Gets or sets the time source; tests replace it.
    /// </summary>
    public Func<TimeSpan> Clock { get; set; } = () => Stopwatch.GetElapsedTime(0);

    /// <summary>
    /// Gets or sets the system gesture areas, where a swipe does not start.
    /// </summary>
    public IGestureExclusion? Exclusion { get; set; }

    /// <summary>
    /// Takes the flag that the last touch was a swipe, so the tap that ends it does not count as a touch.
    /// </summary>
    /// <returns>
    /// <see langword="true"/> when the click must be ignored.
    /// </returns>
    public bool ConsumeClick()
    {
        var suppress = _suppressClick;
        _suppressClick = false;
        return suppress;
    }

    private void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        _suppressClick = false;
        var point = e.GetPosition(_surface);
        var top = TopLevel.GetTopLevel(_surface);
        var window = top is null ? point : e.GetPosition(top);
        _translate.Transitions = null;
        _translate.X = 0;
        _tracker.Start(point.X, point.Y, _surface.Bounds.Width, Clock(), Exclusion, window.X, window.Y);
    }

    private void OnMoved(object? sender, PointerEventArgs e)
    {
        if (!_tracker.Active)
        {
            return;
        }

        var point = e.GetPosition(_surface);
        _tracker.Move(point.X, point.Y, Clock());
        if (_tracker.Horizontal)
        {
            if (!_suppressClick)
            {
                Engaged?.Invoke();
            }

            _translate.X = _tracker.Offset;
            _suppressClick = true;
        }
    }

    private void OnReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_tracker.Active)
        {
            return;
        }

        var wasHorizontal = _tracker.Horizontal;
        var point = e.GetPosition(_surface);
        var result = _tracker.Release(point.X, point.Y, Clock());
        if (result == TrackSwipe.None)
        {
            SpringBack();
        }
        else
        {
            FlyOut(result);
        }

        if (wasHorizontal)
        {
            _suppressClick = true;
        }

        if (result != TrackSwipe.None)
        {
            Swiped?.Invoke(result);
        }
    }

    /// <summary>
    /// Gives the pointer sequence up: another gesture (the long press) won it, and the content returns.
    /// </summary>
    public void Cancel()
    {
        if (_tracker.Active)
        {
            _tracker.Cancel();
            SpringBack();
        }
    }

    /// <summary>
    /// The swiped content arrives from the side opposite to where the old one left, as the new track.
    /// </summary>
    /// <param name="swipe">
    /// The committed swipe.
    /// </param>
    public void EnterFrom(TrackSwipe swipe)
    {
        if (!Ui.Animations)
        {
            _translate.Transitions = null;
            _translate.X = 0;
            return;
        }

        _translate.Transitions = null;
        _translate.X = (swipe == TrackSwipe.Next ? 1 : -1) * _surface.Bounds.Width * .3;
        SpringBack();
    }

    /// <summary>
    /// Gets the horizontal shift of the content, for tests.
    /// </summary>
    internal double Offset => _translate.X;

    private void FlyOut(TrackSwipe swipe)
    {
        var to = (swipe == TrackSwipe.Next ? -1 : 1) * _surface.Bounds.Width;
        _translate.Transitions = Ui.Animations
            ? [new DoubleTransition { Property = TranslateTransform.XProperty, Duration = DesignSystem.Motion.Motion.Short }]
            : null;
        _translate.X = Ui.Animations ? to : 0;
    }

    private void SpringBack()
    {
        _translate.Transitions = Ui.Animations
            ? [new DoubleTransition { Property = TranslateTransform.XProperty, Duration = DesignSystem.Motion.Motion.Short }]
            : null;
        _translate.X = 0;
    }
}
