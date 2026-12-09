using System.Globalization;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using PocketMusic.Core.Presentation.Color;

namespace PocketMusic.DesignSystem.Controls;

/// <summary>
/// Shows an artist photo or a readable initial on the album color.
/// </summary>
public sealed class ArtistCard : MediaCard
{
    /// <summary>
    /// Creates a grid or list card using a photo or the artist's first text element.
    /// </summary>
    public ArtistCard(string artist, IImage? photo = null, Rgb? albumColor = null, bool list = false) : base(artist, useSurface: false)
    {
        double size = list ? 56 : 120;
        var circle = new Border { Width = size, Height = size, CornerRadius = new(size / 2), ClipToBounds = true };

        string letter = StringInfo.GetNextTextElement(artist.Trim()).ToUpperInvariant();
        var initial = Ui.Text(letter, "Title1");
        if (albumColor is { } color)
        {
            var fill = Color.FromUInt32(0xff000000 | color.Packed);
            circle.Background = new SolidColorBrush(fill);
            var displayed = Rgb.FromBytes(fill.R, fill.G, fill.B);
            initial.Foreground = displayed.Contrast(default) >= displayed.Contrast(new Rgb(1, 1, 1))
                ? Brushes.Black : Brushes.White;
        }
        else circle.Role(Border.BackgroundProperty, "Surface3");
        initial.HorizontalAlignment = HorizontalAlignment.Center;
        circle.Child = photo == null ? initial : new Image { Source = photo, Stretch = Stretch.UniformToFill };
        var name = Ui.Text(artist);
        if (!list) name.HorizontalAlignment = HorizontalAlignment.Center;
        Content = new StackPanel
        {
            Orientation = list ? Orientation.Horizontal : Orientation.Vertical,
            Spacing = 4,
            Children = { circle, name }
        };
    }
}
