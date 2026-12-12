namespace PocketMusic.Core.Text;

/// <summary>
/// The forms of a counted word in one language: English uses <see cref="One" /> and <see cref="Other" />, Russian
/// <see cref="One" />, <see cref="Few" /> and <see cref="Many" />.
/// </summary>
/// <param name="One">
/// The form for one («track», «трек»).
/// </param>
/// <param name="Other">
/// The English form for every other count («tracks»).
/// </param>
/// <param name="Few">
/// The Russian form for 2–4 («трека»).
/// </param>
/// <param name="Many">
/// The Russian form for 5–20 and zero («треков»).
/// </param>
public readonly record struct PluralForms(string One, string Other, string? Few = null, string? Many = null)
{
    /// <summary>
    /// The form of the word for a count in the interface language.
    /// </summary>
    /// <param name="count">
    /// The count.
    /// </param>
    /// <returns>
    /// The word alone.
    /// </returns>
    public string Form(long count) => TextFormat.Current.Form(count, this);

    /// <summary>
    /// A count with the word in the interface language.
    /// </summary>
    /// <param name="count">
    /// The count.
    /// </param>
    /// <returns>
    /// For example «21 tracks» or «21 трек».
    /// </returns>
    public string Count(long count) => TextFormat.Current.Count(count, this);
}
