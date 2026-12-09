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
            resources["FontSize." + name] = font.ToDip(size);
            resources["LineHeight." + name] = font.ToDip(line);
        }
        resources["Size.TrackRow"] = Math.Max(64, font.ToDip(20) + font.ToDip(18) + 16);
        resources["Font.Scale"] = font.Scale;
    }
}
