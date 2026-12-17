using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Analysis;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Upgrades;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Health;
using PocketMusic.Tests.Search;

namespace PocketMusic.Tests.Upgrades;

/// <summary>
/// The pilot of the upgrades: only the confirmed list, only under the consent, inside the limits of the day, with the counts of each route.
/// </summary>
public sealed class UpgradePilotTests
{
    [Test]
    public async Task WithoutTheConsentThereAreNoRequests()
    {
        await using var rig = await UpgradeRig.CreateAsync();
        var track = await rig.PublishAsync("Кукушка", "video000001");
        await rig.MeasuredAsync();

        var candidates = await rig.Pilot.PreviewAsync();
        await rig.Pilot.ConfirmAsync([track]);
        var next = await rig.Work.RunAsync(CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(candidates.Select(c => (c.TrackId, c.FromClip)), Is.EqualTo(new[] { (track, false) }));
            Assert.That(next, Is.Null, "there is nothing to come back for");
            Assert.That(rig.Source.Requests, Is.Zero);
            Assert.That(rig.H.Engine.Units, Is.Empty);
            Assert.That(rig.Library.Count("SELECT count(*) FROM outbound_log"), Is.Zero);
            Assert.That(rig.Scheduler.Scheduled, Is.Empty, "a confirmed list alone asks for no job");
        });
        Assert.That((await rig.Pilot.ReadStatusAsync()).Stage, Is.EqualTo(PilotStage.NeedsConsent));
    }

    [Test]
    public async Task OnlyTheTracksOfTheListAreAskedFor()
    {
        await using var rig = await UpgradeRig.CreateAsync();
        var listed = await rig.PublishAsync("Кукушка", "video000001");
        await rig.StartAsync(listed);
        var later = await rig.PublishAsync("Звезда", "video000002");
        rig.Source.Stream = _ => UpgradeRig.Opus();
        rig.H.Engine.Scripts.Enqueue(rig.Download());
        var (before, other) = (rig.PrimaryFile(listed), rig.PrimaryFile(later));

        Assert.That(await rig.Work.RunAsync(CancellationToken.None), Is.Null);

        var status = await rig.Pilot.ReadStatusAsync();
        Assert.Multiple(() =>
        {
            Assert.That(rig.Source.Looks, Is.EqualTo(new[] { "video000001" }), "the new track below the target is not on the list");
            Assert.That(rig.PrimaryFile(listed), Is.Not.EqualTo(before), "the track keeps its ID with the better file");
            Assert.That(rig.PrimaryFile(later), Is.EqualTo(other));
            Assert.That(rig.Item(listed), Is.EqualTo(("done", "applied")));
            Assert.That(status.Stage, Is.EqualTo(PilotStage.Finished));
        });
    }

    [Test]
    public async Task TheReportShowsTheCountersOfEachRoute_TheTrafficAndTheTimes()
    {
        await using var rig = await UpgradeRig.CreateAsync();
        var fallback = await rig.PublishAsync("Кукушка", "video000001");
        var plain = await rig.PublishAsync("Звезда", "video000002");
        var clip = await rig.PublishAsync("Группа крови", "video000003", clip: true, codec: "opus", kbps: 160);
        await rig.KnownClipAsync(clip);
        await rig.StartAsync(fallback, plain, clip);
        rig.Source.Stream = id => id == "video000002" ? null : UpgradeRig.Opus();
        rig.Source.Found = _ => [Raws.Track("album000003", "Группа крови", "An artist", durationMs: 2_008) with { Officiality = 1 }];
        rig.H.Engine.Scripts.Enqueue(rig.Download());
        rig.H.Engine.Scripts.Enqueue(rig.Download(2_000_000));

        Assert.That(await rig.Work.RunAsync(CancellationToken.None), Is.Null);

        var report = (await rig.Pilot.ReadStatusAsync()).Report;
        var format = report.Routes.Single(r => r.Route == UpgradeRoute.Format);
        var album = report.Routes.Single(r => r.Route == UpgradeRoute.Album);
        Assert.Multiple(() =>
        {
            Assert.That(rig.Source.Queries, Is.EqualTo(new[] { "An artist Группа крови" }), "the artist and the title, nothing else");
            Assert.That((format.Below, format.Available, format.SameVersion, format.Applied), Is.EqualTo((2, 1, 1, 1)));
            Assert.That(format.Bytes, Is.EqualTo(3_200_000), "both looks and the download, also the look that found nothing");
            Assert.That((album.Below, album.Available, album.SameVersion, album.Applied), Is.EqualTo((1, 1, 1, 1)));
            Assert.That(album.Bytes, Is.EqualTo(2_200_000), "the search, the look and the download");
            Assert.That((format.Requests, album.Requests), Is.EqualTo((3, 3)));
            Assert.That((format.RequestsOnTarget, album.RequestsOnTarget), Is.EqualTo((0, 0)));
            Assert.That((report.BaselineP95Ms, report.BaselineSamples), Is.EqualTo(((long?)10_000, 50)));
            Assert.That(report.PilotP95Ms, Is.Null, "the owner downloaded nothing during the pilot");
            Assert.That(rig.Library.Read(c => c.Scalar<string?>("SELECT album_video_id FROM clip_counterpart")), Is.EqualTo("album000003"),
                "the file is known as the sound of a clip");
        });
        var day = await rig.Budget.TodayAsync();
        Assert.That((day.Tracks, day.Bytes, day.MobileBytes), Is.EqualTo((2, 5_400_000L, 0L)));
    }

    [Test]
    public async Task ATrackThatReachedTheTargetMeanwhileGetsNoRequest()
    {
        await using var rig = await UpgradeRig.CreateAsync();
        var reached = await rig.PublishAsync("Кукушка", "video000001");
        var unknown = await rig.PublishAsync("Звезда", "video000002");
        await rig.StartAsync(reached, unknown);
        await rig.Library.AnalysedAsync(rig.PrimaryFile(reached), "opus", 160);
        await rig.Library.AnalysedAsync(rig.PrimaryFile(unknown), state: "pending");

        await rig.Work.RunAsync(CancellationToken.None);

        var route = (await rig.Pilot.ReadStatusAsync()).Report.Routes.Single();
        Assert.Multiple(() =>
        {
            Assert.That(rig.Source.Requests, Is.Zero);
            Assert.That(rig.Item(reached), Is.EqualTo(("skipped", "reached")));
            Assert.That(rig.Item(unknown), Is.EqualTo(("skipped", "undetermined")));
            Assert.That((route.Below, route.Requests, route.RequestsOnTarget), Is.EqualTo((0, 0, 0)));
        });
    }

    [Test]
    public async Task OwnFilesPinnedTracksAndGoodTracksAreNotOffered()
    {
        await using var rig = await UpgradeRig.CreateAsync();
        var own = await rig.PublishAsync("Кукушка", "video000001", codec: "mp3", kbps: 128);
        var pinned = await rig.PublishAsync("Звезда", "video000002");
        var good = await rig.PublishAsync("Пачка сигарет", "video000003", codec: "opus", kbps: 160);
        await rig.Library.Writer.ExecuteAsync(c =>
        {
            c.Execute("DELETE FROM provenance WHERE file_id = @f", ("@f", rig.PrimaryFile(own)));
            c.Execute("INSERT INTO upgrade_state (track_id, state, pinned) VALUES (@t, 'below', 1)", ("@t", pinned));
        });

        Assert.That(await rig.Pilot.PreviewAsync(), Is.Empty);
        Assert.That(await rig.Pilot.ConfirmAsync([own, pinned, good]), Is.Zero);
        Assert.That((await rig.Pilot.ReadStatusAsync()).Stage, Is.EqualTo(PilotStage.NoList));
    }

    [Test]
    public async Task TheFirstRequestWaitsForTheBaseTimeOfFiftyDownloads()
    {
        await using var rig = await UpgradeRig.CreateAsync();
        var track = await rig.PublishAsync("Кукушка", "video000001");
        await rig.MeasuredAsync(count: 49);
        await rig.Pilot.ConfirmAsync([track]);
        await rig.Pilot.AllowAsync();
        rig.Source.BeforeAnswer = () =>
        {
            Assert.That(rig.Library.Read(c => c.Scalar<long?>("SELECT baseline_p95_ms FROM upgrade_pilot")), Is.EqualTo(10_000),
                "the base time is in the report before the first request");
            return Task.CompletedTask;
        };

        Assert.That(await rig.Work.RunAsync(CancellationToken.None), Is.EqualTo(UpgradePilotWork.BaselineRetry));
        var waiting = await rig.Pilot.ReadStatusAsync();
        Assert.That((waiting.Stage, waiting.BaselineSamples, rig.Source.Requests), Is.EqualTo((PilotStage.Measuring, 49, 0)));

        await rig.Library.Writer.ExecuteAsync(c => c.Execute("INSERT INTO download_latency (job_id, millis, finished_at) VALUES (7, 10000, 1)"));
        await rig.Work.RunAsync(CancellationToken.None);

        Assert.That(rig.Source.Requests, Is.EqualTo(1));
        Assert.That((await rig.Pilot.ReadStatusAsync()).Report.BaselineSamples, Is.EqualTo(50));
    }

    [Test]
    public async Task FiveTracksADay_TheNextDayGoesOn()
    {
        await using var rig = await UpgradeRig.CreateAsync();
        var tracks = new List<long>();
        for (var i = 0; i < 6; i++)
            tracks.Add(await rig.PublishAsync("Песня " + i, "video00000" + i));
        await rig.StartAsync([.. tracks]);
        rig.Source.Stream = _ => UpgradeRig.Opus();
        for (var i = 0; i < 6; i++)
            rig.H.Engine.Scripts.Enqueue(rig.Download(1_000_000));

        Assert.That(await rig.Work.RunAsync(CancellationToken.None), Is.EqualTo(TimeSpan.FromHours(12)), "the clock of the test says noon");
        Assert.Multiple(async () =>
        {
            Assert.That(rig.H.Engine.Units, Has.Count.EqualTo(5));
            Assert.That(rig.Source.Looks, Has.Count.EqualTo(5), "no request goes out for a track the day has no room for");
            Assert.That((await rig.Pilot.ReadStatusAsync()).Done, Is.EqualTo(5));
        });

        rig.Library.Time.Advance(TimeSpan.FromHours(12));
        Assert.That(await rig.Work.RunAsync(CancellationToken.None), Is.Null);
        Assert.That(rig.H.Engine.Units, Has.Count.EqualTo(6));
    }

    [Test]
    public async Task FiftyMegabytesADay_StopTheWork()
    {
        await using var rig = await UpgradeRig.CreateAsync();
        await rig.StartAsync(await rig.PublishAsync("Кукушка", "video000001"), await rig.PublishAsync("Звезда", "video000002"));
        rig.Source.Stream = _ => UpgradeRig.Opus(30_000_000);
        rig.H.Engine.Scripts.Enqueue(rig.Download(30_000_000));

        Assert.That(await rig.Work.RunAsync(CancellationToken.None), Is.EqualTo(TimeSpan.FromHours(12)));

        var day = await rig.Budget.TodayAsync();
        Assert.That((day.Bytes, rig.H.Engine.Units.Count), Is.EqualTo((30_200_000L, 1)), "30 MB more would not fit: the second download does not start");
        Assert.That((await rig.UpgradeAsync()).State, Is.EqualTo(DownloadState.Queued));
    }

    [TestCase(UpgradeBlocker.Charging)]
    [TestCase(UpgradeBlocker.Network)]
    [TestCase(UpgradeBlocker.Heat)]
    [TestCase(UpgradeBlocker.Access)]
    public async Task WithoutTheConditionsNothingIsAsked_AndNoAttemptIsSpent(UpgradeBlocker blocker)
    {
        await using var rig = await UpgradeRig.CreateAsync();
        var track = await rig.PublishAsync("Кукушка", "video000001");
        await rig.StartAsync(track);
        rig.Conditions.Blocker = blocker;

        Assert.That(await rig.Work.RunAsync(CancellationToken.None), Is.EqualTo(UpgradePilotWork.ConditionsRetry));

        Assert.That((rig.Source.Requests, rig.Item(track).State, rig.Library.Count("SELECT count(*) FROM upgrade_state")), Is.EqualTo((0, "pending", 0L)));
    }

    [Test]
    public async Task UnpluggedDuringTheDownload_TheBytesStayAndTheDownloadGoesOn()
    {
        await using var rig = await UpgradeRig.CreateAsync();
        var track = await rig.PublishAsync("Кукушка", "video000001");
        await rig.StartAsync(track);
        rig.Source.Stream = _ => UpgradeRig.Opus(4_000_000);
        rig.H.Engine.Scripts.Enqueue(DownloadHarness.Endless());

        var run = rig.Work.RunAsync(CancellationToken.None);
        await DownloadHarness.WaitUntilAsync(() => Directory.Exists(Staging()) && Directory.EnumerateFiles(Staging()).Any(), "the partial file");
        rig.Conditions.Blocker = UpgradeBlocker.Charging;
        rig.Library.Time.Advance(TimeSpan.FromSeconds(1));

        Assert.That(await run.WaitAsync(TimeSpan.FromSeconds(20)), Is.EqualTo(UpgradePilotWork.ConditionsRetry));
        var job = await rig.UpgradeAsync();
        Assert.Multiple(() =>
        {
            Assert.That(job.State, Is.EqualTo(DownloadState.Queued));
            Assert.That(File.Exists(rig.H.PartOf(job.Id, "video000001")), Is.True, "the bytes stay for the continuation");
            Assert.That(rig.Library.Count("SELECT coalesce(sum(attempts), 0) FROM upgrade_state"), Is.Zero, "a pause is no attempt");
        });

        rig.Conditions.Blocker = UpgradeBlocker.None;
        rig.H.Engine.Scripts.Enqueue(rig.Download());
        Assert.That(await rig.Work.RunAsync(CancellationToken.None), Is.Null);
        Assert.That(rig.Item(track), Is.EqualTo(("done", "applied")));
        Assert.That((await rig.Budget.TodayAsync()).Tracks, Is.EqualTo(1), "the continuation takes no second track of the day");

        string Staging() => rig.H.StagingOf(rig.Library.Read(c => c.Scalar<long?>("SELECT max(id) FROM download_job WHERE swap_kind = 'upgrade'")) ?? 0);
    }

    [Test]
    public async Task ALookTheEndOfTheConditionsBreaksIsNoAttempt()
    {
        await using var rig = await UpgradeRig.CreateAsync();
        var track = await rig.PublishAsync("Кукушка", "video000001");
        await rig.StartAsync(track);
        rig.Source.Stream = _ =>
        {
            rig.Conditions.Blocker = UpgradeBlocker.Charging;
            throw new UpgradeProbeException(EngineError.Transient, "connection lost");
        };

        Assert.That(await rig.Work.RunAsync(CancellationToken.None), Is.EqualTo(UpgradePilotWork.ConditionsRetry));
        Assert.That(rig.Library.Count("SELECT coalesce(sum(attempts), 0) FROM upgrade_pilot_track"), Is.Zero);
        Assert.That(rig.Item(track).State, Is.EqualTo("pending"));

        rig.Conditions.Blocker = UpgradeBlocker.None;
        rig.Source.Stream = _ => UpgradeRig.Opus();
        rig.H.Engine.Scripts.Enqueue(rig.Download());
        Assert.That(await rig.Work.RunAsync(CancellationToken.None), Is.Null);
        Assert.That(rig.Item(track), Is.EqualTo(("done", "applied")));
    }

    [Test]
    public async Task TemporaryFailuresComeBackAfter6And24Hours_AndThenEnd()
    {
        await using var rig = await UpgradeRig.CreateAsync();
        var track = await rig.PublishAsync("Кукушка", "video000001");
        await rig.StartAsync(track);
        rig.Source.Stream = _ => throw new UpgradeProbeException(EngineError.Transient, "timeout");

        Assert.That(await rig.Work.RunAsync(CancellationToken.None), Is.EqualTo(TimeSpan.FromHours(6)));
        rig.Library.Time.Advance(TimeSpan.FromHours(6));
        Assert.That(await rig.Work.RunAsync(CancellationToken.None), Is.EqualTo(TimeSpan.FromHours(18)), "24 hours after the first failure");
        rig.Library.Time.Advance(TimeSpan.FromHours(18));
        Assert.That(await rig.Work.RunAsync(CancellationToken.None), Is.Null);

        Assert.That((rig.Source.Looks.Count, rig.Item(track)), Is.EqualTo((3, ("done", "failed"))));
    }

    [Test]
    public async Task ASourceThatLimitsTheRatePausesThePilotForADay()
    {
        await using var rig = await UpgradeRig.CreateAsync();
        var tracks = new[] { await rig.PublishAsync("Кукушка", "video000001"), await rig.PublishAsync("Звезда", "video000002") };
        await rig.StartAsync(tracks);
        rig.Source.Stream = _ => throw new UpgradeProbeException(EngineError.Blocked, "http_429");

        Assert.That(await rig.Work.RunAsync(CancellationToken.None), Is.EqualTo(TimeSpan.FromHours(24)));

        Assert.That((rig.Source.Looks.Count, rig.Item(tracks[0]).State, rig.Item(tracks[1]).State), Is.EqualTo((1, "pending", "pending")),
            "no other track is asked for, and no attempt is spent");
    }

    [Test]
    public async Task AnotherRecordingLeavesTheFile_AndIsNotTakenAgain()
    {
        await using var rig = await UpgradeRig.CreateAsync();
        rig.Decoder.Alignment = Tests.Analysis.CopyVerdictTests.Agreement with { StartShift = 0, MiddleShift = 0, EndShift = 900 };
        var track = await rig.PublishAsync("Кукушка", "video000001");
        await rig.StartAsync(track);
        rig.Source.Stream = _ => UpgradeRig.Opus();
        rig.H.Engine.Scripts.Enqueue(rig.Download());
        var file = rig.PrimaryFile(track);

        await rig.Work.RunAsync(CancellationToken.None);

        var route = (await rig.Pilot.ReadStatusAsync()).Report.Routes.Single();
        Assert.Multiple(() =>
        {
            Assert.That(rig.PrimaryFile(track), Is.EqualTo(file));
            Assert.That((route.Available, route.SameVersion, route.Applied), Is.EqualTo((1, 0, 0)));
            Assert.That(rig.Library.Count("SELECT count(*) FROM replacement_rejection"), Is.EqualTo(1));
            Assert.That(rig.Item(track).State, Is.EqualTo("done"));
        });
    }

    [Test]
    public async Task ACopyTheCheckDoubtsWaitsForTheOwner_AndIsNoAppliedUpgrade()
    {
        // The calibration passed, but not for the evidence this pair has.
        await using var rig = await UpgradeRig.CreateAsync(calibration: new CopyCalibration(true, false, false, false));
        var track = await rig.PublishAsync("Кукушка", "video000001");
        await rig.StartAsync(track);
        rig.Source.Stream = _ => UpgradeRig.Opus();
        rig.H.Engine.Scripts.Enqueue(rig.Download());
        var file = rig.PrimaryFile(track);

        Assert.That(await rig.Work.RunAsync(CancellationToken.None), Is.Null);

        var route = (await rig.Pilot.ReadStatusAsync()).Report.Routes.Single();
        Assert.Multiple(async () =>
        {
            Assert.That(rig.Item(track), Is.EqualTo(("done", "review")));
            Assert.That((route.Available, route.SameVersion, route.Applied), Is.EqualTo((1, 0, 0)));
            Assert.That(rig.PrimaryFile(track), Is.EqualTo(file));
            Assert.That((await rig.Swaps.GetReviewsAsync()).Single().Title, Is.EqualTo("Кукушка"), "in «Нужна проверка»");
        });
    }

    [Test]
    public async Task ADamagedFileIsDownloadedOnceMore_InTheChosenStream()
    {
        await using var rig = await UpgradeRig.CreateAsync();
        var track = await rig.PublishAsync("Кукушка", "video000001");
        await rig.StartAsync(track);
        rig.Source.Stream = _ => UpgradeRig.Opus();
        rig.H.Engine.Scripts.Enqueue(DownloadContainerTests.Fixture(DownloadContainerTests.CuedWebm, damageIndex: true));
        rig.H.Engine.Scripts.Enqueue(rig.Download());

        Assert.That(await rig.Work.RunAsync(CancellationToken.None), Is.EqualTo(UpgradePilotWork.ConditionsRetry));
        Assert.That((await rig.UpgradeAsync()).FormatId, Is.EqualTo("251"), "the stream that was weighed, not the best one of the moment");
        Assert.That(await rig.Work.RunAsync(CancellationToken.None), Is.Null);

        Assert.That((rig.H.Engine.Units.Count, rig.Item(track)), Is.EqualTo((2, ("done", "applied"))));
    }

    [Test]
    public async Task StopWithdrawsTheConsent_AndTheListGoesOnUnderANewOne()
    {
        await using var rig = await UpgradeRig.CreateAsync();
        var track = await rig.PublishAsync("Кукушка", "video000001");
        await rig.StartAsync(track);
        await rig.Pilot.StopAsync();

        Assert.That(await rig.Work.RunAsync(CancellationToken.None), Is.Null);
        Assert.That((rig.Source.Requests, rig.Scheduler.Cancels), Is.EqualTo((0, 1)));
        Assert.That((await rig.Pilot.ReadStatusAsync()).Stage, Is.EqualTo(PilotStage.NeedsConsent));

        await rig.Pilot.AllowAsync();
        await rig.Work.RunAsync(CancellationToken.None);
        Assert.That(rig.Source.Looks, Is.EqualTo(new[] { "video000001" }));
    }

    [Test]
    public async Task ARunningPilotKeepsItsList_AFinishedOneMayBeClosed()
    {
        await using var rig = await UpgradeRig.CreateAsync();
        var (first, second) = (await rig.PublishAsync("Кукушка", "video000001"), await rig.PublishAsync("Звезда", "video000002"));
        await rig.StartAsync(first);
        Assert.That(await rig.Pilot.ConfirmAsync([second]), Is.Zero, "a running pilot keeps the list the owner confirmed");

        await rig.Work.RunAsync(CancellationToken.None);
        Assert.That(rig.Source.Looks, Is.EqualTo(new[] { "video000001" }));
        await rig.Pilot.CloseAsync();
        Assert.That((await rig.Pilot.ReadStatusAsync()).Stage, Is.EqualTo(PilotStage.Closed));
    }

    [Test]
    public async Task UntilTheCopyCheckIsCalibratedThePilotCannotBegin()
    {
        // Another class that passed its calibration does not open the pilot: its routes take their copies from YouTube.
        Assert.That(CopyCheckEvidence.Shipped.Calibrated, Is.EqualTo(CopyCalibration.Shipped is { Passed: true, YouTubeCounterpart: true }));
        var closed = new CopyCalibration(false, false, false, false);
        await using var rig = await UpgradeRig.CreateAsync(calibration: closed);
        var track = await rig.PublishAsync("Кукушка", "video000001");
        await rig.MeasuredAsync();

        Assert.That(await rig.Pilot.ConfirmAsync([track]), Is.Zero);
        Assert.That((await rig.Pilot.ReadStatusAsync()).Stage, Is.EqualTo(PilotStage.AwaitsCheck));
        // Also a list and a consent of a build whose gate was open send nothing.
        rig.Build();
        await rig.Pilot.ConfirmAsync([track]);
        await rig.Pilot.AllowAsync();
        rig.Build(calibration: closed);
        var scheduled = rig.Scheduler.Scheduled.Count;
        await rig.Pilot.ResumeAsync();

        Assert.That(await rig.Work.RunAsync(CancellationToken.None), Is.Null);
        Assert.That((rig.Source.Requests, rig.Scheduler.Scheduled.Count, (await rig.Pilot.ReadStatusAsync()).Stage),
            Is.EqualTo((0, scheduled, PilotStage.AwaitsCheck)));
    }

    [TestCase("reached")]
    [TestCase("pinned")]
    public async Task ATrackThatNeedsNothingMoreIsNotContinued(string reason)
    {
        await using var rig = await UpgradeRig.CreateAsync();
        var track = await rig.PublishAsync("Кукушка", "video000001");
        await rig.StartAsync(track);
        rig.Source.Stream = _ => UpgradeRig.Opus(4_000_000);
        rig.H.Engine.Scripts.Enqueue(DownloadHarness.Endless());
        var run = rig.Work.RunAsync(CancellationToken.None);
        await DownloadHarness.WaitUntilAsync(() => rig.H.Engine.Units.Count == 1 && File.Exists(rig.H.PartOf(rig.H.Engine.Units[0].Owner.Id, "video000001")), "the partial file");
        rig.Conditions.Blocker = UpgradeBlocker.Charging;
        rig.Library.Time.Advance(TimeSpan.FromSeconds(1));
        await run.WaitAsync(TimeSpan.FromSeconds(20));
        var job = (await rig.UpgradeAsync()).Id;

        // While the phone was off the charger the file was measured again, or the owner chose «Не улучшать».
        if (reason == "reached")
            await rig.Library.AnalysedAsync(rig.PrimaryFile(track), "opus", 160);
        else
            await rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE upgrade_state SET pinned = 1 WHERE track_id = @t", ("@t", track)));
        rig.Conditions.Blocker = UpgradeBlocker.None;

        Assert.That(await rig.Work.RunAsync(CancellationToken.None), Is.Null);
        var report = (await rig.Pilot.ReadStatusAsync()).Report.Routes.Single();
        Assert.Multiple(async () =>
        {
            Assert.That(rig.H.Engine.Units, Has.Count.EqualTo(1), "the download does not go on");
            Assert.That((await rig.H.JobAsync(job)).State, Is.EqualTo(DownloadState.Cancelled));
            Assert.That(Directory.Exists(rig.H.StagingOf(job)), Is.False);
            Assert.That(rig.Item(track), Is.EqualTo(("skipped", reason == "reached" ? "reached" : "held")));
            Assert.That((report.Requests, report.RequestsOnTarget), Is.EqualTo((2, 0)), "the look and the first download");
        });
    }

    // The look knew no size; the server declares 60 MB, more than any day has.
    [TestCase(0)]
    [TestCase(35_000_000)]
    public async Task AFileLargerThanADayEndsItsTrack_AndTheListGoesOn(long spent)
    {
        await using var rig = await UpgradeRig.CreateAsync();
        var (large, other) = (await rig.PublishAsync("Кукушка", "video000001"), await rig.PublishAsync("Звезда", "video000002"));
        await rig.StartAsync(large, other);
        await rig.SpendAsync(0, spent);
        rig.Source.Stream = _ => UpgradeRig.Opus(null);
        rig.H.Engine.Scripts.Enqueue((unit, _, token) => Declared(unit, token));
        rig.H.Engine.Scripts.Enqueue(rig.Download());

        Assert.That(await rig.Work.RunAsync(CancellationToken.None), Is.Null);

        Assert.That((rig.Item(large), rig.Item(other)), Is.EqualTo((("done", "too_big"), ("done", "applied"))));
        Assert.That((await rig.Budget.TodayAsync()).Tracks, Is.EqualTo(1), "only the download that started takes a track of the day");

        static async IAsyncEnumerable<EngineEvent> Declared(DownloadUnit unit, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
        {
            yield return new ItemStarted("251", "webm", 60_000_000, 2_008, "Opus 160") { Index = unit.Tracks[0].ItemIndex, SourceId = unit.Tracks[0].SourceId };
            await Task.Delay(TimeSpan.FromSeconds(20), token);
        }
    }

    [TestCase(null, 24)]
    [TestCase(48, 48)]
    public async Task ARateLimitDuringTheDownloadPausesThePilotAtOnce(int? asked, int expected)
    {
        await using var rig = await UpgradeRig.CreateAsync();
        var tracks = new[] { await rig.PublishAsync("Кукушка", "video000001"), await rig.PublishAsync("Звезда", "video000002") };
        await rig.StartAsync(tracks);
        rig.Source.Stream = _ => UpgradeRig.Opus();
        var (error, code) = YtDlpProtocol.Classify("ERROR: [youtube] video000001: Unable to download API page: HTTP Error 429: Too Many Requests (caused by <HTTPError 429: Too Many Requests>)");
        rig.H.Engine.Scripts.Enqueue((_, _, _) => Refused(new EngineFailedException(error, code)
            { RetryAfter = asked is { } hours ? TimeSpan.FromHours(hours) : null }));

        Assert.That(await rig.Work.RunAsync(CancellationToken.None), Is.EqualTo(TimeSpan.FromHours(expected)));

        Assert.That((rig.H.Engine.Units.Count, rig.Source.Looks.Count, rig.Item(tracks[0]).State), Is.EqualTo((1, 1, "pending")),
            "no second try and no other track");
        Assert.That((await rig.Budget.TodayAsync()).Tracks, Is.Zero);
    }

    [Test]
    public async Task ARateLimitOfTheSearchCarriesTheWaitOfTheSource()
    {
        await using var rig = await UpgradeRig.CreateAsync();
        var clip = await rig.PublishAsync("Кукушка", "video000001", clip: true, codec: "opus", kbps: 160);
        await rig.KnownClipAsync(clip);
        await rig.StartAsync(clip);
        rig.Source.Found = _ => throw new SourceSearchException(SourceFailure.Unreachable, new SourceRateLimitException(TimeSpan.FromHours(48)));

        Assert.That(await rig.Work.RunAsync(CancellationToken.None), Is.EqualTo(TimeSpan.FromHours(48)));
    }

    [Test]
    public async Task TheRetriesOfARouteAreItsOwn_AndOfThisListOnly()
    {
        await using var rig = await UpgradeRig.CreateAsync();
        var track = await rig.PublishAsync("Кукушка", "video000001", clip: true);
        await rig.StartAsync(track);
        rig.Source.Found = _ => throw new SourceSearchException(SourceFailure.Unreachable);
        rig.Source.Stream = _ => throw new UpgradeProbeException(EngineError.Transient, "connection");

        // Both routes fail, each at its own hours; the third failure of one ends only that one.
        Assert.That(await rig.Work.RunAsync(CancellationToken.None), Is.EqualTo(TimeSpan.FromHours(6)));
        Assert.That(Attempts(), Is.EqualTo(new[] { ("album", 1), ("format", 1) }));
        rig.Source.Stream = _ => null;
        rig.Library.Time.Advance(TimeSpan.FromHours(6));
        await rig.Work.RunAsync(CancellationToken.None);
        Assert.That((rig.Item(track, "album").State, rig.Item(track)), Is.EqualTo(("pending", ("done", "none_better"))));

        // A new list starts from the beginning.
        await rig.Pilot.StopAsync();
        Assert.That(await rig.Pilot.ConfirmAsync([track]), Is.EqualTo(1));
        Assert.That(Attempts(), Is.EqualTo(new[] { ("album", 0), ("format", 0) }));
        Assert.That(rig.Library.Count("SELECT count(*) FROM upgrade_pilot_candidate"), Is.Zero);

        List<(string, int)> Attempts() => rig.Library.Read(c => c.Query("SELECT route, attempts FROM upgrade_pilot_track ORDER BY route",
            r => (r.GetString(0), r.GetInt32(1))));
    }

    [Test]
    public async Task AWeekAfterTheFirstFailureNothingIsAskedAnyMore()
    {
        await using var rig = await UpgradeRig.CreateAsync();
        var track = await rig.PublishAsync("Кукушка", "video000001");
        await rig.StartAsync(track);
        rig.Source.Stream = _ => throw new UpgradeProbeException(EngineError.Transient, "connection");
        await rig.Work.RunAsync(CancellationToken.None);

        // The phone was not charged for a week.
        rig.Library.Time.Advance(TimeSpan.FromDays(7));
        Assert.That(await rig.Work.RunAsync(CancellationToken.None), Is.Null);

        Assert.That((rig.Source.Looks.Count, rig.Item(track)), Is.EqualTo((1, ("done", "failed"))));
    }

    [Test]
    public async Task ALateFirstRetryKeepsTheSecondOneApart()
    {
        await using var rig = await UpgradeRig.CreateAsync();
        await rig.StartAsync(await rig.PublishAsync("Кукушка", "video000001"));
        rig.Source.Stream = _ => throw new UpgradeProbeException(EngineError.Transient, "connection");
        await rig.Work.RunAsync(CancellationToken.None);
        rig.Library.Time.Advance(TimeSpan.FromHours(48));

        Assert.That(await rig.Work.RunAsync(CancellationToken.None), Is.EqualTo(TimeSpan.FromHours(6)));
        Assert.That(rig.Source.Looks, Has.Count.EqualTo(2));
    }

    [Test]
    public async Task WhatWasFoundIsNotAskedForAgain_ThreeCandidatesAndTwoLooksForBothRoutes()
    {
        await using var rig = await UpgradeRig.CreateAsync();
        var track = await rig.PublishAsync("Кукушка", "video000001", clip: true);
        await rig.StartAsync(track);
        rig.Source.Found = _ => [.. Enumerable.Range(1, 5).Select(i => Raws.Track("album00000" + i, "Кукушка", "An artist", durationMs: 2_008))];
        rig.Source.Stream = _ => throw new UpgradeProbeException(EngineError.Transient, "connection");
        // The search is answered, the look at its first candidate fails; the process is killed.
        await rig.Work.RunAsync(CancellationToken.None);
        Assert.That(rig.Library.Read(c => c.Query("SELECT route, video_id, looked FROM upgrade_pilot_candidate ORDER BY route, position",
            r => (r.GetString(0), r.GetString(1), r.GetBoolean(2)))),
            Is.EqualTo(new[] { ("album", "album000001", false), ("album", "album000002", false), ("format", "video000001", false) }));

        rig.Build();
        rig.Source.Looks.Clear();
        rig.Source.Stream = _ => null;
        rig.Library.Time.Advance(TimeSpan.FromHours(6));
        Assert.That(await rig.Work.RunAsync(CancellationToken.None), Is.Null);

        Assert.That(rig.Source.Queries, Has.Count.EqualTo(1), "the search is not repeated");
        Assert.That(rig.Source.Looks, Is.EqualTo(new[] { "album000001", "video000001" }), "one look of two is kept for the other stream");
    }

    [Test]
    public async Task AFinishedLookIsUsedAfterAWithdrawalToo()
    {
        await using var rig = await UpgradeRig.CreateAsync();
        var track = await rig.PublishAsync("Кукушка", "video000001");
        await rig.StartAsync(track);
        rig.Source.Stream = _ => UpgradeRig.Opus(4_000_000);
        rig.H.Engine.Scripts.Enqueue(DownloadHarness.Endless(afterStart: null, format: "251"));
        var run = rig.Work.RunAsync(CancellationToken.None);
        await DownloadHarness.WaitUntilAsync(() => rig.H.Engine.Units.Count == 1, "the download");
        await rig.Pilot.StopAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(20));

        await rig.Pilot.AllowAsync();
        rig.H.Engine.Scripts.Enqueue(rig.Download());
        Assert.That(await rig.Work.RunAsync(CancellationToken.None), Is.Null);

        Assert.That((rig.Source.Looks.Count, rig.Item(track)), Is.EqualTo((1, ("done", "applied"))));
    }

    [Test]
    public async Task AFileWithoutItsHashCostsNoTraffic()
    {
        await using var rig = await UpgradeRig.CreateAsync();
        var track = await rig.PublishAsync("Кукушка", "video000001");
        await rig.StartAsync(track);
        await rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE file SET sha256 = NULL WHERE id = @f", ("@f", rig.PrimaryFile(track))));

        Assert.That(await rig.Work.RunAsync(CancellationToken.None), Is.EqualTo(UpgradePilotWork.ConditionsRetry));

        Assert.That((rig.Source.Requests, rig.Item(track).State), Is.EqualTo((0, "pending")));
    }

    [Test]
    public async Task AnUnforeseenErrorBringsTheJobBack()
    {
        await using var rig = await UpgradeRig.CreateAsync();
        await rig.StartAsync(await rig.PublishAsync("Кукушка", "video000001"));
        rig.Source.Stream = _ => throw new InvalidOperationException("unforeseen");

        Assert.That(await rig.Work.RunAsync(CancellationToken.None), Is.EqualTo(UpgradePilotWork.ConditionsRetry));
    }

    [Test]
    public async Task AnUnlimitedNetworkThatIsNotWifiIsNotEnough()
    {
        await using var rig = await UpgradeRig.CreateAsync();
        (rig.H.Network.IsUnmetered, rig.H.Network.TariffFree) = (false, true);
        var track = await rig.PublishAsync("Кукушка", "video000001");
        await rig.StartAsync(track);
        // The general «Только по Wi-Fi» is about the owner's downloads.
        await rig.H.Coordinator.SetWifiOnlyAsync(false);
        rig.Source.Stream = _ => UpgradeRig.Opus();

        Assert.That(await rig.Work.RunAsync(CancellationToken.None), Is.EqualTo(UpgradePilotWork.ConditionsRetry));
        var job = await rig.UpgradeAsync();
        Assert.That((rig.H.Engine.Units.Count, job.State, job.WifiOnly), Is.EqualTo((0, DownloadState.WaitingForNetwork, true)));
        Assert.That(NetworkPolicy.Blocker(job with { WifiOnly = false }, rig.H.Network), Is.EqualTo(DownloadReason.WifiRequired), "one queued before waits for Wi-Fi too");

        (rig.H.Network.IsUnmetered, rig.H.Network.TariffFree) = (true, true);
        rig.H.Engine.Scripts.Enqueue(rig.Download());
        Assert.That(await rig.Work.RunAsync(CancellationToken.None), Is.Null);
        Assert.That(rig.Item(track), Is.EqualTo(("done", "applied")));
    }

    [Test]
    public async Task AWifiWithATariffIsNotEnoughForTheTransfer()
    {
        await using var rig = await UpgradeRig.CreateAsync();
        (rig.H.Network.IsUnmetered, rig.H.Network.TariffFree) = (true, false);
        await rig.StartAsync(await rig.PublishAsync("Кукушка", "video000001"));
        rig.Source.Stream = _ => UpgradeRig.Opus();

        Assert.That(await rig.Work.RunAsync(CancellationToken.None), Is.EqualTo(UpgradePilotWork.ConditionsRetry));
        Assert.That((rig.H.Engine.Units.Count, (await rig.UpgradeAsync()).State), Is.EqualTo((0, DownloadState.WaitingForNetwork)));
    }

    [Test]
    public async Task AClosedPilotHasNoSecondOne_AndItsConsentEnds()
    {
        await using var rig = await UpgradeRig.CreateAsync();
        var (first, second) = (await rig.PublishAsync("Кукушка", "video000001"), await rig.PublishAsync("Звезда", "video000002"));
        await rig.StartAsync(first);
        await rig.Work.RunAsync(CancellationToken.None);
        Assert.That(await rig.Pilot.ConfirmAsync([second]), Is.Zero, "the report is not thrown away");
        await rig.Pilot.CloseAsync();

        Assert.That(rig.Services.QualityUpgrades.Enabled, Is.False);
        Assert.That(await rig.Pilot.ConfirmAsync([second]), Is.Zero);
        await rig.Pilot.AllowAsync();
        Assert.That(rig.Services.QualityUpgrades.Enabled, Is.False);
        Assert.That(await rig.Work.RunAsync(CancellationToken.None), Is.Null);
        Assert.That((rig.Source.Looks, (await rig.Pilot.ReadStatusAsync()).Stage), Is.EqualTo((new List<string> { "video000001" }, PilotStage.Closed)));
    }

    [Test]
    public async Task TheConsentStaysWhileACopyWaitsForTheOwner()
    {
        await using var rig = await UpgradeRig.CreateAsync(calibration: new CopyCalibration(true, false, false, false));
        await rig.StartAsync(await rig.PublishAsync("Кукушка", "video000001"));
        rig.Source.Stream = _ => UpgradeRig.Opus();
        rig.H.Engine.Scripts.Enqueue(rig.Download());
        await rig.Work.RunAsync(CancellationToken.None);

        await rig.Pilot.CloseAsync();
        var review = (await rig.Swaps.GetReviewsAsync()).Single();
        Assert.That(rig.Services.QualityUpgrades.Enabled, Is.True, "a withdrawal would take the copy away");

        await rig.Swaps.KeepReviewAsync(review.Id);
        await rig.Pilot.ResumeAsync();
        Assert.That(rig.Services.QualityUpgrades.Enabled, Is.False, "the next start ends it");
    }

    [Test]
    public async Task TheEndOfThePilotDecidesAboutEachRoute_AndKeepsTheDecision()
    {
        await using var rig = await UpgradeRig.CreateAsync();
        await rig.StartAsync(await rig.PublishAsync("Кукушка", "video000001"));
        rig.Source.Stream = _ => UpgradeRig.Opus();
        rig.H.Engine.Scripts.Enqueue(rig.Download());
        await rig.Work.RunAsync(CancellationToken.None);

        rig.Build();
        var decision = (await rig.Pilot.ReadStatusAsync()).Decisions.Single();
        Assert.Multiple(() =>
        {
            Assert.That((decision.Route, decision.Passed), Is.EqualTo((UpgradeRoute.Format, false)));
            Assert.That(decision.Failed, Is.Empty);
            Assert.That(decision.Missing, Is.EqualTo(new[] { PilotThreshold.FalseReplacements, PilotThreshold.Speed }),
                "no run of the hard negatives, no download of the owner during the pilot");
        });
    }

    [Test]
    public async Task WithAllTheEvidenceTheRoutePasses()
    {
        await using var rig = await UpgradeRig.CreateAsync();
        rig.Negatives = new HardNegatives(120, 0);
        rig.Build();
        await rig.StartAsync(await rig.PublishAsync("Кукушка", "video000001"));
        rig.Source.Stream = _ =>
        {
            rig.Library.Writer.ExecuteAsync(c => c.Execute("INSERT INTO download_latency (job_id, millis, finished_at) VALUES (5, 9000, @now)",
                ("@now", rig.Library.Time.GetUtcNow().ToUnixTimeMilliseconds()))).GetAwaiter().GetResult();
            rig.Library.Time.Advance(TimeSpan.FromMilliseconds(5));
            return UpgradeRig.Opus();
        };
        rig.H.Engine.Scripts.Enqueue(rig.Download());

        await rig.Work.RunAsync(CancellationToken.None);

        Assert.That((await rig.Pilot.ReadStatusAsync()).Decisions.Single().Passed, Is.True);
    }

    // The five thresholds of «Пороги включения маршрута».
    [TestCase(20, 3, 60_000_000L, 0, 10_500L, 100, 0, "", "", TestName = "ARoutePasses_15Percent_20MB_105PercentOfTheBaseTime")]
    [TestCase(25, 2, 10_000_000L, 0, 10_000L, 100, 0, "Share", "", TestName = "ARouteWith8PercentOfUpgradesStaysOff")]
    [TestCase(20, 3, 78_000_000L, 0, 10_000L, 100, 0, "Traffic", "", TestName = "ARouteWith26MBForAnUpgradeStaysOff")]
    [TestCase(20, 10, 10_000_000L, 1, 10_000L, 100, 0, "OnTarget", "", TestName = "OneRequestForATrackOnTargetKeepsTheRouteOff")]
    [TestCase(20, 10, 10_000_000L, 0, 10_501L, 100, 0, "Speed", "", TestName = "ASlowerFirstCopyKeepsTheRouteOff")]
    [TestCase(20, 10, 10_000_000L, 0, 10_000L, 100, 1, "FalseReplacements", "", TestName = "AFalseReplacementKeepsTheRouteOff")]
    [TestCase(20, 10, 10_000_000L, 0, 10_000L, 99, 0, "", "FalseReplacements", TestName = "TooFewHardPairsAreNoEvidence")]
    [TestCase(20, 10, 10_000_000L, 0, null, 100, 0, "", "Speed", TestName = "WithoutATimeDuringThePilotTheRouteStaysOff")]
    [TestCase(0, 0, 0L, 0, 10_000L, 100, 0, "", "Share,Traffic", TestName = "ARouteWithoutTracksStaysOff")]
    public void ARoutePassesOnlyWithEveryThreshold(int below, int applied, long bytes, int onTarget, long? p95, int pairs, int wrong, string failed, string missing)
    {
        var route = new RouteReport(UpgradeRoute.Format, below, applied, applied, applied, bytes, below, onTarget);

        var decision = new PilotReport([route], 10_000, 50, p95, 10).Judge(route, new HardNegatives(pairs, wrong));

        Assert.That((string.Join(',', decision.Failed), string.Join(',', decision.Missing), decision.Passed),
            Is.EqualTo((failed, missing, failed.Length + missing.Length == 0)));
    }

    private static async IAsyncEnumerable<EngineEvent> Refused(EngineFailedException exception)
    {
        await Task.Yield();
        throw exception;
#pragma warning disable CS0162 // An iterator needs a yield.
        yield break;
#pragma warning restore CS0162
    }
}
