using System.Globalization;

namespace PocketMusic.Core.Text;

/// <summary>
/// The interface languages and the rule that picks one: the language chosen for the app in the system settings, otherwise the
/// first language of the system when the interface has it, otherwise English.
/// </summary>
public static class UiLanguage
{
    /// <summary>
    /// English, the neutral language of the resources.
    /// </summary>
    public const string English = "en";

    /// <summary>
    /// Russian.
    /// </summary>
    public const string Russian = "ru";

    /// <summary>
    /// Spanish.
    /// </summary>
    public const string Spanish = "es";

    /// <summary>
    /// Portuguese, as in Brazil.
    /// </summary>
    public const string Portuguese = "pt";

    /// <summary>
    /// German.
    /// </summary>
    public const string German = "de";

    /// <summary>
    /// Turkish.
    /// </summary>
    public const string Turkish = "tr";

    /// <summary>
    /// Polish.
    /// </summary>
    public const string Polish = "pl";

    /// <summary>
    /// Every language of the interface, in the order the settings show them: English, then by their own names.
    /// </summary>
    public static IReadOnlyList<string> All { get; } = [English, German, Spanish, Polish, Portuguese, Turkish, Russian];

    /// <summary>
    /// The interface language for the app's and the system's language lists.
    /// </summary>
    /// <param name="appLocales">
    /// The language tags chosen for the app in «App languages», empty when it follows the system.
    /// </param>
    /// <param name="systemLocales">
    /// The language tags of the system in their order.
    /// </param>
    /// <returns>
    /// One of <see cref="All" />.
    /// </returns>
    public static string Resolve(IReadOnlyList<string> appLocales, IReadOnlyList<string> systemLocales)
    {
        if (appLocales.Count > 0)
            return Of(appLocales[0]) ?? English;
        return systemLocales.Count > 0 ? Of(systemLocales[0]) ?? English : English;
    }

    /// <summary>
    /// Whether the system would pick another language for the app's Android resources than the interface uses: the app
    /// follows the system and the first system language is none of the interface, so Android could fall back to
    /// another one further down the list.
    /// </summary>
    /// <param name="appLocales">
    /// The language tags chosen for the app.
    /// </param>
    /// <param name="systemLocales">
    /// The language tags of the system.
    /// </param>
    /// <returns>
    /// <see langword="true" /> when the Android resources must be pinned to <see cref="Resolve" />.
    /// </returns>
    public static bool PinsAndroidResources(IReadOnlyList<string> appLocales, IReadOnlyList<string> systemLocales) =>
        appLocales.Count == 0 && (systemLocales.Count == 0 || Of(systemLocales[0]) is null);

    /// <summary>
    /// The interface language of a language tag.
    /// </summary>
    /// <param name="tag">
    /// A tag such as <c>ru-RU</c>, <c>en_US</c> or <c>de</c>.
    /// </param>
    /// <returns>
    /// One of <see cref="All" />, or <see langword="null" /> for any other language.
    /// </returns>
    public static string? Of(string tag)
    {
        var language = tag.Split('-', '_')[0].Trim().ToLowerInvariant();
        return All.Contains(language) ? language : null;
    }

    /// <summary>
    /// The culture of an interface language.
    /// </summary>
    /// <param name="language">
    /// One of <see cref="All" />.
    /// </param>
    /// <returns>
    /// Such as <c>ru-RU</c>; <c>en-US</c> for an unknown language.
    /// </returns>
    public static CultureInfo Culture(string language) =>
        CultureInfo.GetCultureInfo(language switch
        {
            Russian => "ru-RU",
            Spanish => "es-ES",
            Portuguese => "pt-BR",
            German => "de-DE",
            Turkish => "tr-TR",
            Polish => "pl-PL",
            _ => "en-US",
        });

    /// <summary>
    /// Raised after the active interface language changes.
    /// </summary>
    public static event Action? Changed;

    /// <summary>
    /// Makes a language the interface language of the process: the resources, the formatters and the number formats of
    /// every thread.
    /// </summary>
    /// <param name="language">
    /// One of <see cref="All" />.
    /// </param>
    public static void Apply(string language)
    {
        var culture = Culture(language);
        var changed = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName != culture.TwoLetterISOLanguageName;
        CultureInfo.DefaultThreadCurrentCulture = culture;
        CultureInfo.DefaultThreadCurrentUICulture = culture;
        CultureInfo.CurrentCulture = culture;
        CultureInfo.CurrentUICulture = culture;
        if (changed)
            Changed?.Invoke();
    }
}
