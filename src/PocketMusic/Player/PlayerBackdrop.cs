using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Presentation;
using PocketMusic.Core.Presentation.Color;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using MotionTimes = PocketMusic.DesignSystem.Motion.Motion;

namespace PocketMusic.Player;

/// <summary>
/// The background of «Сейчас играет»: the blurred cover, or the gradient of an album without one. It owns the blurred pictures and releases
/// each of them once it is out of sight.
/// </summary>
internal sealed class PlayerBackdrop : Panel
{
    private static readonly Color Dark = Color.FromRgb(11, 12, 15);

    // The layers stay in place; only their content moves from the current layer to the previous one.
    private readonly Layer _previous = new(), _current = new("NowPlayingBackground", "NowPlayingBackdrop");
    private int _request;
    private IDisposable? _fade;

    /// <summary>
    /// Creates an empty background.
    /// </summary>
    internal PlayerBackdrop()
    {
        IsHitTestVisible = false;
        Children.AddRange([_previous.Face, _current.Face]);
    }

    /// <summary>
    /// Gets the duration of the last animated change.
    /// </summary>
    internal TimeSpan? LastTransition { get; private set; }

    /// <summary>
    /// Follows the cover.
    /// </summary>
    /// <param name="cover">
    /// The cover, or <see langword="null"/> for the gradient.
    /// </param>
    /// <param name="album">
    /// The colour of the gradient.
    /// </param>
    /// <param name="animate">
    /// Whether the change is animated.
    /// </param>
    internal async void Show(CoverImage? cover, Rgb album, bool animate)
    {
        var request = ++_request;
        Bitmap? blurred = null;
        if (cover?.Bitmap is { } bitmap)
        {
            using var lease = cover.Retain();
            try
            {
                blurred = await Task.Run(() => BackgroundCache.BlurThumbnail(bitmap));
            }
            catch (Exception error) when (error is InvalidOperationException or ArgumentException or NotSupportedException)
            {
                Ui.Service<ILoggerFactory>()?.CreateLogger<PlayerBackdrop>().LogWarning(error, "Could not blur the playing cover.");
            }

            if (request != _request)
            {
                blurred?.Dispose();
                return;
            }
        }

        _fade?.Dispose();
        _previous.Take(_current);
        _current.Show(blurred, blurred is null ? Gradient(Color.FromUInt32(0xff000000 | album.Packed), Dark) : null);
        if (!animate)
        {
            _previous.Clear();
            return;
        }

        // The previous layer only shows through while the new one fades in; then it lets go of the old cover.
        LastTransition = MotionTimes.Long;
        MotionTimes.Animate(_current.Face, "Opacity", MotionTimes.Long, 0, 1);
        _fade = DispatcherTimer.RunOnce(_previous.Clear, MotionTimes.Long);
    }

    /// <inheritdoc />
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _request++;
        _fade?.Dispose();
        _previous.Clear();
        _current.Clear();
    }

    private static LinearGradientBrush Gradient(Color top, Color bottom) => new()
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
        GradientStops = [new GradientStop(top, 0), new GradientStop(bottom, 1)],
    };

    private sealed class Layer
    {
        private readonly Image _image;
        private readonly Border _scrim = new() { IsVisible = false, Background = Gradient(Color.FromArgb(160, 0, 0, 0), Color.FromArgb(230, 0, 0, 0)) };

        internal Layer(string? name = null, string? imageName = null)
        {
            _image = new Image { Name = imageName, Stretch = Stretch.UniformToFill };
            Face = new Border { Name = name, IsHitTestVisible = false, Child = new Grid { Children = { _image, _scrim } } };
            AutomationProperties.SetAccessibilityView(Face, AccessibilityView.Raw);
        }

        internal Border Face { get; }

        internal void Show(Bitmap? picture, IBrush? background)
        {
            _image.Source = picture;
            _scrim.IsVisible = picture is not null;
            Face.Background = background;
        }

        internal void Take(Layer other)
        {
            Clear();
            Show(other._image.Source as Bitmap, other.Face.Background);
        }

        internal void Clear()
        {
            (_image.Source as Bitmap)?.Dispose();
            Show(null, null);
        }
    }
}
