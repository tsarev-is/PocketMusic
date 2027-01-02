using System.Globalization;

namespace PocketMusic.Core.Text;

/// <summary>
/// The formatter of the interface language, chosen by <see cref="CultureInfo.CurrentUICulture" />, and shortcuts to it.
/// </summary>
public static class TextFormat
{
    /// <summary>
    /// The English formatter.
    /// </summary>
    public static ITextFormatter English { get; } = new EnglishFormatter();

    /// <summary>
    /// The Russian formatter.
    /// </summary>
    public static ITextFormatter Russian { get; } = new RussianFormatter();

    private static readonly Dictionary<string, ITextFormatter> s_all = new(StringComparer.Ordinal)
    {
        [UiLanguage.English] = English,
        [UiLanguage.Spanish] = new LanguageFormatter(LanguageWords.Spanish),
        [UiLanguage.Portuguese] = new LanguageFormatter(LanguageWords.Portuguese),
        [UiLanguage.German] = new LanguageFormatter(LanguageWords.German),
        [UiLanguage.Turkish] = new LanguageFormatter(LanguageWords.Turkish),
        [UiLanguage.Polish] = new LanguageFormatter(LanguageWords.Polish),
        [UiLanguage.Russian] = Russian,
    };

    /// <summary>
    /// The formatter of the current interface language, English for a language the interface does not have.
    /// </summary>
    public static ITextFormatter Current => For(CultureInfo.CurrentUICulture);

    /// <summary>
    /// The formatter of a culture.
    /// </summary>
    /// <param name="culture">
    /// The culture.
    /// </param>
    /// <returns>
    /// The one of its language, otherwise English.
    /// </returns>
    public static ITextFormatter For(CultureInfo culture) =>
        s_all.GetValueOrDefault(culture.TwoLetterISOLanguageName, English);

    /// <summary>
    /// A number in the interface language.
    /// </summary>
    /// <param name="number">
    /// The number.
    /// </param>
    /// <returns>
    /// The text.
    /// </returns>
    public static string Number(decimal number) => Current.Number(number);

    /// <summary>
    /// A share in percent in the interface language.
    /// </summary>
    /// <param name="percent">
    /// The whole percents.
    /// </param>
    /// <returns>
    /// The text.
    /// </returns>
    public static string Percent(int percent) => Current.Percent(percent);

    /// <summary>
    /// A size in the interface language.
    /// </summary>
    /// <param name="bytes">
    /// The size in bytes.
    /// </param>
    /// <param name="preciseGigabytes">
    /// Keep one decimal for gigabytes of ten and more.
    /// </param>
    /// <returns>
    /// The text.
    /// </returns>
    public static string Size(long bytes, bool preciseGigabytes = false) => Current.Size(bytes, preciseGigabytes);

    /// <summary>
    /// Joins the available parts of a subtitle without leaving a separator beside a missing credit.
    /// </summary>
    public static string JoinParts(params string?[] parts) =>
        string.Join(" · ", parts.Where(part => !string.IsNullOrWhiteSpace(part)));

    /// <summary>
    /// A track position or duration: «3:45», «1:02:03»; the same in every language.
    /// </summary>
    /// <param name="time">
    /// The time.
    /// </param>
    /// <returns>
    /// The text.
    /// </returns>
    public static string TrackTime(TimeSpan time) => time.TotalHours >= 1
        ? FormattableString.Invariant($"{(long)time.TotalHours}:{time.Minutes:D2}:{time.Seconds:D2}")
        : FormattableString.Invariant($"{time.Minutes}:{time.Seconds:D2}");

    /// <summary>
    /// The time left with a minus sign: «-2:33».
    /// </summary>
    /// <param name="time">
    /// The time left.
    /// </param>
    /// <returns>
    /// The text.
    /// </returns>
    public static string RemainingTime(TimeSpan time) => "−" + TrackTime(time.Duration());

    /// <summary>
    /// An aggregate length in the interface language.
    /// </summary>
    /// <param name="time">
    /// The length.
    /// </param>
    /// <returns>
    /// The text.
    /// </returns>
    public static string TotalTime(TimeSpan time) => Current.TotalTime(time);

    /// <summary>
    /// A duration in full words in the interface language.
    /// </summary>
    /// <param name="time">
    /// The duration.
    /// </param>
    /// <returns>
    /// The text.
    /// </returns>
    public static string SpokenTime(TimeSpan time) => Current.SpokenTime(time);

    /// <summary>
    /// A duration in full words after «of» in the interface language.
    /// </summary>
    /// <param name="time">
    /// The duration.
    /// </param>
    /// <returns>
    /// The text.
    /// </returns>
    public static string SpokenTimeGenitive(TimeSpan time) => Current.SpokenTimeGenitive(time);
}
