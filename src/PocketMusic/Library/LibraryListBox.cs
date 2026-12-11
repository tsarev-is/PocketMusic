using Avalonia.Automation.Peers;
using Avalonia.Controls;

namespace PocketMusic.Library;

// Each row exposes its own actions, text and selection state. Its recycling container is only layout.
internal sealed class LibraryListBox(LibraryScreen screen) : ListBox
{
    protected override Type StyleKeyOverride => typeof(ListBox);

    protected override Control CreateContainerForItemOverride(object? item, int index, object? recycleKey)
        => new RowContainer { Focusable = false, Classes = { "row-host" } };

    protected override void PrepareContainerForItemOverride(Control container, object? item, int index)
    {
        if (container is RowContainer row && item is ListSlot slot)
            row.Content = screen.Realize(slot, ref row.TrackCell);
        base.PrepareContainerForItemOverride(container, item, index);
    }

    private sealed class RowContainer : ListBoxItem
    {
        // Avalonia clears Content when pooling a ListBoxItem. Keep its expensive track subtree with it.
        internal LibraryScreen.LibraryTrackCell? TrackCell;
        protected override Type StyleKeyOverride => typeof(ListBoxItem);

        protected override AutomationPeer OnCreateAutomationPeer() => new RowPeer(this);
    }

    private sealed class RowPeer(RowContainer owner) : ControlAutomationPeer(owner)
    {
        protected override string GetNameCore() => string.Empty;
    }
}
