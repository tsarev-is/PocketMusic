#if DEBUG
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using PocketMusic.Core.Presentation;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Resources;
using PocketMusic.Texts;

namespace PocketMusic.DesignSystem.Gallery;

/// <summary>
/// Compares the same cover flight alone, over a blurred snapshot and over a cached thumbnail.
/// </summary>
internal sealed class SheetProbe : Grid
{
    internal const int Cycles = 20;
    private static string[] Labels => [Strings.Gallery_ProbeCover, Strings.Gallery_ProbeBlur, Strings.Gallery_ProbeReady];
    private readonly StackPanel _content = new() { IsHitTestVisible = false };
    private readonly Image _background = new() { Stretch = Stretch.UniformToFill };
    private readonly Artwork _cover = new(312, 16);
    private readonly Canvas _stage = new();
    private readonly TextBlock _result = Ui.Text("", "Caption", 4);
    private readonly Button _start;
    private Bitmap? _blurred;

    internal SheetProbe()
    {
        _content.Role(BackgroundProperty, "Bg.Base");
        _content.Children.Add(Ui.Text(Strings.Gallery_Tracks, "Title2"));
        foreach (var title in new[] { "Karma Police", "Paranoid Android", "Lucky", "Let Down", "Airbag", "No Surprises" })
        {
            _content.Children.Add(new TrackRow
            {
                Model = new TrackRowModel(title, "Radiohead", "OK Computer", TimeSpan.FromMinutes(4))
            });
        }
        _stage.Children.Add(_cover);
        Children.AddRange([_content, _background, _stage]);
        _start = Ui.Button(Strings.Gallery_ProbeStart, Run, "primary");
        Children.Add(new StackPanel
        {
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Bottom,
            Children = { _result, _start }
        });
        ClipToBounds = true;
        DetachedFromVisualTree += (_, _) =>
        {
            Variant(0);
            _blurred?.Dispose();
            _blurred = null;
        };
    }

    internal async Task PrepareAsync()
    {
        _cover.Source = await PlaceholderImages.GetAsync(PlaceholderArt.CoverBlue, PlaceholderImages.FullPixels);
        using var cache = new BackgroundCache();
        var frame = await cache.LoadAsync("S4", () => PlaceholderImages.Open(PlaceholderArt.CoverBlue));
        if (this.IsAttachedToVisualTree()) _blurred = new Bitmap(new MemoryStream(frame.Png));
    }

    internal void Variant(int index)
    {
        var previous = _background.Source as RenderTargetBitmap;
        _background.Source = index switch { 0 => null, 1 => CaptureContent(), _ => _blurred };
        previous?.Dispose();
        _background.Effect = index == 1 ? new BlurEffect { Radius = 48 } : null;
    }

    private RenderTargetBitmap CaptureContent()
    {
        // Capture the laid-out list once, excluding the moving cover and the probe controls.
        var scale = TopLevel.GetTopLevel(this)!.RenderScaling;
        var snapshot = new RenderTargetBitmap(PixelSize.FromSize(_content.Bounds.Size, scale), new Vector(96, 96) * scale);
        snapshot.Render(_content);
        return snapshot;
    }

    internal void Sample(double progress)
    {
        var side = 44 + 268 * progress;
        var x = 16 + (Bounds.Width / 2 - 172) * progress;
        var y = (Bounds.Height - 144) * (1 - progress) + 60 * progress - 160 * progress * (1 - progress);
        _cover.RenderTransformOrigin = RelativePoint.TopLeft;
        _cover.RenderTransform = new MatrixTransform(Matrix.CreateScale(side / 312, side / 312) * Matrix.CreateTranslation(x, y));
        _background.Opacity = progress;
    }

    internal static double P95(List<double> frames) => frames.Order().ElementAt((int)Math.Ceiling(.95 * frames.Count) - 1);

    private async void Run()
    {
        _start.IsEnabled = false;
        _result.Text = "";
        if (_blurred == null) await PrepareAsync();
        if (TopLevel.GetTopLevel(this) is not { } top) return;
        var variant = 0;
        var elapsed = 0d;
        TimeSpan? previous = null;
        List<double> samples = [];
        Variant(variant);
        top.RequestAnimationFrame(Frame);

        void Frame(TimeSpan now)
        {
            if (!this.IsAttachedToVisualTree()) return;
            if (previous is { } last)
            {
                var ms = (now - last).TotalMilliseconds;
                samples.Add(ms);
                elapsed += ms;
            }
            previous = now;
            var phase = elapsed % 700;
            Sample(phase < 400 ? phase / 400 : (700 - phase) / 300);
            if (elapsed >= Cycles * 700)
            {
                _result.Text += Loc.Format(Strings.Gallery_ProbeResult, Labels[variant], P95(samples)) + "\n";
                if (++variant == Labels.Length)
                {
                    _start.IsEnabled = true;
                    Sample(0);
                    return;
                }
                samples.Clear();
                previous = null;
                elapsed = 0;
                Variant(variant);
            }
            top.RequestAnimationFrame(Frame);
        }
    }
}
#endif
