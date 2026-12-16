using Microsoft.Extensions.Time.Testing;
using PocketMusic.Core.Background;

namespace PocketMusic.Tests.Background;

/// <summary>
/// The waiting jobs after the switch of the power has changed, and the return of those that had to end.
/// </summary>
[FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public sealed class PowerJobRefitTests
{
    private const int Stock = 1;
    private const int Sibling = 2;

    private static readonly DateTimeOffset Now = new(2026, 3, 2, 3, 0, 0, TimeSpan.Zero);

    private readonly FakeTimeProvider _clock = new(Now);
    private readonly Table _table;
    private readonly PowerJobRefit _jobs;
    private bool _needsCharger;
    private bool _mayWork = true;

    public PowerJobRefitTests()
    {
        _table = new Table(() => _needsCharger);
        _jobs = new PowerJobRefit(_table, () => _needsCharger, () => _mayWork, _clock, new Lock());
    }

    [Test]
    public void AJobThatHadToEndComesBackWithTheCalm()
    {
        _table.Jobs[Stock] = Armed(Now);
        _jobs.Begin(Stock);
        _mayWork = false;
        _jobs.End(Stock, Now, goesOn: true);
        _jobs.GoOn();
        Assert.That(_table.Scheduled, Is.Empty);

        _mayWork = true;
        _jobs.GoOn();
        Assert.That(_table.Scheduled, Is.EqualTo(new[] { (Stock, PowerJobRefit.Settle) }));
        _jobs.GoOn();
        Assert.That(_table.Scheduled, Has.Count.EqualTo(1), "once");
    }

    [Test]
    public void AWakeUpDoesNotReplaceANewerScheduleOfTheJob()
    {
        _table.Jobs[Stock] = Armed(Now);
        _jobs.Begin(Stock);
        _mayWork = false;
        _jobs.End(Stock, Now, goesOn: true);

        // The job beside it has run meanwhile and armed both for the next day.
        _jobs.Begin(Sibling);
        _table.Jobs[Stock] = _table.Jobs[Sibling] = Armed(Now.AddDays(1));
        _jobs.End(Sibling, Now, goesOn: false);
        _mayWork = true;
        _jobs.GoOn();

        Assert.That(_table.Scheduled, Is.Empty);
        Assert.That(_table.Jobs[Stock].At, Is.EqualTo(Now.AddDays(1)));
    }

    [Test]
    public void AWakeUpForgetsAJobThatIsGoneRunsOrIsPeriodic()
    {
        _mayWork = false;
        foreach (var id in new[] { 1, 2, 3 })
            _jobs.End(id, Now, goesOn: true);
        _table.Jobs[2] = Armed(Now);
        _jobs.Begin(2);
        _table.Jobs[3] = new PowerJob(false, true, Now, TimeSpan.Zero);

        _mayWork = true;
        _jobs.GoOn();

        Assert.That(_table.Scheduled, Is.Empty);
    }

    [Test]
    public void TheSwitchMovesAJobWithItsMoment()
    {
        _table.Jobs[1] = Armed(Now.AddHours(5));
        _table.Jobs[2] = Armed(Now.AddHours(-1));
        _table.Jobs[3] = new PowerJob(false, true, null, TimeSpan.Zero);
        _table.Jobs[4] = new PowerJob(true, false, Now.AddHours(5), TimeSpan.FromHours(6));

        _needsCharger = true;
        _jobs.Refit();

        Assert.That(_table.Scheduled, Is.EquivalentTo(new[] { (1, TimeSpan.FromHours(5)), (2, TimeSpan.Zero), (3, TimeSpan.Zero) }));
    }

    [Test]
    public void AJobOfAnEarlierVersionKeepsItsPlaceUntilItHasRun()
    {
        // Scheduled at an unknown moment to wait for 20 hours: tonight, or the next night.
        _table.Jobs[1] = new PowerJob(true, false, null, TimeSpan.FromHours(20));
        _table.Jobs[2] = new PowerJob(true, false, null, TimeSpan.Zero);
        _jobs.Refit();
        Assert.That(_table.Scheduled, Is.EqualTo(new[] { (2, TimeSpan.Zero) }), "one without a wait is due already");

        _jobs.Begin(1);
        _jobs.Refit();
        _jobs.End(1, null, goesOn: false);
        Assert.That(_table.Scheduled, Is.EqualTo(new[] { (2, TimeSpan.Zero), (1, TimeSpan.Zero) }));
    }

    private static PowerJob Armed(DateTimeOffset at) => new(false, false, at, TimeSpan.FromMinutes(1));

    private sealed class Table(Func<bool> needsCharger) : IPowerJobTable
    {
        internal Dictionary<int, PowerJob> Jobs { get; } = [];

        internal List<(int Id, TimeSpan Wait)> Scheduled { get; } = [];

        public IReadOnlyList<int> Pending => [.. Jobs.Keys];

        public PowerJob? Find(int jobId) => Jobs.TryGetValue(jobId, out var job) ? job : null;

        public void Schedule(int jobId, TimeSpan wait)
        {
            Scheduled.Add((jobId, wait));
            Jobs[jobId] = Jobs[jobId] with { NeedsCharger = needsCharger() };
        }
    }
}
