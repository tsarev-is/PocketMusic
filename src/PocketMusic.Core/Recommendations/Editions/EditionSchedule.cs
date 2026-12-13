using System.Globalization;

namespace PocketMusic.Core.Recommendations.Editions;

/// <summary>
/// When the editions come out, by the clock of the phone at the moment of the question: after a flight the next edition follows the new
/// time zone. Pure arithmetic over local time.
/// </summary>
public static class EditionSchedule
{
    /// <summary>
    /// The hour from which the editions of the day are made at night.
    /// </summary>
    public const int NightHour = 3;

    /// <summary>
    /// How long before its hour an edition of a list that comes out several times a day is made.
    /// </summary>
    internal static readonly TimeSpan Ahead = TimeSpan.FromHours(1);

    // The job of such a list runs this long before the hour: the system may run it some minutes late.
    private static readonly TimeSpan SlotLead = TimeSpan.FromMinutes(30);

    private const string MomentFormat = "yyyy-MM-dd'T'HH:mm";
    private const string DateFormat = "yyyy-MM-dd";
    private const string HourFormat = "yyyy-MM-dd'T'HH";

    /// <summary>
    /// The day of the last edition that has already come out by the schedule.
    /// </summary>
    /// <param name="list">
    /// The list.
    /// </param>
    /// <param name="local">
    /// Local time.
    /// </param>
    /// <returns>
    /// The day.
    /// </returns>
    public static DateOnly Due(EditionList list, DateTime local) => DateOnly.FromDateTime(DueAt(list, local));

    /// <summary>
    /// The local moment of the last edition that has already come out by the schedule.
    /// </summary>
    /// <param name="list">
    /// The list.
    /// </param>
    /// <param name="local">
    /// Local time.
    /// </param>
    /// <returns>
    /// The day and the hour.
    /// </returns>
    public static DateTime DueAt(EditionList list, DateTime local)
    {
        if (list.Every is { } step)
        {
            return local.Date.AddHours(local.Hour / step * step);
        }

        var day = DateOnly.FromDateTime(local);
        if (local.Hour < list.Hour)
        {
            day = day.AddDays(-1);
        }

        return VisibleFrom(list, list.Day is { } weekday ? day.AddDays(-(((int)day.DayOfWeek - (int)weekday + 7) % 7)) : day);
    }

    /// <summary>
    /// The day of the next edition.
    /// </summary>
    /// <param name="list">
    /// The list.
    /// </param>
    /// <param name="local">
    /// Local time.
    /// </param>
    /// <returns>
    /// The day.
    /// </returns>
    public static DateOnly Next(EditionList list, DateTime local) => DateOnly.FromDateTime(NextAt(list, local));

    /// <summary>
    /// The local moment of the next edition.
    /// </summary>
    /// <param name="list">
    /// The list.
    /// </param>
    /// <param name="local">
    /// Local time.
    /// </param>
    /// <returns>
    /// The day and the hour.
    /// </returns>
    public static DateTime NextAt(EditionList list, DateTime local) =>
        list.Every is { } step ? DueAt(list, local).AddHours(step) : DueAt(list, local).AddDays(list.Day is null ? 1 : 7);

    /// <summary>
    /// The edition to make now: the one of today once the night has begun, also before its hour, otherwise the last one that is out.
    /// </summary>
    /// <param name="list">
    /// The list.
    /// </param>
    /// <param name="local">
    /// Local time.
    /// </param>
    /// <returns>
    /// The day of the edition.
    /// </returns>
    public static DateOnly Target(EditionList list, DateTime local) => DateOnly.FromDateTime(TargetAt(list, local));

    /// <summary>
    /// The local moment of the edition to make now. A list of several editions a day gets the next one within <see cref="Ahead"/> of its hour.
    /// </summary>
    /// <param name="list">
    /// The list.
    /// </param>
    /// <param name="local">
    /// Local time.
    /// </param>
    /// <returns>
    /// The day and the hour of the edition.
    /// </returns>
    public static DateTime TargetAt(EditionList list, DateTime local)
    {
        var next = NextAt(list, local);
        return (list.Every is null ? next.Date == local.Date && local.Hour >= NightHour : next - local <= Ahead) ? next : DueAt(list, local);
    }

    /// <summary>
    /// The local moment an edition comes out.
    /// </summary>
    /// <param name="list">
    /// The list.
    /// </param>
    /// <param name="day">
    /// The day of the edition.
    /// </param>
    /// <returns>
    /// Local time.
    /// </returns>
    public static DateTime VisibleFrom(EditionList list, DateOnly day) => day.ToDateTime(new TimeOnly(list.Hour, 0));

    /// <summary>
    /// The Monday that begins the week of the shelf «Можно скачать»: from its midnight the search already works for the new week.
    /// </summary>
    /// <param name="local">
    /// Local time.
    /// </param>
    /// <returns>
    /// The day of «Открытия недели».
    /// </returns>
    public static DateOnly ShelfWeek(DateTime local)
    {
        var next = Next(EditionCatalog.Discoveries, local);
        return next == DateOnly.FromDateTime(local) ? next : Due(EditionCatalog.Discoveries, local);
    }

    /// <summary>
    /// When the next night begins.
    /// </summary>
    /// <param name="now">
    /// The moment of the question.
    /// </param>
    /// <param name="zone">
    /// The time zone of the phone.
    /// </param>
    /// <returns>
    /// The next three in the morning, always later than <paramref name="now"/>.
    /// </returns>
    public static DateTimeOffset NextNight(DateTimeOffset now, TimeZoneInfo zone) => Next(now, zone, [NightHour]);

    /// <summary>
    /// When the next search for candidates with their fragments begins.
    /// </summary>
    /// <param name="now">
    /// The moment of the question.
    /// </param>
    /// <param name="zone">
    /// The time zone of the phone.
    /// </param>
    /// <returns>
    /// The next midnight, always later than <paramref name="now"/>.
    /// </returns>
    public static DateTimeOffset NextMidnight(DateTimeOffset now, TimeZoneInfo zone) => Next(now, zone, [0]);

    /// <summary>
    /// When «Сейчас подходит» is made next: half an hour before it comes out.
    /// </summary>
    /// <param name="now">
    /// The moment of the question.
    /// </param>
    /// <param name="zone">
    /// The time zone of the phone.
    /// </param>
    /// <returns>
    /// The moment, always later than <paramref name="now"/>.
    /// </returns>
    public static DateTimeOffset NextSlot(DateTimeOffset now, TimeZoneInfo zone) => Next(now + SlotLead, zone, [.. Hours(EditionCatalog.RightNow)]) - SlotLead;

    /// <summary>
    /// When the lists on the screen may have to look different: an edition comes out, or the day changes under «Обновится завтра».
    /// </summary>
    /// <param name="now">
    /// The moment of the question.
    /// </param>
    /// <param name="zone">
    /// The time zone of the phone.
    /// </param>
    /// <returns>
    /// The next such moment, always later than <paramref name="now"/>.
    /// </returns>
    public static DateTimeOffset NextChange(DateTimeOffset now, TimeZoneInfo zone) => Next(now, zone, [0, .. EditionCatalog.All.SelectMany(Hours)]);

    private static IEnumerable<int> Hours(EditionList list)
    {
        for (var hour = list.Hour; hour < 24; hour += list.Every ?? 24)
        {
            yield return hour;
        }
    }

    /// <summary>
    /// When the last night began: what is made once a night is of this night when it is not older.
    /// </summary>
    /// <param name="now">
    /// The moment.
    /// </param>
    /// <param name="zone">
    /// The time zone of the phone.
    /// </param>
    /// <returns>
    /// The moment, not later than <paramref name="now"/>.
    /// </returns>
    public static DateTimeOffset LastNight(DateTimeOffset now, TimeZoneInfo zone)
    {
        var today = TimeZoneInfo.ConvertTime(now, zone).Date;
        return new[] { today, today.AddDays(-1) }.Select(day => ToUtc(day.AddHours(NightHour), zone)).First(at => at <= now);
    }

    private static DateTimeOffset Next(DateTimeOffset now, TimeZoneInfo zone, int[] hours)
    {
        var today = TimeZoneInfo.ConvertTime(now, zone).Date;
        return hours.SelectMany(hour => new[] { today.AddHours(hour), today.AddDays(1).AddHours(hour) }).Select(local => ToUtc(local, zone)).Where(at => at > now).Min();
    }

    /// <summary>
    /// The UTC moment of a local time. A time the clock skips in spring counts as the first one after the gap.
    /// </summary>
    /// <param name="local">
    /// Local time.
    /// </param>
    /// <param name="zone">
    /// The time zone.
    /// </param>
    /// <returns>
    /// The moment.
    /// </returns>
    public static DateTimeOffset ToUtc(DateTime local, TimeZoneInfo zone)
    {
        local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        while (zone.IsInvalidTime(local))
        {
            local = local.AddMinutes(30);
        }

        return new DateTimeOffset(local, zone.GetUtcOffset(local)).ToUniversalTime();
    }

    internal static string Format(DateOnly day) => day.ToString(DateFormat, CultureInfo.InvariantCulture);

    /// <summary>
    /// The edition in <c>generated_issue.issue_date</c>: its day, and the hour when the day has several («2026-12-14T08»).
    /// </summary>
    internal static string Key(EditionList list, DateTime at) => at.ToString(list.Every is null ? DateFormat : HourFormat, CultureInfo.InvariantCulture);

    /// <summary>
    /// The local moment of an edition by its <see cref="Key"/>.
    /// </summary>
    internal static DateTime ParseKey(EditionList list, string key) => list.Every is null ? VisibleFrom(list, ParseDay(key))
        : DateTime.ParseExact(key, HourFormat, CultureInfo.InvariantCulture);

    internal static string Format(DateTime moment) => moment.ToString(MomentFormat, CultureInfo.InvariantCulture);

    internal static DateTime ParseMoment(string moment) => DateTime.ParseExact(moment, MomentFormat, CultureInfo.InvariantCulture);

    internal static DateOnly ParseDay(string day) => DateOnly.ParseExact(day, DateFormat, CultureInfo.InvariantCulture);
}
