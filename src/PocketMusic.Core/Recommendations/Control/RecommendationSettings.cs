using System.Globalization;
using PocketMusic.Core.Settings;

namespace PocketMusic.Core.Recommendations.Control;

/// <summary>
/// The language of a track as its names tell it.
/// </summary>
public enum TrackLanguage
{
    /// <summary>
    /// The names hold no letters, or the letters tell nothing: the filter never removes such a track.
    /// </summary>
    Unknown,

    /// <summary>
    /// Cyrillic letters of Russian in the title or the artist.
    /// </summary>
    Russian,

    /// <summary>
    /// Latin letters only.
    /// </summary>
    Latin,

    /// <summary>
    /// Another script, or the Cyrillic of another language.
    /// </summary>
    Other,
}

/// <summary>
/// Whether the app offers tracks with a voice.
/// </summary>
public enum VoiceFilter
{
    /// <summary>
    /// «Любые».
    /// </summary>
    Any,

    /// <summary>
    /// «Только с вокалом».
    /// </summary>
    Vocal,

    /// <summary>
    /// «Только инструментал».
    /// </summary>
    Instrumental,
}

/// <summary>
/// What the owner set for everything the app chooses itself.
/// </summary>
/// <param name="Novelty">
/// The slider «Знакомое, новое»: 0 for the familiar only, 1 for the new only.
/// </param>
/// <param name="ExcludedVersions">
/// Values of <c>recording.version</c> that are not offered.
/// </param>
/// <param name="Languages">
/// The languages that are offered; empty for all.
/// </param>
/// <param name="YearFrom">
/// The first year of release that is offered.
/// </param>
/// <param name="YearTo">
/// The last year of release that is offered.
/// </param>
/// <param name="Voice">
/// With a voice, without one, or both; it concerns only the tracks whose sound was analysed.
/// </param>
public sealed record RecommendationPreferences(double Novelty, IReadOnlySet<string> ExcludedVersions, IReadOnlySet<TrackLanguage> Languages,
    int? YearFrom = null, int? YearTo = null, VoiceFilter Voice = VoiceFilter.Any)
{
    /// <summary>
    /// The settings of a new installation.
    /// </summary>
    public static RecommendationPreferences Default { get; } =
        new(RecommendationSettings.DefaultNovelty / 100.0, new HashSet<string>(), new HashSet<TrackLanguage>());
}

/// <summary>
/// The keys of the settings section «Рекомендации».
/// </summary>
public static class RecommendationSettings
{
    /// <summary>
    /// The step of the slider, percent.
    /// </summary>
    public const int NoveltyStep = 10;

    /// <summary>
    /// The share of the new on a new installation, percent.
    /// </summary>
    public const int DefaultNovelty = 30;

    /// <summary>
    /// The versions that can be excluded, in the order they are shown.
    /// </summary>
    public static IReadOnlyList<string> Versions { get; } = ["live", "remix", "cover", "sped", "karaoke", "instrumental"];

    /// <summary>
    /// The languages that can be chosen, in the order they are shown.
    /// </summary>
    public static IReadOnlyList<TrackLanguage> Languages { get; } = [TrackLanguage.Russian, TrackLanguage.Latin, TrackLanguage.Other];

    /// <summary>
    /// The share of the new, percent, in steps of ten.
    /// </summary>
    public static readonly SettingKey<int> Novelty = new("recommendations.novelty", DefaultNovelty,
        value => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var percent) ? ClampNovelty(percent) : DefaultNovelty,
        value => ClampNovelty(value).ToString(CultureInfo.InvariantCulture));

    /// <summary>
    /// The excluded versions, separated by commas.
    /// </summary>
    public static readonly SettingKey<string> ExcludedVersions = Text("recommendations.excluded_versions");

    /// <summary>
    /// The chosen languages, separated by commas.
    /// </summary>
    public static readonly SettingKey<string> ChosenLanguages = Text("recommendations.languages");

    /// <summary>
    /// The first year, 0 without a limit.
    /// </summary>
    public static readonly SettingKey<int> YearFrom = Year("recommendations.year_from");

    /// <summary>
    /// The last year, 0 without a limit.
    /// </summary>
    public static readonly SettingKey<int> YearTo = Year("recommendations.year_to");

    /// <summary>
    /// With a voice, without one, or both.
    /// </summary>
    public static readonly SettingKey<VoiceFilter> Voice = new("recommendations.voice", VoiceFilter.Any,
        value => Enum.TryParse<VoiceFilter>(value, true, out var voice) && Enum.IsDefined(voice) ? voice : VoiceFilter.Any, value => value.ToString().ToLowerInvariant());

    /// <summary>
    /// Whether a changed setting belongs to the recommendations.
    /// </summary>
    /// <param name="key">
    /// The name of the setting.
    /// </param>
    /// <returns>
    /// <see langword="true"/> for the keys of this class.
    /// </returns>
    public static bool Owns(string key) => key.StartsWith("recommendations.", StringComparison.Ordinal);

    /// <summary>
    /// Brings a share to a step of the slider.
    /// </summary>
    /// <param name="percent">
    /// Any number.
    /// </param>
    /// <returns>
    /// From 0 to 100 in steps of ten.
    /// </returns>
    public static int ClampNovelty(int percent) =>
        (int)Math.Round(Math.Clamp(percent, 0, 100) / (double)NoveltyStep, MidpointRounding.AwayFromZero) * NoveltyStep;

    /// <summary>
    /// Reads the settings.
    /// </summary>
    /// <param name="settings">
    /// The store.
    /// </param>
    /// <returns>
    /// The values of this moment.
    /// </returns>
    public static RecommendationPreferences Read(ISettingsStore settings) => new(
        settings.Get(Novelty) / 100.0,
        Split(settings.Get(ExcludedVersions)).Where(Versions.Contains).ToHashSet(StringComparer.Ordinal),
        Split(settings.Get(ChosenLanguages)).Select(v => Enum.TryParse<TrackLanguage>(v, true, out var language) ? language : TrackLanguage.Unknown)
            .Where(l => l != TrackLanguage.Unknown).ToHashSet(),
        settings.Get(YearFrom) is > 0 and var from ? from : null,
        settings.Get(YearTo) is > 0 and var to ? to : null,
        settings.Get(Voice));

    /// <summary>
    /// Writes a set of values as one setting.
    /// </summary>
    /// <param name="values">
    /// The values.
    /// </param>
    /// <returns>
    /// The text to store.
    /// </returns>
    public static string Join(IEnumerable<string> values) => string.Join(',', values.Order(StringComparer.Ordinal));

    private static string[] Split(string value) => value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static SettingKey<string> Text(string name) => new(name, string.Empty, value => value, value => value);

    private static SettingKey<int> Year(string name) => new(name, 0,
        value => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var year) && year is > 0 and < 10000 ? year : 0,
        value => value.ToString(CultureInfo.InvariantCulture));
}
