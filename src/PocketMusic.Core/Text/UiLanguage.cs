using System.Globalization;

namespace PocketMusic.Core.Text;

/// <summary>
/// The interface languages and the rule that picks one: the language chosen for the app in the system settings, otherwise the
/// first language of the system when it is English or Russian, otherwise English.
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
    /// The interface language for the app's and the system's language lists.
    /// </summary>
    /// <param name="appLocales">
    /// The language tags chosen for the app in «App languages», empty when it follows the system.
    /// </param>
    /// <param name="systemLocales">
    /// The language tags of the system in their order.
    /// </param>
    /// <returns>
    /// <see cref="English" /> or <see cref="Russian" />.
    /// </returns>
    public static string Resolve(IReadOnlyList<string> appLocales, IReadOnlyList<string> systemLocales)
    {
        if (appLocales.Count > 0)
            return Of(appLocales[0]) ?? English;
        return systemLocales.Count > 0 ? Of(systemLocales[0]) ?? English : English;
    }

    /// <summary>
    /// Whether the system would pick another language for the app's Android resources than the interface uses: the app
    /// follows the system and the first system language is neither English nor Russian, so Android could fall back to
    /// Russian further down the list.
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
    /// <see cref="English" />, <see cref="Russian" /> or <see langword="null" /> for any other language.
    /// </returns>
    public static string? Of(string tag)
    {
        var language = tag.Split('-', '_')[0].Trim().ToLowerInvariant();
        return language switch
        {
            English => English,
            Russian => Russian,
            _ => null,
        };
    }

    /// <summary>
    /// The culture of an interface language.
    /// </summary>
    /// <param name="language">
    /// <see cref="English" /> or <see cref="Russian" />.
    /// </param>
    /// <returns>
    /// <c>ru-RU</c> or <c>en-US</c>.
    /// </returns>
    public static CultureInfo Culture(string language) =>
        CultureInfo.GetCultureInfo(language == Russian ? "ru-RU" : "en-US");

    /// <summary>
    /// Raised after the active interface language changes.
    /// </summary>
    public static event Action? Changed;

    /// <summary>
    /// Makes a language the interface language of the process: the resources, the formatters and the number formats of
    /// every thread.
    /// </summary>
    /// <param name="language">
    /// <see cref="English" /> or <see cref="Russian" />.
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
