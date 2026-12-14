using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Media;

namespace PocketMusic.DesignSystem.Controls;

/// <summary>
/// A scrolling list whose rows belong to their items, see <see cref="KeptRows"/>. What shows something else is another item.
/// </summary>
internal sealed class KeptRowsList : ListBox
{
    private readonly KeptRows _rows;

    /// <summary>
    /// Creates an empty list.
    /// </summary>
    /// <param name="keeps">
    /// The items whose rows are kept.
    /// </param>
    internal KeptRowsList(Func<object, bool> keeps)
    {
        _rows = new(this, LogicalChildren, keeps, item => ItemTemplate?.Build(item));
        Background = Brushes.Transparent;
        BorderThickness = new(0);
        Padding = new(0);
        ItemsPanel = new FuncTemplate<Panel?>(_rows.CreatePanel);
    }

    /// <inheritdoc />
    protected override Type StyleKeyOverride => typeof(ListBox);

    /// <inheritdoc />
    protected override bool NeedsContainerOverride(object? item, int index, out object? recycleKey)
    {
        recycleKey = _rows.KeyOf(item);
        return true;
    }

    /// <inheritdoc />
    protected override Control CreateContainerForItemOverride(object? item, int index, object? recycleKey) => _rows.Create(recycleKey);

    /// <inheritdoc />
    protected override void PrepareContainerForItemOverride(Control container, object? item, int index)
    {
        _rows.Prepare(container, item, index);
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
        (container as RowPlace)?.Release();
    }
}
