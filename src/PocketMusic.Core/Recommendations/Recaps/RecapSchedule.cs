using PocketMusic.Core.Recommendations.Editions;

namespace PocketMusic.Core.Recommendations.Recaps;

/// <summary>
/// What a recap sums up.
/// </summary>
public enum RecapKind
{
    /// <summary>
    /// «Итоги месяца».
    /// </summary>
    Month,

    /// <summary>
    /// «Мой год».
    /// </summary>
    Year,
}

/// <summary>
/// The days a recap counts.
/// </summary>
/// <param name="Kind">
/// The month or the year.
/// </param>
/// <param name="Start">
/// The first day.
/// </param>
/// <param name="End">
/// The last day: in December yesterday for the year, otherwise the end of the month or the year.
/// </param>
public sealed record RecapPeriod(RecapKind Kind, DateOnly Start, DateOnly End)
{
    /// <summary>
    /// A whole calendar month.
    /// </summary>
    /// <param name="day">
    /// Any day of it.
    /// </param>
    /// <returns>
    /// The period.
    /// </returns>
    public static RecapPeriod Month(DateOnly day)
    {
        var start = new DateOnly(day.Year, day.Month, 1);
        return new RecapPeriod(RecapKind.Month, start, start.AddMonths(1).AddDays(-1));
    }

    /// <summary>
    /// A year from its first day.
    /// </summary>
    /// <param name="year">
    /// The year.
    /// </param>
    /// <param name="end">
    /// The last counted day, or <see langword="null"/> for the whole year.
    /// </param>
    /// <returns>
    /// The period.
    /// </returns>
    public static RecapPeriod Year(int year, DateOnly? end = null) => new(RecapKind.Year, new DateOnly(year, 1, 1), end ?? new DateOnly(year, 12, 31));
}

/// <summary>
/// When the recaps come out, by the clock of the phone: at six in the morning, on the first of a month for the month before, every day of
/// December for the year until yesterday, and on 1 January for the whole year before. Pure arithmetic over local time.
/// </summary>
public static class RecapSchedule
{
    /// <summary>
    /// The hour a recap comes out.
    /// </summary>
    public const int Hour = 6;

    private const int ZoneSpanHours = 26;

    /// <summary>
    /// How long «Главная» shows the recap of a month.
    /// </summary>
    public static readonly TimeSpan MonthOnHome = TimeSpan.FromDays(7);

    /// <summary>
    /// The last recap of a month that should be out.
    /// </summary>
    /// <param name="local">
    /// Local time.
    /// </param>
    /// <returns>
    /// The month.
    /// </returns>
    public static RecapPeriod DueMonth(DateTime local)
    {
        var day = IssueDay(local);
        return RecapPeriod.Month(new DateOnly(day.Year, day.Month, 1).AddDays(-1));
    }

    /// <summary>
    /// The last recap of a year that should be out.
    /// </summary>
    /// <param name="local">
    /// Local time.
    /// </param>
    /// <returns>
    /// In December this year until yesterday, otherwise the whole year before.
    /// </returns>
    public static RecapPeriod DueYear(DateTime local)
    {
        var day = IssueDay(local);
        return day.Month == 12 ? RecapPeriod.Year(day.Year, day.AddDays(-1)) : RecapPeriod.Year(day.Year - 1);
    }

    /// <summary>
    /// Whether «Главная» shows the year now: from the first issue of December until 31 January.
    /// </summary>
    /// <param name="local">
    /// Local time.
    /// </param>
    /// <returns>
    /// <see langword="true"/> in these two months.
    /// </returns>
    public static bool IsYearOnHome(DateTime local) => local.Month == 1 || IssueDay(local).Month == 12;

    /// <summary>
    /// The next moment a recap comes out.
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
    public static DateTimeOffset Next(DateTimeOffset now, TimeZoneInfo zone)
    {
        for (var day = TimeZoneInfo.ConvertTime(now, zone).Date; ; day = day.AddDays(1))
        {
            if ((day.Day == 1 || day.Month == 12) && EditionSchedule.ToUtc(day.AddHours(Hour), zone) is var at && at > now)
            {
                return at;
            }
        }
    }

    /// <summary>
    /// Whether the system job has to be armed, when the app starts, comes to the front or changes the time zone.
    /// </summary>
    /// <param name="pending">
    /// The moment the waiting job was armed for, or <see langword="null"/> when there is none.
    /// </param>
    /// <param name="now">
    /// The moment of the question.
    /// </param>
    /// <param name="zone">
    /// The time zone of the phone.
    /// </param>
    /// <returns>
    /// The moment to arm it for, or <see langword="null"/> to leave the job alone: it stands right, or its time has come and it runs or
    /// waits for the battery. It is <paramref name="now"/> when a flight to the east has taken the clock past the hour the job waited for; in
    /// December a change of the zone may ask for a run that finds nothing to do.
    /// </returns>
    public static DateTimeOffset? Arm(DateTimeOffset? pending, DateTimeOffset now, TimeZoneInfo zone)
    {
        var next = Next(now, zone);
        if (pending is not { } at)
        {
            return next;
        }

        if (at <= now || at == next)
        {
            return null;
        }

        // The same hour on the wall is at most 26 hours apart between two zones.
        return Next(at - TimeSpan.FromHours(ZoneSpanHours) - TimeSpan.FromTicks(1), zone) <= now ? now : next;
    }

    // Until six in the morning the issues of yesterday are the last ones.
    private static DateOnly IssueDay(DateTime local) => DateOnly.FromDateTime(local).AddDays(local.Hour < Hour ? -1 : 0);
}
