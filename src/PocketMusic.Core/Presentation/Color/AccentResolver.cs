namespace PocketMusic.Core.Presentation.Color;

/// <summary>
/// Selects an artwork accent that stays legible in the active theme.
/// </summary>
public static class AccentResolver
{
    /// <summary>
    /// Returns the theme accent used when an artwork color is unavailable.
    /// </summary>
    public static Rgb Default(bool dark) => dark ? Rgb.FromBytes(138, 180, 255) : Rgb.FromBytes(47, 95, 208);

    /// <summary>
    /// Returns the foreground for controls filled with the selected accent.
    /// </summary>
    public static Rgb Label(bool dark) => dark ? Rgb.FromBytes(11, 12, 15) : Rgb.FromBytes(255, 255, 255);
    private static Rgb Surface(bool dark) => dark ? Rgb.FromBytes(38, 42, 51) : Rgb.FromBytes(226, 229, 234);

    /// <summary>
    /// Selects and contrast-adjusts the first suitable artwork swatch.
    /// </summary>
    public static Rgb Resolve(ArtworkPalette? palette, bool dark, bool enabled = true)
    {
        if (enabled && palette != null)
        {
            foreach (var sample in new[] { palette.Vibrant, palette.Muted, palette.Dominant })
            {
                if (sample is not { Share: >= AccentTuning.MinimumShare }) continue;
                var color = sample.Color.ToLab().Polar;
                if (color.C < AccentTuning.GrayChroma) break;
                return Tune(color with { C = Math.Min(color.C, AccentTuning.MaximumChroma) }, dark);
            }
        }
        return Default(dark);
    }

    internal static Rgb Tune(Oklch color, bool dark)
    {
        var background = Surface(dark);
        var original = color.InGamut();
        if (original.Contrast(background) >= AccentTuning.ContrastTarget) return original;
        double pass = dark ? 1 : 0, fail = color.L;
        for (int i = 0; i < 22; i++)
        {
            double mid = (pass + fail) / 2;
            if ((color with { L = mid }).InGamut().Contrast(background) >= AccentTuning.ContrastTarget) pass = mid;
            else fail = mid;
        }
        return (color with { L = pass }).InGamut();
    }
}
