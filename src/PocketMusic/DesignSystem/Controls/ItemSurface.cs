using System.Diagnostics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Presentation;

namespace PocketMusic.DesignSystem.Controls;

/// <summary>
/// Provides edge-to-edge press feedback and an optional long-press action for a row or card.
/// </summary>
public class ItemSurface : Button
{
    protected override Type StyleKeyOverride => typeof(Button);

    /// <summary>
    /// Raised when a long press requests context actions for this item.
    /// </summary>
    public event Action? MenuRequested;

    /// <summary>
    /// How long the finger rests before <see cref="MenuRequested"/>, instead of the time of the system.
    /// </summary>
    internal TimeSpan? HoldAfter { get; set; }

    private DispatcherTimer? holdTimer;
    private LongPressTracker? hold;
    private IPointer? pointer;
    private long pressedAt;
    private bool held;
    private bool actionPressed;
    private Control? artworkScope;

    static ItemSurface()
    {
        PointerPressedEvent.AddClassHandler<ItemSurface>((surface, e) => surface.OnPress(e), RoutingStrategies.Tunnel);
        PointerMovedEvent.AddClassHandler<ItemSurface>((surface, e) => surface.OnMove(e), RoutingStrategies.Tunnel);
        PointerReleasedEvent.AddClassHandler<ItemSurface>((surface, e) => surface.OnRelease(e), RoutingStrategies.Tunnel);
        PointerCaptureLostEvent.AddClassHandler<ItemSurface>((surface, _) => surface.StopHold(),
            RoutingStrategies.Direct | RoutingStrategies.Bubble, handledEventsToo: true);
    }

    /// <summary>
    /// Creates a surface suitable for use in a control template.
    /// </summary>
    public ItemSurface()
    {
        Classes.Add("row");
        SetValue(IsHoldingEnabledProperty, false);
    }

    internal ItemSurface(string name, Action? activate = null) : this()
    {
        AutomationProperties.SetName(this, name);
        if (activate is not null) Click += (_, _) => activate();
    }

    internal IHaptics? Haptics { get; set; }

    internal void SetActionPressed(bool pressed)
    {
        actionPressed = pressed;
        PseudoClasses.Set(":action-pressed", pressed);
        UpdateArtworkScope();
    }

    // Some rows keep their artwork next to the press surface so actions can use their own columns.
    internal void SetArtworkScope(Control scope)
    {
        artworkScope = scope;
        UpdateArtworkScope();
    }

    private void UpdateArtworkScope() => artworkScope?.Classes.Set("item-artwork-pressed", IsPressed || actionPressed);

    private void OnPress(PointerPressedEventArgs e)
    {
        var buttons = e.GetCurrentPoint(this).Properties;
        if (buttons.IsRightButtonPressed && MenuRequested is { } menu)
        {
            // The right button of a mouse is the long press of a finger.
            e.Handled = true;
            menu();
            return;
        }
        if (!buttons.IsLeftButtonPressed) return;
        held = false;
        if (MenuRequested is null || !Touch.Is(e)) return;

        pointer = e.Pointer;
        pressedAt = Stopwatch.GetTimestamp();
        var timeout = HoldAfter ?? Ui.Service<HostAppearance>()?.LongPressTimeout() ?? TimeSpan.FromMilliseconds(400);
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

    private void OnMove(PointerEventArgs e)
    {
        if (hold is null || e.Pointer != pointer) return;
        var point = e.GetPosition(this);
        hold.Move(point.X, point.Y);
        if (!hold.Pending) StopHold();
    }

    private void OnRelease(PointerReleasedEventArgs e)
    {
        if (e.Pointer == pointer) StopHold();
        // A lifted finger gives the focus to what it had pressed, and would take it from the field that this hold opened.
        if (held && HoldAfter is not null) e.Handled = true;
        if (held) Dispatcher.UIThread.Post(() => held = false, DispatcherPriority.Input);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        StopHold();
        held = false;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnHold(object? sender, EventArgs e)
    {
        if (hold?.Poll(Stopwatch.GetElapsedTime(pressedAt)) == true && MenuRequested is { } menu)
        {
            StopHold();
            held = true;
            (Haptics ?? Ui.Service<IHaptics>())?.Perform(Haptic.LongPress);
            menu();
        }
        else if (hold?.Pending == true) holdTimer!.Interval = TimeSpan.FromMilliseconds(1);
        else StopHold();
    }

    internal void StopHold()
    {
        holdTimer?.Stop();
        hold = null;
        pointer = null;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsPressedProperty) UpdateArtworkScope();
        if (change.Property == ContentProperty && Content is Control face)
        {
            face.IsHitTestVisible = false;
            AutomationProperties.SetAccessibilityView(face, AccessibilityView.Raw);
        }
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new SurfacePeer(this);

    // The surface has a single action. Exploring its image or labels should focus the named button.
    private sealed class SurfacePeer(ItemSurface owner) : ButtonAutomationPeer(owner)
    {
        protected override IReadOnlyList<AutomationPeer> GetChildrenCore() => [];
    }

    protected override void OnClick() { if (!held) base.OnClick(); }

    /// <summary>
    /// Whether the key opens the menu of what is focused, as the right button of a mouse does.
    /// </summary>
    /// <param name="e">
    /// The key.
    /// </param>
    /// <returns>
    /// <see langword="true"/> for the menu key and for Shift+F10.
    /// </returns>
    internal static bool IsMenuKey(KeyEventArgs e) => e.Key == Key.Apps || e is { Key: Key.F10, KeyModifiers: KeyModifiers.Shift };

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (MenuRequested is { } menu && IsMenuKey(e))
        {
            e.Handled = true;
            menu();
            return;
        }

        base.OnKeyDown(e);
    }
}
