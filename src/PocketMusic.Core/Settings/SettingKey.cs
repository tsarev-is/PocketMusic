using System.Globalization;
using PocketMusic.Core.Playback;

namespace PocketMusic.Core.Settings;

/// <summary>
/// Defines a preference and the value in effect when it has no stored override.
/// </summary>
/// <typeparam name="T">
/// The value type.
/// </typeparam>
/// <param name="Name">
/// The stable name stored in the library database.
/// </param>
/// <param name="Default">
/// The value when the database has no override.
/// </param>
/// <param name="Parse">
/// Reads a stored value.
/// </param>
/// <param name="Format">
/// Normalizes and serializes a value.
/// </param>
/// <param name="IsSecret">
/// Marks keys that must be kept out of the preferences database.
/// </param>
public sealed record SettingKey<T>(string Name, T Default, Func<string, T> Parse, Func<T, string> Format,
    bool IsSecret = false)
{
    internal void EnsurePublic()
    {
        if (IsSecret || Diagnostics.LogRedactor.IsSecret(Name))
            throw new ArgumentException("Secrets cannot be stored as settings.", "key");
    }

    internal string? FormatOverride(T value)
    {
        var formatted = Format(value);
        return Equals(Parse(formatted), Default) ? null : formatted;
    }
}

/// <summary>
/// The owner's app appearance preference.
/// </summary>
public enum ThemeChoice
{
    /// <summary>
    /// Follows the system appearance.
    /// </summary>
    System,
    /// <summary>
    /// Always uses the dark appearance.
    /// </summary>
    Dark,
    /// <summary>
    /// Always uses the light appearance.
    /// </summary>
    Light,
}

/// <summary>
/// The preferences supported by M1 and their defaults.
/// </summary>
public static class SettingsKeys
{
    /// <summary>
    /// Controls ReplayGain mode.
    /// </summary>
    public static readonly SettingKey<LoudnessMode> LoudnessMode = EnumKey("playback.loudness_mode", Playback.LoudnessMode.Auto);
    /// <summary>
    /// Adjusts ReplayGain in decibels.
    /// </summary>
    public static readonly SettingKey<decimal> Preamp = new("playback.preamp_db", 0,
        value => decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var db) ? ClampPreamp(db) : 0,
        value => ClampPreamp(value).ToString("G29", CultureInfo.InvariantCulture));
    /// <summary>
    /// Whether «Автопродолжение» is on in a new queue.
    /// </summary>
    public static readonly SettingKey<bool> Autoplay = new("playback.autoplay", false, value => value == "true", value => value ? "true" : "false");
    /// <summary>
    /// «Кроссфейд»: the overlap of two tracks in seconds, 0 while it is off (the default, also after an update).
    /// </summary>
    public static readonly SettingKey<int> Crossfade = new("playback.crossfade.seconds", 0,
        value => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds) ? ClampCrossfade(seconds) : 0,
        value => ClampCrossfade(value).ToString(CultureInfo.InvariantCulture));
    /// <summary>
    /// Whether the player uses measured transitions between tracks.
    /// </summary>
    public static readonly SettingKey<bool> Smooth = new("playback.smooth", false, value => value == "on", value => value ? "on" : "off");
    /// <summary>
    /// «Мягкая пауза и перемотка»: short fades around pause, resume, skips and seeks.
    /// </summary>
    public static readonly SettingKey<bool> SoftFades = BoolKey("playback.softfades");
    /// <summary>
    /// Sets the app appearance.
    /// </summary>
    public static readonly SettingKey<ThemeChoice> Theme = EnumKey("appearance.theme", ThemeChoice.System);
    /// <summary>
    /// Allows artwork to supply the app accent.
    /// </summary>
    public static readonly SettingKey<bool> CoverAccent = BoolKey("appearance.cover_accent");
    /// <summary>
    /// Removes paths and names from diagnostic exports.
    /// </summary>
    public static readonly SettingKey<bool> ScrubExport = BoolKey("diagnostics.export_scrub");

    /// <summary>
    /// The lowest preamp setting in decibels.
    /// </summary>
    public const decimal PreampMin = -6;
    /// <summary>
    /// The highest preamp setting in decibels.
    /// </summary>
    public const decimal PreampMax = 6;
    /// <summary>
    /// The preamp increment in decibels.
    /// </summary>
    public const decimal PreampStep = 0.5m;

    /// <summary>
    /// Keeps a crossfade length within 0 (off) and <see cref="TransitionPlanner.MaximumSeconds"/>.
    /// </summary>
    /// <param name="seconds">
    /// The length in seconds.
    /// </param>
    /// <returns>
    /// The length the player uses.
    /// </returns>
    public static int ClampCrossfade(int seconds) => Math.Clamp(seconds, 0, TransitionPlanner.MaximumSeconds);

    /// <summary>
    /// Rounds a preamp value to the nearest supported increment and limit.
    /// </summary>
    public static decimal ClampPreamp(decimal value) =>
        Math.Round(Math.Clamp(value, PreampMin, PreampMax) / PreampStep, MidpointRounding.AwayFromZero) * PreampStep;

    internal static string? Normalize(string key, string? value) => key switch
    {
        "playback.loudness_mode" => Normalize(LoudnessMode, value),
        "playback.preamp_db" => Normalize(Preamp, value),
        "playback.autoplay" => Normalize(Autoplay, value),
        "playback.crossfade.seconds" => Normalize(Crossfade, value),
        "playback.smooth" => Normalize(Smooth, value),
        "playback.softfades" => Normalize(SoftFades, value),
        "appearance.theme" => Normalize(Theme, value),
        "appearance.cover_accent" => Normalize(CoverAccent, value),
        "diagnostics.export_scrub" => Normalize(ScrubExport, value),
        "recommendations.novelty" => Normalize(Recommendations.Control.RecommendationSettings.Novelty, value),
        "recommendations.year_from" => Normalize(Recommendations.Control.RecommendationSettings.YearFrom, value),
        "recommendations.year_to" => Normalize(Recommendations.Control.RecommendationSettings.YearTo, value),
        "recommendations.network-tracks" => Normalize(NetworkTracks.NetworkTrackSettings.Mode, value),
        "library.keep_relistened" => Normalize(NetworkTracks.NetworkTrackSettings.KeepRelistened, value),
        "playback.network_cache_mb" => Normalize(NetworkTracks.NetworkTrackSettings.CacheLimit, value),
        _ when EqualizerSettings.Names.Contains(key) => EqualizerSettings.Normalize(key, value),
        _ => value,
    };

    private static string? Normalize<T>(SettingKey<T> key, string? value) =>
        value is null || Equals(key.Parse(value), key.Default) ? null : key.Format(key.Parse(value));

    private static SettingKey<T> EnumKey<T>(string name, T fallback) where T : struct, Enum =>
        new(name, fallback,
            value => Enum.TryParse<T>(value, true, out var parsed) && Enum.IsDefined(parsed) ? parsed : fallback,
            value => value.ToString().ToLowerInvariant());

    private static SettingKey<bool> BoolKey(string name) =>
        new(name, true, value => !bool.TryParse(value, out var parsed) || parsed, value => value ? "true" : "false");
}
