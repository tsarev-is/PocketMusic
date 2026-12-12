using PocketMusic.Core.Recommendations.Editions;

namespace PocketMusic.Tests.Recommendations;

public sealed class EditionScheduleTests
{
    // 14 December 2026 is a Monday.
    private static DateTime At(int day, int hour, int minute = 0) => new(2026, 12, day, hour, minute, 0);

    private static DateTimeOffset Utc(int day, int hour) => new(2026, 12, day, hour, 0, 0, TimeSpan.Zero);

    private static DateOnly Day(int day) => new(2026, 12, day);

    [Test]
    public void EveryListHasItsDayAndHour()
    {
        Assert.Multiple(() =>
        {
            Assert.That(EditionSchedule.Due(EditionCatalog.Mix, At(14, 3, 59)), Is.EqualTo(Day(13)));
            Assert.That(EditionSchedule.Due(EditionCatalog.Mix, At(14, 4)), Is.EqualTo(Day(14)));
            Assert.That(EditionSchedule.Due(EditionCatalog.OnRepeat, At(14, 4)), Is.EqualTo(Day(14)));
            Assert.That(EditionSchedule.Due(EditionCatalog.Discoveries, At(14, 3, 59)), Is.EqualTo(Day(7)), "the Monday before");
            Assert.That(EditionSchedule.Due(EditionCatalog.Discoveries, At(14, 4)), Is.EqualTo(Day(14)));
            Assert.That(EditionSchedule.Due(EditionCatalog.FavoritesMix, At(16, 4)), Is.EqualTo(Day(16)), "Wednesday");
            Assert.That(EditionSchedule.Due(EditionCatalog.ReleaseRadar, At(18, 5, 59)), Is.EqualTo(Day(11)));
            Assert.That(EditionSchedule.Due(EditionCatalog.ReleaseRadar, At(18, 6)), Is.EqualTo(Day(18)), "Friday at six");
            Assert.That(EditionSchedule.Due(EditionCatalog.ForgottenFavorites, At(20, 4)), Is.EqualTo(Day(20)), "Sunday");
        });
    }

    [Test]
    public void TheNextEditionIsTomorrowOrInAWeek()
    {
        Assert.Multiple(() =>
        {
            Assert.That(EditionSchedule.Next(EditionCatalog.Mix, At(14, 12)), Is.EqualTo(Day(15)));
            Assert.That(EditionSchedule.Next(EditionCatalog.Mix, At(14, 2)), Is.EqualTo(Day(14)));
            Assert.That(EditionSchedule.Next(EditionCatalog.Discoveries, At(14, 12)), Is.EqualTo(Day(21)));
        });
    }

    [Test]
    public void TheNightMakesTheEditionOfTheComingMorning()
    {
        Assert.Multiple(() =>
        {
            Assert.That(EditionSchedule.Target(EditionCatalog.Discoveries, At(14, 2, 59)), Is.EqualTo(Day(7)));
            Assert.That(EditionSchedule.Target(EditionCatalog.Discoveries, At(14, 3)), Is.EqualTo(Day(14)));
            Assert.That(EditionSchedule.Target(EditionCatalog.ReleaseRadar, At(18, 3, 30)), Is.EqualTo(Day(18)), "made at night, shown at six");
            Assert.That(EditionSchedule.Target(EditionCatalog.Discoveries, At(15, 3, 30)), Is.EqualTo(Day(14)), "a late one is still Monday's");
            Assert.That(EditionSchedule.NextNight(Utc(14, 1), TimeZoneInfo.Utc), Is.EqualTo(Utc(14, 3)));
            Assert.That(EditionSchedule.NextNight(Utc(14, 3), TimeZoneInfo.Utc), Is.EqualTo(Utc(15, 3)));
            Assert.That(EditionSchedule.NextChange(Utc(14, 3), TimeZoneInfo.Utc), Is.EqualTo(Utc(14, 4)));
            Assert.That(EditionSchedule.NextChange(Utc(14, 4), TimeZoneInfo.Utc), Is.EqualTo(Utc(14, 6)));
            Assert.That(EditionSchedule.NextChange(Utc(14, 6), TimeZoneInfo.Utc), Is.EqualTo(Utc(14, 8)), "«Сейчас подходит»");
            Assert.That(EditionSchedule.NextChange(Utc(14, 20), TimeZoneInfo.Utc), Is.EqualTo(Utc(15, 0)), "«завтра» becomes «сегодня»");
        });
    }

    [Test]
    public void WhatFitsNowComesOutEveryFourHoursByTheClockOfThePhone()
    {
        var list = EditionCatalog.RightNow;
        Assert.Multiple(() =>
        {
            Assert.That(EditionSchedule.DueAt(list, At(14, 3, 59)), Is.EqualTo(At(14, 0)));
            Assert.That(EditionSchedule.DueAt(list, At(14, 8)), Is.EqualTo(At(14, 8)));
            Assert.That(EditionSchedule.NextAt(list, At(14, 21)), Is.EqualTo(At(15, 0)));
            Assert.That(EditionSchedule.TargetAt(list, At(14, 6, 30)), Is.EqualTo(At(14, 4)));
            Assert.That(EditionSchedule.TargetAt(list, At(14, 7, 30)), Is.EqualTo(At(14, 8)), "made half an hour ahead");
            Assert.That(EditionSchedule.Key(list, At(14, 8)), Is.EqualTo("2026-12-14T08"));
            Assert.That(EditionSchedule.ParseKey(list, "2026-12-14T08"), Is.EqualTo(At(14, 8)));
            Assert.That(EditionSchedule.Key(EditionCatalog.Mix, At(14, 4)), Is.EqualTo("2026-12-14"));
            Assert.That(EditionSchedule.NextSlot(Utc(14, 6), TimeZoneInfo.Utc), Is.EqualTo(Utc(14, 8).AddMinutes(-30)));
            Assert.That(EditionSchedule.NextSlot(Utc(14, 8).AddMinutes(-30), TimeZoneInfo.Utc), Is.EqualTo(Utc(14, 12).AddMinutes(-30)));
            Assert.That(EditionSchedule.NextSlot(Utc(14, 6), TimeZoneInfo.CreateCustomTimeZone("east", TimeSpan.FromHours(3), "east", "east")), Is.EqualTo(Utc(14, 9).AddMinutes(-30)), "noon there");
        });
    }

    [Test]
    public void TheShelfOfTheNewWeekIsSearchedFromMidnightOfMonday()
    {
        Assert.That(EditionSchedule.ShelfWeek(At(13, 23, 59)), Is.EqualTo(Day(7)));
        Assert.That(EditionSchedule.ShelfWeek(At(14, 0)), Is.EqualTo(Day(14)));
        Assert.That(EditionSchedule.ShelfWeek(At(16, 1)), Is.EqualTo(Day(14)));
        Assert.That(EditionSchedule.NextMidnight(Utc(14, 0), TimeZoneInfo.Utc), Is.EqualTo(Utc(15, 0)));
    }

    [Test]
    public void AnHourTheClockSkipsInSpringStillHasAMoment()
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("test", TimeSpan.Zero, "test", "test", "test summer",
        [
            TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(DateTime.MinValue.Date, DateTime.MaxValue.Date, TimeSpan.FromHours(1),
                TimeZoneInfo.TransitionTime.CreateFixedDateRule(new DateTime(1, 1, 1, 4, 0, 0), 3, 29), TimeZoneInfo.TransitionTime.CreateFixedDateRule(new DateTime(1, 1, 1, 4, 0, 0), 10, 25)),
        ]);

        Assert.That(EditionSchedule.ToUtc(new DateTime(2026, 3, 29, 4, 0, 0), zone), Is.EqualTo(new DateTimeOffset(2026, 3, 29, 4, 0, 0, TimeSpan.Zero)), "four o'clock became five");
    }
}
