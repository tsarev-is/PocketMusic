using System.Runtime.CompilerServices;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Tests.Background;
using PocketMusic.Tests.Library;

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

    [TestCase("level")]
    [TestCase("app")]
    [TestCase("music")]
    public async Task ASubscriptionGivesWayWhenTheCalmEndsAndGoesOnWhenItIsBack(string end)
    {
        await using var h = await DownloadHarness.CreateAsync();
        var power = new PowerRig();
        power.Unplug(50);
        h.BuildRunner(calm: power.Calm);
        var subscription = await SubscribeAsync(h);
        h.Engine.Scripts.Enqueue(DownloadHarness.Endless());
        using var background = new CancellationTokenSource();

        var run = h.Runner.RunAsync(background.Token, DownloadScope.Subscriptions);
        await h.WaitForStateAsync(subscription, DownloadState.Downloading);
        Set(true);
        await run.WaitAsync(TimeSpan.FromSeconds(20));

        Assert.That(((await h.JobAsync(subscription)).State, h.Runner.HoldsSubscriptions), Is.EqualTo((DownloadState.Queued, true)), "its job comes back for it");

        Set(false);
        h.Engine.Scripts.Enqueue(DownloadHarness.Endless());
        run = h.Runner.RunAsync(background.Token, DownloadScope.Subscriptions);
        await h.WaitForStateAsync(subscription, DownloadState.Downloading);
        Assert.That(h.Runner.HoldsSubscriptions, Is.False);
        background.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(20));

        void Set(bool ends)
        {
            if (end == "level") power.Phone.BatteryLevel = ends ? 30 : 50;
            else if (end == "app") power.Presence.IsVisible = ends;
            else if (ends) power.Playing.Play(1);
            else power.Playing.Pause();
        }
    }

    [Test]
    public async Task TheExecutorOfTheOwnerLeavesASubscriptionToItsOwnJobWhileTheCalmIsAway()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var power = new PowerRig();
        power.Presence.IsVisible = true;
        h.BuildRunner(calm: power.Calm);
        var owner = await h.EnqueueTrackAsync("o1", "Своё");
        h.Engine.Scripts.Enqueue(DownloadHarness.Endless());
        using var user = new CancellationTokenSource();
        var run = h.Runner.RunAsync(user.Token);
        await h.WaitForStateAsync(owner, DownloadState.Downloading);

        var subscription = await SubscribeAsync(h);
        h.Work.AutomaticScheduled.Clear();
        await h.Coordinator.ScheduleAsync();
        await Task.Delay(200);
        var held = (await h.JobAsync(subscription)).State;
        var scheduled = h.Work.AutomaticScheduled.Count;

        h.Engine.Scripts.Enqueue(DownloadHarness.Endless());
        power.Presence.IsVisible = false;
        await h.WaitForStateAsync(subscription, DownloadState.Downloading);
        var ownerGoesOn = (await h.JobAsync(owner)).State;
        user.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Multiple(() =>
        {
            Assert.That(held, Is.EqualTo(DownloadState.Queued));
            Assert.That(scheduled, Is.EqualTo(1));
            Assert.That(ownerGoesOn, Is.EqualTo(DownloadState.Downloading));
        });
    }

    [TestCase(DownloadScope.Subscriptions)]
    [TestCase(DownloadScope.All)]
    public async Task AFileIsNotCheckedOnceTheCalmHasEnded(DownloadScope scope)
    {
        await using var h = await DownloadHarness.CreateAsync();
        var power = new PowerRig();
        power.Unplug(50);
        h.BuildRunner(calm: power.Calm);
        var subscription = await SubscribeAsync(h);

        // Nobody is told of the end: only a look at the power finds it.
        power.Phone.IsQuiet = true;
        h.Engine.Scripts.Enqueue(LosesPowerAsync);
        await h.Runner.RunAsync(default, scope).WaitAsync(TimeSpan.FromSeconds(20));

        var held = await h.JobAsync(subscription);
        Assert.That((h.Verifier.Calls, held.State, held.StopKind, h.Runner.HoldsSubscriptions), Is.EqualTo((0, DownloadState.Queued, StopKind.None, true)));
        Assert.That(File.Exists(held.StagedFile), Is.True);

        power.Phone.BatteryLevel = 50;
        await h.Runner.RunAsync(default, scope).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.That(((await h.JobAsync(subscription)).State, h.Verifier.Calls, h.Engine.Units.Count), Is.EqualTo((DownloadState.Imported, 1, 1)), "the file was here");

        async IAsyncEnumerable<EngineEvent> LosesPowerAsync(DownloadUnit unit, string root, [EnumeratorCancellation] CancellationToken token)
        {
            await foreach (var item in FakeEngine.DownloadAll(unit, root, "251", token))
            {
                if (item is ItemFinished)
                    power.Phone.BatteryLevel = 30;
                yield return item;
            }
        }
    }

    [Test]
    public async Task TheExtractorIsNotStartedOnceTheCalmHasEnded()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var power = new PowerRig();
        power.Unplug(50);
        h.BuildRunner(calm: power.Calm);
        var subscription = await SubscribeAsync(h);
        power.Phone.IsQuiet = true;
        h.Engine.PinGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var run = h.Runner.RunAsync(default, DownloadScope.Subscriptions);
        await DownloadHarness.WaitUntilAsync(() => h.Engine.Pins == 1, "the version of the extractor");
        power.Phone.BatteryLevel = 30;
        h.Engine.PinGate.SetResult();
        await run.WaitAsync(TimeSpan.FromSeconds(20));

        Assert.That((h.Engine.Units.Count, (await h.JobAsync(subscription)).State, h.Runner.HoldsSubscriptions), Is.EqualTo((0, DownloadState.Queued, true)));
    }

    [Test]
    public async Task TheLocalJobLeavesAStagedSubscriptionToTheCalm()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var power = new PowerRig();
        power.Presence.IsVisible = true;
        h.BuildRunner(calm: power.Calm);
        var subscription = await SubscribeAsync(h);
        var folder = Path.Combine(h.StagingOf(subscription), subscription.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var file = Path.Combine(folder, "s1.cache.mp3");
        AudioFiles.Tagged(file, "Подписка", "Кино", null);
        await h.Store.UpdateAsync(subscription, j => j with { StagedFile = file, StagingPath = folder });

        await h.Runner.RunAsync(default, DownloadScope.Local).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.That(((await h.JobAsync(subscription)).State, h.Verifier.Calls, h.Runner.HoldsSubscriptions), Is.EqualTo((DownloadState.Queued, 0, true)));

        power.Presence.IsVisible = false;
        await h.Runner.RunAsync(default, DownloadScope.Local).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.That(((await h.JobAsync(subscription)).State, h.Engine.Units.Count), Is.EqualTo((DownloadState.Imported, 0)));
    }

    private static async Task<long> SubscribeAsync(DownloadHarness h) => (await h.Store.EnqueueAsync(new DownloadRequest(DownloadKind.Track,
        DownloadHarness.Item("s1", "Подписка") with { Discography = new DiscographyJob { Subscription = true } }, WifiOnly: true))).Id;
}
