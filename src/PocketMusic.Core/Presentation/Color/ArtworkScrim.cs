using System.Text;

namespace PocketMusic.Core.Presentation.Color;

/// <summary>
/// Calculates the album fallback color and the overlay opacity required for readable text.
/// </summary>
public static class ArtworkScrim
{
    /// <summary>
    /// Maps a normalized album name to a deterministic fallback color.
    /// </summary>
    public static Rgb AlbumColor(string album)
    {
        uint hash = 2166136261;
        foreach (byte value in Encoding.UTF8.GetBytes(album.Normalize(NormalizationForm.FormKC).ToLowerInvariant()))
            hash = unchecked((hash ^ value) * 16777619);
        return new Oklch(.45, .10, (hash % 360) * Math.PI / 180).InGamut();
    }

    /// <summary>
    /// Finds the black overlay opacity that protects white text over the supplied pixels.
    /// </summary>
    public static double Opacity(IEnumerable<Rgb> pixels, double minimum)
    {
        var sorted = pixels.OrderBy(c => c.Luminance).ToArray();
        if (sorted.Length == 0) return minimum;
        var white = Rgb.FromBytes(255, 255, 255);
        var threshold = sorted[(int)Math.Ceiling(sorted.Length * .95) - 1];
        // Protect small highlights as well as the representative text zone.
        double alpha = minimum;
        foreach (var sample in sorted.Where(c => c.Luminance >= threshold.Luminance))
        {
            if (sample.Mix(default, alpha).Contrast(white) >= 4.5) continue;
            double low = alpha, high = 1;
            for (int i = 0; i < 16; i++)
            {
                double mid = (low + high) / 2;
                if (sample.Mix(default, mid).Contrast(white) >= 4.5) high = mid;
                else low = mid;
            }
            alpha = high;
        }
        return alpha;
    }
}
