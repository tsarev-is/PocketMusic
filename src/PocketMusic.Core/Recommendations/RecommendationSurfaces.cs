namespace PocketMusic.Core.Recommendations;

/// <summary>
/// Codes of the surfaces on which the app chooses the tracks. They are stored in <c>play_event.surface_type</c>,
/// <c>queue_entry.origin_surface_type</c> and <c>exposure.surface</c>.
/// </summary>
public static class RecommendationSurfaces
{
    /// <summary>
    /// «Моё радио».
    /// </summary>
    public const string MyRadio = "my_radio";

    /// <summary>
    /// Radio of a track, an artist, an album or a playlist.
    /// </summary>
    public const string Radio = "radio";

    /// <summary>
    /// The section «Автопродолжение» of the queue.
    /// </summary>
    public const string Autoplay = "autoplay";

    /// <summary>
    /// The inserts of the smart shuffle.
    /// </summary>
    public const string SmartShuffle = "smart_shuffle";

    /// <summary>
    /// A daily mix.
    /// </summary>
    public const string Mix = "mix";

    /// <summary>
    /// «Открытия недели».
    /// </summary>
    public const string WeeklyDiscoveries = "discoveries";

    /// <summary>
    /// «Радар релизов».
    /// </summary>
    public const string ReleaseRadar = "release_radar";

    /// <summary>
    /// «На повторе».
    /// </summary>
    public const string OnRepeat = "on_repeat";

    /// <summary>
    /// «Любимое, микс».
    /// </summary>
    public const string FavoritesMix = "favorites_mix";

    /// <summary>
    /// «Забытое любимое».
    /// </summary>
    public const string ForgottenFavorites = "forgotten_favorites";

    /// <summary>
    /// «Настроение недели».
    /// </summary>
    public const string WeeklyMood = "weekly_mood";

    /// <summary>
    /// «Сейчас подходит».
    /// </summary>
    public const string RightNow = "right_now";

    private static readonly string?[] All = [MyRadio, Radio, Autoplay, SmartShuffle, Mix, WeeklyDiscoveries, ReleaseRadar, OnRepeat, FavoritesMix, ForgottenFavorites, WeeklyMood, RightNow];

    /// <summary>
    /// Whether the app itself chose what plays from this surface.
    /// </summary>
    /// <param name="surface">
    /// Code of a surface.
    /// </param>
    /// <returns>
    /// <see langword="true"/> for the surfaces of this class.
    /// </returns>
    public static bool IsAutomatic(string? surface) => All.Contains(surface);

    /// <summary>
    /// The surfaces for the list of an <c>IN</c> in SQL.
    /// </summary>
    internal static string SqlList { get; } = string.Join(", ", All.Select(surface => $"'{surface}'"));
}
