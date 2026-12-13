using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using PocketMusic.DesignSystem.Controls;

namespace PocketMusic.DesignSystem.Motion;

/// <summary>
/// A single artwork slot above both pages. Geometry is measured before either page moves.
/// The arc and the size are functions of the same progress in both directions.
/// </summary>
internal sealed class SharedElementTransition : IDisposable
{
    private readonly Canvas _overlay;
    private readonly Control _first;
    private readonly Control _second;
    private readonly Rect _from;
    private readonly Rect _to;
    private readonly double _smallRadius;
    private readonly Artwork _image;
    private readonly MatrixTransform _transform = new();
    private readonly IDisposable? _lease;

    internal SharedElementTransition(Canvas overlay, Artwork small, Artwork large, Control largeHost,
        IImage? source, IDisposable? lease)
    {
        _overlay = overlay;
        _first = small;
        _second = largeHost;
        _lease = lease;
        _from = new Rect(small.TranslatePoint(default, overlay) ?? default, small.Bounds.Size);
        _to = new Rect(large.TranslatePoint(default, overlay) ?? default, large.Bounds.Size);
        _smallRadius = small.CornerRadius.TopLeft;
        _image = new Artwork(Math.Max(1, _to.Width), 16)
        {
            Name = "SharedCover",
            Source = source ?? small.Source ?? small.FallbackSource,
            RenderTransformOrigin = RelativePoint.TopLeft,
            RenderTransform = _transform,
        };
        AutomationProperties.SetAccessibilityView(_image, AccessibilityView.Raw);
        _first.Opacity = _second.Opacity = 0;
        overlay.Children.Add(_image);
    }

    private Rect Frame(double progress)
    {
        var side = _from.Width + (_to.Width - _from.Width) * progress;
        var lift = Math.Min(80, Math.Abs(_from.Center.Y - _to.Center.Y) / 4);
        var position = _from.Position + (_to.Position - _from.Position) * progress
            - new Vector(0, 2 * lift * progress * (1 - progress));
        return new Rect(position, new Size(side, side));
    }

    internal void Follow(double progress)
    {
        var frame = Frame(progress);
        var scale = frame.Width / _image.Width;
        _transform.Matrix = Matrix.CreateScale(scale, scale) * Matrix.CreateTranslation(frame.X, frame.Y);
        _image.CornerRadius = new CornerRadius(Radius(progress));
    }

    // Scale changes the clip as well. Compensate in local coordinates so the displayed radius
    // interpolates between the actual two corners even on a partial return.
    private double Radius(double progress) =>
        (_smallRadius + (16 - _smallRadius) * progress) * _image.Width / Math.Max(1, Frame(progress).Width);

    private sealed class RadiusEasing(Func<double, double> radius, double start, double end) : Easing
    {
        public override double Ease(double progress) => (radius(progress) - start) / (end - start);
    }

    internal void Animate(TimeSpan duration, Func<double, double> progress)
    {
        _transform.Matrix = Matrix.Identity;
        var start = Radius(progress(0));
        var end = Radius(progress(1));
        _image.CornerRadius = new CornerRadius(start);
        if (Math.Abs(end - start) > .01)
        {
            _image.Transitions = [new CornerRadiusTransition
            {
                Property = Border.CornerRadiusProperty,
                Duration = duration,
                Easing = new RadiusEasing(t => Radius(progress(t)), start, end),
            }];
            _image.CornerRadius = new CornerRadius(end);
        }
        _image.UpdateLayout();
        Motion.AnimatePath(_image, "Offset", duration, t =>
        {
            var frame = Frame(progress(t));
            return new Vector3D(frame.X, frame.Y, 0);
        });
        Motion.AnimatePath(_image, "Scale", duration, t =>
        {
            var scale = Frame(progress(t)).Width / _image.Width;
            return new Vector3D(scale, scale, 1);
        });
    }

    public void Dispose()
    {
        _overlay.Children.Remove(_image);
        _first.Opacity = _second.Opacity = 1;
        _lease?.Dispose();
    }
}
