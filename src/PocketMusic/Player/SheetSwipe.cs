using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using PocketMusic.Core.Presentation;
using PocketMusic.DesignSystem.Controls;
using Direction = PocketMusic.Core.Presentation.SwipeDirection;

namespace PocketMusic.Player;

/// <summary>
/// Tracks one pointer in window coordinates, even while the player moves underneath it.
/// The horizontal recognizer keeps the original pointer until a vertical drag wins.
/// </summary>
internal sealed class SheetSwipe
{
    private readonly Control _surface;
    private readonly bool _opening;
    private readonly Func<PointerPressedEventArgs, bool> _canStart;
    private readonly DownwardFling _velocity = new();
    private IPointer? _pointer;
    private Point _origin;
    private bool _engaged;

    internal SheetSwipe(Control surface, bool opening, Func<PointerPressedEventArgs, bool> canStart)
    {
        _surface = surface;
        _opening = opening;
        _canStart = canStart;
        surface.AddHandler(InputElement.PointerPressedEvent, Press, RoutingStrategies.Tunnel);
        surface.AddHandler(InputElement.PointerMovedEvent, Move, RoutingStrategies.Tunnel, true);
        surface.AddHandler(InputElement.PointerReleasedEvent, Release, RoutingStrategies.Tunnel, true);
        surface.AddHandler(InputElement.PointerCaptureLostEvent, Lost, RoutingStrategies.Direct | RoutingStrategies.Bubble);
        surface.DetachedFromVisualTree += (_, _) => Cancel();
    }

    internal Func<PointerEventArgs, ulong> Timestamp { get; set; } = e => e.Timestamp;
    internal event Action? Started;
    internal event Action<double>? Moved;
    internal event Action<double, double, bool>? Released;
    internal double Offset { get; private set; }

    private Point Position(PointerEventArgs e) => e.GetPosition(TopLevel.GetTopLevel(_surface));

    private void Press(object? sender, PointerPressedEventArgs e)
    {
        if (_pointer != null || !Touch.Is(e) || !e.GetCurrentPoint(_surface).Properties.IsLeftButtonPressed || !_canStart(e)) return;
        _origin = Position(e);
        _velocity.Start(Timestamp(e), _origin.Y);
        _pointer = e.Pointer;
    }

    private void Move(object? sender, PointerEventArgs e)
    {
        if (e.Pointer != _pointer) return;
        var point = Position(e);
        var delta = point - _origin;
        _velocity.Add(Timestamp(e), point.Y);
        if (!_engaged)
        {
            var direction = _opening ? SwipeDirectionLock.MiniPlayer(delta.X, delta.Y) : SwipeDirectionLock.Decide(delta.X, delta.Y);
            if (direction == Direction.Pending) return;
            if (direction != (_opening ? Direction.Up : Direction.Down))
            {
                Cancel();
                return;
            }

            _engaged = true;
            e.Pointer.Capture(_surface);
            Started?.Invoke();
        }

        e.Handled = true;
        e.PreventGestureRecognition();
        Offset = Math.Max(0, _opening ? -delta.Y : delta.Y);
        Moved?.Invoke(Offset);
    }

    private void Release(object? sender, PointerReleasedEventArgs e)
    {
        Move(sender, e);
        if (e.Pointer == _pointer) End(false);
    }

    private void Lost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (e.Pointer == _pointer && e.Pointer.Captured != _surface) Cancel();
    }

    internal void Cancel(bool notify = true) => End(true, notify);

    private void End(bool cancelled, bool notify = true)
    {
        var pointer = _pointer;
        _pointer = null;
        if (!_engaged) return;
        _engaged = false;
        if (pointer?.Captured == _surface) pointer.Capture(null);
        if (notify) Released?.Invoke(Offset, _opening ? -_velocity.Velocity : _velocity.Velocity, cancelled);
        Offset = 0;
    }
}
