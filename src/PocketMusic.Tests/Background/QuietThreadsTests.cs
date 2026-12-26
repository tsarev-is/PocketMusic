using PocketMusic.Core.Platform;

namespace PocketMusic.Tests.Background;

/// <summary>
/// Heavy work runs on threads of its own with a lowered priority, never on those of the pool or of the interface.
/// </summary>
[NonParallelizable]
public sealed class QuietThreadsTests
{
    [TearDown]
    public void TearDown() => QuietThreads.Use(null);

    [Test]
    public async Task WorkRunsOnAThreadThatLoweredItsOwnPriority()
    {
        using var lowered = new ThreadLocal<bool>();
        QuietThreads.Use(() => lowered.Value = true);
        var workers = new QuietThreads.Workers(2, TimeSpan.FromSeconds(5));
        var (quiet, pool) = await Task.Factory.StartNew(() => (lowered.Value, Thread.CurrentThread.IsThreadPoolThread), CancellationToken.None, TaskCreationOptions.None, workers);

        Assert.That((quiet, pool), Is.EqualTo((true, false)));
        Assert.That(lowered.Value, Is.False, "the caller keeps its priority");
    }

    [Test]
    public void ALoopRunsOnTheQuietThreadsOnlyAlsoFromInsideTheirOwnWork()
    {
        using var lowered = new ThreadLocal<bool>();
        QuietThreads.Use(() => lowered.Value = true);
        var workers = new QuietThreads.Workers(2, TimeSpan.FromSeconds(5));
        var options = new ParallelOptions { TaskScheduler = workers };
        var outside = 0;
        var done = 0;
        void Loop() => Parallel.For(0, 200, options, _ =>
        {
            if (!lowered.Value) Interlocked.Increment(ref outside);
            Interlocked.Increment(ref done);
        });

        Loop();
        // Every thread is taken by a loop that waits for its own parts.
        var nested = Enumerable.Range(0, 4).Select(_ => Task.Factory.StartNew(Loop, CancellationToken.None, TaskCreationOptions.None, workers)).ToArray();

        Assert.That(Task.WaitAll(nested, TimeSpan.FromSeconds(20)), Is.True, "a loop inside quiet work does not wait for a free thread");
        Assert.That((outside, done), Is.EqualTo((0, 1000)));
        Assert.That(workers.Threads, Is.LessThanOrEqualTo(2));
    }

    [Test]
    public async Task TheThreadsEndAfterTheWorkAndNewWorkStartsThemAgain()
    {
        var workers = new QuietThreads.Workers(2, TimeSpan.FromMilliseconds(50));
        Task<int> Run() => Task.Factory.StartNew(() => 7, CancellationToken.None, TaskCreationOptions.None, workers);

        Assert.That(await Run(), Is.EqualTo(7));
        Assert.That(() => workers.Threads, Is.Zero.After(10_000, 20));
        Assert.That(await Run(), Is.EqualTo(7));
    }

    [Test]
    public async Task APriorityThatCannotBeLoweredDoesNotStopTheWork()
    {
        QuietThreads.Use(() => throw new InvalidOperationException());
        var workers = new QuietThreads.Workers(1, TimeSpan.FromSeconds(5));

        Assert.That(await Task.Factory.StartNew(() => 7, CancellationToken.None, TaskCreationOptions.None, workers), Is.EqualTo(7));
    }
}
