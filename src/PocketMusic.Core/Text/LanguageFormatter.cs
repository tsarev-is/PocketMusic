using System.Globalization;

namespace PocketMusic.Core.Text;

/// <summary>
/// The formatter of a language whose rules fit into words and patterns: what it says is in <see cref="LanguageWords" />. English and Russian have
/// formatters of their own.
/// </summary>
/// <param name="words">
/// The words and the patterns.
/// </param>
public sealed class LanguageFormatter(LanguageWords words) : ITextFormatter
{
    private readonly NumberFormatInfo _numbers = new() { NumberGroupSeparator = words.Thousands, NumberDecimalSeparator = "," };

    private static readonly string[] s_units = ["B", "KB", "MB", "GB"];

    /// <inheritdoc />
    public CultureInfo Culture { get; } = CultureInfo.GetCultureInfo(words.Culture);

    /// <inheritdoc />
    public bool HasFewAndMany => words.Plural is not null;

    /// <inheritdoc />
    public string Form(long count, PluralForms forms)
    {
        var absolute = Math.Abs(count);
        return absolute == 1 ? forms.One : words.Plural?.Invoke(absolute) switch
        {
            true => forms.Few ?? forms.Other,
            false => forms.Many ?? forms.Other,
            null => forms.Other,
        };
    }

    /// <inheritdoc />
    public string Count(long count, PluralForms forms) => $"{Number(count)} {Form(count, forms)}";

    /// <inheritdoc />
    public PluralForms Noun(Noun noun) => words.Nouns[(int)noun];

    /// <inheritdoc />
    public string Number(decimal number) => number.ToString("#,0.############################", _numbers);

    /// <inheritdoc />
    public string Percent(int percent) => string.Format(CultureInfo.InvariantCulture, words.Percent, percent);

    /// <inheritdoc />
    public string Size(long bytes, bool preciseGigabytes = false)
    {
        var (value, unit) = SiSize.Split(bytes, preciseGigabytes, s_units.Length);
        return $"{Number(value)} {s_units[unit]}";
    }

    /// <inheritdoc />
    public string TotalTime(TimeSpan time)
    {
        var (day, hour, minute) = words.ShortUnits;
        if (time == TimeSpan.Zero) return $"0 {minute}";
        if (time.Days > 0) return $"{time.Days} {day}" + (time.Hours == 0 ? "" : $" {time.Hours} {hour}");
        if (time.Hours > 0) return $"{time.Hours} {hour}" + (time.Minutes == 0 ? "" : $" {time.Minutes} {minute}");
        return $"{Math.Max(1, time.Minutes)} {minute}";
    }

    /// <inheritdoc />
    public string SpokenTime(TimeSpan time) => Spoken(time, Noun(Text.Noun.Hour), Noun(Text.Noun.Minute), Noun(Text.Noun.Second));

    /// <inheritdoc />
    public string SpokenTimeGenitive(TimeSpan time) =>
        words.TimeGenitive is [var hour, var minute, var second] ? Spoken(time, hour, minute, second) : SpokenTime(time);

    /// <inheritdoc />
    public string RelativeDate(DateTimeOffset instant, DateTimeOffset now, TimeZoneInfo zone)
    {
        var today = TimeZoneInfo.ConvertTime(now, zone).Date;
        var date = TimeZoneInfo.ConvertTime(instant, zone).Date;
        return (today - date).Days switch
        {
            0 => words.Today,
            1 => words.Yesterday,
            >= 2 and <= 6 => string.Format(CultureInfo.InvariantCulture, words.DaysAgo, (today - date).Days),
            _ => Date(date, today.Year != date.Year),
        };
    }

    /// <inheritdoc />
    public string Date(DateTime date, bool withYear) => string.Format(CultureInfo.InvariantCulture, withYear ? words.DateWithYear : words.Date,
        date.Day, MonthName(date.Month, genitive: true), date.Year);

    /// <inheritdoc />
    public string ShortDate(DateTime date) => string.Format(CultureInfo.InvariantCulture, words.Date, date.Day, words.ShortMonths[date.Month - 1]);

    /// <inheritdoc />
    public string MonthName(int month, bool genitive = false) => (genitive ? words.MonthsGenitive ?? words.Months : words.Months)[month - 1];

    private string Spoken(TimeSpan time, PluralForms hour, PluralForms minute, PluralForms second)
    {
        List<string> parts = [];
        if (time.TotalHours >= 1) parts.Add(Count((long)time.TotalHours, hour));
        if (time.Minutes > 0) parts.Add(Count(time.Minutes, minute));
        if (time.Seconds > 0 || parts.Count == 0) parts.Add(Count(time.Seconds, second));
        return string.Join(" ", parts);
    }
}
