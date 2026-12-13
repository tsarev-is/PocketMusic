namespace PocketMusic.Core.Upgrades;

/// <summary>
/// A daily limit of work without a press of the owner: the upgrades and the nightly recheck of the wishlist offer the same ones, and each
/// counts its own day.
/// </summary>
/// <param name="Name">
/// The name in the settings.
/// </param>
/// <param name="Items">
/// The downloads that may start in a day.
/// </param>
/// <param name="Bytes">
/// The traffic of a day.
/// </param>
public sealed record DailyLimitPreset(string Name, int Items, long Bytes)
{
    /// <summary>
    /// «Экономный»: 5 items and 50 MB.
    /// </summary>
    public static DailyLimitPreset Economy { get; } = new("economy", 5, 50_000_000);

    /// <summary>
    /// «Обычный»: 20 items and 250 MB.
    /// </summary>
    public static DailyLimitPreset Normal { get; } = new("normal", 20, 250_000_000);

    /// <summary>
    /// The presets in the order they are offered.
    /// </summary>
    public static IReadOnlyList<DailyLimitPreset> All { get; } = [Economy, Normal];

    /// <summary>
    /// Finds a saved preset.
    /// </summary>
    /// <param name="name">
    /// The saved name.
    /// </param>
    /// <returns>
    /// The preset; «Экономный» when nothing was saved.
    /// </returns>
    public static DailyLimitPreset Of(string? name) => All.FirstOrDefault(preset => preset.Name == name) ?? Economy;
}
