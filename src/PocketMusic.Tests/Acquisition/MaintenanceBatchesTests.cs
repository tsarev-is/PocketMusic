using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Background;
using PocketMusic.Core.Platform;
using PocketMusic.Tests.Background;

namespace PocketMusic.Tests.Acquisition;

/// <summary>
/// Automatic work in portions with a cursor, deferred when the phone is close to overheating.
/// </summary>
public sealed class MaintenanceBatchesTests
{
    private sealed class Work(int count) : IMaintenanceWork
    {
        public string Name => "enrichment";

        public List<long> Processed { get; } = [];

        public List<int> Portions { get; } = [];

        public Action<long>? OnItem { get; set; }

        public Task<IReadOnlyList<long>> NextAsync(long? after, int size, CancellationToken cancellationToken)
        {
            Portions.Add(size);
            IReadOnlyList<long> items = Enumerable.Range(1, count).Select(i => (long)i).Where(i => i > (after ?? 0)).Take(size).ToList();
            return Task.FromResult(items);
        }

        public Task ProcessAsync(long item, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Processed.Add(item);
            OnItem?.Invoke(item);
            return Task.CompletedTask;
        }
    }

    [Test]
    public async Task Work_RunsInPortionsOf50AndSavesTheCursor()
    {
        var settings = new MemorySettings();
        var batches = new MaintenanceBatches(settings, new FakeThermal(), NullLogger<MaintenanceBatches>.Instance);
        var work = new Work(120);

        var outcome = await batches.RunAsync(work, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(outcome, Is.EqualTo(MaintenanceOutcome.Done));
            Assert.That(work.Processed, Is.EqualTo(Enumerable.Range(1, 120).Select(i => (long)i)));
            Assert.That(work.Portions, Is.All.EqualTo(MaintenanceBatches.PortionSize));
            Assert.That(batches.CursorOf("enrichment"), Is.EqualTo(120));
        });
    }

    [Test]
    public async Task ARunThatMayNotGoOnLeavesTheItemItWasAtToTheNextOne()
    {
        var batches = new MaintenanceBatches(new MemorySettings(), new FakeThermal(), NullLogger<MaintenanceBatches>.Instance);
        var power = new PowerRig();
        power.Unplug(50);
        power.Phone.IsQuiet = true;
        var first = new Work(60) { OnItem = item => { if (item == 30) power.Phone.BatteryLevel = 30; } };

        MaintenanceOutcome stopped;
        using (var run = power.Calm.FollowWork(default))
        using (ScheduledRun.Begin(() => run.Holds))
        {
            stopped = await batches.RunAsync(first, run.Token);
        }

        Assert.Multiple(() =>
        {
            Assert.That(stopped, Is.EqualTo(MaintenanceOutcome.Stopped));
            Assert.That(first.Processed, Has.Count.EqualTo(30));
            Assert.That(batches.CursorOf("enrichment"), Is.EqualTo(29), "what it could still do of the last one is not known");
        });
        var second = new Work(60);
        Assert.That(await batches.RunAsync(second, default), Is.EqualTo(MaintenanceOutcome.Done));
        Assert.That(second.Processed[0], Is.EqualTo(30));
    }

    [Test]
    public async Task InterruptedPortion_ContinuesFromTheCursorWithoutRepeating()
    {
        var settings = new MemorySettings();
        var batches = new MaintenanceBatches(settings, new FakeThermal(), NullLogger<MaintenanceBatches>.Instance);
        using var stop = new CancellationTokenSource();
        var first = new Work(120) { OnItem = item => { if (item == 30) stop.Cancel(); } };

        var stopped = await batches.RunAsync(first, stop.Token);
        var second = new Work(120);
        var done = await batches.RunAsync(second, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(stopped, Is.EqualTo(MaintenanceOutcome.Stopped));
            Assert.That(batches.CursorOf("enrichment"), Is.EqualTo(120));
            Assert.That(second.Processed[0], Is.EqualTo(31), "the run goes on after the last finished item");
            Assert.That(done, Is.EqualTo(MaintenanceOutcome.Done));
        });
    }

    [Test]
    public async Task FolderGrantAndStartupRecoveryPrecedeTheFirstBackgroundItem()
    {
        var storage = new Library.FakeStorageAccess("/volume/Music/PocketMusic") { HasCollectionAccess = false };
        var batches = new MaintenanceBatches(new MemorySettings(), new FakeThermal(), NullLogger<MaintenanceBatches>.Instance);
        var work = new Work(1);
        var recovery = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.That(await batches.RunAfterRecoveryAsync(work, storage, recovery.Task, default), Is.EqualTo(MaintenanceOutcome.Stopped));
        storage.HasCollectionAccess = true;
        var run = batches.RunAfterRecoveryAsync(work, storage, recovery.Task, default);
        Assert.That(work.Processed, Is.Empty);
        Assert.That(run.IsCompleted, Is.False);
        recovery.SetResult();
        Assert.That(await run, Is.EqualTo(MaintenanceOutcome.Done));
        Assert.That(work.Processed, Is.EqualTo(new[] { 1 }));
    }

    [Test]
    public async Task WarmPhone_DefersTheWorkBeforeAPortion()
    {
        var thermal = new FakeThermal { Value = 0.95f };
        var batches = new MaintenanceBatches(new MemorySettings(), thermal, NullLogger<MaintenanceBatches>.Instance);
        var work = new Work(120) { OnItem = item => { if (item == 50) thermal.Value = 0.92f; } };
        thermal.Value = 0.5f;

        var outcome = await batches.RunAsync(work, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(outcome, Is.EqualTo(MaintenanceOutcome.Deferred));
            Assert.That(work.Processed, Has.Count.EqualTo(50), "the portion in progress is finished, the next one waits");
            Assert.That(batches.CursorOf("enrichment"), Is.EqualTo(50));
        });
    }

    [TestCase(null, false)]
    [TestCase(float.NaN, false)]
    [TestCase(0.5f, false)]
    [TestCase(0.89f, false)]
    [TestCase(0.9f, true)]
    [TestCase(1.2f, true)]
    public void Defer_FollowsTheHeadroomLimit(float? headroom, bool defer)
    {
        Assert.That(MaintenanceBatches.ShouldDefer(headroom), Is.EqualTo(defer));
    }

    [Test]
    public void NewItems_ScheduleAJobWithTheConditionsOfTheWork()
    {
        var scheduler = new Scheduler();
        var thermal = new FakeThermal { Value = 0.95f };
        var batches = new MaintenanceBatches(new MemorySettings(), thermal, NullLogger<MaintenanceBatches>.Instance, scheduler);
        var work = new NetworkWork();

        batches.WorkAdded(work);
        var warm = batches.IsTooWarm;
        thermal.Value = 0.3f;

        Assert.Multiple(() =>
        {
            Assert.That(scheduler.Scheduled.Single().Constraints, Is.EqualTo(new MaintenanceConstraints(MaintenanceNetwork.Unmetered, RequiresIdle: true)));
            Assert.That(new Work(1) is IMaintenanceWork plain ? plain.Constraints : null, Is.EqualTo(MaintenanceConstraints.Default));
            Assert.That(warm, Is.True);
            Assert.That(batches.IsTooWarm, Is.False);
        });
    }

    private sealed class Scheduler : IMaintenanceScheduler
    {
        public List<IMaintenanceWork> Scheduled { get; } = [];

        public void Schedule(IMaintenanceWork work) => Scheduled.Add(work);
    }

    private sealed class NetworkWork : IMaintenanceWork
    {
        public string Name => "covers";

        public MaintenanceConstraints Constraints => new(MaintenanceNetwork.Unmetered, RequiresIdle: true);

        public Task<IReadOnlyList<long>> NextAsync(long? after, int count, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<long>>([]);

        public Task ProcessAsync(long item, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
