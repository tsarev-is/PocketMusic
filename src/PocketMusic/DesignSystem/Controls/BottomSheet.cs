using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Input.GestureRecognizers;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using PocketMusic.Core.Presentation;
using PocketMusic.Resources;

namespace PocketMusic.DesignSystem.Controls;

/// <summary>
/// Arranges a sheet header, scrollable content and an optional fixed footer.
/// </summary>
public sealed class BottomSheet : Border
{
    private static readonly StyledProperty<IBrush?> OnSheetBackgroundProperty =
        AvaloniaProperty.Register<BottomSheet, IBrush?>("OnSheetBackground");
    private static readonly StyledProperty<IBrush?> OnSheetPressedBackgroundProperty =
        AvaloniaProperty.Register<BottomSheet, IBrush?>("OnSheetPressedBackground");

    /// <summary>
    /// The space between the sides of a sheet and its content.
    /// </summary>
    internal const double Inset = 16;

    internal Control Header { get; }
    internal bool FullHeight { get; init; }

    /// <summary>
    /// Gets the scrollable body between the header and optional footer.
    /// </summary>
    public ScrollViewer Body { get; }

    /// <summary>
    /// Gets the fixed footer, if the sheet has one.
    /// </summary>
    public Control? Footer { get; }

    /// <summary>
    /// Raised when a downward sheet gesture requests dismissal.
    /// </summary>
    public event Action? DismissRequested;
    internal DownwardSwipe Swipe { get; }
    private double _dismissOffset;

    internal double TakeDismissOffset()
    {
        var offset = _dismissOffset;
        _dismissOffset = 0;
        return offset;
    }

    /// <summary>
    /// Leaves the current pointer sequence to the content: a drag inside the body that is not a swipe of the sheet.
    /// </summary>
    public void CancelDismissGesture() => Swipe.Cancel();

    /// <summary>
    /// Creates the sheet with a focusable heading and optional fixed footer.
    /// </summary>
    public BottomSheet(Control header, Control body, Control? footer = null)
    {
        Header = header;
        Header.Focusable = true;
        VerticalAlignment = VerticalAlignment.Bottom;
        _corners = this.Bind(CornerRadiusProperty, this.GetResourceObservable("Radius.Sheet"));
        BoxShadow = BoxShadows.Parse("0 -2 16 0 #66000000");
        Padding = new(Inset, 8, Inset, 8);
        this.Role(BackgroundProperty, "Surface2");
        this.Role(OnSheetBackgroundProperty, "Surface.OnSheet");
        this.Role(OnSheetPressedBackgroundProperty, "Surface.OnSheet.Pressed");
        // Over a wide window a sheet stays a column in the middle: its rows are read and pressed without crossing the screen.
        if (!HostFeatures.Current.IsPhone)
            MaxWidth = 640;
        var layout = new Grid { RowDefinitions = new("Auto,Auto,*,Auto"), RowSpacing = 8 };
        _handle.Role(BackgroundProperty, "Text.Tertiary");
        layout.Place(_handle, 0);
        layout.Place(header, 0, 1);

        // The body reaches the sides of the sheet: the press fill of its rows does too, and the scroll indicator stays clear of them.
        Body = new ScrollViewer { Content = body, Margin = new(-Inset, 0), Padding = new(Inset, 0) };
        layout.Place(Body, 0, 2);
        if (footer != null) layout.Place(footer, 0, 3);
        Footer = footer;
        Child = layout;
        KeyboardNavigation.SetTabNavigation(this, KeyboardNavigationMode.Cycle);
        Swipe = new DownwardSwipe(this, e =>
        {
            // A window in the middle and a menu at the pointer have no edge to be swept to.
            if (IsFloating) return false;
            var point = e.GetPosition(layout);
            var inBody = e.Source is Visual v && (v == Body || Body.IsVisualAncestorOf(v));
            return point.Y <= header.Bounds.Bottom || (inBody && Body.Offset.Y <= 0);
        });
        Swipe.Committed += offset =>
        {
            _dismissOffset = offset;
            DismissRequested?.Invoke();
        };

        // Let the tunnel handler decide at 16 dp before the scroller captures a touch on the same move.
        Body.TemplateApplied += (_, e) =>
        {
            if (e.NameScope.Find<ScrollContentPresenter>("PART_ContentPresenter") is not { } presenter) return;
            foreach (var recognizer in presenter.GestureRecognizers.OfType<ScrollGestureRecognizer>())
                recognizer.ScrollStartDistance = SwipeDirectionLock.Distance;
        };
    }

    /// <summary>
    /// Gets how the sheet is shown over the wide window of a computer; everywhere else it comes from the bottom edge.
    /// </summary>
    internal SheetKind Kind { get; init; }

    /// <summary>
    /// Gets or sets a value indicating whether what the menu is about is in sight beside it, so that a menu at the pointer has no heading.
    /// </summary>
    internal bool IsBesideItsSubject { get; set; }

    /// <summary>
    /// Gets a value indicating whether the sheet is a menu, a window or a panel now, not a sheet at the bottom edge.
    /// </summary>
    internal bool IsFloating { get; private set; }

    /// <summary>
    /// Takes the look of a menu, a window or a panel of a computer.
    /// </summary>
    internal void Float()
    {
        IsFloating = true;
        _handle.IsVisible = false;
        _corners.Dispose();
        var menu = Kind == SheetKind.Menu;
        CornerRadius = new CornerRadius(Kind == SheetKind.Panel ? 0 : menu ? 8 : 16);
        BoxShadow = Kind == SheetKind.Panel ? default : BoxShadows.Parse("0 8 32 0 #80000000");
        this.Role(BorderBrushProperty, "Line.Divider");
        BorderThickness = Kind == SheetKind.Panel ? new Thickness(1, 0, 0, 0) : new Thickness(1);
        var layout = (Grid)Child!;
        layout.RowSpacing = menu ? 4 : 12;
        // A pointer needs less room than a finger: more of a list is seen at once.
        foreach (var row in Body.GetLogicalDescendants().OfType<ItemSurface>().Where(row => row.MinHeight == SheetRowHeight))
        {
            row.MinHeight = menu ? 36 : 44;
            row.Padding = new Thickness(Inset, menu ? 2 : 4);
        }

        if (menu)
        {
            if (IsBesideItsSubject)
            {
                // Whoever does not see the row hears what the menu is about from the menu itself.
                Header.IsVisible = false;
                Focusable = true;
                AutomationProperties.SetName(this, AutomationProperties.GetName(Header)
                    ?? Header.GetLogicalDescendants().Prepend(Header).OfType<TextBlock>().FirstOrDefault()?.Text);
            }
            else
            {
                CompactHeader();
            }

            return;
        }

        // Esc and a press beside the window close it too, but not everyone tries them.
        var close = Ui.IconButton(Icons.Close, Strings.Dismiss, () => DismissRequested?.Invoke());
        close.Name = "SheetClose";
        close.HorizontalAlignment = HorizontalAlignment.Right;
        close.VerticalAlignment = VerticalAlignment.Top;
        close.Margin = new Thickness(0, -8, -8, -8);
        Header.Margin = new Thickness(Header.Margin.Left, Header.Margin.Top, Header.Margin.Right + 44, Header.Margin.Bottom);
        layout.Place(close, 0, 1);
    }

    // The menu stands beside what it is about: its name is enough, the picture is in sight.
    private void CompactHeader()
    {
        foreach (var picture in Header.GetLogicalDescendants().OfType<Artwork>())
            picture.IsVisible = false;
        foreach (var text in Header.GetLogicalDescendants().Prepend(Header).OfType<TextBlock>())
        {
            text.Classes.RemoveAll(text.Classes.Where(name => name.StartsWith("Text", StringComparison.Ordinal)).ToList());
            text.Classes.Add("TextCaption");
            text.MaxLines = 1;
            text.TextWrapping = TextWrapping.NoWrap;
            text.Role(TextBlock.ForegroundProperty, "Text.Secondary");
        }
    }

    private const double SheetRowHeight = 56;

    private readonly IDisposable _corners;

    private readonly Border _handle = new() { Width = 32, Height = 4, CornerRadius = new(2), HorizontalAlignment = HorizontalAlignment.Center };

    /// <inheritdoc />
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.NewValue is not IBrush brush) return;
        if (change.Property == OnSheetBackgroundProperty)
        {
            Resources["ChipBackground"] = brush;
            Resources["SecondaryButtonBackground"] = brush;
        }
        else if (change.Property == OnSheetPressedBackgroundProperty)
        {
            Resources["ChipAndSecondaryPressedBackground"] = brush;
        }
    }
}
