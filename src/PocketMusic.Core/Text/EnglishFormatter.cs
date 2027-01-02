using System.Globalization;

namespace PocketMusic.Core.Text;

/// <summary>
/// Numbers, counted words, durations, sizes and dates in English: the forms one and other.
/// </summary>
public sealed class EnglishFormatter : ITextFormatter
{
    private static readonly NumberFormatInfo Numbers = new() { NumberGroupSeparator = ",", NumberDecimalSeparator = "." };

    private static readonly string[] Units = ["B", "KB", "MB", "GB"];

    private static readonly string[] Months =
        ["January", "February", "March", "April", "May", "June", "July", "August", "September", "October", "November", "December"];

    private static readonly Dictionary<Noun, PluralForms> Words = new()
    {
        [Text.Noun.Track] = new("track", "tracks"),
        [Text.Noun.Album] = new("album", "albums"),
        [Text.Noun.Artist] = new("artist", "artists"),
        [Text.Noun.Playlist] = new("playlist", "playlists"),
        [Text.Noun.File] = new("file", "files"),
        [Text.Noun.Copy] = new("copy", "copies"),
        [Text.Noun.Day] = new("day", "days"),
        [Text.Noun.Hour] = new("hour", "hours"),
        [Text.Noun.Minute] = new("minute", "minutes"),
        [Text.Noun.Second] = new("second", "seconds"),
    };

    /// <inheritdoc />
    public CultureInfo Culture { get; } = CultureInfo.GetCultureInfo("en-US");

    /// <inheritdoc />
    public string Form(long count, PluralForms forms) => Math.Abs(count) == 1 ? forms.One : forms.Other;

    /// <inheritdoc />
    public string Count(long count, PluralForms forms) => $"{Number(count)} {Form(count, forms)}";

    /// <inheritdoc />
    public PluralForms Noun(Noun noun) => Words[noun];

    /// <inheritdoc />
    public string Number(decimal number) => number.ToString("#,0.############################", Numbers);

    /// <inheritdoc />
    public string Percent(int percent) => percent.ToString(Numbers) + "%";

    /// <inheritdoc />
    public string Size(long bytes, bool preciseGigabytes = false)
    {
        var (value, unit) = SiSize.Split(bytes, preciseGigabytes, Units.Length);
        return $"{Number(value)} {Units[unit]}";
    }

    /// <inheritdoc />
    public string TotalTime(TimeSpan time)
    {
        if (time == TimeSpan.Zero) return "0 min";
        if (time.Days > 0) return $"{time.Days} d" + (time.Hours == 0 ? "" : $" {time.Hours} h");
        if (time.Hours > 0) return $"{time.Hours} h" + (time.Minutes == 0 ? "" : $" {time.Minutes} min");
        return $"{Math.Max(1, time.Minutes)} min";
    }

    /// <inheritdoc />
    public string SpokenTime(TimeSpan time)
    {
        List<string> parts = [];
        if (time.TotalHours >= 1) parts.Add(Count((long)time.TotalHours, Words[Text.Noun.Hour]));
        if (time.Minutes > 0) parts.Add(Count(time.Minutes, Words[Text.Noun.Minute]));
        if (time.Seconds > 0 || parts.Count == 0) parts.Add(Count(time.Seconds, Words[Text.Noun.Second]));
        return string.Join(" ", parts);
    }

    /// <inheritdoc />
    public string SpokenTimeGenitive(TimeSpan time) => SpokenTime(time);

    /// <inheritdoc />
    public string RelativeDate(DateTimeOffset instant, DateTimeOffset now, TimeZoneInfo zone)
    {
        var today = TimeZoneInfo.ConvertTime(now, zone).Date;
        var date = TimeZoneInfo.ConvertTime(instant, zone).Date;
        return (today - date).Days switch
        {
            0 => "today",
            1 => "yesterday",
            >= 2 and <= 6 => Count((today - date).Days, Words[Text.Noun.Day]) + " ago",
            _ => Date(date, today.Year != date.Year),
        };
    }

    /// <inheritdoc />
    public string Date(DateTime date, bool withYear) => withYear
        ? FormattableString.Invariant($"{Months[date.Month - 1]} {date.Day}, {date.Year}")
        : FormattableString.Invariant($"{Months[date.Month - 1]} {date.Day}");

    /// <inheritdoc />
    public string MonthName(int month, bool genitive = false) => Months[month - 1];

    /// <inheritdoc />
    public string ShortDate(DateTime date) => date.ToString("MMM d", Culture);

    /// <inheritdoc />
    public bool HasFewAndMany => false;
}
