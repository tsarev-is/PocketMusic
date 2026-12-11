using System.Diagnostics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Threading;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Presentation;

namespace PocketMusic.DesignSystem.Controls;

/// <summary>
/// Provides shared button behavior and a long-press context action for library cards.
/// </summary>
public class MediaCard : Button
{
    protected override Type StyleKeyOverride => typeof(Button);

    /// <summary>
    /// Raised when a long press requests context actions for this card.
    /// </summary>
    public event Action? MenuRequested;
    private DispatcherTimer? holdTimer;
    private LongPressTracker? hold;
    private IPointer? pointer;
    private long pressedAt;
    private bool held;

    /// <summary>
    /// Initializes the card's accessible name and hold gesture.
    /// </summary>
    protected internal MediaCard(string title, bool useSurface = true)
    {
        Classes.Add("row");
        if (useSurface) Classes.Add("card");
        Padding = new Thickness(0);
        HorizontalAlignment = HorizontalAlignment.Stretch;
        if (useSurface) this.Role(BackgroundProperty, "Surface1");
        AutomationProperties.SetName(this, title);
        SetValue(IsHoldingEnabledProperty, false);
        AddHandler(PointerPressedEvent, OnPress, RoutingStrategies.Tunnel);
        AddHandler(PointerMovedEvent, (_, e) =>
        {
            if (hold is null || e.Pointer != pointer) return;
            var point = e.GetPosition(this);
            hold.Move(point.X, point.Y);
            if (!hold.Pending) StopHold();
        }, RoutingStrategies.Tunnel);
        AddHandler(PointerReleasedEvent, (_, e) =>
        {
            if (e.Pointer == pointer) StopHold();
            if (held) Dispatcher.UIThread.Post(() => held = false, DispatcherPriority.Input);
        }, RoutingStrategies.Tunnel);
        PointerCaptureLost += (_, _) => StopHold();
        DetachedFromVisualTree += (_, _) => StopHold();
    }

    private void OnPress(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        held = false;
        if (MenuRequested is null) return;

        pointer = e.Pointer;
        pressedAt = Stopwatch.GetTimestamp();
        var timeout = Ui.Service<HostAppearance>()?.LongPressTimeout() ?? TimeSpan.FromMilliseconds(400);
        var point = e.GetPosition(this);
        hold = new(timeout);
        hold.Start(point.X, point.Y, TimeSpan.Zero);
        if (holdTimer is null)
        {
            holdTimer = new DispatcherTimer();
            holdTimer.Tick += OnHold;
        }
        holdTimer.Interval = timeout;
        holdTimer.Start();
    }

    private void OnHold(object? sender, EventArgs e)
    {
        if (hold?.Poll(Stopwatch.GetElapsedTime(pressedAt)) == true && MenuRequested is { } menu)
        {
            StopHold();
            held = true;
            Ui.Service<IHaptics>()?.Perform(Haptic.LongPress);
            menu();
        }
        else if (hold?.Pending == true) holdTimer!.Interval = TimeSpan.FromMilliseconds(1);
        else StopHold();
    }

    private void StopHold()
    {
        holdTimer?.Stop();
        hold = null;
        pointer = null;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ContentProperty && Content is Control face)
        {
            face.IsHitTestVisible = false;
            AutomationProperties.SetAccessibilityView(face, AccessibilityView.Raw);
        }
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new CardPeer(this);

    // A card has a single action. Exploring its image or labels should focus the named button.
    private sealed class CardPeer(MediaCard owner) : ButtonAutomationPeer(owner)
    {
        protected override IReadOnlyList<AutomationPeer> GetChildrenCore() => [];
    }

    protected override void OnClick() { if (!held) base.OnClick(); }
}
