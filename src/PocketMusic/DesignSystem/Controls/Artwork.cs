using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace PocketMusic.DesignSystem.Controls;

/// <summary>
/// Reserves space for an image and shows a music glyph until a source is available.
/// </summary>
public sealed class Artwork : Border
{
    private readonly Image image = new() { Stretch = Stretch.UniformToFill };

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

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != SourceProperty) return;
        image.Source = Source;
        Placeholder.IsVisible = Source == null;
        if (Source != null) Motion.Motion.Animate(image, "Opacity", Motion.Motion.Short, 0, 1);
    }

    private bool fitWidth;

    internal void FillWidth()
    {
        fitWidth = true;
        Width = Height = double.NaN;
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
            Child = new Grid { Children = { Placeholder, image } }
        };
        clip.Bind(CornerRadiusProperty, this.GetObservable(CornerRadiusProperty));
        Child = clip;
    }
}
