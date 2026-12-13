using PocketMusic.Core.Recommendations.Recaps;

namespace PocketMusic.Tests.Recaps;

/// <summary>
/// When the recaps come out, by the clock on the wall.
/// </summary>
public sealed class RecapScheduleTests
{
    private static readonly TimeZoneInfo Moscow = TimeZoneInfo.CreateCustomTimeZone("msk", TimeSpan.FromHours(3), "msk", "msk");
    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.CreateCustomTimeZone("ny", TimeSpan.FromHours(-5), "ny", "ny");

    [TestCase("2026-01-31T23:59", "2025-12-01", "2025-12-31")]
    [TestCase("2026-02-01T05:59", "2025-12-01", "2025-12-31")]
    [TestCase("2026-02-01T06:00", "2026-01-01", "2026-01-31")]
    [TestCase("2026-03-01T06:00", "2026-02-01", "2026-02-28")]
    [TestCase("2028-03-01T06:00", "2028-02-01", "2028-02-29")]
    [TestCase("2026-12-31T12:00", "2026-11-01", "2026-11-30")]
    [TestCase("2027-01-01T06:00", "2026-12-01", "2026-12-31")]
    public void AMonthComesOutOnTheFirstOfTheNextAtSix(string local, string start, string end) =>
        Assert.That(RecapSchedule.DueMonth(DateTime.Parse(local)), Is.EqualTo(new RecapPeriod(RecapKind.Month, DateOnly.Parse(start), DateOnly.Parse(end))));

    [TestCase("2026-11-30T12:00", "2025-01-01", "2025-12-31")]
    [TestCase("2026-12-01T05:59", "2025-01-01", "2025-12-31")]
    [TestCase("2026-12-01T06:00", "2026-01-01", "2026-11-30")]
    [TestCase("2026-12-10T06:00", "2026-01-01", "2026-12-09")]
    [TestCase("2026-12-31T06:00", "2026-01-01", "2026-12-30")]
    [TestCase("2027-01-01T05:59", "2026-01-01", "2026-12-30")]
    [TestCase("2027-01-01T06:00", "2026-01-01", "2026-12-31")]
    public void AYearIsRenewedEveryDayOfDecemberAndFinalOnNewYearsDay(string local, string start, string end) =>
        Assert.That(RecapSchedule.DueYear(DateTime.Parse(local)), Is.EqualTo(new RecapPeriod(RecapKind.Year, DateOnly.Parse(start), DateOnly.Parse(end))));

    [TestCase("2026-12-01T05:59", false)]
    [TestCase("2026-12-01T06:00", true)]
    [TestCase("2027-01-01T00:30", true)]
    [TestCase("2027-01-31T23:59", true)]
    [TestCase("2027-02-01T00:00", false)]
    public void TheYearStandsOnHomeFromDecemberToTheEndOfJanuary(string local, bool shown) =>
        Assert.That(RecapSchedule.IsYearOnHome(DateTime.Parse(local)), Is.EqualTo(shown));

    [TestCase("2026-01-31T23:59", "2026-02-01T06:00")]
    [TestCase("2026-02-01T06:00", "2026-03-01T06:00")]
    [TestCase("2026-11-30T12:00", "2026-12-01T06:00")]
    [TestCase("2026-12-01T06:00", "2026-12-02T06:00")]
    [TestCase("2026-12-31T06:00", "2027-01-01T06:00")]
    [TestCase("2027-01-01T06:00", "2027-02-01T06:00")]
    public void TheJobWaitsForTheNextIssue(string local, string next)
    {
        var now = new DateTimeOffset(DateTime.Parse(local), Moscow.BaseUtcOffset);
        Assert.That(RecapSchedule.Next(now, Moscow), Is.EqualTo(new DateTimeOffset(DateTime.Parse(next), Moscow.BaseUtcOffset)));
    }

    [Test]
    public void AnotherTimeZoneMovesAWaitingJobButNotOneThatIsDue()
    {
        var now = new DateTimeOffset(2026, 1, 31, 12, 0, 0, TimeSpan.Zero);
        var armed = RecapSchedule.Arm(null, now, Moscow);
        Assert.That(armed, Is.EqualTo(new DateTimeOffset(2026, 2, 1, 3, 0, 0, TimeSpan.Zero)));
        Assert.That(RecapSchedule.Arm(armed, now, Moscow), Is.Null, "it stands right");
        Assert.That(RecapSchedule.Arm(armed, now, NewYork), Is.EqualTo(new DateTimeOffset(2026, 2, 1, 11, 0, 0, TimeSpan.Zero)), "six in the morning there");
        Assert.That(RecapSchedule.Arm(armed, armed!.Value.AddHours(2), Moscow), Is.Null, "it waits for the battery or runs");
    }

    [Test]
    public void AFlightToTheEastOverSixInTheMorningRunsTheJobAtOnce()
    {
        // Waiting in New York for 1 April, 06:00 (11:00 UTC), the phone lands in Moscow, where it is already 09:00.
        var armed = RecapSchedule.Next(new DateTimeOffset(2026, 3, 20, 0, 0, 0, TimeSpan.Zero), NewYork);
        var now = new DateTimeOffset(2026, 4, 1, 6, 0, 0, TimeSpan.Zero);
        Assert.That(armed, Is.GreaterThan(now));
        Assert.That(RecapSchedule.Next(now, Moscow), Is.EqualTo(new DateTimeOffset(2026, 5, 1, 3, 0, 0, TimeSpan.Zero)), "the next issue is a month away");
        Assert.That(RecapSchedule.Arm(armed, now, Moscow), Is.EqualTo(now));

        // An hour before six there it only moves.
        var early = new DateTimeOffset(2026, 4, 1, 2, 0, 0, TimeSpan.Zero);
        Assert.That(RecapSchedule.Arm(armed, early, Moscow), Is.EqualTo(new DateTimeOffset(2026, 4, 1, 3, 0, 0, TimeSpan.Zero)));

        // The widest jump there is, in December with an issue every day.
        var west = TimeZoneInfo.CreateCustomTimeZone("w", TimeSpan.FromHours(-12), "w", "w");
        var east = TimeZoneInfo.CreateCustomTimeZone("e", TimeSpan.FromHours(14), "e", "e");
        var day = new DateTimeOffset(2026, 12, 9, 18, 30, 0, TimeSpan.Zero);
        Assert.That(RecapSchedule.Arm(RecapSchedule.Next(day, west), day, east), Is.EqualTo(day));
    }
}
