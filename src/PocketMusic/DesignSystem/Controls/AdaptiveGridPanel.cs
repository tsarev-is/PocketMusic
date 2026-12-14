using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;

namespace PocketMusic.DesignSystem.Controls;

/// <summary>
/// Arranges cards of one width and reflows them when width or font scale changes. The cards of one line are equally high; a line is as high
/// as its tallest card, so a card with more text leaves no empty room under the others.
/// </summary>
public sealed class AdaptiveGridPanel : UniformGrid
{
    private static readonly StyledProperty<double> FontScaleProperty =
        AvaloniaProperty.Register<AdaptiveGridPanel, double>("FontScale", 1);

    /// <summary>
    /// Creates a grid bound to the current font scale.
    /// </summary>
    public AdaptiveGridPanel()
    {
        Columns = AdaptiveGrid.Columns(Bounds.Width, GetValue(FontScaleProperty));
        this.Role(FontScaleProperty, "Font.Scale");
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var columns = Math.Max(1, Columns);
        var width = double.IsInfinity(availableSize.Width) ? double.PositiveInfinity : Math.Max(0, (availableSize.Width - (columns - 1) * ColumnSpacing) / columns);
        double widest = 0, height = 0;
        foreach (var line in Lines(columns))
        {
            foreach (var card in line)
            {
                card.Measure(new Size(width, double.PositiveInfinity));
                widest = Math.Max(widest, card.DesiredSize.Width);
            }

            height += line.Max(card => card.DesiredSize.Height) + RowSpacing;
        }

        return new Size(double.IsInfinity(width) ? widest * columns + (columns - 1) * ColumnSpacing : availableSize.Width, Math.Max(0, height - RowSpacing));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var columns = Math.Max(1, Columns);
        var width = Math.Max(0, (finalSize.Width - (columns - 1) * ColumnSpacing) / columns);
        double top = 0;
        foreach (var line in Lines(columns))
        {
            var height = line.Max(card => card.DesiredSize.Height);
            for (var column = 0; column < line.Length; column++)
                line[column].Arrange(new Rect(column * (width + ColumnSpacing), top, width, height));
            top += height + RowSpacing;
        }

        return finalSize;
    }

    private IEnumerable<Control[]> Lines(int columns) => Children.Where(card => card.IsVisible).Chunk(columns);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == BoundsProperty || change.Property == FontScaleProperty)
            SetCurrentValue(ColumnsProperty, AdaptiveGrid.Columns(Bounds.Width, GetValue(FontScaleProperty)));
    }
}
