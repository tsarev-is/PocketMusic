namespace PocketMusic.Core.Presentation.Color;

/// <summary>
/// The quiet backdrop of every screen: two soft fields of color from a cover at the top corners that melt into the base of the theme.
/// </summary>
/// <param name="Base">
/// The plain background of the theme (<c>Bg.Base</c>), reached at the lower edge.
/// </param>
/// <param name="First">
/// The color of the left corner.
/// </param>
/// <param name="Second">
/// The color of the right corner.
/// </param>
public sealed record AmbientBackdrop(Rgb Base, Rgb First, Rgb Second)
{
    /// <summary>
    /// The share of the window height the colors take; below it the plain base goes on.
    /// </summary>
    public const double HeightShare = .62;

    /// <summary>
    /// The luminance the colors stay under in the dark theme and above in the light one, so every text role keeps 4.5:1 on them and on a
    /// translucent card over them.
    /// </summary>
    public const double DarkLuminance = .0138, LightLuminance = .855;

    private const double DarkChroma = .075, LightChroma = .042, WeakChroma = .04;

    // Below these a color is a speck or the noise of a black and white picture.
    private const double MinimumShare = .02, MinimumChroma = .02;

    // About a seventh of the color circle: two colors of a cover nearer than that read as one.
    private const double HueGap = .45, HueShift = .65;

    // The blue-violet of a screen without a cover.
    private const double DefaultHue = 4.75;

    /// <summary>
    /// Chooses the colors.
    /// </summary>
    /// <param name="palette">
    /// The colors of a cover, or <see langword="null"/> for the calm default.
    /// </param>
    /// <param name="dark">
    /// Whether the dark theme is on.
    /// </param>
    /// <returns>
    /// The backdrop.
    /// </returns>
    public static AmbientBackdrop Of(ArtworkPalette? palette, bool dark)
    {
        // Most covers are dark: their color is weak and seldom among the candidates for the accent, yet it is what the cover looks like.
        var swatches = palette is { Swatches.Count: > 0 } ? palette.Swatches : [.. new[] { palette?.Vibrant, palette?.Muted, palette?.Dominant }.OfType<Swatch>()];
        var colors = swatches
            .Select(swatch => (Color: swatch.Color.ToLab().Polar, swatch.Share))
            .Where(candidate => candidate.Share >= MinimumShare && candidate.Color.C >= MinimumChroma)
            .OrderByDescending(candidate => candidate.Share * candidate.Color.C)
            .Select(candidate => candidate.Color with { C = Math.Max(candidate.Color.C * 1.5, WeakChroma) })
            .ToArray();

        // A gray cover has no color to give.
        var first = colors.Length > 0 ? colors[0] : new Oklch(.5, DarkChroma, DefaultHue);
        var second = colors.Skip(1).FirstOrDefault(color => Distance(color.H, first.H) >= HueGap, first with { H = first.H + HueShift });
        return new(dark ? Rgb.FromBytes(11, 12, 15) : Rgb.FromBytes(255, 255, 255), Tune(first, dark), Tune(second, dark));
    }

    /// <summary>
    /// The color at a point of the upper part of the window.
    /// </summary>
    /// <param name="x">
    /// The share of the width, from the left.
    /// </param>
    /// <param name="y">
    /// The share of the height of the colored part, from the top.
    /// </param>
    /// <returns>
    /// The opaque color.
    /// </returns>
    public Rgb At(double x, double y)
    {
        var left = Field((x - .05) / 1.05, y);
        var right = Field((x - 1) / .85, y / .82);
        return Base.Mix(Second, right * .9).Mix(First, left);
    }

    /// <summary>
    /// Draws the backdrop as a small picture to be stretched over the window. The noise of one level hides the steps of the dark theme.
    /// </summary>
    /// <param name="width">
    /// The width in pixels.
    /// </param>
    /// <param name="height">
    /// The height in pixels.
    /// </param>
    /// <returns>
    /// Opaque pixels, four bytes each: blue, green, red, alpha.
    /// </returns>
    public byte[] Render(int width, int height)
    {
        var pixels = new byte[width * height * 4];
        var noise = new Random(1);
        for (int y = 0, at = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++, at += 4)
            {
                var color = At((x + .5) / width, (y + .5) / height);
                var grain = noise.NextDouble();
                pixels[at] = Level(color.B, grain);
                pixels[at + 1] = Level(color.G, grain);
                pixels[at + 2] = Level(color.R, grain);
                pixels[at + 3] = 255;
            }
        }

        return pixels;
    }

    private static byte Level(double value, double grain) => (byte)Math.Clamp(Math.Floor(value * 255 + .0001 + grain * .9998), 0, 255);

    // Smooth at the center and at the edge: no visible start or end.
    private static double Field(double x, double y)
    {
        var rest = 1 - x * x - y * y;
        return rest <= 0 ? 0 : rest * rest * (3 - 2 * rest);
    }

    private static double Distance(double a, double b)
    {
        var turn = Math.Abs(a - b) % (2 * Math.PI);
        return Math.Min(turn, 2 * Math.PI - turn);
    }

    private static Rgb Tune(Oklch color, bool dark)
    {
        color = color with { C = Math.Min(color.C, dark ? DarkChroma : LightChroma) };
        double pass = dark ? 0 : 1, fail = dark ? .4 : .8;
        for (var i = 0; i < 20; i++)
        {
            var middle = (pass + fail) / 2;
            var luminance = (color with { L = middle }).InGamut().Luminance;
            if (dark ? luminance <= DarkLuminance : luminance >= LightLuminance)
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
