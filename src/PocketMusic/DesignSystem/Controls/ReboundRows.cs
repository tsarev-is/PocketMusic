using Avalonia.Controls;
using Avalonia.Controls.Templates;

namespace PocketMusic.DesignSystem.Controls;

/// <summary>
/// A virtualized column inside a page that scrolls. The items of one type share their rows: a row that leaves the screen stays in the tree and
/// shows the next item. Anything else in the list (a heading, an offer) is built each time it comes into sight.
/// </summary>
/// <typeparam name="TItem">
/// The type of the items that share their rows.
/// </typeparam>
/// <typeparam name="TRow">
/// Their row.
/// </typeparam>
internal sealed class ReboundRows<TItem, TRow> : ItemsControl
    where TItem : class
    where TRow : Control, IRecycledRow
{
    private static readonly object Kind = new();

    private readonly Func<TRow> _make;
    private readonly Action<TRow, TItem> _show;

    /// <summary>
    /// Creates an empty column.
    /// </summary>
    /// <param name="make">
    /// Builds a row.
    /// </param>
    /// <param name="show">
    /// Shows an item in a row.
    /// </param>
    internal ReboundRows(Func<TRow> make, Action<TRow, TItem> show)
    {
        _make = make;
        _show = show;
        ItemsPanel = new FuncTemplate<Panel?>(() => new RecyclingRowsPanel());
    }

    /// <inheritdoc />
    protected override Type StyleKeyOverride => typeof(ItemsControl);

    /// <inheritdoc />
    protected override bool NeedsContainerOverride(object? item, int index, out object? recycleKey)
    {
        recycleKey = item is TItem ? Kind : null;
        return true;
    }

    /// <inheritdoc />
    protected override Control CreateContainerForItemOverride(object? item, int index, object? recycleKey) => new RowPlace(LogicalChildren);

    /// <inheritdoc />
    protected override void PrepareContainerForItemOverride(Control container, object? item, int index)
    {
        if (container is RowPlace place)
        {
            place.Index = index;
            if (item is TItem shown)
            {
                place.Fill(_make);
                _show((TRow)place.Kept!, shown);
            }
            else if (ItemTemplate?.Build(item) is { } single)
            {
                place.Show(single);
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
    }
}
