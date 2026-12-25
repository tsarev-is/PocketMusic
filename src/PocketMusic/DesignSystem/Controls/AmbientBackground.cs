using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PocketMusic.Core.Presentation.Color;

namespace PocketMusic.DesignSystem.Controls;

/// <summary>
/// Paints the backdrop of the window: soft colors of a cover at the top that stay in place while the content scrolls. A header that covers
/// scrolled content paints its own piece of the same picture. The control takes no room in the layout.
/// </summary>
internal sealed class AmbientBackground : Panel
{
    /// <summary>
    /// The colors a page gives the backdrop while it is on top.
    /// </summary>
    internal static readonly AttachedProperty<ArtworkPalette?> PageColorsProperty =
        AvaloniaProperty.RegisterAttached<AmbientBackground, Control, ArtworkPalette?>("PageColors");

    private readonly AmbientColors? _colors;
    private readonly Control? _origin;
    private readonly Image _previous = Layer(), _current = Layer();
    private int _version;
    private Point _arrangedAt;

    /// <summary>
    /// Creates the backdrop.
    /// </summary>
    /// <param name="colors">
    /// The colors, or <see langword="null"/> without a theme service: nothing is painted.
    /// </param>
    /// <param name="origin">
    /// The page a header lies at the top of: the piece is cut where that page stands in the window; <see langword="null"/> for the whole window.
    /// </param>
    internal AmbientBackground(AmbientColors? colors, Control? origin = null)
    {
        _colors = colors;
        _origin = origin;
        Name = "AmbientBackground";
        IsHitTestVisible = false;
        AutomationProperties.SetAccessibilityView(this, AccessibilityView.Raw);
        Children.AddRange([_previous, _current]);
    }

    /// <summary>
    /// Gets the picture on top, for tests.
    /// </summary>
    internal IImage? Picture => _current.Source;

    /// <inheritdoc />
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_colors is not null)
        {
            _colors.Changed += Show;
            Show(false);
        }

        // The tabs of a window move to its side and back when it is resized; a page of the phone stays where it is.
        if (_origin is not null && !HostFeatures.Current.IsPhone)
        {
            LayoutUpdated += FollowPage;
        }
    }

    /// <inheritdoc />
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_colors is not null)
        {
            _colors.Changed -= Show;
        }

        LayoutUpdated -= FollowPage;
        _version++;
        Replace(_previous, null);
        Replace(_current, null);
        base.OnDetachedFromVisualTree(e);
    }

    /// <inheritdoc />
    protected override Size MeasureOverride(Size availableSize)
    {
        foreach (var layer in Children)
        {
            layer.Measure(Size.Infinity);
        }

        return default;
    }

    /// <inheritdoc />
    protected override Size ArrangeOverride(Size finalSize)
    {
        var window = TopLevel.GetTopLevel(this);
        var size = window?.ClientSize ?? finalSize;
        var at = window is not null && _origin?.TranslatePoint(default, window) is { } point ? point : default;
        _arrangedAt = PlaceOfPage();
        var place = new Rect(-at.X, -at.Y, size.Width, size.Height * AmbientBackdrop.HeightShare);
        _previous.Arrange(place);
        _current.Arrange(place);
        return finalSize;
    }

    // A header is arranged before the page it belongs to gets its new place.
    private void FollowPage(object? sender, EventArgs e)
    {
        if (PlaceOfPage() != _arrangedAt)
        {
            InvalidateArrange();
        }
    }

    // The place in the layout alone: a page that slides in does not count as moved.
    private Point PlaceOfPage()
    {
        var place = default(Point);
        for (Visual? visual = _origin; visual is not null; visual = visual.GetVisualParent())
        {
            place += visual.Bounds.Position;
        }

        return place;
    }

    private void Show(bool animate)
    {
        var version = ++_version;
        var fade = animate && Ui.Animations && IsEffectivelyVisible;
        Replace(_previous, null);
        if (fade)
        {
            // Both pictures are opaque: the old one stays under the new one until that has come in.
            (_previous.Source, _current.Source) = (_current.Source, null);
        }

        Replace(_current, _colors!.CreatePicture());
        InvalidateArrange();
        if (!fade)
        {
            return;
        }

        Motion.Motion.Animate(_current, "Opacity", Motion.Motion.Long, 0, 1);
        DispatcherTimer.RunOnce(() =>
        {
            if (version == _version)
            {
                Replace(_previous, null);
            }
        }, Motion.Motion.Long + TimeSpan.FromMilliseconds(50));
    }

    private static Image Layer()
    {
        var layer = new Image { Stretch = Stretch.Fill };
        RenderOptions.SetBitmapInterpolationMode(layer, BitmapInterpolationMode.LowQuality);
        return layer;
    }

    private static void Replace(Image layer, Bitmap? picture)
    {
        var old = layer.Source as Bitmap;
        layer.Source = picture;
        old?.Dispose();
    }
}
