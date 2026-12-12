using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using PocketMusic.Core.Presentation;

namespace PocketMusic.DesignSystem.Controls;

/// <summary>
/// Shows an artist photo, or the artist placeholder picture, cropped to a circle.
/// </summary>
public sealed class ArtistCard : MediaCard
{
    /// <summary>
    /// Creates a grid or list card using a photo or, without one, the artist placeholder picture.
    /// </summary>
    public ArtistCard(string artist, IImage? photo = null, bool list = false, bool wrap = false) : base(artist, useSurface: false)
    {
        double size = list ? 56 : 120;
        Picture = new Artwork(size, size / 2) { Source = photo, Fallback = ArtworkPlaceholders.ForArtist(artist) };
        var name = wrap ? Ui.Paragraph(artist) : Ui.Text(artist);
        if (!list) name.HorizontalAlignment = HorizontalAlignment.Center;
        Content = new StackPanel
        {
            Orientation = list ? Orientation.Horizontal : Orientation.Vertical,
            Spacing = 4,
            Children = { Picture, name }
        };
    }

    /// <summary>
    /// Gets the round picture slot.
    /// </summary>
    public Artwork Picture { get; }
}
