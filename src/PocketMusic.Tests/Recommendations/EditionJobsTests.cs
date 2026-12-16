using Microsoft.Extensions.Time.Testing;
using PocketMusic.Core.Recommendations.Editions;

namespace PocketMusic.Tests.Recommendations;

/// <summary>
/// The night jobs over a scheduler that behaves as the one of Android: a job that has just ended still counts as pending under its number.
/// </summary>
[FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public sealed class EditionJobsTests
{
    private static readonly Dictionary<EditionJobKind, (int First, int Second)> Ids = new()
    {
        [EditionJobKind.Charging] = (1, 2), [EditionJobKind.Idle] = (3, 4), [EditionJobKind.Network] = (5, 6),
    };

    private readonly FakeTimeProvider _clock = new(Utc(1, 12));
    private readonly Table _table = new();
    private EditionJobs _jobs = null!;

    [SetUp]
    public void Arm()
    {
        _jobs = new EditionJobs(_table, Ids, _clock);
        _jobs.Arm(network: true);
    }

    [Test]
    public void EveryNightIsArmedByTheOneBefore()
    {
        Assert.That(_table.Armed, Is.EqualTo(new[] { (EditionJobKind.Charging, Utc(2, 3)), (EditionJobKind.Idle, Utc(2, 3)), (EditionJobKind.Network, Utc(2, 3)) }));

        for (var day = 2; day <= 4; day++)
        {
            _clock.SetUtcNow(Utc(day, 3));
            Run(EditionJobKind.Charging);
            Run(EditionJobKind.Network);

            Assert.That(_table.Armed, Is.EqualTo(new[] { (EditionJobKind.Charging, Utc(day + 1, 3)), (EditionJobKind.Idle, Utc(day + 1, 3)), (EditionJobKind.Network, Utc(day + 1, 3)) }),
                "after the night of the " + day);
        }
    }

    [Test]
    public void AShelfThatWaitedForWifiUntilTheDayComesBackTheNextNight()
    {
        _clock.SetUtcNow(Utc(2, 3));
        Run(EditionJobKind.Charging);

        // The app comes to the front in the morning: the job of the night still waits for its network and is left alone.
        _clock.SetUtcNow(Utc(2, 9));
        _jobs.Arm(network: true);
        Assert.That(_table.Armed, Does.Contain((EditionJobKind.Network, Utc(2, 3))));

        // Home at noon: the system runs it, the shelf does not ask by day.
        _clock.SetUtcNow(Utc(2, 12));
        Run(EditionJobKind.Network, made: false);
        Assert.That(_table.Armed, Does.Contain((EditionJobKind.Network, Utc(3, 3))));
        _clock.SetUtcNow(Utc(3, 3));
        Run(EditionJobKind.Network);
        Assert.That(_table.Armed, Does.Contain((EditionJobKind.Network, Utc(4, 3))));
    }

    [Test]
    public void AJobThatWasStoppedLeavesTheOtherConditionItsChance()
    {
        _clock.SetUtcNow(Utc(2, 3));
        Run(EditionJobKind.Charging, made: false);

        Assert.That(_table.Armed, Is.EquivalentTo(new[] { (EditionJobKind.Charging, Utc(3, 3)), (EditionJobKind.Idle, Utc(2, 3)), (EditionJobKind.Network, Utc(2, 3)) }));
    }

    [Test]
    public void AnotherTimeZoneMovesTheNight()
    {
        _clock.SetUtcNow(Utc(1, 20));
        _clock.SetLocalTimeZone(TimeZoneInfo.CreateCustomTimeZone("west", TimeSpan.FromHours(-5), "west", "west"));
        _jobs.Arm(network: true);

        Assert.That(_table.Armed, Is.EqualTo(new[] { (EditionJobKind.Charging, Utc(2, 8)), (EditionJobKind.Idle, Utc(2, 8)), (EditionJobKind.Network, Utc(2, 8)) }), "three in the morning there");
    }

    [Test]
    public void AnotherTimeZoneMovesANightThatIsMinutesAway()
    {
        _clock.SetUtcNow(Utc(2, 3).AddMinutes(-10));
        _clock.SetLocalTimeZone(TimeZoneInfo.CreateCustomTimeZone("west", TimeSpan.FromHours(-5), "west", "west"));
        _jobs.Arm(network: true);

        Assert.That(_table.Armed.Select(j => j.At), Is.All.EqualTo(Utc(2, 8)), "ten in the evening there is no night");

        // One that has come due waits for the power and stays where it is.
        _clock.SetUtcNow(Utc(2, 9));
        _jobs.Arm(network: true);
        Assert.That(_table.Armed.Select(j => j.At), Is.All.EqualTo(Utc(2, 8)));
    }

    [Test]
    public void AnotherTimeZoneMovesTheMidnightOfTheShelf()
    {
        var jobs = new EditionJobs(_table, AllIds, _clock);
        jobs.Arm(network: true, shelf: true);
        _clock.SetUtcNow(Utc(1, 23));
        _clock.SetLocalTimeZone(TimeZoneInfo.CreateCustomTimeZone("west", TimeSpan.FromHours(-5), "west", "west"));
        jobs.Arm(network: true, shelf: true);
        Assert.That((At(EditionJobKind.ShelfCharging), At(EditionJobKind.ShelfIdle)), Is.EqualTo((Utc(2, 5), Utc(2, 5))), "the old midnight is seven in the evening there");

        // A search that goes on the same night stays where it is.
        _clock.SetUtcNow(Utc(2, 6));
        var id = _table.Jobs.First(j => j.Value.Kind == EditionJobKind.ShelfCharging).Key;
        jobs.Ended(id, made: false, network: true, shelf: true);
        _table.Jobs.Remove(id);
        jobs.Arm(network: true, shelf: true);
        Assert.That(At(EditionJobKind.ShelfCharging), Is.EqualTo(Utc(2, 6) + EditionJobs.GoOn));
    }

    [Test]
    public void WithoutAPermissionToAskThereIsNoNetworkJob()
    {
        _jobs.Arm(network: false);

        Assert.That(_table.Armed.Select(j => j.Kind), Is.EqualTo(new[] { EditionJobKind.Charging, EditionJobKind.Idle }));
        Assert.That(_jobs.KindOf(4), Is.EqualTo(EditionJobKind.Idle));
        Assert.That(_jobs.KindOf(7), Is.Null);
    }

    [Test]
    public void WithoutTheMixesOnlyTheSearchesAreArmed()
    {
        var jobs = new EditionJobs(_table, AllIds, _clock);
        jobs.Arm(network: true, shelf: true);
        jobs.Arm(network: true, shelf: true, editions: false);
        var searches = new[] { EditionJobKind.Network, EditionJobKind.ShelfCharging, EditionJobKind.ShelfIdle };
        Assert.That(_table.Armed.Select(j => j.Kind), Is.EquivalentTo(searches));

        jobs.Ended(_table.Jobs.First(j => j.Value.Kind == EditionJobKind.Network).Key, made: true, network: true, shelf: true, editions: false);
        Assert.That(_table.Armed.Select(j => j.Kind).Distinct(), Is.EquivalentTo(searches), "a job that ends does not bring them back");

        jobs.Arm(network: true, shelf: true);
        Assert.That(_table.Armed.Select(j => j.Kind), Does.Contain(EditionJobKind.Charging).And.Contain(EditionJobKind.Idle).And.Contain(EditionJobKind.Slots));
    }

    [Test]
    public void TheShelfWithFragmentsWorksFromMidnightAndGoesOnTheSameNight()
    {
        var jobs = new EditionJobs(_table, AllIds, _clock);
        jobs.Arm(network: true, shelf: true);
        Assert.That(At(EditionJobKind.ShelfCharging), Is.EqualTo(Utc(2, 0)));
        Assert.That(At(EditionJobKind.ShelfIdle), Is.EqualTo(Utc(2, 0)));

        // The system lets a job run for minutes: what is left goes on a little later, and a start of the process does not move it.
        _clock.SetUtcNow(Utc(2, 1));
        End(EditionJobKind.ShelfCharging, made: false);
        Assert.That(At(EditionJobKind.ShelfCharging), Is.EqualTo(Utc(2, 1) + EditionJobs.GoOn));
        Assert.That(At(EditionJobKind.ShelfIdle), Is.EqualTo(Utc(2, 0)), "the other condition keeps its chance");
        jobs.Arm(network: true, shelf: true);
        Assert.That(At(EditionJobKind.ShelfCharging), Is.EqualTo(Utc(2, 1) + EditionJobs.GoOn));

        _clock.SetUtcNow(Utc(2, 2));
        End(EditionJobKind.ShelfCharging, made: true);
        Assert.That((At(EditionJobKind.ShelfCharging), At(EditionJobKind.ShelfIdle)), Is.EqualTo((Utc(3, 0), Utc(3, 0))), "done for this night under both conditions");

        _clock.SetUtcNow(Utc(3, 4));
        End(EditionJobKind.ShelfIdle, made: false);
        Assert.That(At(EditionJobKind.ShelfIdle), Is.EqualTo(Utc(4, 0)), "the night is over at four");

        jobs.Arm(network: true, shelf: false);
        Assert.That(_table.Armed.Select(j => j.Kind), Has.None.EqualTo(EditionJobKind.ShelfCharging).And.None.EqualTo(EditionJobKind.ShelfIdle), "switched off");

        void End(EditionJobKind kind, bool made)
        {
            var id = _table.Jobs.First(j => j.Value.Kind == kind).Key;
            jobs.Ended(id, made, network: true, shelf: true);
            _table.Jobs.Remove(id);
        }
    }

    [Test]
    public void AShelfThatIsFirstArmedAtNightBeginsTheSameNight()
    {
        _table.Jobs.Clear();
        _clock.SetUtcNow(Utc(2, 1));
        var jobs = new EditionJobs(_table, AllIds, _clock);

        jobs.Arm(network: true, shelf: true);

        Assert.That((At(EditionJobKind.ShelfCharging), At(EditionJobKind.ShelfIdle)), Is.EqualTo((Utc(2, 1), Utc(2, 1))), "one in the morning of Monday");
        jobs.Arm(network: true, shelf: true);
        Assert.That(_table.Armed.Count(j => j.Kind is EditionJobKind.ShelfCharging or EditionJobKind.ShelfIdle), Is.EqualTo(2));

        // It has done its work: the next one is tomorrow, whatever job ends or starts after it.
        var id = _table.Jobs.First(j => j.Value.Kind == EditionJobKind.ShelfIdle).Key;
        jobs.Ended(id, made: true, network: true, shelf: true);
        _table.Jobs.Remove(id);
        jobs.Arm(network: true, shelf: true);
        Assert.That((At(EditionJobKind.ShelfCharging), At(EditionJobKind.ShelfIdle)), Is.EqualTo((Utc(3, 0), Utc(3, 0))));

        // The consent goes and comes back in the same hour, then by day.
        jobs.Arm(network: true, shelf: false);
        jobs.Arm(network: true, shelf: true);
        Assert.That(At(EditionJobKind.ShelfCharging), Is.EqualTo(Utc(2, 1)));
        jobs.Arm(network: true, shelf: false);
        _clock.SetUtcNow(Utc(2, 4));
        jobs.Arm(network: true, shelf: true);
        Assert.That(At(EditionJobKind.ShelfCharging), Is.EqualTo(Utc(3, 0)), "the night is over at four");
    }

    [Test]
    public void WhatFitsNowIsMadeHalfAnHourBeforeEachOfItsHours()
    {
        var jobs = new EditionJobs(_table, AllIds, _clock);
        jobs.Arm(network: false);
        Assert.That(At(EditionJobKind.Slots), Is.EqualTo(Utc(1, 16).AddMinutes(-30)));

        _clock.SetUtcNow(Utc(1, 16).AddMinutes(-30));
        var id = _table.Jobs.First(j => j.Value.Kind == EditionJobKind.Slots).Key;
        jobs.Ended(id, made: true, network: false);
        _table.Jobs.Remove(id);
        Assert.That(At(EditionJobKind.Slots), Is.EqualTo(Utc(1, 20).AddMinutes(-30)));
    }

    private static readonly Dictionary<EditionJobKind, (int First, int Second)> AllIds = new(Ids)
    {
        [EditionJobKind.ShelfCharging] = (7, 8), [EditionJobKind.ShelfIdle] = (9, 10), [EditionJobKind.Slots] = (11, 12),
    };

    private DateTimeOffset At(EditionJobKind kind) => _table.Jobs.Values.Single(j => j.Kind == kind).At;

    private static DateTimeOffset Utc(int day, int hour) => new(2026, 3, day, hour, 0, 0, TimeSpan.Zero);

    private void Run(EditionJobKind kind, bool made = true)
    {
        var (id, job) = _table.Jobs.First(j => j.Value.Kind == kind);
        Assert.That(job.At, Is.LessThanOrEqualTo(_clock.GetUtcNow()), kind + " is not due");
        _jobs.Ended(id, made, network: true);
        _table.Jobs.Remove(id);
    }

    private sealed class Table : IEditionJobTable
    {
        internal SortedDictionary<int, (EditionJobKind Kind, DateTimeOffset At)> Jobs { get; } = [];

        internal (EditionJobKind Kind, DateTimeOffset At)[] Armed => Jobs.Values.OrderBy(j => j.Kind).ToArray();

        public DateTimeOffset? PendingFor(int jobId) => Jobs.TryGetValue(jobId, out var job) ? job.At : null;

        public void Schedule(int jobId, EditionJobKind kind, DateTimeOffset at) => Jobs[jobId] = (kind, at);

        public void Cancel(int jobId) => Jobs.Remove(jobId);
    }
}
