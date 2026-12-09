using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace PocketMusic.DesignSystem.Controls;

/// <summary>
/// Arranges a sheet header, scrollable content and an optional fixed footer.
/// </summary>
public sealed class BottomSheet : Border
{
    internal Control Header { get; }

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
    private Point? dragStart;

    /// <summary>
    /// Leaves the current pointer sequence to the content: a drag inside the body that is not a swipe of the sheet.
    /// </summary>
    public void CancelDismissGesture() => dragStart = null;

    /// <summary>
    /// Creates the sheet with a focusable heading and optional fixed footer.
    /// </summary>
    public BottomSheet(Control header, Control body, Control? footer = null)
    {
        Header = header;
        Header.Focusable = true;
        VerticalAlignment = VerticalAlignment.Bottom;
        CornerRadius = new(24, 24, 0, 0);
        BoxShadow = BoxShadows.Parse("0 -2 16 0 #66000000");
        Padding = new(16, 8, 16, 8);
        this.Role(BackgroundProperty, "Surface2");
        var layout = new Grid { RowDefinitions = new("Auto,Auto,*,Auto"), RowSpacing = 8 };
        var handle = new Border { Width = 32, Height = 4, CornerRadius = new(2), HorizontalAlignment = HorizontalAlignment.Center };
        handle.Role(BackgroundProperty, "Text.Tertiary");
        layout.Place(handle, 0);
        layout.Place(header, 0, 1);
        Body = new ScrollViewer { Content = body };
        layout.Place(Body, 0, 2);
        if (footer != null) layout.Place(footer, 0, 3);
        Footer = footer;
        Child = layout;
        KeyboardNavigation.SetTabNavigation(this, KeyboardNavigationMode.Cycle);
        AddHandler(PointerPressedEvent, (_, e) =>
        {
            bool inBody = e.Source is Visual v && (v == Body || Body.IsVisualAncestorOf(v));
            bool inHeader = e.GetPosition(layout).Y <= header.Bounds.Bottom;
            dragStart = inHeader || (inBody && Body.Offset.Y <= 0) ? e.GetPosition(this) : null;
        }, RoutingStrategies.Tunnel);
        AddHandler(PointerMovedEvent, (_, e) =>
        {
            if (dragStart is not { } start) return;
            Vector offset = e.GetPosition(this) - start;
            if (offset.Y < -8 || Math.Abs(offset.X) > 24) dragStart = null;
            else if (offset.Y > 48 && offset.Y >= 2 * Math.Abs(offset.X))
            {
                dragStart = null;
                e.Handled = true;
                DismissRequested?.Invoke();
            }
        }, RoutingStrategies.Tunnel);
        AddHandler(PointerReleasedEvent, (_, _) => dragStart = null, RoutingStrategies.Tunnel);
    }
}
