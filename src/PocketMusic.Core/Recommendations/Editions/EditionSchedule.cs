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

    private const string MomentFormat = "yyyy-MM-dd'T'HH:mm";
    private const string DateFormat = "yyyy-MM-dd";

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
    public static DateOnly Due(EditionList list, DateTime local)
    {
        var day = DateOnly.FromDateTime(local);
        if (local.Hour < list.Hour)
        {
            day = day.AddDays(-1);
        }

        return list.Day is { } weekday ? day.AddDays(-(((int)day.DayOfWeek - (int)weekday + 7) % 7)) : day;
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
    public static DateOnly Next(EditionList list, DateTime local) => Due(list, local).AddDays(list.Day is null ? 1 : 7);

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
    public static DateOnly Target(EditionList list, DateTime local)
    {
        var next = Next(list, local);
        return next == DateOnly.FromDateTime(local) && local.Hour >= NightHour ? next : Due(list, local);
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
    /// The Monday that begins the week of the shelf «Можно скачать»: from the night of Sunday the search already works for the new week.
    /// </summary>
    /// <param name="local">
    /// Local time.
    /// </param>
    /// <returns>
    /// The day of «Открытия недели».
    /// </returns>
    public static DateOnly ShelfWeek(DateTime local) => Target(EditionCatalog.Discoveries, local);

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
    public static DateTimeOffset NextChange(DateTimeOffset now, TimeZoneInfo zone) => Next(now, zone, [0, .. EditionCatalog.All.Select(list => list.Hour)]);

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

    internal static string Format(DateTime moment) => moment.ToString(MomentFormat, CultureInfo.InvariantCulture);

    internal static DateTime ParseMoment(string moment) => DateTime.ParseExact(moment, MomentFormat, CultureInfo.InvariantCulture);

    internal static DateOnly ParseDay(string day) => DateOnly.ParseExact(day, DateFormat, CultureInfo.InvariantCulture);
}
