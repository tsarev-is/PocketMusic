using System.Globalization;
using PocketMusic.Core.Text;
using PocketMusic.Resources;

namespace PocketMusic.Texts;

/// <summary>
/// Reads the resources that the generated <see cref="Strings" /> class does not cover: counted words, whose forms differ per
/// language, and texts with placeholders.
/// </summary>
public static class Loc
{
    /// <summary>
    /// The forms of a counted word in the interface language: the resource keys <c>key.One</c> and <c>key.Other</c> in
    /// English, <c>key.One</c>, <c>key.Few</c> and <c>key.Many</c> in Russian.
    /// </summary>
    /// <param name="key">
    /// The key without the form, for example <c>Stats.Plays</c>.
    /// </param>
    /// <returns>
    /// The forms.
    /// </returns>
    public static PluralForms Plural(string key)
    {
        var culture = CultureInfo.CurrentUICulture;
        var one = Get(key + ".One", culture);
        var other = Strings.ResourceManager.GetString(key + ".Other", culture);
        var few = Strings.ResourceManager.GetString(key + ".Few", culture);
        var many = Strings.ResourceManager.GetString(key + ".Many", culture);
        if (TextFormat.For(culture) == TextFormat.Russian)
            return new PluralForms(one, many ?? other ?? one, few, many);
        return new PluralForms(one, other ?? one);
    }

    /// <summary>
    /// A count with its word from the resources: <c>Loc.Count("Stats.Plays", 21)</c> gives «21 plays» or «21 прослушивание».
    /// </summary>
    /// <param name="key">
    /// The key without the form.
    /// </param>
    /// <param name="count">
    /// The count.
    /// </param>
    /// <returns>
    /// The text.
    /// </returns>
    public static string Count(string key, long count) => Plural(key).Count(count);

    /// <summary>
    /// Fills the placeholders <c>{0}</c>, <c>{1}</c> of a resource text with the formats of the interface language.
    /// </summary>
    /// <param name="format">
    /// The text from <see cref="Strings" />.
    /// </param>
    /// <param name="args">
    /// The values.
    /// </param>
    /// <returns>
    /// The text.
    /// </returns>
    public static string Format(string format, params object?[] args) =>
        string.Format(TextFormat.Current.Culture, format, args);

    private static string Get(string key, CultureInfo culture) =>
        Strings.ResourceManager.GetString(key, culture) ?? throw new InvalidOperationException($"Resource {key} is missing.");
}
