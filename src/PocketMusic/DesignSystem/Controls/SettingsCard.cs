using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace PocketMusic.DesignSystem.Controls;

/// <summary>
/// A rounded surface with a group of <see cref="SettingsRow"/>: the rows get their side insets from it, thin lines separate the visible
/// ones, and their press fill ends at the rounded sides.
/// </summary>
public sealed class SettingsCard : Border
{
    /// <summary>
    /// The side inset of the content of a card.
    /// </summary>
    public const double Inset = 16;

    private readonly Rows _rows = new();

    /// <summary>
    /// Creates a card.
    /// </summary>
    /// <param name="rows">
    /// The rows from top to bottom; a row may also be a panel with rows of its own.
    /// </param>
    public SettingsCard(params Control[] rows)
    {
        this.Role(BackgroundProperty, "Surface.Card");
        this.Role(CornerRadiusProperty, "Radius.Hero");
        ClipToBounds = true;
        SetValue(SettingsRow.InsetProperty, Inset);
        var lines = new Lines(_rows);
        _rows.Arranged += lines.InvalidateVisual;
        _rows.Children.AddRange(rows);
        Child = new Panel { Children = { _rows, lines } };
    }

    /// <summary>
    /// Gets the rows of the card.
    /// </summary>
    public Avalonia.Controls.Controls Children => _rows.Children;

    private sealed class Rows : StackPanel
    {
        internal event Action? Arranged;

        protected override Size ArrangeOverride(Size finalSize)
        {
            var size = base.ArrangeOverride(finalSize);
            Arranged?.Invoke();
            return size;
        }
    }

    private sealed class Lines : Control
    {
        private static readonly StyledProperty<IBrush?> LineProperty = AvaloniaProperty.Register<Lines, IBrush?>("Line");
        private readonly Panel _rows;

        static Lines() => AffectsRender<Lines>(LineProperty);

        internal Lines(Panel rows)
        {
            _rows = rows;
            IsHitTestVisible = false;
            this.Role(LineProperty, "Line.Divider");
        }

        public override void Render(DrawingContext context)
        {
            if (GetValue(LineProperty) is not { } line)
                return;
            var first = true;
            Draw(_rows, 0);

            void Draw(Panel panel, double top)
            {
                foreach (var child in panel.Children)
                {
                    if (!child.IsVisible || child.Bounds.Height <= 0)
                        continue;
                    var y = top + child.Bounds.Top;
                    if (child is StackPanel nested)
                    {
                        Draw(nested, y);
                        continue;
                    }
                    // A progress bar or a note belongs to the row above it.
                    if (!first && child is SettingsRow)
                        context.FillRectangle(line, new Rect(0, y, Bounds.Width, 1));
                    first = false;
                }
            }
        }
    }
}
