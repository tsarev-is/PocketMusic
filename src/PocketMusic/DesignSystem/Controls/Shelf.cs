using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Styling;
using PocketMusic.Resources;

namespace PocketMusic.DesignSystem.Controls;

/// <summary>
/// Displays horizontally snapping cards and expands an isolated album into a wide row.
/// </summary>
public sealed class Shelf : StackPanel
{
    private readonly StackPanel cards = new() { Orientation = Orientation.Horizontal, Spacing = 12, Margin = new Thickness(16, 0) };
    private readonly ScrollViewer scroller;

    /// <summary>
    /// Raised when the user requests the full collection.
    /// </summary>
    public event Action? AllRequested;

    /// <summary>
    /// Creates a titled shelf for the supplied cards in display order.
    /// </summary>
    public Shelf(string title, IEnumerable<Control> items)
    {
        Spacing = 12;
        var header = new Grid { ColumnDefinitions = new("*,Auto"), Margin = new(16, 0) };
        header.Place(Ui.Text(title, "Title2", 2), 0);
        header.Place(Ui.Button(Strings.All, () => AllRequested?.Invoke(), "chip"), 1);
        Children.Add(header);
        cards.Styles.Add(new Style(x => x.OfType<StackPanel>().Class("single").Child().Is<Control>())
        {
            Setters = { new Setter(HorizontalAlignmentProperty, HorizontalAlignment.Stretch) }
        });
        scroller = new ScrollViewer
        {
            Content = cards,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalSnapPointsType = SnapPointsType.Mandatory
        };
        Children.Add(scroller);
        SetItems(items);
    }

    /// <summary>
    /// Replaces the shelf content and adapts the layout to the new item count.
    /// </summary>
    public void SetItems(IEnumerable<Control> items)
    {
        if (cards.Children.Count == 1 && cards.Children[0] is AlbumCard previous) previous.SetWide(false);
        cards.Children.Clear();
        cards.Children.AddRange(items);
        IsVisible = cards.Children.Count != 0;
        bool single = cards.Children.Count == 1;
        cards.Classes.Set("single", single);
        cards.Orientation = single ? Orientation.Vertical : Orientation.Horizontal;
        scroller.HorizontalScrollBarVisibility = single ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Hidden;
        if (single && cards.Children[0] is AlbumCard album) album.SetWide(true);
    }
}
