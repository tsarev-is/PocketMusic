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
    public void WithoutAPermissionToAskThereIsNoNetworkJob()
    {
        _jobs.Arm(network: false);

        Assert.That(_table.Armed.Select(j => j.Kind), Is.EqualTo(new[] { EditionJobKind.Charging, EditionJobKind.Idle }));
        Assert.That(_jobs.KindOf(4), Is.EqualTo(EditionJobKind.Idle));
        Assert.That(_jobs.KindOf(7), Is.Null);
    }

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
