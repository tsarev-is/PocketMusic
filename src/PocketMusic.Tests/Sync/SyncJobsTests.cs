using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Sync;

namespace PocketMusic.Tests.Sync;

/// <summary>
/// The one job of the system around the syncs: it belongs to the last of them.
/// </summary>
public sealed class SyncJobsTests
{
    [Test]
    public async Task ASyncThatIsOver_LeavesTheJobOfTheNextOneAlone()
    {
        var scheduled = new List<int>();
        var cancelled = 0;
        // Neither job is started by the system: each of them has to be taken back by its own sync.
        var jobs = new SyncJobs(run =>
        {
            scheduled.Add(run);
            return false;
        }, () => cancelled++, NullLogger.Instance);
        TaskCompletionSource first = new(), second = new();
        var older = jobs.RunAsync(_ => first.Task);
        var newer = jobs.RunAsync(_ => second.Task);
        Assert.That(scheduled, Is.Unique.And.Count.EqualTo(2));
        Assert.That(jobs.Find(scheduled[0]), Is.Null, "a late start of the first job must not follow the second sync");
        Assert.That(jobs.Find(scheduled[1]), Is.Not.Null);

        first.SetResult();
        await older;
        Assert.That(cancelled, Is.Zero, "the job is the one of the second sync by now");
        Assert.That(jobs.Find(scheduled[1]), Is.Not.Null);

        second.SetResult();
        await newer;
        Assert.That(cancelled, Is.EqualTo(1));
        Assert.That(jobs.Find(scheduled[1]), Is.Null);
    }

    [Test]
    public async Task TheStopOfAJobThatWasReplaced_LeavesTheNextSyncAlone()
    {
        var number = 0;
        var jobs = new SyncJobs(run =>
        {
            number = run;
            return false;
        }, () => { }, NullLogger.Instance);
        await jobs.RunAsync(_ => Task.CompletedTask);
        var first = number;
        await jobs.RunAsync(token =>
        {
            jobs.Find(number)!.Started.TrySetResult();
            jobs.Stop(first);
            Assert.That(token.IsCancellationRequested, Is.False, "the stop of the first job comes after the start of the second");
            jobs.Stop(number);
            Assert.That(token.IsCancellationRequested, Is.True);
            return Task.CompletedTask;
        });
        jobs.Stop(number);
    }

    [Test]
    public async Task AJobThatRuns_EndsItself_AndItsStopEndsTheSync()
    {
        var cancelled = 0;
        SyncJobs jobs = null!;
        SyncRun? run = null;
        jobs = new(number =>
        {
            Task.Run(() => (run = jobs.Find(number))!.Started.TrySetResult());
            return true;
        }, () => cancelled++, NullLogger.Instance);

        await jobs.RunAsync(async token =>
        {
            run!.Stop.Cancel();
            Assert.That(token.IsCancellationRequested, Is.True);
            await Task.Yield();
        });
        Assert.That(cancelled, Is.Zero);
        Assert.That(run!.Over.Task.IsCompleted, Is.True);
    }
}
