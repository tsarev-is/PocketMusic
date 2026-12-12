using PocketMusic.Core.Acquisition;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Upgrades;
using PocketMusic.Tests.Acquisition;

namespace PocketMusic.Tests.Upgrades;

/// <summary>
/// The upgrades in the queue of the downloads: the owner's downloads come first, one step runs at a time, and nothing of them is on «Загрузки».
/// </summary>
public sealed class UpgradeQueueTests
{
    [Test]
    public async Task ADownloadOfTheOwnerTakesThePlaceAtOnce_AndTheUpgradeContinuesAfterIt()
    {
        await using var rig = await UpgradeRig.CreateAsync();
        var track = await rig.PublishAsync("Кукушка", "video000001");
        await rig.StartAsync(track);
        rig.Source.Stream = _ => UpgradeRig.Opus(4_000_000);
        rig.H.Engine.Scripts.Enqueue(DownloadHarness.Endless());

        var run = rig.Work.RunAsync(CancellationToken.None);
        long upgrade = 0;
        await DownloadHarness.WaitUntilAsync(() => (upgrade = LastUpgrade(rig)) != 0 && File.Exists(rig.H.PartOf(upgrade, "video000001")), "the partial file");
        // The owner presses «Скачать»; their download has not even started yet.
        var pressed = await rig.H.EnqueueTrackAsync("pressed", "Звезда");
        await rig.H.WaitForStateAsync(upgrade, DownloadState.Queued);

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(rig.H.PartOf(upgrade, "video000001")), Is.True, "the bytes stay");
            Assert.That(run.IsCompleted, Is.False, "the upgrade waits for the owner's download");
        });

        rig.H.Verifier.Probe = _ => new(true, null);
        await rig.H.RunAsync();
        Assert.That((await rig.H.JobAsync(pressed)).State, Is.EqualTo(DownloadState.Imported));
        rig.H.Verifier.Probe = _ => new(true, 2_008);
        Assert.That(await run.WaitAsync(TimeSpan.FromSeconds(20)), Is.Null);
        Assert.That(rig.H.Engine.Units.Select(u => u.Upgrade is not null), Is.EqualTo(new[] { true, false, true }), "the upgrade, the owner's, the upgrade again");
        Assert.That((await rig.Budget.TodayAsync()).Tracks, Is.EqualTo(1));
    }

    [Test]
    public async Task NoLookGoesOutWhileTheOwnerDownloads()
    {
        await using var rig = await UpgradeRig.CreateAsync();
        await rig.StartAsync(await rig.PublishAsync("Кукушка", "video000001"));
        var pressed = await rig.H.EnqueueTrackAsync("pressed", "Звезда");

        var run = rig.Work.RunAsync(CancellationToken.None);
        await Task.Delay(200);
        Assert.That((run.IsCompleted, rig.Source.Requests), Is.EqualTo((false, 0)));

        await rig.H.Coordinator.CancelAsync(pressed);
        await run.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.That(rig.Source.Requests, Is.EqualTo(1));
    }

    [Test]
    public async Task AnUpgradeIsOnNoListOfTheDownloads_AndTheQueueNeverRunsIt()
    {
        await using var rig = await UpgradeRig.CreateAsync();
        var (id, other) = await QueuedAsync(rig);

        await rig.H.RunAsync();

        Assert.Multiple(async () =>
        {
            Assert.That((await rig.H.Store.GetAllAsync()).Select(j => j.Id), Is.EqualTo(new[] { other }));
            Assert.That((await rig.H.Store.GetUpgradesAsync()).Select(j => j.Id), Is.EqualTo(new[] { id }));
            Assert.That(rig.H.Engine.Units.Single().Owner.Id, Is.EqualTo(other), "only the owner's download ran");
            Assert.That((await rig.H.JobAsync(id)).State, Is.EqualTo(DownloadState.Queued));
            Assert.That((await rig.H.JobAsync(id)).WifiOnly, Is.True);
        });
    }

    [Test]
    public async Task AllowMobileDoesNotReachAnUpgrade()
    {
        await using var rig = await UpgradeRig.CreateAsync();
        var (id, _) = await QueuedAsync(rig);

        await rig.H.Coordinator.SetWifiOnlyAsync(false);
        await rig.H.Coordinator.AllowMobileAsync(id);

        Assert.That((await rig.H.JobAsync(id)).WifiOnly, Is.True, "«Скачать по мобильной сети» and «Только по Wi-Fi» are about the owner's downloads");
    }

    [Test]
    public async Task ACopyTheOwnerChoseTakesThePlaceOfTheUpgradeOfTheTrack()
    {
        await using var rig = await UpgradeRig.CreateAsync();
        var (id, _) = await QueuedAsync(rig);
        var job = await rig.H.JobAsync(id);

        var chosen = await rig.H.Coordinator.EnqueueReplacementAsync(job.Replacement!.TrackId, job.Replacement.Expected, FileSwapKind.Manual,
            ReplacementTargetTests.Candidate("chosen"));

        Assert.That(chosen, Is.Not.Null);
        Assert.That((await rig.H.JobAsync(id)).State, Is.EqualTo(DownloadState.Cancelled));
        Assert.That((await rig.H.JobAsync(chosen!.Value)).State, Is.EqualTo(DownloadState.Queued));
    }

    [Test]
    public async Task OneBackgroundStepAtATime()
    {
        await using var rig = await UpgradeRig.CreateAsync();
        var first = await rig.Network.EnterAsync(CancellationToken.None);
        var second = rig.Steps.StartAsync(UpgradeLimits.Pilot, null, CancellationToken.None);
        await Task.Delay(50);
        Assert.That(second.IsCompleted, Is.False, "another background load of the app would be counted with the upgrade");

        first.Dispose();
        await using var step = await second.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(step, Is.Not.Null);
    }

    [Test]
    public async Task TheTimeToTheFirstCopyIsMeasuredFromThePress()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var quick = await h.EnqueueTrackAsync("quick", "Кукушка");
        h.Library.Time.Advance(TimeSpan.FromSeconds(7));
        await h.RunAsync();
        var paused = await h.EnqueueTrackAsync("paused", "Звезда");
        await h.Coordinator.PauseAsync(paused);
        h.Library.Time.Advance(TimeSpan.FromHours(1));
        await h.Coordinator.ResumeAsync(paused);
        await h.RunAsync();

        Assert.That(h.Library.Read(c => c.Query("SELECT job_id, millis FROM download_latency ORDER BY job_id", r => (r.GetInt64(0), r.GetInt64OrNull(1)))),
            Is.EqualTo(new[] { (quick, (long?)7_000), (paused, null) }), "a pause of the owner is not the speed of the queue");
    }

    [Test]
    public async Task ADownloadOfASubscriptionIsNoMeasureOfThePress()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var item = DownloadHarness.Item("auto", "Кукушка") with { Discography = new() { Subscription = true } };
        await h.Store.EnqueueAsync(new DownloadRequest(DownloadKind.Track, item, WifiOnly: true));
        await h.RunAsync();

        Assert.That((h.Library.Count("SELECT count(*) FROM download_job WHERE state = 'imported'"), h.Library.Count("SELECT count(*) FROM download_latency")),
            Is.EqualTo((1L, 0L)));
    }

    [TestCase(new long[0], ExpectedResult = null)]
    [TestCase(new long[] { 5 }, ExpectedResult = 5)]
    [TestCase(new long[] { 20, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19 }, ExpectedResult = 19)]
    public long? TheNinetyFifthPercentileIsTheNearestRank(long[] millis) => DownloadLatency.P95(millis);

    private static async Task<(long Upgrade, long Other)> QueuedAsync(UpgradeRig rig)
    {
        var track = await rig.PublishAsync("Кукушка", "video000001");
        await rig.Services.QualityUpgrades.SetAsync(true);
        var (id, _) = (await rig.H.Store.EnqueueReplacementAsync(track, await ReplacementTargetTests.Version(rig.H, track), FileSwapKind.Upgrade,
            ReplacementTargetTests.Candidate("better") with { WifiOnly = true }, grant: 1))!.Value;
        rig.H.Verifier.Probe = _ => new(true, null);
        return (id, await rig.H.EnqueueTrackAsync("pressed", "Звезда"));
    }

    private static long LastUpgrade(UpgradeRig rig) =>
        rig.Library.Read(c => c.Scalar<long?>("SELECT max(id) FROM download_job WHERE swap_kind = 'upgrade'")) ?? 0;
}
