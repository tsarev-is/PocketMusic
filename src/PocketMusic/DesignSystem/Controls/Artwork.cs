using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using PocketMusic.Core.Presentation;

namespace PocketMusic.DesignSystem.Controls;

/// <summary>
/// Reserves space for an image and shows the placeholder picture (or, without one, a music glyph) until a source is available.
/// </summary>
public sealed class Artwork : Border
{
    private readonly Image image = new() { Stretch = Stretch.UniformToFill };
    private readonly Image fallbackImage = new() { Name = "ArtworkFallback", Stretch = Stretch.UniformToFill, IsVisible = false };
    private int fallbackVersion;

    /// <summary>
    /// Gets the glyph displayed while the artwork source is missing.
    /// </summary>
    public PmIcon Placeholder { get; } = new() { Text = Icons.MusicNote };

    /// <summary>
    /// Identifies the bindable Source property.
    /// </summary>
    public static readonly StyledProperty<IImage?> SourceProperty = AvaloniaProperty.Register<Artwork, IImage?>(nameof(Source));

    /// <summary>
    /// Gets or sets the image displayed inside the rounded artwork bounds.
    /// </summary>
    public IImage? Source { get => GetValue(SourceProperty); set => SetValue(SourceProperty, value); }

    /// <summary>
    /// Identifies the bindable Fallback property.
    /// </summary>
    public static readonly StyledProperty<PlaceholderArt?> FallbackProperty =
        AvaloniaProperty.Register<Artwork, PlaceholderArt?>(nameof(Fallback));

    /// <summary>
    /// Gets or sets the placeholder picture shown while <see cref="Source"/> is missing; without one the music glyph is shown.
    /// </summary>
    public PlaceholderArt? Fallback { get => GetValue(FallbackProperty); set => SetValue(FallbackProperty, value); }

    /// <summary>
    /// Gets the picture shown in place of the missing source, or <see langword="null"/> while a source or the glyph is shown.
    /// </summary>
    public PlaceholderArt? ShownFallback => Source == null ? Fallback : null;

    /// <summary>
    /// Gets the decoded placeholder bitmap of the slot (for tests).
    /// </summary>
    internal IImage? FallbackSource => fallbackImage.Source;

    /// <summary>
    /// Whether a cover comes in slowly. In a list that scrolls it does not: the covers of a row would be blended at every frame.
    /// </summary>
    internal bool Fades { get; set; } = true;

    /// <summary>
    /// Whether a source that takes the place of another one fades in as the first one does; the slot is empty at the start of that fade.
    /// </summary>
    internal bool FadesReplacement { get; init; } = true;

    internal Stretch Stretch { get => image.Stretch; set => image.Stretch = value; }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == SourceProperty)
        {
            image.Source = Source;
            var fadeIn = Source != null && Fades && (FadesReplacement || change.OldValue is null) && Ui.Animations;
            if (fadeIn) Motion.Motion.Animate(image, "Opacity", Motion.Motion.Short, 0, 1);
            UpdateFallback(fadeIn);
        }
        else if (change.Property == FallbackProperty || (change.Property == WidthProperty && Fallback != null))
        {
            UpdateFallback(false);
        }
    }

    /// <summary>
    /// Shows the placeholder picture decoded for the size of the slot. When a source arrives, the picture stays under it while the
    /// source fades in, so the slot does not flash empty.
    /// </summary>
    private void UpdateFallback(bool fadeOut)
    {
        var version = ++fallbackVersion;
        Placeholder.IsVisible = Source == null && Fallback == null;
        if (Fallback is not { } art)
        {
            fallbackImage.Source = null;
            fallbackImage.IsVisible = false;
            return;
        }

        if (Source == null)
        {
            var pixels = PlaceholderImages.PixelsFor(fitWidth ? double.NaN : Width);
            fallbackImage.IsVisible = true;
            if (PlaceholderImages.TryGet(art, pixels, out var ready))
            {
                fallbackImage.Source = ready;
            }
            else
            {
                // The first use of a picture decodes it off the UI thread; the reserved slot shows its surface meanwhile.
                fallbackImage.Source = null;
                _ = ShowFallbackAsync(art, pixels, version);
            }
        }
        else if (fadeOut && fallbackImage.IsVisible)
        {
            DispatcherTimer.RunOnce(() =>
            {
                if (version == fallbackVersion) fallbackImage.IsVisible = false;
            }, Motion.Motion.Short);
        }
        else
        {
            fallbackImage.IsVisible = false;
        }
    }

    private async Task ShowFallbackAsync(PlaceholderArt art, int pixels, int version)
    {
        Avalonia.Media.Imaging.Bitmap bitmap;
        try
        {
            bitmap = await PlaceholderImages.GetAsync(art, pixels);
        }
        catch (Exception exception) when (exception is IOException or ArgumentException or InvalidOperationException)
        {
            return;
        }

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            // The cell may have been rebound or given a cover while the picture was decoding.
            if (version == fallbackVersion && Source == null && Fallback == art) fallbackImage.Source = bitmap;
        });
    }

    private bool fitWidth;

    internal void FillWidth()
    {
        fitWidth = true;
        Width = Height = double.NaN;
        if (Fallback != null) UpdateFallback(false);
        HorizontalAlignment = HorizontalAlignment.Stretch;
    }

    /// <summary>
    /// Reserves the space used for artwork in a track row.
    /// </summary>
    public Artwork() : this(ArtworkSize.Row) { }

    /// <summary>
    /// Applies the size, rounding and elevation for the requested placement.
    /// </summary>
    public Artwork(ArtworkSize usage) : this(usage switch
    {
        ArtworkSize.MiniPlayer => 44,
        ArtworkSize.AlbumCard => 144,
        ArtworkSize.AlbumHeader => 220,
        ArtworkSize.Pin => 104,
        _ => 48
    }, usage switch
    { ArtworkSize.MiniPlayer or ArtworkSize.Row => 6, ArtworkSize.AlbumCard or ArtworkSize.Pin => 10, _ => 12 })
    {
        // A scrolling list can bind several thumbnails per frame.
        Fades = usage != ArtworkSize.Row;
        if (usage != ArtworkSize.NowPlaying) return;
        fitWidth = true;
        Width = Height = double.NaN;
        HorizontalAlignment = HorizontalAlignment.Center;
        VerticalAlignment = VerticalAlignment.Center;
        Margin = new Thickness(24, 0);
        BoxShadow = BoxShadows.Parse("0 0 24 0 #66000000");
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (!fitWidth || !double.IsFinite(availableSize.Width)) return base.MeasureOverride(availableSize);
        var side = Math.Min(availableSize.Width, availableSize.Height);
        base.MeasureOverride(new Size(side, side));
        return new Size(side, side);
    }

    /// <summary>
    /// Creates a square cover with an explicit size and corner radius.
    /// </summary>
    public Artwork(double size, double radius)
    {
        Width = Height = size;
        CornerRadius = new(radius);

        this.Role(BackgroundProperty, "Surface3");
        Placeholder.Role(TextBlock.ForegroundProperty, "Text.Tertiary");
        var clip = new Border
        {
            ClipToBounds = true,
            Child = new Grid
            {
                Children = { Placeholder, fallbackImage, image, new Border { Classes = { "artwork-feedback" } } },
            },
        };
        clip.Bind(CornerRadiusProperty, this.GetObservable(CornerRadiusProperty));
        Child = clip;
    }
}
