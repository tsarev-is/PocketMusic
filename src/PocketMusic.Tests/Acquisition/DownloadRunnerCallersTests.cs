using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Acquisition.Discography;

namespace PocketMusic.Tests.Acquisition;

/// <summary>
/// The one executor shared by the user-initiated job and the background job of the subscriptions: each job joins it with its own stop,
/// and the background job runs only the downloads of subscriptions.
/// </summary>
public sealed class DownloadRunnerCallersTests
{
    [TestCase(true)]
    [TestCase(false)]
    public async Task StoppingOneOfTwoJobsKeepsTheExecutorForTheOther(bool firstStopsFirst)
    {
        await using var h = await DownloadHarness.CreateAsync();
        var id = await h.EnqueueTrackAsync("v1", "Кукушка");
        h.Engine.Scripts.Enqueue(DownloadHarness.Endless());
        using var first = new CancellationTokenSource();
        using var second = new CancellationTokenSource();
        var run = h.Runner.RunAsync(first.Token);
        await h.WaitForStateAsync(id, DownloadState.Downloading);
        var joined = h.Runner.RunAsync(second.Token);

        (firstStopsFirst ? first : second).Cancel();
        await Task.Delay(200);
        var stillRunning = h.Runner.IsRunning;
        var state = (await h.JobAsync(id)).State;
        (firstStopsFirst ? second : first).Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Multiple(() =>
        {
            Assert.That(joined, Is.SameAs(run), "one executor");
            Assert.That(stillRunning, Is.True, "the other job keeps it");
            Assert.That(state, Is.EqualTo(DownloadState.Downloading));
            Assert.That(h.Runner.IsRunning, Is.False, "without jobs it stops");
        });
    }

    [Test]
    public async Task TheBackgroundJobOfSubscriptionsRunsOnlyTheirDownloads()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var subscription = (await h.Store.EnqueueAsync(new DownloadRequest(DownloadKind.Track,
            DownloadHarness.Item("s1", "Подписка") with { Discography = new DiscographyJob { Subscription = true } }, WifiOnly: true))).Id;
        var owner = await h.EnqueueTrackAsync("o1", "Своё");
        h.Engine.Scripts.Enqueue(DownloadHarness.Endless());
        h.Engine.Scripts.Enqueue(DownloadHarness.Endless());
        using var background = new CancellationTokenSource();
        using var user = new CancellationTokenSource();

        var run = h.Runner.RunAsync(background.Token, DownloadScope.Subscriptions);
        await h.WaitForStateAsync(subscription, DownloadState.Downloading);
        await Task.Delay(200);
        var waiting = (await h.JobAsync(owner)).State;

        // The owner's job joins: the executor takes every job; when it goes, the owner's download waits for its own job again.
        _ = h.Runner.RunAsync(user.Token);
        await h.WaitForStateAsync(owner, DownloadState.Downloading);
        h.Engine.Scripts.Enqueue(DownloadHarness.Endless());
        user.Cancel();
        await h.WaitForStateAsync(owner, DownloadState.Queued);
        await Task.Delay(200);
        var afterUser = (await h.JobAsync(owner)).State;
        var subscriptionGoesOn = (await h.JobAsync(subscription)).State;
        background.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Multiple(() =>
        {
            Assert.That(waiting, Is.EqualTo(DownloadState.Queued), "the background job does not run the owner's download");
            Assert.That(afterUser, Is.EqualTo(DownloadState.Queued));
            Assert.That(subscriptionGoesOn, Is.EqualTo(DownloadState.Downloading));
        });
    }
}
