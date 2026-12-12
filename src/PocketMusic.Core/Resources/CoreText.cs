using System.Globalization;
using PocketMusic.Core.Text;

namespace PocketMusic.Core.Resources;

/// <summary>
/// Reads the core's interface texts that <see cref="CoreStrings" /> does not cover: counted words and texts with placeholders.
/// </summary>
internal static class CoreText
{
    /// <summary>
    /// The forms of a counted word in the interface language (<c>key.One</c>, <c>key.Other</c> in English; <c>key.One</c>,
    /// <c>key.Few</c>, <c>key.Many</c> in Russian).
    /// </summary>
    /// <param name="key">
    /// The key without the form.
    /// </param>
    /// <returns>
    /// The forms.
    /// </returns>
    public static PluralForms Plural(string key)
    {
        var culture = CultureInfo.CurrentUICulture;
        var one = CoreStrings.ResourceManager.GetString(key + ".One", culture)
            ?? throw new InvalidOperationException($"Resource {key}.One is missing.");
        var other = CoreStrings.ResourceManager.GetString(key + ".Other", culture);
        var few = CoreStrings.ResourceManager.GetString(key + ".Few", culture);
        var many = CoreStrings.ResourceManager.GetString(key + ".Many", culture);
        return TextFormat.For(culture) == TextFormat.Russian
            ? new PluralForms(one, many ?? other ?? one, few, many)
            : new PluralForms(one, other ?? one);
    }

    /// <summary>
    /// Fills the placeholders of a resource text with the formats of the interface language.
    /// </summary>
    /// <param name="format">
    /// The text from <see cref="CoreStrings" />.
    /// </param>
    /// <param name="args">
    /// The values.
    /// </param>
    /// <returns>
    /// The text.
    /// </returns>
    public static string Format(string format, params object?[] args) => string.Format(TextFormat.Current.Culture, format, args);
}
