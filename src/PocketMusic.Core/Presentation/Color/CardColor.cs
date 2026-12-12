namespace PocketMusic.Core.Presentation.Color;

/// <summary>
/// The background of a full-screen card: the color of an artwork, as dark as light text on it needs.
/// </summary>
public static class CardColor
{
    /// <summary>
    /// The light text of the cards (<c>Text.Primary</c> of the dark theme).
    /// </summary>
    public static readonly Rgb Text = Rgb.FromBytes(242, 243, 245);

    /// <summary>
    /// Chooses the background.
    /// </summary>
    /// <param name="palette">
    /// The colors of the artwork, or <see langword="null"/> without one.
    /// </param>
    /// <param name="name">
    /// The name that gives a steady color when the artwork has none.
    /// </param>
    /// <returns>
    /// A color on which <see cref="Text"/> has a contrast of at least 4.5:1.
    /// </returns>
    public static Rgb Background(ArtworkPalette? palette, string name)
    {
        var sample = new[] { palette?.Vibrant, palette?.Muted, palette?.Dominant }.FirstOrDefault(s => s is { Share: >= AccentTuning.MinimumShare })?.Color ?? ArtworkScrim.AlbumColor(name);
        if (sample.Contrast(Text) >= AccentTuning.ContrastTarget)
        {
            return sample;
        }

        var color = sample.ToLab().Polar;
        double pass = 0, fail = color.L;
        for (var i = 0; i < 22; i++)
        {
            var middle = (pass + fail) / 2;
            if ((color with { L = middle }).InGamut().Contrast(Text) >= AccentTuning.ContrastTarget)
            {
                pass = middle;
            }
            else
            {
                fail = middle;
            }
        }

        return (color with { L = pass }).InGamut();
    }
}
