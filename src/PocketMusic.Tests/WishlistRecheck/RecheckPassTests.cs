using PocketMusic.Core.Background;
using PocketMusic.Tests.Health;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Acquisition.WishlistRecheck;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Upgrades;
using PocketMusic.Tests.Acquisition;

namespace PocketMusic.Tests.WishlistRecheck;

/// <summary>
/// The nightly pass: when it runs, what stops it, where it goes on, and what becomes of a sure find.
/// </summary>
public sealed class RecheckPassTests
{
    [Test]
    public async Task ASureFindIsDownloadedAndLeavesTheWishlist()
    {
        await using var rig = await RecheckRig.CreateAsync();
        await rig.WishAsync("Song");
        rig.Answers(titles: "Song");
        rig.H.Engine.Scripts.Enqueue(rig.Costs(3 * RecheckRig.Mb));

        Assert.That(await rig.RunAsync(), Is.EqualTo(rig.Hours.UntilNext));

        var job = (await rig.JobAsync("Song"))!;
        var run = await rig.LastAsync();
        Assert.Multiple(async () =>
        {
            Assert.That((job.State, job.FromRecheck), Is.EqualTo((DownloadState.Imported, true)));
            Assert.That(DownloadActions.SectionOf(job), Is.EqualTo(DownloadSection.Done));
            Assert.That(await rig.HasAsync("Song"), Is.False);
            Assert.That((run.Checked, run.Queued, run.Choice, run.BelowTarget, run.Bytes, run.Stop),
                Is.EqualTo((1, 1, 0, 0, 3 * RecheckRig.Mb, (RecheckStop?)RecheckStop.Done)));
            Assert.That(rig.YouTube.Calls.Select(c => c.Operation).Distinct(), Is.EqualTo(new[] { OutboundOperation.WishlistRecheck }));
            Assert.That(await rig.Budget.TodayAsync(), Is.EqualTo(new RecheckDay(1, 3 * RecheckRig.Mb)));
        });
    }

    [Test]
    public async Task WithoutTheConsentNothingIsAsked()
    {
        await using var rig = await RecheckRig.CreateAsync(on: false);
        await rig.WishAsync("Song");

        Assert.That(await rig.RunAsync(), Is.Null);

        Assert.That((rig.Queries.Count(), await rig.Runs.LastAsync()), Is.EqualTo((0, (RecheckRun?)null)));
    }

    [Test]
    public async Task ByDayNothingIsAsked()
    {
        await using var rig = await RecheckRig.CreateAsync();
        await rig.WishAsync("Song");
        rig.Time.SetUtcNow(new DateTimeOffset(2026, 12, 10, 7, 10, 0, TimeSpan.Zero));

        Assert.That(await rig.RunAsync(), Is.EqualTo(TimeSpan.FromMinutes(17 * 60 + 50)));

        Assert.That(rig.Queries, Is.Empty);
    }

    [Test]
    public async Task TheOwnerAsksByDayAndDoesNotWaitForTheTermOfAnItem()
    {
        await using var rig = await RecheckRig.CreateAsync();
        await rig.WishAsync("Song");
        rig.Answers();
        await rig.RunAsync();
        var asked = rig.YouTube.Calls.Count;
        Assert.That(asked, Is.Positive);
        rig.Time.SetUtcNow(new DateTimeOffset(2026, 12, 10, 7, 10, 0, TimeSpan.Zero));

        using (OwnerRun.Begin())
        {
            await rig.RunAsync();
        }

        Assert.That(rig.YouTube.Calls, Has.Count.EqualTo(2 * asked), "once more, and only once");
        Assert.That((await rig.LastAsync()).Stop, Is.EqualTo(RecheckStop.Done));
    }

    [TestCase(UpgradeBlocker.Network)]
    [TestCase(UpgradeBlocker.Charging)]
    public async Task ThePhoneThatIsNotReadyStartsNoPass(UpgradeBlocker blocker)
    {
        await using var rig = await RecheckRig.CreateAsync();
        await rig.WishAsync("Song");
        rig.Phone.Blocker = blocker;

        Assert.That(await rig.RunAsync(), Is.EqualTo(RecheckNight.Retry));

        Assert.That(rig.Queries, Is.Empty);
    }

    [Test]
    public async Task MusicBetweenTwoItemsStopsTheRequests_AndThePassGoesOnAfterFifteenMinutes()
    {
        await using var rig = await RecheckRig.CreateAsync();
        foreach (var title in new[] { "One", "Two", "Three" })
            await rig.WishAsync(title);
        rig.Bandcamp.BeforeAnswer = (_, _) =>
        {
            if (rig.Bandcamp.Calls.Count == 1)
                rig.Playing.Play(1);
            return Task.CompletedTask;
        };

        Assert.That(await rig.RunAsync(), Is.EqualTo(RecheckNight.Retry));
        var run = await rig.LastAsync();
        Assert.That((run.Checked, run.Stop, rig.YouTube.Calls.Count), Is.EqualTo((1, (RecheckStop?)RecheckStop.Music, 1)));

        rig.Time.Advance(TimeSpan.FromMinutes(5));
        rig.Playing.Pause();
        rig.Time.Advance(TimeSpan.FromMinutes(10));
        Assert.That(await rig.RunAsync(), Is.EqualTo(RecheckNight.Retry), "ten minutes of silence are too few");
        Assert.That(rig.YouTube.Calls, Has.Count.EqualTo(1));

        rig.Time.Advance(TimeSpan.FromMinutes(5));
        await rig.RunAsync();
        run = await rig.LastAsync();
        Assert.Multiple(() =>
        {
            Assert.That((run.Checked, run.Stop), Is.EqualTo((3, (RecheckStop?)RecheckStop.Done)));
            Assert.That(rig.YouTube.Calls.Select(c => c.Query), Is.EqualTo(new[] { "Artist One", "Artist Two", "Artist Three" }));
        });
    }

    [Test]
    public async Task WithdrawingTheConsentDuringASearchEndsThePassAndItsJob()
    {
        await using var rig = await RecheckRig.CreateAsync();
        await rig.WishAsync("One");
        await rig.WishAsync("Two");
        rig.YouTube.BeforeAnswer = (_, _) => rig.Service.DisableAsync();

        Assert.That(await rig.RunAsync(), Is.Null);

        var run = await rig.LastAsync();
        Assert.Multiple(() =>
        {
            Assert.That((run.Checked, run.Stop), Is.EqualTo((0, (RecheckStop?)RecheckStop.Consent)));
            Assert.That(rig.Queries.Count(), Is.EqualTo(1));
            Assert.That(rig.Scheduler.IsScheduled, Is.False);
        });
    }

    [Test]
    public async Task WithdrawingTheConsentDuringADownloadStopsItAndRemovesItsPart()
    {
        await using var rig = await RecheckRig.CreateAsync();
        await rig.WishAsync("One");
        rig.Answers(titles: "One");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.H.Engine.Scripts.Enqueue(DownloadHarness.Endless("251", () => started.TrySetResult()));
        var pass = rig.RunAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(20));
        var job = (await rig.JobAsync("One"))!;

        await rig.Service.DisableAsync();

        Assert.That(await pass, Is.Null);
        var stopped = await rig.H.JobAsync(job.Id);
        Assert.Multiple(async () =>
        {
            Assert.That(stopped.State, Is.EqualTo(DownloadState.Cancelled));
            Assert.That(Directory.Exists(rig.H.StagingOf(job.Id)), Is.False);
            Assert.That(await rig.HasAsync("One"), Is.True);
        });
    }

    [Test]
    public async Task AKilledProcessGoesOnWithTheNextItemAndTheRestOfTheLimit()
    {
        await using var rig = await RecheckRig.CreateAsync();
        var titles = new[] { "One", "Two", "Three", "Four", "Five", "Six" };
        foreach (var title in titles)
            await rig.WishAsync(title);
        rig.Answers(titles: titles);
        using var killed = new CancellationTokenSource();
        rig.YouTube.BeforeAnswer = (_, _) =>
        {
            if (rig.YouTube.Calls.Count == 4)
                killed.Cancel();
            return Task.CompletedTask;
        };
        Assert.That(async () => await rig.RunAsync(killed.Token), Throws.InstanceOf<OperationCanceledException>());
        Assert.That(await rig.Budget.TodayAsync(), Is.EqualTo(new RecheckDay(3, 0)));
        rig.YouTube.BeforeAnswer = null;

        rig.Build();
        Assert.That(await rig.RunAsync(), Is.EqualTo(rig.Hours.UntilNext));

        var run = await rig.LastAsync();
        Assert.Multiple(async () =>
        {
            Assert.That((run.Checked, run.Queued, run.Stop), Is.EqualTo((5, 5, (RecheckStop?)RecheckStop.Limit)));
            Assert.That(await rig.HasAsync("Six"), Is.True);
            Assert.That(rig.YouTube.Calls.Select(c => c.Query), Is.EqualTo(new[] { "Artist One", "Artist Two", "Artist Three", "Artist Four", "Artist Four", "Artist Five" }));
        });
    }

    [Test]
    public async Task ADownloadOffTheChargerGoesOnTheNextNightFromTheSamePlace()
    {
        await using var rig = await RecheckRig.CreateAsync();
        await rig.WishAsync("One");
        rig.Answers(titles: "One");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.H.Engine.Scripts.Enqueue(DownloadHarness.Endless("251", () => started.TrySetResult()));
        var pass = rig.RunAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(20));
        rig.Phone.Blocker = UpgradeBlocker.Charging;
        rig.Time.Advance(UpgradeSteps.Tick);
        Assert.That(await pass, Is.EqualTo(RecheckNight.Retry));

        var job = (await rig.JobAsync("One"))!;
        Assert.Multiple(async () =>
        {
            Assert.That((job.State, job.RunsAtNight), Is.EqualTo((DownloadState.Queued, true)));
            Assert.That(File.Exists(rig.H.PartOf(job.Id, "yt-One")), Is.True, "the part stays");
            Assert.That((await rig.LastAsync()).Stop, Is.EqualTo(RecheckStop.Charging));
        });
        await rig.H.RunAsync();
        Assert.That((await rig.H.JobAsync(job.Id)).State, Is.EqualTo(DownloadState.Queued), "the queue of the owner leaves it to the night");

        rig.Phone.Blocker = UpgradeBlocker.None;
        await rig.RunNightAsync(1);
        Assert.Multiple(async () =>
        {
            Assert.That((await rig.H.JobAsync(job.Id)).State, Is.EqualTo(DownloadState.Imported));
            Assert.That(rig.YouTube.Calls, Has.Count.EqualTo(1), "nothing is searched again");
            Assert.That((await rig.Budget.TodayAsync()).Items, Is.Zero, "it took its item yesterday");
        });
    }

    [Test]
    public async Task AFindWaitsForTheSpaceOfThePhone()
    {
        await using var rig = await RecheckRig.CreateAsync();
        await rig.WishAsync("One");
        rig.Answers(titles: "One");
        rig.H.Files.Free = _ => 1000;

        await rig.RunAsync();

        var job = (await rig.JobAsync("One"))!;
        Assert.Multiple(() =>
        {
            Assert.That((job.State, job.Reason), Is.EqualTo((DownloadState.WaitingForUser, DownloadReason.LowSpace)));
            Assert.That(rig.H.Engine.Units, Is.Empty);
        });

        rig.H.Files.Free = _ => 2_000_000_000;
        await rig.RunNightAsync(1);
        Assert.That((await rig.H.JobAsync(job.Id)).State, Is.EqualTo(DownloadState.Imported));
    }

    [Test]
    public async Task AnotherRecordingIsHeldForTheOwner()
    {
        await using var rig = await RecheckRig.CreateAsync();
        await rig.WishAsync("One");
        rig.Answers(titles: "One");
        rig.H.Verifier.Probe = _ => new MediaProbe(true, 320_000);

        await rig.RunAsync();

        var job = (await rig.JobAsync("One"))!;
        Assert.Multiple(async () =>
        {
            Assert.That((job.State, job.Reason), Is.EqualTo((DownloadState.WaitingForUser, DownloadReason.RecheckMismatch)));
            Assert.That(DownloadActions.SectionOf(job), Is.Null, "it is listed in «Нужна проверка»");
            Assert.That(DownloadActions.For(job), Is.EqualTo(new[] { DownloadAction.ListenNew, DownloadAction.AddAnyway, DownloadAction.Cancel }));
            Assert.That(await rig.HasAsync("One"), Is.True);
            Assert.That(rig.Library.Count("SELECT count(*) FROM track"), Is.Zero);
        });

        await rig.H.Coordinator.AcceptMismatchAsync(job.Id);
        await rig.H.RunAsync();
        Assert.That((await rig.H.JobAsync(job.Id)).State, Is.EqualTo(DownloadState.Imported));
    }

    [Test]
    public async Task ThePressOfTheOwnerMakesANightlyFindAnOrdinaryDownload()
    {
        await using var rig = await RecheckRig.CreateAsync();
        await rig.WishAsync("One");
        rig.Answers(titles: "One");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.H.Engine.Scripts.Enqueue(DownloadHarness.Endless("251", () => started.TrySetResult()));
        var pass = rig.RunAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(20));
        rig.Playing.Play(1);
        rig.Time.Advance(UpgradeSteps.Tick);
        await pass;
        var job = (await rig.JobAsync("One"))!;

        await rig.H.Coordinator.ContinueNowAsync(job.Id);
        await rig.H.RunAsync();

        job = await rig.H.JobAsync(job.Id);
        Assert.That((job.State, job.FromRecheck, job.RunsAtNight), Is.EqualTo((DownloadState.Imported, true, false)));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task DownloadingTheSameCopyByHandDoesNotWaitForTheNight(bool automatic)
    {
        await using var rig = await RecheckRig.CreateAsync();
        await rig.WishAsync("One");
        rig.Answers(titles: "One");
        rig.H.Files.Free = _ => 1000;
        await rig.RunAsync();
        var find = (await rig.JobAsync("One"))!;
        Assert.That(find.RunsAtNight, Is.True);
        rig.H.Files.Free = _ => 2_000_000_000;

        // «Скачать» on the same copy in the search; what the app queues by itself takes nothing over.
        var request = new DownloadRequest(find.Kind, new DownloadItem(find.Source!, find.SourceId, find.Url, find.Title, find.Artist, find.Album));
        Assert.That(await rig.H.Coordinator.EnqueueAsync(request, automatic: automatic), Is.EqualTo(find.Id), "the same copy has one job");

        Assert.That((await rig.H.JobAsync(find.Id)).RunsAtNight, Is.EqualTo(automatic));
        if (automatic)
            return;
        // The space is there again: the press alone is enough.
        Assert.That(rig.H.Work.Scheduled, Is.Not.Empty);
        await rig.H.RunAsync();
        Assert.That((await rig.H.JobAsync(find.Id)).State, Is.EqualTo(DownloadState.Imported));
    }

    [Test]
    public async Task ThePressOnANightlyAlbumKeepsTheWifiRuleOfItsSheet()
    {
        await using var rig = await RecheckRig.CreateAsync();
        var album = DownloadHarness.Album("list", "Album", "One", "Two");
        var (root, _) = await rig.H.Store.EnqueueAsync(album);
        await NightlyAsync(rig, root);
        rig.H.Network.IsUnmetered = false;

        await rig.H.Coordinator.EnqueueAsync(album with { WifiOnly = true });

        Assert.That((await rig.H.Store.GetAllAsync()).Select(j => (j.RunsAtNight, j.WifiOnly)), Is.All.EqualTo((false, true)));
        await rig.H.RunAsync();
        Assert.That(rig.H.Engine.Units, Is.Empty, "the phone is on a mobile network");
    }

    [Test]
    public async Task ATakeoverThatCannotBeWrittenChangesNothing()
    {
        await using var rig = await RecheckRig.CreateAsync();
        var id = await rig.H.EnqueueTrackAsync("one", "One");
        await NightlyAsync(rig, id);
        await rig.Library.Writer.ExecuteAsync(c => c.Execute(
            "CREATE TEMP TRIGGER full BEFORE UPDATE OF wifi_only ON download_job BEGIN SELECT RAISE(ABORT, 'full'); END"));
        var request = new DownloadRequest(DownloadKind.Track, DownloadHarness.Item("one", "One"), WifiOnly: true);

        Assert.That(() => rig.H.Coordinator.EnqueueAsync(request), Throws.InstanceOf<Microsoft.Data.Sqlite.SqliteException>());

        var job = await rig.H.JobAsync(id);
        Assert.That((job.RunsAtNight, job.WifiOnly), Is.EqualTo((true, false)), "no executor may take it without its Wi-Fi rule");
    }

    [Test]
    public async Task ThePressOnANightlyDownloadAKilledProcessLeftStartsItAgain()
    {
        await using var rig = await RecheckRig.CreateAsync();
        var id = await rig.H.EnqueueTrackAsync("one", "One");
        await NightlyAsync(rig, id);
        await rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE download_job SET state='downloading' WHERE id=@id", ("@id", id)));

        await rig.H.Coordinator.EnqueueAsync(new DownloadRequest(DownloadKind.Track, DownloadHarness.Item("one", "One")));

        Assert.That((await rig.H.JobAsync(id)).State, Is.EqualTo(DownloadState.Queued));
        Assert.That(rig.H.Work.Scheduled, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task ThePressOnANightlyFileAKilledProcessLeftKeepsTheFile()
    {
        await using var rig = await RecheckRig.CreateAsync();
        var id = await rig.H.EnqueueTrackAsync("one", "One");
        rig.H.Verifier.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = rig.H.Runner.RunAsync();
        await DownloadHarness.WaitUntilAsync(() => rig.H.Verifier.Entered, "the check");
        rig.H.Runner.RequestStop(StopCause.System);
        rig.H.Verifier.Gate.SetResult();
        await run.WaitAsync(TimeSpan.FromSeconds(30));
        await NightlyAsync(rig, id);
        await rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE download_job SET state='verifying' WHERE id=@id AND staged_file IS NOT NULL", ("@id", id)));
        Assert.That((await rig.H.JobAsync(id)).State, Is.EqualTo(DownloadState.Verifying));

        await rig.H.Coordinator.EnqueueAsync(new DownloadRequest(DownloadKind.Track, DownloadHarness.Item("one", "One")));

        Assert.That(rig.H.Work.Scheduled, Has.Count.EqualTo(1));
        await rig.H.RunAsync();
        Assert.That((await rig.H.JobAsync(id)).State, Is.EqualTo(DownloadState.Imported));
        Assert.That(rig.H.Engine.Units, Has.Count.EqualTo(1), "nothing is downloaded again");
    }

    [Test]
    public async Task ThePressDuringTheNightlyDownloadOfTheTrackTakesItToTheQueue()
    {
        await using var rig = await RecheckRig.CreateAsync();
        await rig.WishAsync("One");
        rig.Answers(titles: "One");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.H.Engine.Scripts.Enqueue(DownloadHarness.Endless("251", () => started.TrySetResult()));
        var pass = rig.RunAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(20));
        var id = (await rig.JobAsync("One"))!.Id;

        await rig.H.Coordinator.ContinueNowAsync(id);

        var job = await rig.H.JobAsync(id);
        Assert.That((job.State, job.RunsAtNight), Is.EqualTo((DownloadState.Queued, false)));
        Assert.That(rig.H.Work.Scheduled, Has.Count.EqualTo(1), "the pass let it go before the system was asked");
        await rig.H.RunAsync();
        Assert.That((await rig.H.JobAsync(id)).State, Is.EqualTo(DownloadState.Imported));
        rig.Playing.Play(1);
        rig.Time.Advance(UpgradeSteps.Tick);
        await pass;
    }

    [Test]
    public async Task AnExecutorThatWaitsForTheNetworkOfAnotherTrackTakesThePressedOne()
    {
        await using var rig = await RecheckRig.CreateAsync();
        var find = await rig.H.EnqueueTrackAsync("one", "One");
        await NightlyAsync(rig, find);
        await rig.H.EnqueueTrackAsync("wifi", "Waits for Wi-Fi", wifiOnly: true);
        rig.H.Network.IsUnmetered = false;
        var run = rig.H.Runner.RunAsync();
        await DownloadHarness.WaitUntilAsync(() => rig.H.Runner.IsIdle, "the executor to wait");
        await Task.Delay(100);

        await rig.H.Coordinator.ContinueNowAsync(find);

        await rig.H.WaitForStateAsync(find, DownloadState.Imported);
        rig.H.Runner.RequestStop(StopCause.System);
        await run.WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Test]
    public async Task ARecordingBlockedInTheCountryDoesNotStopItsSource()
    {
        await using var rig = await RecheckRig.CreateAsync();
        await rig.WishAsync("One");
        await rig.WishAsync("Two");
        rig.Answers(titles: ["One", "Two"]);
        rig.H.Engine.Scripts.Enqueue((unit, _, _) => Refused(unit));

        await rig.RunAsync();

        var jobs = await rig.H.Store.GetAllAsync();
        Assert.That(jobs.Select(j => (j.State, j.Reason)), Is.EquivalentTo(new[]
        {
            (DownloadState.Failed, DownloadReason.RegionRestricted), (DownloadState.Imported, DownloadReason.None),
        }));

        static async IAsyncEnumerable<EngineEvent> Refused(DownloadUnit unit)
        {
            await Task.Yield();
            yield return YtDlpProtocol.Parse($"ERROR: [youtube] {unit.Tracks[0].SourceId}: Video unavailable. The uploader has blocked it in your country on copyright grounds",
                stderr: true)!;
        }
    }

    // The job as the nightly pass would have queued it.
    private static Task NightlyAsync(RecheckRig rig, long root) => rig.Library.Writer.ExecuteAsync(c => c.Execute(
        "UPDATE download_job SET origin='recheck', grant_epoch=1 WHERE id=@id OR parent_id=@id", ("@id", root)));

    [Test]
    public async Task ALinkToACopyThatWaitsForTheNightIsDownloadedNow()
    {
        await using var rig = await RecheckRig.CreateAsync();
        var link = DownloadLinks.Parse("https://artist.bandcamp.com/track/one#pocketmusic=12.101.103")!;
        await rig.H.Coordinator.ReceiveLinkAsync(link);
        var find = (await rig.H.Store.GetAllAsync()).Single().Id;
        await rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE download_job SET origin='recheck', grant_epoch=1 WHERE id=@id", ("@id", find)));
        Assert.That((await rig.H.JobAsync(find)).RunsAtNight, Is.True);

        await rig.H.Coordinator.ReceiveLinkAsync(link);

        Assert.That((await rig.H.Store.GetAllAsync()).Single().RunsAtNight, Is.False);
    }

    [Test]
    public async Task ThePassWaitsForTheDownloadsOfTheOwner()
    {
        await using var rig = await RecheckRig.CreateAsync();
        await rig.WishAsync("One");
        var own = await rig.H.EnqueueTrackAsync("own", "Own", durationMs: 200_000);

        var pass = rig.RunAsync();
        await Task.Delay(200);
        Assert.That((pass.IsCompleted, rig.Queries.Count()), Is.EqualTo((false, 0)));
        await rig.H.RunAsync();
        Assert.That((await rig.H.JobAsync(own)).State, Is.EqualTo(DownloadState.Imported));
        for (var i = 0; i < 200 && !pass.IsCompleted; i++)
        {
            rig.Time.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(10);
        }

        await pass;
        Assert.That(rig.YouTube.Calls.Select(c => c.Query), Is.EqualTo(new[] { "Artist One" }));
    }

    [Test]
    public async Task AnItemThatDownloadsIsNotChecked()
    {
        await using var rig = await RecheckRig.CreateAsync();
        var item = await rig.WishAsync("One");
        await rig.WishAsync("Two");
        var job = await rig.H.EnqueueTrackAsync("own", "One");
        await rig.H.Store.ApplyAsync(job, DownloadTrigger.Pause);
        await rig.Library.Writer.ExecuteAsync(c => WishlistStore.AttachDownload(c, item.Id, job, null));

        await rig.RunAsync();

        Assert.That(rig.YouTube.Calls.Select(c => c.Query), Is.EqualTo(new[] { "Artist Two" }));
    }

    [Test]
    public async Task BetterChosenDuringTheDownloadKeepsTheWishUntilTheTarget()
    {
        await using var rig = await RecheckRig.CreateAsync();
        // The wish has no length, and the source calls the track otherwise: only its download tells that the collection has it.
        var item = await rig.WishAsync("One", durationMs: null);
        rig.SoundCloud.Results = _ => [RecheckRig.Copy("SoundCloud", "sc", "One", "mp3", 128)];
        rig.H.Engine.Scripts.Enqueue((unit, root, token) => ChangingModeAsync(rig, item.Id, unit, root, token));

        await rig.RunAsync();

        item = await rig.ItemAsync("One");
        var track = (await rig.JobAsync("One"))!.TrackId!.Value;
        await rig.Wishes.RemoveAcquiredAsync();
        Assert.Multiple(async () =>
        {
            Assert.That(await rig.HasAsync("One"), Is.True, "the file is not measured yet");
            Assert.That(rig.Wishes.IsOwnedBelowTarget(item), Is.True);
            Assert.That(await rig.Wishes.OwnedTrackAsync(item), Is.EqualTo(track));
        });

        var file = rig.Library.Read(c => c.Scalar<long>("SELECT file_id FROM track_file WHERE track_id = @t AND is_primary = 1", ("@t", track)));
        await rig.Library.AnalysedAsync(file, "mp3", 128);
        await rig.Wishes.RemoveAcquiredAsync();
        Assert.That(await rig.HasAsync("One"), Is.True);
        await rig.Library.AnalysedAsync(file, "mp3", 320);
        await rig.Wishes.RemoveAcquiredAsync();
        Assert.That(await rig.HasAsync("One"), Is.False);
    }

    private static async IAsyncEnumerable<EngineEvent> ChangingModeAsync(RecheckRig rig, long wish, DownloadUnit unit, string root,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
    {
        await rig.Wishlist.SetModeAsync(wish, WishlistMode.Better);
        await foreach (var item in FakeEngine.DownloadAll(unit, root, "251", token).WithCancellation(token))
            yield return item;
    }

    [Test]
    public async Task AnAddressThatLeadsToAnotherRecordingIsHeld_WhateverItSaysOfItself()
    {
        await using var rig = await RecheckRig.CreateAsync();
        await rig.WishAsync("One");
        rig.Answers(titles: "One");
        rig.H.Verifier.Probe = _ => new MediaProbe(true, 320_000);
        rig.H.Engine.Scripts.Enqueue((unit, root, token) => ResolvedAsync(unit, root, 320_000, token));

        await rig.RunAsync();

        var job = (await rig.JobAsync("One"))!;
        Assert.That((job.State, job.Reason, job.ExpectedDurationMs), Is.EqualTo((DownloadState.WaitingForUser, DownloadReason.RecheckMismatch, (long?)200_000)));
    }

    private static async IAsyncEnumerable<EngineEvent> ResolvedAsync(DownloadUnit unit, string root, long durationMs,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
    {
        await foreach (var item in FakeEngine.DownloadAll(unit, root, "251", token).WithCancellation(token))
            yield return item is ItemStarted started ? started with { DurationMs = durationMs } : item;
    }

    // Three tracks: the first came as another recording, the second downloads when the owner acts.
    private static async Task<(IReadOnlyList<DownloadJob> Tracks, Task<TimeSpan?> Pass)> AlbumAsync(RecheckRig rig)
    {
        var edition = rig.HoldMe();
        rig.H.Verifier.Probe = path => new MediaProbe(true, edition.Tracks.Single(t => Path.GetFileName(path).StartsWith(t.VideoId! + ".", StringComparison.Ordinal)).DurationMs
            + (Path.GetFileName(path).StartsWith(edition.Tracks[0].VideoId! + ".", StringComparison.Ordinal) ? 120_000 : 0));
        await rig.Wishlist.AddAsync(WishlistItem.ForEdition(edition));
        rig.H.Engine.Scripts.Enqueue(FirstOnlyAsync);
        var pass = rig.RunAsync();
        IReadOnlyList<DownloadJob> tracks = [];
        for (var i = 0; i < 1000 && !tracks.Any(t => t.Reason == DownloadReason.RecheckMismatch); i++)
        {
            await Task.Delay(10);
            tracks = (await rig.H.Store.GetAllAsync()).Where(j => j.IsWorkItem).OrderBy(j => j.Discography?.Position).ToList();
        }

        Assert.That(tracks.Select(t => t.Reason).First(), Is.EqualTo(DownloadReason.RecheckMismatch));
        return (tracks, pass);
    }

    private static async IAsyncEnumerable<EngineEvent> FirstOnlyAsync(DownloadUnit unit, string root,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
    {
        foreach (var item in FakeEngine.Track(unit, root, unit.Tracks[0], "251"))
            yield return item;
        await Task.Delay(Timeout.Infinite, token);
    }

    [Test]
    public async Task WithdrawingTheConsentKeepsATrackThatWaitsForTheCheck()
    {
        await using var rig = await RecheckRig.CreateAsync();
        var (tracks, pass) = await AlbumAsync(rig);

        await rig.Service.DisableAsync();

        Assert.That(await pass, Is.Null);
        var held = await rig.H.JobAsync(tracks[0].Id);
        var others = new List<DownloadJob>();
        foreach (var track in tracks.Skip(1))
            others.Add(await rig.H.JobAsync(track.Id));
        Assert.Multiple(async () =>
        {
            Assert.That((held.State, File.Exists(held.StagedFile)), Is.EqualTo((DownloadState.WaitingForUser, true)));
            Assert.That(others.Select(t => t.State), Is.All.EqualTo(DownloadState.Cancelled));
            Assert.That(await rig.H.Store.RechecksToWithdrawAsync(), Is.Empty);
        });
        await rig.H.Coordinator.AcceptMismatchAsync(held.Id);
        await rig.H.RunAsync();
        Assert.That((await rig.H.JobAsync(held.Id)).State, Is.EqualTo(DownloadState.Imported));
    }

    [Test]
    public async Task ThePressOnOneTrackOfAnAlbumLeavesTheOthersToTheNight()
    {
        await using var rig = await RecheckRig.CreateAsync();
        var (tracks, pass) = await AlbumAsync(rig);
        rig.Playing.Play(1);
        rig.Time.Advance(UpgradeSteps.Tick);
        await pass;
        rig.H.Settings.Set(DownloadCoordinator.WifiOnlyKey, "on");

        await rig.H.Coordinator.ContinueNowAsync(tracks[1].Id);

        var after = (await rig.H.Store.GetAllAsync()).Where(j => j.IsWorkItem).ToDictionary(j => j.Id);
        Assert.Multiple(() =>
        {
            Assert.That((after[tracks[1].Id].RunsAtNight, after[tracks[1].Id].WifiOnly), Is.EqualTo((false, true)));
            Assert.That(tracks.Skip(2).Select(t => after[t.Id].RunsAtNight), Is.All.True);
        });
        await rig.H.RunAsync();
        Assert.That(tracks.Skip(2).Select(t => rig.H.JobAsync(t.Id).Result.State), Is.All.EqualTo(DownloadState.Queued));
    }
}
