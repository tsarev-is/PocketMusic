using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Presentation;
using PocketMusic.DesignSystem.Motion;
using SwipeDirection = PocketMusic.Core.Presentation.SwipeDirection;

namespace PocketMusic.DesignSystem.Controls;

/// <summary>
/// Shows one card of a row at a time over its whole area. A sideways drag brings the next card with the finger; buttons of the page do the
/// same through <see cref="Show"/>. With animations removed the cards only cross-fade.
/// </summary>
public sealed class CardPager : Panel
{
    private const double Threshold = .25;
    private const double EdgeResistance = .2;

    private readonly DownwardFling _fling = new();
    private Func<int, Control>? _create;
    private int _count;
    private Control? _current, _neighbour, _leaving;
    private int _neighbourIndex = -1;
    private IPointer? _pointer;
    private Point _start;
    private double _drag;
    private bool _engaged;
    private IDisposable? _settling;
    private PageTransition? _fade;

    /// <summary>
    /// Creates an empty pager.
    /// </summary>
    public CardPager()
    {
        ClipToBounds = true;

        // The whole area takes the finger, also where a card is empty.
        Background = Brushes.Transparent;
        AddHandler(PointerPressedEvent, OnPressed, RoutingStrategies.Tunnel);
        AddHandler(PointerMovedEvent, OnMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerReleasedEvent, OnReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerCaptureLostEvent, OnCaptureLost, RoutingStrategies.Bubble | RoutingStrategies.Direct);
        DetachedFromVisualTree += (_, _) =>
        {
            StopTracking();
            Settle();
        };
    }

    /// <summary>
    /// Raised when another card becomes the current one, at the start of its movement.
    /// </summary>
    public event Action? IndexChanged;

    /// <summary>
    /// Gets the current card, or -1 without cards.
    /// </summary>
    public int Index { get; private set; } = -1;

    /// <summary>
    /// The clock of the drag, for tests.
    /// </summary>
    internal Func<PointerEventArgs, ulong> Timestamp { get; set; } = e => e.Timestamp;

    /// <summary>
    /// The zones where the system takes the gestures.
    /// </summary>
    internal IGestureExclusion? Exclusion { get; set; }

    /// <summary>
    /// The view of the current card.
    /// </summary>
    internal Control? Current => _current;

    /// <summary>
    /// Whether a card follows the finger or moves to its place.
    /// </summary>
    internal bool IsMoving => _engaged || _settling is not null || _fade is not null;

    /// <summary>
    /// Replaces the cards.
    /// </summary>
    /// <param name="count">
    /// How many there are.
    /// </param>
    /// <param name="create">
    /// Makes the view of a card when it is needed.
    /// </param>
    /// <param name="index">
    /// The card to show first.
    /// </param>
    public void SetCards(int count, Func<int, Control> create, int index)
    {
        StopTracking();
        Settle();
        Children.Clear();
        (_create, _count) = (create, count);
        Index = count == 0 ? -1 : Math.Clamp(index, 0, count - 1);
        _current = Index < 0 ? null : Add(Index);
    }

    /// <summary>
    /// Goes to a card.
    /// </summary>
    /// <param name="index">
    /// Its number; one that does not exist changes nothing.
    /// </param>
    /// <returns>
    /// Whether the card has changed.
    /// </returns>
    public bool Show(int index)
    {
        StopTracking();
        Settle();
        if (index < 0 || index >= _count || index == Index)
        {
            return false;
        }

        if (Ui.Animations)
        {
            Bring(index);
            Move(_neighbour!, index > Index ? Bounds.Width : -Bounds.Width);
            Commit();
        }
        else
        {
            Fade(index);
        }

        return true;
    }

    private Control Add(int index)
    {
        var card = _create!(index);
        card.RenderTransform = new TranslateTransform();
        Children.Add(card);
        return card;
    }

    private void Bring(int index)
    {
        if (_neighbourIndex == index)
        {
            return;
        }

        Drop(ref _neighbour);
        _neighbour = Add(index);
        _neighbour.IsHitTestVisible = false;
        _neighbourIndex = index;
    }

    private void Drop(ref Control? card)
    {
        if (card is not null)
        {
            Children.Remove(card);
            card = null;
        }

        _neighbourIndex = -1;
    }

    private static void Move(Control card, double offset, bool animate = false)
    {
        var shift = (TranslateTransform)card.RenderTransform!;
        shift.Transitions = animate
            ? [new DoubleTransition { Property = TranslateTransform.XProperty, Duration = Motion.Motion.Medium, Easing = new SplineEasing(.2, 0, 0, 1) }]
            : null;
        shift.X = offset;
    }

    // The neighbour becomes the current card at once; both slide on from where the finger left them.
    private void Commit()
    {
        var forward = _neighbourIndex > Index;
        (_leaving, _current, Index) = (_current, _neighbour, _neighbourIndex);
        (_neighbour, _neighbourIndex) = (null, -1);
        _leaving!.IsHitTestVisible = false;
        _current!.IsHitTestVisible = true;
        Move(_leaving, forward ? -Bounds.Width : Bounds.Width, animate: true);
        Move(_current, 0, animate: true);
        _settling = DispatcherTimer.RunOnce(Settle, Motion.Motion.Medium);
        IndexChanged?.Invoke();
    }

    private void Return()
    {
        Move(_current!, 0, animate: true);
        if (_neighbour is not null)
        {
            Move(_neighbour, _neighbourIndex > Index ? Bounds.Width : -Bounds.Width, animate: true);
        }

        _settling = DispatcherTimer.RunOnce(Settle, Motion.Motion.Medium);
    }

    private void Fade(int index)
    {
        (_leaving, Index) = (_current, index);
        _current = Add(index);
        var fade = _fade = new PageTransition(TransitionKind.ReducedFade);
        _ = FinishAsync(fade, fade.Start(_leaving, _current, true, CancellationToken.None));
        IndexChanged?.Invoke();
    }

    private async Task FinishAsync(PageTransition fade, Task running)
    {
        await running;
        if (_fade == fade)
        {
            Settle();
        }
    }

    private void Settle()
    {
        _settling?.Dispose();
        _settling = null;
        var fade = _fade;
        _fade = null;
        fade?.Finish();
        Drop(ref _leaving);
        Drop(ref _neighbour);
        if (_current is not null)
        {
            Move(_current, 0);
        }
    }

    private bool StopTracking()
    {
        var (pointer, engaged) = (_pointer, _engaged);
        _pointer = null;
        _engaged = false;
        if (engaged && pointer?.Captured == this)
        {
            pointer.Capture(null);
        }

        return engaged;
    }

    private void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        var start = Position(e);
        if (_pointer is not null || _current is null || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || Exclusion?.Contains(start.X, start.Y) == true)
        {
            return;
        }

        Settle();
        (_pointer, _start, _drag) = (e.Pointer, start, 0);
    }

    private void OnMoved(object? sender, PointerEventArgs e)
    {
        if (e.Pointer == _pointer && Follow(e))
        {
            e.Handled = true;
            e.PreventGestureRecognition();
        }
    }

    private bool Follow(PointerEventArgs e)
    {
        var delta = Position(e) - _start;
        if (!_engaged)
        {
            var direction = SwipeDirectionLock.Decide(delta.X, delta.Y);
            if (direction == SwipeDirection.Pending)
            {
                return false;
            }

            if (direction != SwipeDirection.Horizontal)
            {
                StopTracking();
                return false;
            }

            _engaged = true;
            _fling.Start(Timestamp(e), 0);
            e.Pointer.Capture(this);
        }

        // The speed counts towards the side the drag has gone to.
        var side = Math.Sign(delta.X);
        if (side != Math.Sign(_drag))
        {
            _fling.Start(Timestamp(e), 0);
        }

        _drag = Math.Clamp(delta.X, -Bounds.Width, Bounds.Width);
        _fling.Add(Timestamp(e), Math.Abs(_drag));
        if (!Ui.Animations)
        {
            return true;
        }

        var next = Index - side;
        if (side != 0 && next >= 0 && next < _count)
        {
            Bring(next);
            Move(_current!, _drag);
            Move(_neighbour!, _drag - side * Bounds.Width);
        }
        else
        {
            Drop(ref _neighbour);
            Move(_current!, _drag * EdgeResistance);
        }

        return true;
    }

    private void OnReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.Pointer != _pointer)
        {
            return;
        }

        if (!Follow(e))
        {
            StopTracking();
            return;
        }

        e.Handled = true;
        e.PreventGestureRecognition();
        StopTracking();
        var next = Index - Math.Sign(_drag);
        var goes = next != Index && next >= 0 && next < _count && (Math.Abs(_drag) >= Bounds.Width * Threshold || _fling.IsFling);
        if (!Ui.Animations)
        {
            if (goes)
            {
                Show(next);
            }
        }
        else if (goes)
        {
            Commit();
        }
        else
        {
            Return();
        }
    }

    private void OnCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (e.Pointer == _pointer && e.Pointer.Captured != this && StopTracking() && Ui.Animations)
        {
            Return();
        }
    }

    private Point Position(PointerEventArgs e) => e.GetPosition(TopLevel.GetTopLevel(this));
}
