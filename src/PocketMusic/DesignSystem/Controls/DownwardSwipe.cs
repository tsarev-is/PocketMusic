using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using PocketMusic.Core.Presentation;
using SwipeDirection = PocketMusic.Core.Presentation.SwipeDirection;

namespace PocketMusic.DesignSystem.Controls;

/// <summary>
/// Follows a downward swipe and settles it on release. Positions use the stationary window while the surface moves.
/// </summary>
internal sealed class DownwardSwipe
{
    internal static readonly TimeSpan ExitDuration = TimeSpan.FromMilliseconds(300);
    private const double Threshold = .25;

    private readonly Control _surface;
    private readonly Func<PointerPressedEventArgs, bool> _canStart;
    private readonly TranslateTransform _translation = new();
    private IPointer? _pointer;
    private Point _start;
    private readonly DownwardFling _fling = new();
    private bool _engaged;
    private IDisposable? _returnTimer;

    internal DownwardSwipe(Control surface, Func<PointerPressedEventArgs, bool> canStart)
    {
        _surface = surface;
        _canStart = canStart;
        surface.RenderTransform = _translation;
        surface.AddHandler(InputElement.PointerPressedEvent, OnPressed, RoutingStrategies.Tunnel);
        surface.AddHandler(InputElement.PointerMovedEvent, OnMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        surface.AddHandler(InputElement.PointerReleasedEvent, OnReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        surface.AddHandler(InputElement.PointerCaptureLostEvent, OnCaptureLost, RoutingStrategies.Bubble | RoutingStrategies.Direct);
        surface.DetachedFromVisualTree += (_, _) => Reset();
    }

    internal Func<PointerEventArgs, ulong> Timestamp { get; set; } = e => e.Timestamp;
    internal event Action? Started;
    internal event Action<double>? Committed;
    internal event Action? Returned;
    internal double Offset => _translation.Y;
    internal bool IsMoving => _engaged || _returnTimer is not null;

    internal void Cancel()
    {
        if (!StopTracking()) return;

        _translation.Transitions = Ui.Animations
            ? [new DoubleTransition
            {
                Property = TranslateTransform.YProperty,
                Duration = Motion.Motion.Medium,
                Easing = new SpringEasing { Mass = 1, Stiffness = 220, Damping = 26 },
            }]
            : null;
        _translation.Y = 0;
        if (Ui.Animations)
        {
            _returnTimer = Avalonia.Threading.DispatcherTimer.RunOnce(() =>
            {
                _returnTimer = null;
                Returned?.Invoke();
            }, Motion.Motion.Medium);
        }
        else
            Returned?.Invoke();
    }

    internal void Reset()
    {
        var wasMoving = IsMoving;
        StopTracking();
        _returnTimer?.Dispose();
        _returnTimer = null;
        _translation.Transitions = null;
        _translation.Y = 0;
        if (wasMoving) Returned?.Invoke();
    }

    private bool StopTracking()
    {
        var pointer = _pointer;
        var engaged = _engaged;
        _pointer = null;
        _engaged = false;
        if (engaged && pointer?.Captured == _surface) pointer.Capture(null);
        return engaged;
    }

    private void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_pointer is not null || !Touch.Is(e) || !e.GetCurrentPoint(_surface).Properties.IsLeftButtonPressed || !_canStart(e)) return;
        Reset();
        _pointer = e.Pointer;
        _start = Position(e);
        _fling.Start(Timestamp(e), _start.Y);
    }

    private void OnMoved(object? sender, PointerEventArgs e)
    {
        if (e.Pointer != _pointer || !Follow(e)) return;
        e.Handled = true;
        e.PreventGestureRecognition();
    }

    private bool Follow(PointerEventArgs e)
    {
        var point = Position(e);
        var delta = point - _start;
        _fling.Add(Timestamp(e), point.Y);
        if (!_engaged)
        {
            var direction = SwipeDirectionLock.Decide(delta.X, delta.Y);
            if (direction == SwipeDirection.Pending) return false;
            if (direction != SwipeDirection.Down)
            {
                Cancel();
                return false;
            }

            _engaged = true;
            e.Pointer.Capture(_surface);
            Started?.Invoke();
        }

        _translation.Y = Math.Clamp(delta.Y, 0, _surface.Bounds.Height);
        return true;
    }

    private void OnReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.Pointer != _pointer) return;
        if (!Follow(e))
        {
            Cancel();
            return;
        }

        e.Handled = true;
        e.PreventGestureRecognition();
        var offset = Offset;
        if (offset > 0 && (offset >= _surface.Bounds.Height * Threshold || _fling.IsFling))
        {
            StopTracking();
            Committed?.Invoke(offset);
        }
        else
        {
            Cancel();
        }
    }

    private void OnCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (e.Pointer == _pointer && e.Pointer.Captured != _surface) Cancel();
    }

    private Point Position(PointerEventArgs e) => e.GetPosition(TopLevel.GetTopLevel(_surface));
}
