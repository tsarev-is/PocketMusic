using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

namespace PocketMusic.DesignSystem.Controls;

/// <summary>
/// The face of every scroll bar: a thin line over the content that shows while the content moves and goes a second after it stops,
/// as Android's scroll indicators do. The theme of <see cref="Avalonia.Controls.Primitives.ScrollBar"/> puts it into all the lists,
/// pages and sheets, so none of them has to ask for it.
/// </summary>
public sealed class ScrollIndicator : Decorator
{
    /// <summary>
    /// How long the line stays after the content stops.
    /// </summary>
    public static readonly TimeSpan Linger = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Identifies the bindable Position property.
    /// </summary>
    public static readonly StyledProperty<double> PositionProperty = AvaloniaProperty.Register<ScrollIndicator, double>(nameof(Position));

    private DispatcherTimer? _timer;
    private long _movedAt;
    private bool _fading;

    /// <summary>
    /// Creates the line, hidden until the content moves.
    /// </summary>
    public ScrollIndicator()
    {
        Opacity = 0;
        DetachedFromVisualTree += (_, _) => Hide();
    }

    /// <summary>
    /// Gets or sets the scroll position the line follows.
    /// </summary>
    public double Position { get => GetValue(PositionProperty); set => SetValue(PositionProperty, value); }

    /// <summary>
    /// Gets whether the line is on the screen.
    /// </summary>
    internal bool IsShown => _timer?.IsEnabled == true && !_fading;

    /// <inheritdoc />
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == PositionProperty && IsEffectivelyVisible && TopLevel.GetTopLevel(this) is not null)
        {
            Show();
        }
    }

    private void Show()
    {
        // A moving list reports every frame: the running timer asks for the last move itself instead of being started anew each time.
        _movedAt = Stopwatch.GetTimestamp();
        if (IsShown)
        {
            return;
        }

        _fading = false;
        Motion.Motion.RestoreOpacity(this);
        if (_timer is null)
        {
            _timer = new DispatcherTimer();
            _timer.Tick += (_, _) => OnTick();
        }

        _timer.Interval = Linger;
        _timer.Start();
    }

    private void OnTick()
    {
        var rest = Linger - Stopwatch.GetElapsedTime(_movedAt);
        if (!_fading && rest > TimeSpan.Zero)
        {
            _timer!.Interval = rest;
        }
        else if (_fading || !Ui.Animations)
        {
            Hide();
        }
        else
        {
            _fading = true;
            Motion.Motion.Animate(this, "Opacity", Motion.Motion.Short, 1, 0);
            _timer!.Interval = Motion.Motion.Short;
        }
    }

    private void Hide()
    {
        _timer?.Stop();
        _fading = false;
        Opacity = 0;
    }
}
