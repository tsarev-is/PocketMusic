using Avalonia.Automation.Peers;
using Avalonia.Controls;

namespace PocketMusic.DesignSystem.Controls;

/// <summary>
/// The texts of a row with no action of its own: a screen reader reads them once, as the name of the row.
/// </summary>
internal sealed class RowInfo : Border
{
    protected override AutomationPeer OnCreateAutomationPeer() => new RowInfoPeer(this);

    private sealed class RowInfoPeer(Control owner) : ControlAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Text;
        protected override IReadOnlyList<AutomationPeer> GetChildrenCore() => [];
    }
}
