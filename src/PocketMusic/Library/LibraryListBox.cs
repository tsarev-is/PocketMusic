using Avalonia.Controls;
using PocketMusic.DesignSystem.Controls;

namespace PocketMusic.Library;

/// <summary>
/// The list of a library page: rows of one kind are used again, everything else is shown as it is.
/// </summary>
internal sealed class LibraryListBox(LibraryScreen screen) : ListBox
{
    /// <inheritdoc />
    protected override Type StyleKeyOverride => typeof(ListBox);

    /// <inheritdoc />
    protected override bool NeedsContainerOverride(object? item, int index, out object? recycleKey)
    {
        recycleKey = item is ListSlot slot ? screen.KindOf(slot) : null;
        return true;
    }

    /// <inheritdoc />
    protected override Control CreateContainerForItemOverride(object? item, int index, object? recycleKey) => new RowPlace(LogicalChildren);

    /// <inheritdoc />
    protected override void PrepareContainerForItemOverride(Control container, object? item, int index)
    {
        if (container is RowPlace place && item is ListSlot slot)
        {
            place.Index = index;
            if (screen.KindOf(slot) is { } kind)
            {
                place.Fill(() => screen.NewRow(kind));
                screen.Bind(place.Kept!, slot);
            }
            else
            {
                place.Show(screen.Realize(slot));
            }
        }

        base.PrepareContainerForItemOverride(container, item, index);
    }

    /// <inheritdoc />
    protected override void ContainerIndexChangedOverride(Control container, int oldIndex, int newIndex)
    {
        base.ContainerIndexChangedOverride(container, oldIndex, newIndex);
        if (container is RowPlace place) place.Index = newIndex;
    }

    /// <inheritdoc />
    protected override void ClearContainerForItemOverride(Control container)
    {
        base.ClearContainerForItemOverride(container);
        if (container is not RowPlace place)
        {
            return;
        }

        place.ReleaseTouch();
        place.Release();
        (place.Kept as IRecycledRow)?.Park();
        // A panel that builds all its rows throws its containers away.
        if (ItemsPanelRoot is not RecyclingRowsPanel)
        {
            place.Drop();
        }
    }
}
