using Microsoft.Extensions.Time.Testing;
using PocketMusic.Core.Acquisition.WishlistRecheck;
using PocketMusic.Core.Upgrades;
using PocketMusic.Tests.Metadata;
using PocketMusic.Tests.Upgrades;

namespace PocketMusic.Tests.WishlistRecheck;

/// <summary>
/// The hours of the pass and what it waits for, on a virtual clock.
/// </summary>
public sealed class RecheckNightTests
{
    [TestCase("00:50", false, "00:10")]
    [TestCase("01:00", true, "1.00:00")]
    [TestCase("05:59", true, "19:01")]
    [TestCase("06:00", false, "19:00")]
    [TestCase("07:10", false, "17:50")]
    public void ThePassRunsFromOneToSix(string clock, bool open, string next)
    {
        var night = new RecheckNight(new FakeTimeProvider(new DateTimeOffset(2026, 12, 10, 0, 0, 0, TimeSpan.Zero) + TimeSpan.Parse(clock)));

        Assert.That((night.IsOpen, night.UntilNext), Is.EqualTo((open, TimeSpan.Parse(next))));
    }

    [Test]
    public void TheHoursAreThoseOfThePhone_AlsoAfterItsZoneChanged()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 9, 22, 30, 0, TimeSpan.Zero));
        var night = new RecheckNight(time);
        time.SetLocalTimeZone(Zone(3));
        Assert.That((night.IsOpen, night.UntilEnd), Is.EqualTo((true, TimeSpan.FromHours(4.5))), "01:30 in Moscow");

        time.SetLocalTimeZone(Zone(-3));
        Assert.That((night.IsOpen, night.UntilNext), Is.EqualTo((false, TimeSpan.FromHours(5.5))), "19:30 in Buenos Aires");
    }

    [Test]
    public void NearTheEndOfTheNightTheNextTryIsTomorrow()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 10, 5, 30, 0, TimeSpan.Zero));
        var night = new RecheckNight(time);
        Assert.That(night.UntilRetry, Is.EqualTo(TimeSpan.FromMinutes(15)));

        time.Advance(TimeSpan.FromMinutes(20));
        Assert.That(night.UntilRetry, Is.EqualTo(TimeSpan.FromHours(19) + TimeSpan.FromMinutes(10)));
    }

    [Test]
    public void ThePassWaitsFifteenMinutesAfterTheMusic()
    {
        var time = new FakeTimeProvider(RecheckRig.Night);
        var playing = new FakePlaying();
        var conditions = new RecheckConditions(new FakeUpgradeConditions(), new RecheckNight(time), time, playing);
        Assert.That(conditions.Blocker, Is.EqualTo(UpgradeBlocker.None));

        playing.Play(1);
        Assert.That(conditions.Blocker, Is.EqualTo(UpgradeBlocker.Music));
        playing.Pause();
        time.Advance(TimeSpan.FromMinutes(14));
        Assert.That(conditions.Blocker, Is.EqualTo(UpgradeBlocker.Music));
        time.Advance(TimeSpan.FromMinutes(1));
        Assert.That(conditions.Blocker, Is.EqualTo(UpgradeBlocker.None));
    }

    private static TimeZoneInfo Zone(int hours) => TimeZoneInfo.CreateCustomTimeZone("test" + hours, TimeSpan.FromHours(hours), "test", "test");
}
