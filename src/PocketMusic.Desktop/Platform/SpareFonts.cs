using Avalonia.Media;
using SkiaSharp;

namespace PocketMusic.Desktop.Platform;

/// <summary>
/// Chinese, Japanese and Korean signs on a system that has no font for them: without one every sign of a title or of the lyrics is an empty box.
/// </summary>
internal static class SpareFonts
{
    /// <summary>
    /// The font the client brings along.
    /// </summary>
    public const string Family = "avares://PocketMusic.Desktop/Assets/Fonts/DroidSansFallback.ttf#Droid Sans Fallback";

    // A sign every font of the script has, and the signs the font stands in for.
    private static readonly (int Sign, string Range)[] Scripts =
    [
        ('你', "U+2E80-2FDF, U+3000-303F, U+3100-312F, U+31A0-31EF, U+3200-33FF, U+4E00-9FFF, U+F900-FAFF, U+FE30-FE4F, U+FF00-FFEF"),
        ('あ', "U+3040-30FF, U+31F0-31FF"),
        ('한', "U+1100-11FF, U+3130-318F, U+AC00-D7AF"),
    ];

    /// <summary>
    /// Asks this system which scripts it has no font for.
    /// </summary>
    /// <returns>
    /// The fonts that stand in, none on a system that shows everything itself.
    /// </returns>
    public static IReadOnlyList<FontFallback> Missing() => Missing(sign =>
    {
        using var face = SKFontManager.Default.MatchCharacter(sign);
        return face is not null && face.ContainsGlyph(sign);
    });

    /// <summary>
    /// Tells which scripts have no font.
    /// </summary>
    /// <param name="has">
    /// Whether the system has a font for a sign.
    /// </param>
    /// <returns>
    /// The fonts that stand in.
    /// </returns>
    internal static IReadOnlyList<FontFallback> Missing(Func<int, bool> has) =>
        [.. Scripts.Where(script => !has(script.Sign)).Select(script => new FontFallback { FontFamily = new(Family), UnicodeRange = UnicodeRange.Parse(script.Range) })];
}
