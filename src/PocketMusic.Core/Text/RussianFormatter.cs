using System.Globalization;

namespace PocketMusic.Core.Text;

/// <summary>
/// Numbers, counted words, durations, sizes and dates in Russian: the forms one, few and many.
/// </summary>
public sealed class RussianFormatter : ITextFormatter
{
    private static readonly NumberFormatInfo Numbers = new() { NumberGroupSeparator = " ", NumberDecimalSeparator = "," };

    private static readonly string[] Units = ["Б", "КБ", "МБ", "ГБ"];

    private static readonly string[] Months =
        ["январь", "февраль", "март", "апрель", "май", "июнь", "июль", "август", "сентябрь", "октябрь", "ноябрь", "декабрь"];

    private static readonly string[] MonthsGenitive =
        ["января", "февраля", "марта", "апреля", "мая", "июня", "июля", "августа", "сентября", "октября", "ноября", "декабря"];

    private static readonly Dictionary<Noun, PluralForms> Words = new()
    {
        [Text.Noun.Track] = Ru("трек", "трека", "треков"),
        [Text.Noun.Album] = Ru("альбом", "альбома", "альбомов"),
        [Text.Noun.Artist] = Ru("исполнитель", "исполнителя", "исполнителей"),
        [Text.Noun.Playlist] = Ru("плейлист", "плейлиста", "плейлистов"),
        [Text.Noun.File] = Ru("файл", "файла", "файлов"),
        [Text.Noun.Copy] = Ru("копия", "копии", "копий"),
        [Text.Noun.Day] = Ru("день", "дня", "дней"),
        [Text.Noun.Hour] = Ru("час", "часа", "часов"),
        [Text.Noun.Minute] = Ru("минута", "минуты", "минут"),
        [Text.Noun.Second] = Ru("секунда", "секунды", "секунд"),
    };

    private static readonly PluralForms HoursGenitive = Ru("часа", "часов", "часов");
    private static readonly PluralForms MinutesGenitive = Ru("минуты", "минут", "минут");
    private static readonly PluralForms SecondsGenitive = Ru("секунды", "секунд", "секунд");

    /// <inheritdoc />
    public CultureInfo Culture { get; } = CultureInfo.GetCultureInfo("ru-RU");

    /// <inheritdoc />
    public string Form(long count, PluralForms forms)
    {
        int ending = (int)Math.Abs(count % 100);
        var many = forms.Many ?? forms.Other;
        if (ending is >= 11 and <= 14) return many;
        return (ending % 10) switch { 1 => forms.One, >= 2 and <= 4 => forms.Few ?? forms.Other, _ => many };
    }

    /// <inheritdoc />
    public string Count(long count, PluralForms forms) => $"{Number(count)} {Form(count, forms)}";

    /// <inheritdoc />
    public PluralForms Noun(Noun noun) => Words[noun];

    /// <inheritdoc />
    public string Number(decimal number) => number.ToString("#,0.############################", Numbers);

    /// <inheritdoc />
    public string Percent(int percent) => percent.ToString(Numbers) + "\u00a0%";

    /// <inheritdoc />
    public string Size(long bytes, bool preciseGigabytes = false)
    {
        var (value, unit) = SiSize.Split(bytes, preciseGigabytes, Units.Length);
        return $"{Number(value)} {Units[unit]}";
    }

    /// <inheritdoc />
    public string TotalTime(TimeSpan time)
    {
        if (time == TimeSpan.Zero) return "0 мин";
        if (time.Days > 0) return $"{time.Days} сут" + (time.Hours == 0 ? "" : $" {time.Hours} ч");
        if (time.Hours > 0) return $"{time.Hours} ч" + (time.Minutes == 0 ? "" : $" {time.Minutes} мин");
        return $"{Math.Max(1, time.Minutes)} мин";
    }

    /// <inheritdoc />
    public string SpokenTime(TimeSpan time) =>
        Spoken(time, Words[Text.Noun.Hour], Words[Text.Noun.Minute], Words[Text.Noun.Second]);

    /// <inheritdoc />
    public string SpokenTimeGenitive(TimeSpan time) => Spoken(time, HoursGenitive, MinutesGenitive, SecondsGenitive);

    /// <inheritdoc />
    public string RelativeDate(DateTimeOffset instant, DateTimeOffset now, TimeZoneInfo zone)
    {
        var today = TimeZoneInfo.ConvertTime(now, zone).Date;
        var date = TimeZoneInfo.ConvertTime(instant, zone).Date;
        return (today - date).Days switch
        {
            0 => "сегодня",
            1 => "вчера",
            >= 2 and <= 6 => Count((today - date).Days, Words[Text.Noun.Day]) + " назад",
            _ => Date(date, today.Year != date.Year),
        };
    }

    /// <inheritdoc />
    public string Date(DateTime date, bool withYear) => withYear
        ? FormattableString.Invariant($"{date.Day} {MonthsGenitive[date.Month - 1]} {date.Year}")
        : FormattableString.Invariant($"{date.Day} {MonthsGenitive[date.Month - 1]}");

    /// <inheritdoc />
    public string MonthName(int month, bool genitive = false) => genitive ? MonthsGenitive[month - 1] : Months[month - 1];

    private static PluralForms Ru(string one, string few, string many) => new(one, many, few, many);

    private string Spoken(TimeSpan time, PluralForms hour, PluralForms minute, PluralForms second)
    {
        List<string> parts = [];
        if (time.TotalHours >= 1) parts.Add(Count((long)time.TotalHours, hour));
        if (time.Minutes > 0) parts.Add(Count(time.Minutes, minute));
        if (time.Seconds > 0 || parts.Count == 0) parts.Add(Count(time.Seconds, second));
        return string.Join(" ", parts);
    }

    /// <inheritdoc />
    public string ShortDate(DateTime date)
    {
        var day = date.ToString("d MMM", Culture);
        return day.EndsWith('.') || date.Month == 5 ? day : day + ".";
    }

    /// <inheritdoc />
    public bool HasFewAndMany => true;
}
