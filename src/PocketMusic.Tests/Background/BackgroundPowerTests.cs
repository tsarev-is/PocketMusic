using PocketMusic.Core.Background;
using PocketMusic.Core.Platform;

namespace PocketMusic.Tests.Background;

/// <summary>
/// When the phone has the power for work nobody waits for.
/// </summary>
[FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public sealed class BackgroundPowerTests
{
    private readonly PowerRig _rig = new();

    [TestCase(false, 31, false, true, true)]
    [TestCase(false, 30, false, true, false)]
    [TestCase(false, 29, false, true, false)]
    [TestCase(false, null, false, true, false, TestName = "Unknown charge")]
    [TestCase(false, 100, true, true, false, TestName = "Battery saver")]
    [TestCase(false, 100, false, false, false, TestName = "Switched off")]
    [TestCase(true, 5, true, false, true, TestName = "On the charger nothing else matters")]
    public void TheChargerOrABatteryWithEnoughChargeAllowsTheWork(bool charging, int? level, bool saving, bool onBattery, bool allows)
    {
        (_rig.Phone.IsCharging, _rig.Phone.BatteryLevel, _rig.Phone.IsSaving, _rig.Switches.OnBattery) = (charging, level, saving, onBattery);

        Assert.That(_rig.Power.Allows, Is.EqualTo(allows));
        Assert.That(_rig.Calm.MayWork, Is.EqualTo(allows));
        Assert.That(_rig.Calm.IsCalm, Is.EqualTo(allows), "the work in the network keeps the same condition");
    }

    [Test]
    public void TheSwitchIsOnUntilTheOwnerDecidesOtherwise()
    {
        var settings = new MemorySettings();
        Assert.That(new BackgroundSwitches(settings).OnBattery, Is.True);

        new BackgroundSwitches(settings).OnBattery = false;

        Assert.That(new BackgroundSwitches(settings).OnBattery, Is.False);
    }

    [Test]
    public void OnlyAChangeThatMattersIsTold()
    {
        var told = 0;
        _rig.Power.Changed += () => told++;

        _rig.Phone.BatteryLevel = 25;
        Assert.That(told, Is.Zero, "still too low");
        _rig.Phone.BatteryLevel = 60;
        Assert.That((told, _rig.Power.BatteryAllows), Is.EqualTo((1, true)), "a job does not need the charger any more");
        _rig.Phone.BatteryLevel = 59;
        _rig.Switches.Editions = false;
        Assert.That(told, Is.EqualTo(1));
        _rig.Phone.IsCharging = false;
        Assert.That(told, Is.EqualTo(2));
        _rig.Switches.OnBattery = false;
        Assert.That((told, _rig.Power.Allows), Is.EqualTo((3, false)));
    }

    [TestCase("level")]
    [TestCase("saver")]
    [TestCase("switch")]
    [TestCase("app")]
    [TestCase("music")]
    public void ARunOnBatteryEndsWithTheConditionAndTheNextOneGoesOn(string end)
    {
        _rig.Unplug(50);
        using (var run = _rig.Calm.FollowWork(default))
        {
            _rig.Phone.BatteryLevel = 31;
            Assert.That(run.Token.IsCancellationRequested, Is.False);
            Set(end, true);
            Assert.That(run.Token.IsCancellationRequested, Is.True);
            Set(end, false);
            Assert.That(run.Token.IsCancellationRequested, Is.True, "this run has ended");
        }

        using var next = _rig.Calm.FollowWork(default);
        Assert.That(next.Token.IsCancellationRequested, Is.False);
    }

    [TestCase("level")]
    [TestCase("saver")]
    public void TheCalmOfTheNetworkEndsWithThePowerToo(string end)
    {
        _rig.Unplug(50);
        using var calm = _rig.Calm.Begin(default);
        Assert.That(calm.Holds, Is.True);

        Set(end, true);

        Assert.That((calm.Holds, calm.Token.IsCancellationRequested), Is.EqualTo((false, true)));
    }

    [TestCase("app")]
    [TestCase("music")]
    public void OnTheChargerAJobGivesWayToTheOwnerToo(string end)
    {
        using (var run = _rig.Calm.FollowWork(default))
        {
            Assert.That((_rig.Calm.MayWork, run.Token.IsCancellationRequested), Is.EqualTo((true, false)));
            Set(end, true);
            Assert.That((_rig.Calm.MayWork, run.Token.IsCancellationRequested), Is.EqualTo((false, true)));
        }

        Set(end, false);
        Assert.That(_rig.Calm.MayWork, Is.True);
    }

    [Test]
    public void TheChargerIsTakenAwayFromARunTheBatteryCanCarry()
    {
        _rig.Phone.BatteryLevel = 50;
        using var run = _rig.Calm.FollowWork(default);

        _rig.Phone.IsCharging = false;
        Assert.That(run.Token.IsCancellationRequested, Is.False);

        _rig.Phone.BatteryLevel = 30;
        Assert.That(run.Token.IsCancellationRequested, Is.True);
    }

    [Test]
    public void OnlyTheSwitchAsksTheSystemForTheCharger()
    {
        foreach (var (level, saving) in new[] { (80, false), (30, false), (5, false), (80, true) })
        {
            (_rig.Phone.BatteryLevel, _rig.Phone.IsSaving) = (level, saving);
            Assert.That(_rig.Power.NeedsCharger, Is.False, "a job that waits hears of the battery when it runs");
        }

        _rig.Switches.OnBattery = false;
        Assert.That(_rig.Power.NeedsCharger, Is.True);
    }

    [TestCase("level")]
    [TestCase("saver")]
    public void AConditionIsReadBeforeTheNextPieceAlthoughNobodyHasToldOfItsEnd(string end)
    {
        _rig.Unplug(50);
        using var run = _rig.Calm.FollowWork(default);
        using (ScheduledRun.Begin(() => run.Holds))
        {
            Assert.DoesNotThrow(() => ScheduledRun.Check(run.Token));
            _rig.Phone.IsQuiet = true;
            Set(end, true);
            Assert.That(run.Token.IsCancellationRequested, Is.False, "the news is still on its way");

            Assert.That(ScheduledRun.MayGoOn, Is.False);
            Assert.Catch<OperationCanceledException>(() => ScheduledRun.Check(default));
            Assert.That(run.Token.IsCancellationRequested, Is.True);
            Set(end, false);
            Assert.That(ScheduledRun.MayGoOn, Is.False, "this run has ended");
        }

        Assert.That(ScheduledRun.MayGoOn, Is.True, "the work of the owner asks nobody");
    }

    [Test]
    public void TheOwnerWhoStartsTheWorkNeedsNoCharger()
    {
        _rig.Unplug(10);
        _rig.Presence.IsVisible = true;
        Assert.That((_rig.Calm.HasPower, _rig.Calm.MayWork, _rig.Calm.IsCalm), Is.EqualTo((false, false, false)));

        using (OwnerRun.Begin())
        {
            Assert.That((_rig.Calm.HasPower, _rig.Calm.MayWork, _rig.Calm.IsCalm), Is.EqualTo((true, true, true)));
        }
    }

    private void Set(string end, bool ends)
    {
        switch (end)
        {
            case "level":
                _rig.Phone.BatteryLevel = ends ? 30 : 50;
                break;
            case "saver":
                _rig.Phone.IsSaving = ends;
                break;
            case "switch":
                _rig.Switches.OnBattery = !ends;
                break;
            case "app":
                _rig.Presence.IsVisible = ends;
                break;
            case "music" when ends:
                _rig.Playing.Play(1);
                break;
            default:
                _rig.Playing.Pause();
                break;
        }
    }
}
