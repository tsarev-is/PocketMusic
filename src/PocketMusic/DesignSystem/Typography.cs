using Avalonia.Controls;
using PocketMusic.Core.Platform;

namespace PocketMusic.DesignSystem;

/// <summary>
/// Scales the design system's type and row-height tokens from platform font metrics.
/// </summary>
public static class Typography
{
    private static readonly (string Name, float Size, float Line)[] Styles =
    [
        ("Display", 32, 38),
        ("Title1", 24, 30),
        ("Title2", 20, 26),
        ("Headline", 17, 22),
        ("Body", 15, 20),
        ("Subhead", 13, 18),
        ("Caption", 12, 16),
        ("Badge", 11, 14),
    ];

    /// <summary>
    /// Updates text sizes, line heights and row sizing from the platform's font metrics.
    /// </summary>
    public static void Apply(IResourceDictionary resources, IFontScale font)
    {
        foreach (var (name, size, line) in Styles)
        {
            // The line keeps its ratio to the text, as a native TextView does: the non-linear scale grows 30 sp less than 24 sp, and a line
            // scaled on its own clips the descenders of large headings.
            var dip = font.ToDip(size);
            resources["FontSize." + name] = dip;
            resources["LineHeight." + name] = dip * line / size;
        }
        resources["Size.TrackRow"] = Math.Max(HostFeatures.Current.IsPhone ? 64 : ComputerRow, font.ToDip(20) + font.ToDip(18) + 16);
        resources["Font.Scale"] = font.Scale;
    }

    /// <summary>
    /// The height of a track row on a computer: a pointer needs no room for a finger, and more of a list is seen at once.
    /// </summary>
    internal const double ComputerRow = 56;
}
