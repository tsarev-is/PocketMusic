using PocketMusic.Core.Acquisition;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Upgrades;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.DataSafety;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.Upgrades;

/// <summary>
/// The numbered consents of «Улучшение копий» and «Список желаний Soulseek», and the withdrawal at each point of an upgrade: the file of the
/// track stays, nothing partial is left.
/// </summary>
public sealed class UpgradeConsentTests
{
    [Test]
    public async Task EachChangeOfAConsentTakesANewNumber_AndARequestOfTheOldOneIsNoLongerCurrent()
    {
        await using var library = await TempLibrary.CreateAsync();
        var services = new ExternalServices(new MemorySettings(), library.Writer);
        var grant = services.QualityUpgrades;
        await grant.Ready;
        Assert.That((grant.Enabled, await grant.StartAsync(true, default)), Is.EqualTo((false, (OutboundIntent?)null)), "off until the owner allows it");

        await grant.SetAsync(true);
        var intent = (await grant.StartAsync(wifiOnly: true, default))!;
        Assert.That((intent.Operation, intent.GrantEpoch, intent.WifiOnly, grant.IsCurrent(intent)), Is.EqualTo((OutboundOperation.QualityUpgrade, (long?)1, true, true)));
        Assert.That(services.SoulseekWishlist.Enabled, Is.False, "each operation has a consent of its own");

        await grant.SetAsync(false);
        Assert.That((intent.OwnerCancellation.IsCancellationRequested, grant.IsCurrent(intent)), Is.EqualTo((true, false)));
        await grant.SetAsync(true);
        Assert.That(grant.IsCurrent(intent), Is.False, "a new consent does not revive an old request");
        Assert.That((await grant.StartAsync(true, default))!.GrantEpoch, Is.EqualTo(3));

        var restarted = new ExternalServices(new MemorySettings(), library.Writer).QualityUpgrades;
        await restarted.Ready;
        Assert.That(restarted.Enabled, Is.True, "the consent is kept over a restart");
    }

    [Test]
    public async Task ARequestUnderAnOldNumberIsNotSent()
    {
        await using var library = await TempLibrary.CreateAsync();
        var services = new ExternalServices(new MemorySettings(), library.Writer);
        var journal = new OutboundJournal(library.Writer, library.Time);
        var boundary = new OutboundBoundary(journal, services, () => true, library.Log.For<OutboundBoundary>());
        await services.QualityUpgrades.SetAsync(true);
        var old = (await services.QualityUpgrades.StartAsync(true, default))!;
        // The process ended between the new number and the cancellation: only the number tells.
        var stale = new OutboundIntent(old.Operation, old.WifiOnly) { GrantEpoch = old.GrantEpoch };
        await services.QualityUpgrades.SetAsync(false);
        var sent = 0;

        Assert.CatchAsync(() => boundary.SendAsync(stale, OutboundProvider.YouTubeMusic, () => Task.FromResult(++sent), _ => true, CancellationToken.None));

        Assert.That(sent, Is.Zero);
    }

    [Test]
    public async Task WithdrawnAfterTheLook_TheDownloadDoesNotStart()
    {
        await using var rig = await UpgradeRig.CreateAsync();
        var track = await rig.PublishAsync("Кукушка", "video000001");
        await rig.StartAsync(track);
        rig.Source.Stream = _ =>
        {
            rig.Services.QualityUpgrades.SetAsync(false).GetAwaiter().GetResult();
            return UpgradeRig.Opus();
        };
        // The answer arrives although the consent is gone.
        Assert.That(await rig.Work.RunAsync(CancellationToken.None), Is.Null);

        Assert.That((rig.H.Engine.Units.Count, rig.Library.Count("SELECT count(*) FROM download_job WHERE swap_kind = 'upgrade'")), Is.EqualTo((0, 0L)));
    }

    [Test]
    public async Task WithdrawnDuringTheDownload_TheProcessEndsAndThePartialFileGoes()
    {
        await using var rig = await UpgradeRig.CreateAsync();
        var track = await rig.PublishAsync("Кукушка", "video000001");
        await rig.StartAsync(track);
        rig.Source.Stream = _ => UpgradeRig.Opus(4_000_000);
        rig.H.Engine.Scripts.Enqueue(DownloadHarness.Endless());
        var file = rig.PrimaryFile(track);

        var run = rig.Work.RunAsync(CancellationToken.None);
        long job = 0;
        await DownloadHarness.WaitUntilAsync(() => (job = LastUpgrade(rig)) != 0 && File.Exists(rig.H.PartOf(job, "video000001")), "the partial file");
        await rig.Pilot.StopAsync();

        Assert.That(await run.WaitAsync(TimeSpan.FromSeconds(20)), Is.Null);
        var settled = await rig.H.JobAsync(job);
        Assert.Multiple(() =>
        {
            Assert.That(settled.State, Is.EqualTo(DownloadState.Cancelled));
            Assert.That(Directory.Exists(rig.H.StagingOf(job)), Is.False);
            Assert.That(rig.PrimaryFile(track), Is.EqualTo(file));
        });
    }

    [Test]
    public async Task WithdrawnWhileTheCopyIsCompared_NothingIsReplaced()
    {
        await using var rig = await UpgradeRig.CreateAsync();
        var track = await rig.PublishAsync("Кукушка", "video000001");
        await rig.StartAsync(track);
        rig.Source.Stream = _ => UpgradeRig.Opus();
        rig.H.Engine.Scripts.Enqueue(rig.Download());
        var compared = 0;
        // The copy is checked and lies in staging; the new number is saved before the work is cancelled.
        rig.Decoder.OnCompare = () =>
        {
            compared++;
            rig.Services.QualityUpgrades.SetAsync(false).GetAwaiter().GetResult();
        };
        var file = rig.PrimaryFile(track);

        await rig.Work.RunAsync(CancellationToken.None);
        await rig.Pilot.StopAsync();

        var job = await rig.H.JobAsync(LastUpgrade(rig));
        Assert.Multiple(() =>
        {
            Assert.That(compared, Is.EqualTo(1));
            Assert.That(job.State, Is.EqualTo(DownloadState.Cancelled));
            Assert.That(rig.PrimaryFile(track), Is.EqualTo(file));
            Assert.That(Directory.Exists(rig.H.StagingOf(job.Id)), Is.False);
            Assert.That(rig.Library.Count("SELECT count(*) FROM file_swap WHERE state NOT IN ('cancelled', 'failed')"), Is.Zero);
        });
    }

    [TestCase("file-swap-recorded")]
    [TestCase("file-swap-pending")]
    public async Task KilledAfterTheNewNumberWasSaved_TheStartRollsTheReplacementBack(string point)
    {
        await using var rig = await UpgradeRig.CreateAsync();
        var track = await rig.PublishAsync("Кукушка", "video000001");
        await rig.StartAsync(track);
        var version = await ReplacementTargetTests.Version(rig.H, track);
        var intent = (await rig.Services.QualityUpgrades.StartAsync(true, default))!;
        var (id, _) = (await rig.H.Store.EnqueueReplacementAsync(track, version, FileSwapKind.Upgrade, ReplacementTargetTests.Candidate("better"),
            grant: intent.GrantEpoch))!.Value;
        Directory.CreateDirectory(rig.H.StagingOf(id));
        var staged = AudioFiles.Copy(DownloadContainerTests.CuedWebm, Path.Combine(rig.H.StagingOf(id), "better.f251.webm"));
        await rig.H.Store.ApplyAsync(id, DownloadTrigger.Start);
        await rig.H.Store.ApplyAsync(id, DownloadTrigger.Downloaded, update: j => j with { StagedFile = staged });
        await rig.H.Store.ApplyAsync(id, DownloadTrigger.Verified);
        var crashed = rig.H.RepairPublisher(swaps: rig.H.Safety.Swaps(new ThrowingCrashPoint(point), grants: rig.Services,
            verifier: Analysis.CopyVerificationStorageTests.Confirming(rig.Library.Time)));
        // The candidate is taken by the journal as unfinished, then the process ends.
        Assert.ThrowsAsync<SimulatedCrash>(async () => await crashed.PublishAsync(await rig.H.JobAsync(id), staged));
        await rig.Library.Writer.ExecuteAsync(c => c.Execute(
            "UPDATE operation_grant SET enabled = 0, grant_epoch = grant_epoch + 1 WHERE operation = 'QualityUpgrade'"));

        rig.H.Safety.Restart();
        rig.Build();
        await rig.Swaps.ReconcileAsync();
        await rig.H.RepairPublisher().ReconcileAsync(CancellationToken.None);
        await rig.H.Coordinator.ReconcileAtStartAsync();
        await rig.Pilot.ResumeAsync();

        var job = await rig.H.JobAsync(id);
        Assert.Multiple(() =>
        {
            Assert.That(rig.Library.Read(c => c.Query("SELECT state, error_code FROM file_swap", r => (r.GetString(0), r.GetStringOrNull(1)))),
                Is.EqualTo(new[] { ("cancelled", (string?)FileSwapService.Revoked) }));
            Assert.That(job.State, Is.EqualTo(DownloadState.Cancelled));
            Assert.That(rig.PrimaryFile(track), Is.EqualTo(version.FileId), "the file of the track stays");
            Assert.That(File.Exists(staged), Is.False);
            Assert.That(rig.H.Safety.LibraryFiles(), Has.Count.EqualTo(1), "the unfinished copy left the collection");
            Assert.That(rig.Scheduler.Scheduled, Has.Count.EqualTo(1), "only the consent asked for the job, not this start");
        });
    }

    [Test]
    public async Task AnUpgradeGoesOutOnAnyNetworkWithoutATariff_OrOnWifiOnlyWhenItsSourceWantsThat()
    {
        await using var library = await TempLibrary.CreateAsync();
        var services = new ExternalServices(new MemorySettings(), library.Writer);
        var (wifi, free) = (false, true);
        var boundary = new OutboundBoundary(new OutboundJournal(library.Writer, library.Time), services, () => wifi, library.Log.For<OutboundBoundary>(), () => free);
        await services.QualityUpgrades.SetAsync(true);
        var any = (await services.QualityUpgrades.StartAsync(wifiOnly: false, default, tariffFree: true))!;
        var strict = (await services.QualityUpgrades.StartAsync(wifiOnly: true, default, tariffFree: true))!;

        Assert.That(await SendAsync(any), Is.True, "an unlimited mobile network or a cable");
        Assert.ThrowsAsync<OutboundWifiRequiredException>(() => SendAsync(strict));
        (wifi, free) = (true, false);
        Assert.ThrowsAsync<OutboundWifiRequiredException>(() => SendAsync(any), "a Wi-Fi with a tariff");

        Task<bool> SendAsync(OutboundIntent intent) =>
            boundary.SendAsync(intent, OutboundProvider.YouTubeMusic, () => Task.FromResult(true), _ => true, CancellationToken.None);
    }

    [Test]
    public async Task TheStagingOfARefusedCopyThatCouldNotBeDeletedGoesAtTheNextStart()
    {
        await using var rig = await UpgradeRig.CreateAsync();
        rig.Decoder.Alignment = Analysis.CopyVerdictTests.Agreement with { StartShift = 0, MiddleShift = 0, EndShift = 900 };
        await rig.StartAsync(await rig.PublishAsync("Кукушка", "video000001"));
        rig.Source.Stream = _ => UpgradeRig.Opus();
        rig.H.Engine.Scripts.Enqueue(rig.Download());
        rig.H.Files.FailDelete = _ => true;
        await rig.Work.RunAsync(CancellationToken.None);
        var job = LastUpgrade(rig);
        Assert.That(Directory.Exists(rig.H.StagingOf(job)), Is.True);

        rig.H.Files.FailDelete = null;
        await rig.H.RepairPublisher().ReconcileAsync(CancellationToken.None);

        Assert.That(Directory.Exists(rig.H.StagingOf(job)), Is.False);
        Assert.That(await rig.H.Store.GetUpgradeLeftoversAsync(CancellationToken.None), Is.Empty);
    }

    [Test]
    public async Task AFailedUpgradeHoldsNoVersionOfTheExtractor()
    {
        await using var rig = await UpgradeRig.CreateAsync();
        await rig.StartAsync(await rig.PublishAsync("Кукушка", "video000001"));
        rig.Source.Stream = _ => UpgradeRig.Opus();
        rig.H.Verifier.Probe = _ => new(false, null, "broken");
        for (var i = 0; i < 4; i++)
            rig.H.Engine.Scripts.Enqueue(rig.Download());
        while (await rig.Work.RunAsync(CancellationToken.None) is { } next)
            rig.Library.Time.Advance(next);

        Assert.That((await rig.H.JobAsync(LastUpgrade(rig))).State, Is.EqualTo(DownloadState.Failed));
        Assert.That(await rig.H.Store.GetUnfinishedVersionsAsync(CancellationToken.None), Is.Empty);
    }

    [Test]
    public async Task AStartUnderTheConsentAsksForTheJobAgain()
    {
        await using var rig = await UpgradeRig.CreateAsync();
        await rig.StartAsync(await rig.PublishAsync("Кукушка", "video000001"));
        rig.Build();

        await rig.Pilot.ResumeAsync();

        Assert.That(rig.Scheduler.Scheduled, Is.EqualTo(new[] { TimeSpan.Zero, TimeSpan.Zero }));
    }

    private static long LastUpgrade(UpgradeRig rig) =>
        rig.Library.Read(c => c.Scalar<long?>("SELECT max(id) FROM download_job WHERE swap_kind = 'upgrade'")) ?? 0;
}
