namespace PocketMusic.Core.Presentation.Color;

/// <summary>
/// Represents an sRGB color with normalized channels for display and contrast calculations.
/// </summary>
public readonly record struct Rgb(double R, double G, double B)
{
    /// <summary>
    /// Converts eight-bit display channels to normalized sRGB.
    /// </summary>
    public static Rgb FromBytes(int r, int g, int b) => new(r / 255d, g / 255d, b / 255d);

    /// <summary>
    /// Indicates whether all three channels are representable in sRGB.
    /// </summary>
    public bool InGamut => R is >= 0 and <= 1 && G is >= 0 and <= 1 && B is >= 0 and <= 1;

    /// <summary>
    /// Gets the clamped and rounded display color as 0xRRGGBB.
    /// </summary>
    public uint Packed => (Byte(R) << 16) | (Byte(G) << 8) | Byte(B);
    private static uint Byte(double value) => (uint)Math.Round(Math.Clamp(value, 0, 1) * 255);
    private static double Linear(double c) => c <= .04045 ? c / 12.92 : Math.Pow((c + .055) / 1.055, 2.4);
    private static double Srgb(double c) => c <= .0031308 ? 12.92 * c : 1.055 * Math.Pow(c, 1 / 2.4) - .055;

    /// <summary>
    /// Gets the WCAG relative luminance after linearizing the display channels.
    /// </summary>
    public double Luminance => .2126 * Linear(R) + .7152 * Linear(G) + .0722 * Linear(B);

    /// <summary>
    /// Returns the WCAG contrast ratio between the two colors.
    /// </summary>
    public double Contrast(Rgb other)
    {
        double a = Luminance, b = other.Luminance;
        return (Math.Max(a, b) + .05) / (Math.Min(a, b) + .05);
    }

    /// <summary>
    /// Interpolates the display channels by the supplied fraction.
    /// </summary>
    public Rgb Mix(Rgb end, double t) => new(R + (end.R - R) * t, G + (end.G - G) * t, B + (end.B - B) * t);

    /// <summary>
    /// Converts the color to Cartesian OKLab coordinates.
    /// </summary>
    public Oklab ToLab()
    {
        double r = Linear(R), g = Linear(G), b = Linear(B);
        double l = Math.Cbrt(.4122214708 * r + .5363325363 * g + .0514459929 * b);
        double m = Math.Cbrt(.2119034982 * r + .6806995451 * g + .1073969566 * b);
        double s = Math.Cbrt(.0883024619 * r + .2817188376 * g + .6299787005 * b);
        return new(.2104542553 * l + .793617785 * m - .0040720468 * s,
            1.9779984951 * l - 2.428592205 * m + .4505937099 * s,
            .0259040371 * l + .7827717662 * m - .808675766 * s);
    }

    internal static Rgb FromLab(Oklab lab)
    {
        var (light, a, b) = lab;
        double l = Math.Pow(light + .3963377774 * a + .2158037573 * b, 3);
        double m = Math.Pow(light - .1055613458 * a - .0638541728 * b, 3);
        double s = Math.Pow(light - .0894841775 * a - 1.291485548 * b, 3);
        return new(Srgb(4.0767416621 * l - 3.3077115913 * m + .2309699292 * s),
            Srgb(-1.2684380046 * l + 2.6097574011 * m - .3413193965 * s),
            Srgb(-.0041960863 * l - .7034186147 * m + 1.707614701 * s));
    }
}
