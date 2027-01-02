using System.Globalization;

namespace PocketMusic.Core.Text;

/// <summary>
/// Numbers, counted words, durations, sizes and dates in one interface language.
/// </summary>
public interface ITextFormatter
{
    /// <summary>
    /// The culture of the language: its month names and date patterns.
    /// </summary>
    CultureInfo Culture { get; }

    /// <summary>
    /// The form of a counted word.
    /// </summary>
    /// <param name="count">
    /// The count.
    /// </param>
    /// <param name="forms">
    /// The forms of the word in this language.
    /// </param>
    /// <returns>
    /// The word alone.
    /// </returns>
    string Form(long count, PluralForms forms);

    /// <summary>
    /// A count with its word.
    /// </summary>
    /// <param name="count">
    /// The count.
    /// </param>
    /// <param name="forms">
    /// The forms of the word in this language.
    /// </param>
    /// <returns>
    /// «21 tracks», «21 трек».
    /// </returns>
    string Count(long count, PluralForms forms);

    /// <summary>
    /// The forms of a common counted word in this language.
    /// </summary>
    /// <param name="noun">
    /// The word.
    /// </param>
    /// <returns>
    /// Its forms.
    /// </returns>
    PluralForms Noun(Noun noun);

    /// <summary>
    /// A number with grouped thousands, independent of the ambient culture.
    /// </summary>
    /// <param name="number">
    /// The number.
    /// </param>
    /// <returns>
    /// «12,400.5», «12 400,5».
    /// </returns>
    string Number(decimal number);

    /// <summary>
    /// A share in percent.
    /// </summary>
    /// <param name="percent">
    /// The whole percents.
    /// </param>
    /// <returns>
    /// «45%», «45 %».
    /// </returns>
    string Percent(int percent);

    /// <summary>
    /// A size in decimal (SI) units.
    /// </summary>
    /// <param name="bytes">
    /// The size in bytes, not negative.
    /// </param>
    /// <param name="preciseGigabytes">
    /// Keep one decimal for gigabytes of ten and more.
    /// </param>
    /// <returns>
    /// «1.2 GB», «1,2 ГБ».
    /// </returns>
    string Size(long bytes, bool preciseGigabytes = false);

    /// <summary>
    /// The aggregate length of a list or a period.
    /// </summary>
    /// <param name="time">
    /// The length.
    /// </param>
    /// <returns>
    /// «1 h 12 min», «1 ч 12 мин».
    /// </returns>
    string TotalTime(TimeSpan time);

    /// <summary>
    /// A duration for TalkBack, in full words.
    /// </summary>
    /// <param name="time">
    /// The duration.
    /// </param>
    /// <returns>
    /// «4 minutes 24 seconds», «4 минуты 24 секунды».
    /// </returns>
    string SpokenTime(TimeSpan time);

    /// <summary>
    /// A duration for TalkBack after «of» («из»): the Russian genitive, the English plain form.
    /// </summary>
    /// <param name="time">
    /// The duration.
    /// </param>
    /// <returns>
    /// «4 minutes», «4 минут».
    /// </returns>
    string SpokenTimeGenitive(TimeSpan time);

    /// <summary>
    /// A day relative to today on the phone.
    /// </summary>
    /// <param name="instant">
    /// The moment to describe.
    /// </param>
    /// <param name="now">
    /// The current moment.
    /// </param>
    /// <param name="zone">
    /// The time zone of the phone.
    /// </param>
    /// <returns>
    /// «today», «yesterday», «2 days ago», «December 2», «March 12, 2025».
    /// </returns>
    string RelativeDate(DateTimeOffset instant, DateTimeOffset now, TimeZoneInfo zone);

    /// <summary>
    /// A calendar date with the month in words.
    /// </summary>
    /// <param name="date">
    /// The date.
    /// </param>
    /// <param name="withYear">
    /// Whether to add the year.
    /// </param>
    /// <returns>
    /// «December 2», «2 декабря», «March 12, 2025», «12 марта 2025».
    /// </returns>
    string Date(DateTime date, bool withYear);

    /// <summary>
    /// The name of a month.
    /// </summary>
    /// <param name="month">
    /// The month, 1 to 12.
    /// </param>
    /// <param name="genitive">
    /// The Russian genitive («декабря») instead of the nominative («декабрь»); English has one form.
    /// </param>
    /// <returns>
    /// «December», «декабрь», «декабря».
    /// </returns>
    string MonthName(int month, bool genitive = false);

    /// <summary>
    /// A day without its year, with a short month, for a name.
    /// </summary>
    /// <param name="date">
    /// The day.
    /// </param>
    /// <returns>
    /// «Jan 5», «5 янв.».
    /// </returns>
    string ShortDate(DateTime date);

    /// <summary>
    /// Whether the language has two plurals: the texts with a number then have <c>.Few</c> and <c>.Many</c> in place of <c>.Other</c>.
    /// </summary>
    bool HasFewAndMany { get; }
}
