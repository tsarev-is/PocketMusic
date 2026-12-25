using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;

namespace PocketMusic.DesignSystem.Controls;

/// <summary>
/// The head of a page with a picture. On a phone the picture stands above the text; on the wide page of a computer the text and the
/// buttons stand at the right of it.
/// </summary>
internal class PictureHeading : Grid
{
    private const double Gap = 24;

    /// <summary>
    /// Creates the head.
    /// </summary>
    /// <param name="picture">
    /// The picture.
    /// </param>
    internal PictureHeading(Control picture)
    {
        ColumnDefinitions = new("Auto,*");
        RowDefinitions = new("Auto,Auto");
        this.Place(picture, 0);
        this.Place(Details, 0, 1);
        SetColumnSpan(picture, 2);
        SetColumnSpan(Details, 2);
        _alignment = picture.HorizontalAlignment;
    }

    // The place its page gave the picture: a phone keeps it.
    private readonly HorizontalAlignment _alignment;

    /// <summary>
    /// Gets what stands under the picture or beside it.
    /// </summary>
    internal StackPanel Details { get; } = new();

    /// <summary>
    /// Gets a value indicating whether the text stands beside the picture.
    /// </summary>
    internal bool IsWide { get; private set; }

    /// <summary>
    /// Tells the parts of the head how it is laid out now.
    /// </summary>
    /// <param name="wide">
    /// Whether the text stands beside the picture.
    /// </param>
    protected virtual void Arrange(bool wide)
    {
    }

    /// <inheritdoc />
    protected override Size MeasureOverride(Size availableSize)
    {
        var wide = WideLayout.IsPage(availableSize.Width);
        if (wide != IsWide)
        {
            IsWide = wide;
            SetColumnSpan(Children[0], wide ? 1 : 2);
            SetColumn(Details, wide ? 1 : 0);
            SetRow(Details, wide ? 0 : 1);
            SetColumnSpan(Details, wide ? 1 : 2);
            Details.Margin = new Thickness(wide ? Gap : 0, 0, 0, 0);
            Details.VerticalAlignment = wide ? VerticalAlignment.Center : VerticalAlignment.Stretch;
            Children[0].VerticalAlignment = VerticalAlignment.Top;
            Children[0].HorizontalAlignment = wide ? HorizontalAlignment.Left : _alignment;
            Arrange(wide);
        }

        return base.MeasureOverride(availableSize);
    }
}
