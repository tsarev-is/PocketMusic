using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Platform;

namespace PocketMusic.Tests.Acquisition;

/// <summary>
/// Stops told apart, the reconciliation at start, a refused schedule and the owner's actions on jobs.
/// </summary>
public sealed class DownloadCoordinatorTests
{
    [Test]
    public async Task NetworkStop_WaitsForTheNetworkAndKeepsThePartialFile()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var id = await h.EnqueueTrackAsync("v1", "Кукушка");
        h.Engine.Scripts.Enqueue(DownloadHarness.Endless());
        var run = h.Runner.RunAsync();
        await h.WaitForStateAsync(id, DownloadState.Downloading);
        h.Network.IsConnected = false;

        h.Runner.RequestStop(StopCause.Network);
        await run.WaitAsync(TimeSpan.FromSeconds(20));

        var job = await h.JobAsync(id);
        Assert.Multiple(() =>
        {
            Assert.That(job.State, Is.EqualTo(DownloadState.WaitingForNetwork));
            Assert.That(job.StopKind, Is.EqualTo(StopKind.Network));
            Assert.That(job.Reason, Is.EqualTo(DownloadReason.NoNetwork));
            Assert.That(File.Exists(h.PartOf(id, "v1")), Is.True);
        });
    }

    [Test]
    public async Task LeavingWifi_WaitsForWifiWithItsAction()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var id = await h.EnqueueTrackAsync("v1", "Кукушка", wifiOnly: true);
        h.Engine.Scripts.Enqueue(DownloadHarness.Endless());
        var run = h.Runner.RunAsync();
        await h.WaitForStateAsync(id, DownloadState.Downloading);
        h.Network.IsUnmetered = false;

        h.Runner.RequestStop(StopCause.Network);
        await run.WaitAsync(TimeSpan.FromSeconds(20));

        var job = await h.JobAsync(id);
        Assert.Multiple(() =>
        {
            Assert.That(job.State, Is.EqualTo(DownloadState.WaitingForNetwork));
            Assert.That(job.Reason, Is.EqualTo(DownloadReason.WifiRequired));
        });
    }

    [Test]
    public async Task JobStartedAgainWhenTheNetworkIsBack_ContinuesTheWaitingTracks()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var id = await h.EnqueueTrackAsync("v1", "Кукушка", wifiOnly: true);
        await h.Store.ApplyAsync(id, DownloadTrigger.WaitForNetwork, DownloadReason.WifiRequired);
        var other = await h.EnqueueTrackAsync("v2", "Звезда", wifiOnly: true);
        await h.Store.ApplyAsync(other, DownloadTrigger.WaitForNetwork, DownloadReason.WifiRequired);
        h.Network.IsUnmetered = true;

        // The system runs the job once its network condition holds again.
        await h.RunAsync();

        Assert.Multiple(async () =>
        {
            Assert.That((await h.JobAsync(id)).State, Is.EqualTo(DownloadState.Imported));
            Assert.That((await h.JobAsync(other)).State, Is.EqualTo(DownloadState.Imported));
        });
    }

    [Test]
    public async Task ReconciliationWhileTheExecutorRuns_LeavesItsJobsAlone()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var id = await h.EnqueueTrackAsync("v1", "Кукушка");
        h.Engine.Scripts.Enqueue(DownloadHarness.Endless());
        var run = h.Runner.RunAsync();
        await h.WaitForStateAsync(id, DownloadState.Downloading);

        var recovered = await h.Runner.RecoverIfIdleAsync([await h.JobAsync(id)], DownloadTrigger.Recover);

        var job = await h.JobAsync(id);
        h.Runner.RequestStop(StopCause.System);
        await run.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Multiple(() =>
        {
            Assert.That(recovered, Is.False);
            Assert.That(job.State, Is.EqualTo(DownloadState.Downloading));
        });
    }

    [Test]
    public async Task SystemStop_GoesBackToTheQueueAndContinuesItself()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var id = await h.EnqueueTrackAsync("v1", "Кукушка");
        h.Engine.Scripts.Enqueue(DownloadHarness.Endless());
        var run = h.Runner.RunAsync();
        await h.WaitForStateAsync(id, DownloadState.Downloading);

        h.Runner.RequestStop(StopCause.System);
        await run.WaitAsync(TimeSpan.FromSeconds(20));
        var stopped = await h.JobAsync(id);

        // The system runs the job again: the executor continues from the partial file, without a banner.
        h.Work.IsDownloadJobPending = true;
        await h.Coordinator.ReconcileAtStartAsync();
        await h.RunAsync();

        Assert.Multiple(async () =>
        {
            Assert.That(stopped.State, Is.EqualTo(DownloadState.Queued));
            Assert.That(stopped.StopKind, Is.EqualTo(StopKind.SystemStopped));
            Assert.That(DownloadActions.For(stopped)[0], Is.EqualTo(DownloadAction.ContinueNow));
            Assert.That((await h.JobAsync(id)).State, Is.EqualTo(DownloadState.Imported));
        });
    }

    [Test]
    public async Task ProcessKilledWhileTheJobIsStillScheduled_IsRecoveredWithoutABanner()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var id = await h.EnqueueTrackAsync("v1", "Кукушка");
        await h.Store.ApplyAsync(id, DownloadTrigger.Start);
        await h.Store.ApplyAsync(id, DownloadTrigger.Resolved);
        h.Work.IsDownloadJobPending = true;

        h.BuildRunner();
        await h.Coordinator.ReconcileAtStartAsync();

        var job = await h.JobAsync(id);
        Assert.Multiple(() =>
        {
            Assert.That(job.State, Is.EqualTo(DownloadState.Queued));
            Assert.That(job.StopKind, Is.Not.EqualTo(StopKind.UserStop));
        });
    }

    [Test]
    public async Task OwnerStop_IsToldByAJobGoneFromTheSystemQueue_AndWaitsForContinue()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var active = await h.EnqueueTrackAsync("v1", "Кукушка");
        var queued = await h.EnqueueTrackAsync("v2", "Звезда");
        var paused = await h.EnqueueTrackAsync("v3", "Пачка сигарет");
        await h.Store.ApplyAsync(active, DownloadTrigger.Start);
        await h.Store.ApplyAsync(active, DownloadTrigger.Resolved);
        await h.Store.ApplyAsync(paused, DownloadTrigger.Pause);
        h.Work.IsDownloadJobPending = false;

        h.BuildRunner();
        await h.Coordinator.ReconcileAtStartAsync();
        await h.Coordinator.RecheckAsync();

        Assert.Multiple(async () =>
        {
            Assert.That((await h.JobAsync(active)).StopKind, Is.EqualTo(StopKind.UserStop));
            Assert.That((await h.JobAsync(active)).State, Is.EqualTo(DownloadState.Paused));
            Assert.That((await h.JobAsync(queued)).StopKind, Is.EqualTo(StopKind.UserStop));
            Assert.That((await h.JobAsync(paused)).StopKind, Is.EqualTo(StopKind.UserPause), "a pause of the owner stays a pause");
            Assert.That(h.Work.Scheduled, Is.Empty, "nothing starts by itself after «Стоп»");
        });

        await h.Coordinator.ContinueAfterStopAsync();

        Assert.Multiple(async () =>
        {
            Assert.That((await h.JobAsync(active)).State, Is.EqualTo(DownloadState.Queued));
            Assert.That((await h.JobAsync(queued)).State, Is.EqualTo(DownloadState.Queued));
            Assert.That((await h.JobAsync(paused)).State, Is.EqualTo(DownloadState.Paused));
            Assert.That(h.Work.Scheduled, Has.Count.EqualTo(1));
        });
    }

    [TestCase(DownloadProcessExit.OwnerStopped, true, DownloadState.Paused, StopKind.UserStop)]
    [TestCase(DownloadProcessExit.Interrupted, false, DownloadState.Queued, StopKind.None)]
    public async Task ProcessExitRecordOverridesTheSchedulersRetainedJob(DownloadProcessExit exit, bool retained,
        DownloadState state, StopKind stop)
    {
        await using var h = await DownloadHarness.CreateAsync();
        var id = await h.EnqueueTrackAsync("v1", "Кукушка");
        await h.Store.ApplyAsync(id, DownloadTrigger.Start);
        await h.Store.ApplyAsync(id, DownloadTrigger.Resolved, update: j => j with { BytesDone = 523264 });
        h.Work.IsDownloadJobPending = retained;
        h.Work.PreviousDownloadProcessExit = exit;

        h.BuildRunner();
        await h.Coordinator.ReconcileAtStartAsync();

        var job = await h.JobAsync(id);
        Assert.That((job.State, job.StopKind), Is.EqualTo((state, stop)));
        Assert.That(job.BytesDone, Is.EqualTo(523264));
        if (exit == DownloadProcessExit.OwnerStopped)
        {
            Assert.That(h.Work.Cancels, Is.EqualTo(1));
            await h.Coordinator.ContinueAfterStopAsync();
            Assert.That((await h.JobAsync(id)).State, Is.EqualTo(DownloadState.Queued));
        }
    }

    [Test]
    public async Task SystemStoppedJobWithoutAScheduledJob_IsAnOwnerStop()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var id = await h.EnqueueTrackAsync("v1", "Кукушка");
        await h.Store.ApplyAsync(id, DownloadTrigger.SystemStop);

        await h.Coordinator.ReconcileAtStartAsync();

        Assert.That((await h.JobAsync(id)).StopKind, Is.EqualTo(StopKind.UserStop));
    }

    [Test]
    public async Task NoPartialData_StartsTheDownloadAgainFromZero()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var id = await h.EnqueueTrackAsync("v1", "Кукушка");
        await h.Store.ApplyAsync(id, DownloadTrigger.Start);
        await h.Store.ApplyAsync(id, DownloadTrigger.Resolved, update: j => j with { BytesDone = 1000, BytesTotal = 4000 });
        h.Work.IsDownloadJobPending = true;

        await h.Coordinator.ReconcileAtStartAsync();
        await h.RunAsync();

        Assert.Multiple(async () =>
        {
            Assert.That((await h.JobAsync(id)).State, Is.EqualTo(DownloadState.Imported));
            Assert.That(h.Engine.Units, Has.Count.EqualTo(1));
        });
    }

    [Test]
    public async Task RefusedSchedule_WaitsForStartAgain()
    {
        await using var h = await DownloadHarness.CreateAsync();
        h.Work.Result = ScheduleResult.Refused;
        var id = await h.Coordinator.EnqueueAsync(new DownloadRequest(DownloadKind.Track, DownloadHarness.Item("v1", "Кукушка")));

        var refused = await h.JobAsync(id);
        h.Work.Result = ScheduleResult.Accepted;
        await h.Coordinator.StartAgainAsync();

        Assert.Multiple(async () =>
        {
            Assert.That(refused.State, Is.EqualTo(DownloadState.WaitingForUser));
            Assert.That(refused.Reason, Is.EqualTo(DownloadReason.ScheduleRefused));
            Assert.That(refused.StopKind, Is.EqualTo(StopKind.ScheduleRefused));
            Assert.That(DownloadActions.For(refused)[0], Is.EqualTo(DownloadAction.StartAgain));
            Assert.That((await h.JobAsync(id)).State, Is.EqualTo(DownloadState.Queued));
            Assert.That(h.Work.Scheduled, Has.Count.EqualTo(2));
        });
    }

    [Test]
    public async Task Schedule_UsesTheStrictestNetworkAndTheEstimatedBytes()
    {
        await using var h = await DownloadHarness.CreateAsync();
        await h.Store.EnqueueAsync(new DownloadRequest(DownloadKind.Track, DownloadHarness.Item("v1", "Кукушка") with { ExpectedSize = 8_000_000 }, WifiOnly: true));

        await h.Coordinator.ScheduleAsync();
        await h.Store.EnqueueAsync(new DownloadRequest(DownloadKind.Track, DownloadHarness.Item("v2", "Звезда") with { ExpectedSize = 2_000_000 }));
        await h.Coordinator.ScheduleAsync();

        Assert.Multiple(() =>
        {
            Assert.That(h.Work.Scheduled[0].Network, Is.EqualTo(DownloadNetwork.Unmetered));
            Assert.That(h.Work.Scheduled[0].Bytes, Is.EqualTo(8_000_000 + DownloadCoordinator.ResolveOverhead));
            Assert.That(h.Work.Scheduled[1].Network, Is.EqualTo(DownloadNetwork.Any), "a job for any network may run with the Wi-Fi job");
        });
    }

    [Test]
    public async Task Pause_HoldsAfterARestart()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var id = await h.EnqueueTrackAsync("v1", "Кукушка");
        await h.Coordinator.PauseAsync(id);

        h.BuildRunner();
        await h.Coordinator.ReconcileAtStartAsync();
        await h.RunAsync();

        var job = await h.JobAsync(id);
        Assert.Multiple(() =>
        {
            Assert.That(job.State, Is.EqualTo(DownloadState.Paused));
            Assert.That(job.StopKind, Is.EqualTo(StopKind.UserPause));
            Assert.That(h.Engine.Units, Is.Empty);
        });
    }

    [Test]
    public async Task PauseOfATrackInARunningAlbum_RestartsTheProcessWithoutIt()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var (root, _) = await h.Store.EnqueueAsync(DownloadHarness.Album("A", "Группа крови", "Раз", "Два"));
        var children = await h.ChildrenAsync(root);
        h.Engine.Scripts.Enqueue(DownloadHarness.Endless());
        var run = h.Runner.RunAsync();
        await h.WaitForStateAsync(children[0].Id, DownloadState.Downloading);

        await h.Coordinator.PauseAsync(children[1].Id);
        await run.WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Multiple(async () =>
        {
            Assert.That(h.Engine.Units, Has.Count.EqualTo(2));
            Assert.That(h.Engine.Units[1].Indexes, Is.EqualTo(new[] { 1 }));
            Assert.That((await h.JobAsync(children[0].Id)).State, Is.EqualTo(DownloadState.Imported));
            Assert.That((await h.JobAsync(children[1].Id)).State, Is.EqualTo(DownloadState.Paused));
        });
    }

    [Test]
    public async Task CancelAlbum_CancelsTheUnfinishedTracksAndClearsStaging()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var (root, _) = await h.Store.EnqueueAsync(DownloadHarness.Album("A", "Группа крови", "Раз", "Два", "Три"));
        var children = await h.ChildrenAsync(root);
        await h.Store.ApplyAsync(children[0].Id, DownloadTrigger.AlreadyImported);
        Directory.CreateDirectory(Path.Combine(h.StagingOf(root), "2"));
        File.WriteAllBytes(Path.Combine(h.StagingOf(root), "2", "x.part"), [1]);

        var unfinished = await h.Coordinator.CountUnfinishedAsync(root);
        await h.Coordinator.CancelAsync(root);

        var after = await h.ChildrenAsync(root);
        Assert.Multiple(async () =>
        {
            Assert.That(unfinished, Is.EqualTo(2));
            Assert.That(after.Select(c => c.State), Is.EqualTo(new[] { DownloadState.Imported, DownloadState.Cancelled, DownloadState.Cancelled }));
            Assert.That((await h.JobAsync(root)).State, Is.EqualTo(DownloadState.Cancelled));
            Assert.That(Directory.Exists(h.StagingOf(root)), Is.False);
            Assert.That(DownloadActions.Group(await h.Store.GetAllAsync(), h.Library.Time.GetUtcNow()), Is.Empty, "a cancelled job leaves the list");
        });
    }

    [Test]
    public async Task RetryDiscography_BringsBackACancelledAlbumWithItsMissingTracks()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var (root, _) = await h.Store.EnqueueAsync(new DownloadRequest(DownloadKind.Discography, new DownloadItem("YouTubeMusic", "artist", null, "Кино"),
            [DownloadHarness.Album("A", "Группа крови", "Раз"), DownloadHarness.Album("B", "Звезда", "Два")]));
        var albums = await h.ChildrenAsync(root);
        await h.Coordinator.CancelAsync(albums[1].Id);
        var cancelled = await h.JobAsync(albums[1].Id);

        await h.Coordinator.RetryAsync(root);

        Assert.Multiple(async () =>
        {
            Assert.That(cancelled.State, Is.EqualTo(DownloadState.Cancelled));
            Assert.That((await h.JobAsync(albums[1].Id)).State, Is.EqualTo(DownloadState.Queued));
            Assert.That((await h.ChildrenAsync(albums[1].Id)).Single().State, Is.EqualTo(DownloadState.Queued));
        });
    }

    [Test]
    public async Task CancelTrack_RemovesItsPartialData()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var id = await h.EnqueueTrackAsync("v1", "Кукушка");
        Directory.CreateDirectory(h.StagingOf(id));
        File.WriteAllBytes(h.PartOf(id, "v1"), [1, 2, 3]);

        await h.Coordinator.CancelAsync(id);

        Assert.Multiple(async () =>
        {
            Assert.That((await h.JobAsync(id)).State, Is.EqualTo(DownloadState.Cancelled));
            Assert.That(Directory.Exists(h.StagingOf(id)), Is.False);
        });
    }

    [Test]
    public async Task PauseAllAndResumeAll_StopAndContinueEveryTrack()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var (root, _) = await h.Store.EnqueueAsync(DownloadHarness.Album("A", "Группа крови", "Раз", "Два"));
        var single = await h.EnqueueTrackAsync("v1", "Кукушка");

        await h.Coordinator.PauseAllAsync();
        var paused = await h.Store.GetAllAsync();
        await h.Coordinator.ResumeAllAsync();
        var resumed = await h.Store.GetAllAsync();

        Assert.Multiple(() =>
        {
            Assert.That(paused.Where(j => j.Kind == DownloadKind.Track).Select(j => j.State), Is.All.EqualTo(DownloadState.Paused));
            Assert.That(paused.Single(j => j.Id == root).State, Is.EqualTo(DownloadState.Paused));
            Assert.That(resumed.Where(j => j.Kind == DownloadKind.Track).Select(j => j.State), Is.All.EqualTo(DownloadState.Queued));
            Assert.That(resumed.Single(j => j.Id == single).StopKind, Is.EqualTo(StopKind.None));
        });
    }

    [Test]
    public async Task WifiOnlyThatCouldNotBeWrittenForTheDownloadsGoesBack()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var first = await h.EnqueueTrackAsync("v1", "Кукушка");
        var second = await h.EnqueueTrackAsync("v2", "Звезда");
        h.Network.IsUnmetered = false;
        // The rule can be written, the wait of the second download cannot.
        await h.Library.Writer.ExecuteAsync(c => c.Execute(
            $"CREATE TEMP TRIGGER full BEFORE UPDATE OF state ON download_job WHEN new.id={second} BEGIN SELECT RAISE(ABORT, 'full'); END"));
        var told = new List<bool>();
        h.Coordinator.WifiOnlyChanged += () => told.Add(h.Coordinator.WifiOnly);

        Assert.That(() => h.Coordinator.SetWifiOnlyAsync(true), Throws.InstanceOf<Microsoft.Data.Sqlite.SqliteException>());

        Assert.That((h.Coordinator.WifiOnly, told.Last()), Is.EqualTo((false, false)));
        foreach (var id in new[] { first, second })
        {
            var job = await h.JobAsync(id);
            Assert.That((job.State, job.WifiOnly), Is.EqualTo((DownloadState.Queued, false)), "all follow the rule or none");
        }
    }

    [Test]
    public async Task WifiOnly_OnMobileData_StopsTheQueueAndMobileDownloadLiftsItForOneJob()
    {
        await using var h = await DownloadHarness.CreateAsync();
        h.Network.IsUnmetered = false;
        var first = await h.EnqueueTrackAsync("v1", "Кукушка");
        var second = await h.EnqueueTrackAsync("v2", "Звезда");

        await h.Coordinator.SetWifiOnlyAsync(true);
        var waiting = await h.Store.GetAllAsync();
        await h.Coordinator.AllowMobileAsync(first);

        Assert.Multiple(async () =>
        {
            Assert.That(h.Coordinator.WifiOnly, Is.True);
            Assert.That(waiting.Select(j => j.Reason), Is.All.EqualTo(DownloadReason.WifiRequired));
            Assert.That((await h.JobAsync(first)).State, Is.EqualTo(DownloadState.Queued));
            Assert.That((await h.JobAsync(first)).WifiOnly, Is.False);
            Assert.That((await h.JobAsync(second)).State, Is.EqualTo(DownloadState.WaitingForNetwork));
        });

        await h.Coordinator.SetWifiOnlyAsync(false);

        Assert.That((await h.JobAsync(second)).State, Is.EqualTo(DownloadState.Queued));
    }

    [Test]
    public async Task ClearDone_RemovesOnlyFinishedJobs()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var done = await h.EnqueueTrackAsync("v1", "Кукушка");
        await h.Store.ApplyAsync(done, DownloadTrigger.AlreadyImported);
        var waiting = await h.EnqueueTrackAsync("v2", "Звезда");

        await h.Coordinator.ClearDoneAsync();

        var jobs = await h.Store.GetAllAsync();
        Assert.That(jobs.Select(j => j.Id), Is.EqualTo(new[] { waiting }));
    }
}
