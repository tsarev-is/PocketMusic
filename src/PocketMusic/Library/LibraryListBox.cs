using Avalonia.Automation.Peers;
using Avalonia.Controls;

namespace PocketMusic.Library;

// Each row exposes its own actions, text and selection state. Its recycling container is only layout.
internal sealed class LibraryListBox : ListBox
{
    protected override Type StyleKeyOverride => typeof(ListBox);

    protected override Control CreateContainerForItemOverride(object? item, int index, object? recycleKey)
        => new RowContainer { Focusable = false };

    private sealed class RowContainer : ListBoxItem
    {
        protected override Type StyleKeyOverride => typeof(ListBoxItem);

        protected override AutomationPeer OnCreateAutomationPeer() => new RowPeer(this);
    }

    private sealed class RowPeer(RowContainer owner) : ControlAutomationPeer(owner)
    {
        protected override string GetNameCore() => string.Empty;
    }
}
