using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Input.GestureRecognizers;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using PocketMusic.Core.Presentation;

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
        this.Role(CornerRadiusProperty, "Radius.Sheet");
        BoxShadow = BoxShadows.Parse("0 -2 16 0 #66000000");
        Padding = new(Inset, 8, Inset, 8);
        this.Role(BackgroundProperty, "Surface2");
        this.Role(OnSheetBackgroundProperty, "Surface.OnSheet");
        this.Role(OnSheetPressedBackgroundProperty, "Surface.OnSheet.Pressed");
        // Over a wide window a sheet stays a column in the middle: its rows are read and pressed without crossing the screen.
        if (!HostFeatures.Current.IsPhone)
            MaxWidth = 640;
        var layout = new Grid { RowDefinitions = new("Auto,Auto,*,Auto"), RowSpacing = 8 };
        var handle = new Border { Width = 32, Height = 4, CornerRadius = new(2), HorizontalAlignment = HorizontalAlignment.Center };
        handle.Role(BackgroundProperty, "Text.Tertiary");
        layout.Place(handle, 0);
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
