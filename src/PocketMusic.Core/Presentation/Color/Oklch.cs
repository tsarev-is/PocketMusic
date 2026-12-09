namespace PocketMusic.Core.Presentation.Color;

/// <summary>
/// Represents lightness, chroma and hue in radians for perceptual gamut adjustment.
/// </summary>
public readonly record struct Oklch(double L, double C, double H)
{
    /// <summary>
    /// Reduces chroma until the color can be displayed in sRGB.
    /// </summary>
    public Rgb InGamut()
    {
        for (double chroma = C; chroma > 0; chroma -= .01)
        {
            var rgb = new Oklab(L, chroma * Math.Cos(H), chroma * Math.Sin(H)).ToRgb();
            if (rgb.InGamut) return rgb;
        }
        return new Oklab(L, 0, 0).ToRgb();
    }
}
