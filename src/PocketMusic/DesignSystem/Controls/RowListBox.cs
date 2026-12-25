using Avalonia;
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

        // A row that changes while the list takes it away is still measured once, already outside the page. That would mark it as styled
        // without the styles of the app, and the next item shown in it would keep the padding of the base theme.
        protected override Size MeasureCore(Size availableSize) => Parent is null ? default : base.MeasureCore(availableSize);
    }

    private sealed class RowHostPeer(Control owner) : ControlAutomationPeer(owner)
    {
        protected override string GetNameCore() => "";
    }
}
