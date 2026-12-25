using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;

namespace PocketMusic.Player;

/// <summary>
/// The round buttons of «Сейчас играет» in equal cells over the whole width: all in one row, or three to a row at a large font, where each caption
/// wraps inside its own cell. The cells are counted from the buttons seen at each measuring, so a button that appears later never falls to a new row.
/// </summary>
internal sealed class RoundButtonRow : Panel
{
    private const double SmallestCell = 48;
    private const double LargeFont = 1.3;
    private const double LineSpacing = 8;

    internal RoundButtonRow() => this.GetResourceObservable("Font.Scale").Subscribe(new Avalonia.Reactive.AnonymousObserver<object?>(_ => InvalidateMeasure()));

    private bool _plain;

    /// <summary>
    /// Whether the buttons stand one after another at their own widths, as beside a mouse.
    /// </summary>
    internal bool IsPlain
    {
        get => _plain;
        set
        {
            if (_plain == value) return;
            _plain = value;
            InvalidateMeasure();
        }
    }

    /// <inheritdoc />
    protected override Size MeasureOverride(Size availableSize)
    {
        if (_plain)
        {
            foreach (var button in Children) button.Measure(Size.Infinity);
            return new Size(Children.Sum(button => button.DesiredSize.Width), Children.Count == 0 ? 0 : Children.Max(button => button.DesiredSize.Height));
        }

        var (_, cell, rows) = Cells(availableSize.Width);
        var height = 0d;
        foreach (var row in rows)
        {
            foreach (var button in row)
            {
                button.Measure(new Size(cell, double.PositiveInfinity));
            }

            height += row.Max(button => button.DesiredSize.Height);
        }

        return new Size(double.IsFinite(availableSize.Width) ? availableSize.Width : 0, height + Math.Max(0, rows.Count - 1) * LineSpacing);
    }

    /// <inheritdoc />
    protected override Size ArrangeOverride(Size finalSize)
    {
        if (_plain)
        {
            var left = 0d;
            foreach (var button in Children)
            {
                button.Arrange(new Rect(left, (finalSize.Height - button.DesiredSize.Height) / 2, button.DesiredSize.Width, button.DesiredSize.Height));
                left += button.DesiredSize.Width;
            }

            return finalSize;
        }

        var (start, cell, rows) = Cells(finalSize.Width);
        var top = 0d;
        foreach (var row in rows)
        {
            for (var i = 0; i < row.Length; i++)
            {
                row[i].Arrange(new Rect(start + i * cell, top, cell, row[i].DesiredSize.Height));
            }

            top += row.Max(button => button.DesiredSize.Height) + LineSpacing;
        }

        return finalSize;
    }

    // Cells of whole pixels: the layout would round each button on its own and leave unequal ones.
    private (double Start, double Cell, List<Control[]> Rows) Cells(double width)
    {
        var buttons = Children.Where(child => child.IsVisible).ToList();
        if (buttons.Count == 0 || !double.IsFinite(width) || width <= 0)
        {
            return (0, SmallestCell, buttons.Count == 0 ? [] : [[.. buttons]]);
        }

        var scale = this.TryFindResource("Font.Scale", out var value) && value is double factor ? factor : 1;
        var fits = Math.Max(1, (int)(width / SmallestCell));
        var columns = Math.Min(buttons.Count, scale > LargeFont ? Math.Min(3, fits) : fits);
        var density = LayoutHelper.GetLayoutScale(this);
        var cell = Math.Floor(width * density / columns) / density;
        return (Math.Floor((width - cell * columns) / 2 * density) / density, cell, [.. buttons.Chunk(columns)]);
    }
}
