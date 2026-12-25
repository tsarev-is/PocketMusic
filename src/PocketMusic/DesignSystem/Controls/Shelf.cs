using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Styling;
using PocketMusic.Resources;

namespace PocketMusic.DesignSystem.Controls;

/// <summary>
/// Displays horizontally snapping cards and expands an isolated album into a wide row.
/// </summary>
public sealed class Shelf : StackPanel
{
    private readonly CardRow cards = new() { Orientation = Orientation.Horizontal, Spacing = 12, Margin = new Thickness(16, 0) };
    private readonly ScrollViewer scroller;
    private readonly Button all;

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
        var header = new Grid { MinHeight = 48, ColumnDefinitions = new("*,Auto,Auto"), Margin = new(16, 0) };
        var heading = Ui.Paragraph(title, "Title2");
        Avalonia.Automation.AutomationProperties.SetHeadingLevel(heading, 2);
        header.Place(heading, 0);
        all = Ui.Button(Strings.All, () => AllRequested?.Invoke(), "chip");
        header.Place(all, 2);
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
        scroller.ScrollChanged += (_, e) =>
        {
            // The last snap point depends on the width of the screen, which is known only after the cards were arranged.
            if (e.ExtentDelta.X != 0 || e.ViewportDelta.X != 0)
                cards.End = Math.Max(0, scroller.Extent.Width - scroller.Viewport.Width);
            ShowSteps();
        };
        Children.Add(scroller);
        if (!HostFeatures.Current.IsPhone)
        {
            // A mouse cannot sweep a shelf aside.
            left = Ui.IconButton(Icons.ChevronLeft, Strings.Shelf_Back, () => Step(-1));
            right = Ui.IconButton(Icons.ChevronRight, Strings.Shelf_Forward, () => Step(1));
            left.Name = "ShelfBack";
            right.Name = "ShelfForward";
            header.Place(steps = new StackPanel { Orientation = Orientation.Horizontal, IsVisible = false, Children = { left, right } }, 1);
        }

        SetItems(items);
    }

    private readonly Button? left, right;
    private readonly StackPanel? steps;

    // Nearly a whole view of cards: the last one in sight becomes the first.
    private void Step(int direction)
    {
        var end = Math.Max(0, scroller.Extent.Width - scroller.Viewport.Width);
        scroller.Offset = scroller.Offset.WithX(Math.Clamp(scroller.Offset.X + direction * Math.Max(160, scroller.Viewport.Width - 168), 0, end));
    }

    private void ShowSteps()
    {
        if (steps is null) return;
        var end = scroller.Extent.Width - scroller.Viewport.Width;
        steps.IsVisible = end > 1;
        left!.IsEnabled = scroller.Offset.X > 1;
        right!.IsEnabled = scroller.Offset.X < end - 1;
    }

    internal void ConfigureCards(double gap, bool showAll)
    {
        cards.Spacing = gap;
        all.IsVisible = showAll;
    }

    internal void SetActionEnabled(bool enabled) => all.IsEnabled = enabled;

    /// <summary>
    /// Replaces the shelf content and adapts the layout to the new item count. A card that is already here stays in the tree: a card that
    /// leaves it and comes back loses its cover for a moment.
    /// </summary>
    public void SetItems(IEnumerable<Control> items)
    {
        if (cards.Children.Count == 1 && cards.Children[0] is AlbumCard previous) previous.SetWide(false);
        cards.SetChildren(items.ToList());
        IsVisible = cards.Children.Count != 0;
        // On a computer one card stays a card: stretched over the page it would be a bar.
        bool single = cards.Children.Count == 1 && HostFeatures.Current.IsPhone;
        cards.Classes.Set("single", single);
        cards.Orientation = single ? Orientation.Vertical : Orientation.Horizontal;
        scroller.HorizontalScrollBarVisibility = single ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Hidden;
        if (single && cards.Children[0] is AlbumCard album) album.SetWide(true);
    }

    /// <summary>
    /// The cards: the shelf stops at the left edge of each, and at its end. A plain <see cref="StackPanel"/> has no stop at the end, and a shelf
    /// scrolled to the last card goes back to the card before.
    /// </summary>
    private sealed class CardRow : StackPanel, IScrollSnapPointsInfo
    {
        private double _end;

        protected override Type StyleKeyOverride => typeof(StackPanel);

        /// <summary>
        /// The farthest the shelf scrolls.
        /// </summary>
        internal double End
        {
            get => _end;
            set
            {
                if (_end == value)
                    return;
                _end = value;
                RaiseEvent(new RoutedEventArgs(HorizontalSnapPointsChangedEvent));
            }
        }

        IReadOnlyList<double> IScrollSnapPointsInfo.GetIrregularSnapPoints(Orientation orientation, SnapPointsAlignment snapPointsAlignment)
        {
            var points = GetIrregularSnapPoints(orientation, snapPointsAlignment);
            return orientation == Orientation.Horizontal && points.Count != 0 ? [.. points.Where(point => point < End), End] : points;
        }
    }
}
