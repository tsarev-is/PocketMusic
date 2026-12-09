using Avalonia.Automation.Peers;
using Avalonia.Controls;

namespace PocketMusic.Views;

/// <summary>
/// Text for the eyes only: it gives the screen reader neither a node to land on nor a text change to read.
/// </summary>
/// <remarks>
/// <c>AutomationProperties.AccessibilityView="Raw"</c> is not enough on Android: Avalonia still hands TalkBack the node
/// with its text, and TalkBack focuses text nodes and reads every change of the focused one.
/// </remarks>
public class UnspokenTextBlock : TextBlock
{
    /// <inheritdoc />
    protected override Type StyleKeyOverride => typeof(TextBlock);

    /// <inheritdoc />
    protected override AutomationPeer OnCreateAutomationPeer()
    {
        return new NoneAutomationPeer(this);
    }
}
