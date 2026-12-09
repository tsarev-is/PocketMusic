using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Input;
using PocketMusic.Core.Platform;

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
    private bool held;

    /// <summary>
    /// Initializes the card's accessible name and hold gesture.
    /// </summary>
    protected MediaCard(string title, bool useSurface = true)
    {
        Classes.AddRange(["flat", "text"]);
        Padding = new Thickness(0);
        if (useSurface) this.Role(BackgroundProperty, "Surface1");
        AutomationProperties.SetName(this, title);
        SetValue(IsHoldingEnabledProperty, true);
        SetValue(IsHoldWithMouseEnabledProperty, true);
        Holding += (_, e) =>
        {
            if (e.HoldingState != HoldingState.Started) return;
            held = true;
            Ui.Service<IHaptics>()?.Perform(Haptic.LongPress);
            MenuRequested?.Invoke();
        };
        AddHandler(PointerPressedEvent, (_, _) => held = false, Avalonia.Interactivity.RoutingStrategies.Tunnel);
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
