using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Media;

namespace PocketMusic.DesignSystem.Controls;

/// <summary>
/// Virtualizes design-system rows without adding selection chrome or a second spoken name.
/// </summary>
internal sealed class RowListBox : ListBox
{
    internal RowListBox()
    {
        Background = Brushes.Transparent;
        BorderThickness = new(0);
        Padding = new(0);
    }

    protected override Type StyleKeyOverride => typeof(ListBox);

    protected override Control CreateContainerForItemOverride(object? item, int index, object? recycleKey) =>
        new RowHost { Classes = { "row-host" }, Focusable = false };

    private sealed class RowHost : ListBoxItem
    {
        protected override Type StyleKeyOverride => typeof(ListBoxItem);

        protected override AutomationPeer OnCreateAutomationPeer() => new RowHostPeer(this);
    }

    private sealed class RowHostPeer(Control owner) : ControlAutomationPeer(owner)
    {
        protected override string GetNameCore() => "";
    }
}
