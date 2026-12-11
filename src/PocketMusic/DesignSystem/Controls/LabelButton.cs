using Avalonia.Automation.Peers;
using Avalonia.Controls;

namespace PocketMusic.DesignSystem.Controls;

/// <summary>
/// A button of the design system that a screen reader reads once: its name, not again the text or the icon inside it.
/// </summary>
public sealed class LabelButton : Button
{
    /// <inheritdoc />
    protected override Type StyleKeyOverride => typeof(Button);

    /// <inheritdoc />
    protected override AutomationPeer OnCreateAutomationPeer() => new LabelButtonPeer(this);

    private sealed class LabelButtonPeer(Button owner) : ButtonAutomationPeer(owner)
    {
        // A button without a name of its own is read through its content.
        protected override IReadOnlyList<AutomationPeer>? GetChildrenCore() => string.IsNullOrEmpty(GetName()) ? base.GetChildrenCore() : [];
    }
}
