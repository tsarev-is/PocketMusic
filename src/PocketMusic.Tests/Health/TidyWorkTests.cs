using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Background;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Library.Import;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Metadata.CoverArt;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.DataSafety;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Metadata;

namespace PocketMusic.Tests.Health;

/// <summary>
/// The pass that tidies names and covers: when it may work, what it works on and what makes it begin.
/// </summary>
public sealed class TidyWorkTests
{
    private readonly AppPresence _presence = new();
    private MetadataRig _rig = null!;
    private BackgroundSwitches _switches = null!;
    private TidyWork _work = null!;
    private TidyCoordinator _coordinator = null!;

    [SetUp]
    public async Task SetUp()
    {
        _rig = await MetadataRig.CreateAsync();
        _presence.IsVisible = false;
        _switches = new BackgroundSwitches(new MemorySettings());
        var library = _rig.Library;
        var fixes = new TidyFixes(library.Writer, _rig.Rewriter, library.Tags, _rig.Services, library.Time, library.Log.For<TidyFixes>(), _rig.Client,
            analysisOn: () => false);
        var covers = new TidyCovers(library.Writer, _rig.Covers, new AlbumCoverPublisher(library.Writer, _rig.Files, library.Thumbnails, library.Events,
            library.Log.For<AlbumCoverPublisher>(), tags: library.Tags), _rig.Services, library.Events, library.Time, library.Log.For<TidyCovers>());
        _work = new TidyWork(library.Writer, fixes, covers, _switches, new BackgroundCalm(_presence, _rig.Playing, _rig.Connectivity), library.Log.For<TidyWork>(), _rig.Rewriter);
        _coordinator = new TidyCoordinator(_work, _rig.Batches, _switches, _rig.Services, library.Events, library.Writer, _rig.Playing, library.Time,
            library.Log.For<TidyCoordinator>(), _presence, _rig.Rewriter, _rig.Uploads);
    }

    [TearDown]
    public async Task TearDown()
    {
        _coordinator.Dispose();
        await _rig.DisposeAsync();
    }

    private Task<IReadOnlyList<long>> NextAsync() => _work.NextAsync(null, 50, default);

    private int Passes => _rig.Scheduler.Scheduled.Count(name => name == TidyWork.WorkName);

    private string TitleOf(string path) => _rig.TagsOf(path).Title!;

    private string PathOf(long file) => _rig.Library.Read(c => c.Scalar<string>("SELECT path FROM file WHERE id = @f", ("@f", file)))!;

    [Test]
    public async Task ThePassTakesUntidyNamesAndPoorCoversAndFixesBoth()
    {
        CoverPolicyTests.Image(_rig, $"/release/{CoverPolicyTests.Release}/front-1200", CoverFixtures.Image(1200));
        var album = await CoverPolicyTests.AlbumAsync(_rig, title: "Clean", picture: CoverFixtures.Image(300));
        var covered = _rig.Library.Read(c => c.Scalar<long>("SELECT id FROM file"));
        var untidy = await _rig.ImportAsync("Song (Official Video)", "Artist", "Other", source: ProvenanceSource.LocalScan);
        await _rig.ImportAsync("Tidy", "Artist", "Third", source: ProvenanceSource.LocalScan);

        var due = await NextAsync();
        Assert.That(due, Is.EquivalentTo(new[] { covered, untidy.FileId }));
        foreach (var file in due)
        {
            await _work.ProcessAsync(file, default);
        }

        Assert.Multiple(() =>
        {
            Assert.That(TitleOf(PathOf(untidy.FileId)), Is.EqualTo("Song"));
            Assert.That(_rig.Library.Read(c => CoverAlbum.Read(c, album))!.Side, Is.EqualTo(1200));
        });
        Assert.That(await NextAsync(), Is.Empty);
    }

    [Test]
    public async Task AnAlbumWhoseCoverTheArchiveRefusesNowIsAskedAboutAgain()
    {
        var front = $"/release/{CoverPolicyTests.Release}/front-1200";
        _rig.Network.Status(u => u.Host == "coverartarchive.org", System.Net.HttpStatusCode.Forbidden);
        var album = await CoverPolicyTests.AlbumAsync(_rig, title: "Clean", picture: CoverFixtures.Image(300));
        var file = _rig.Library.Read(c => c.Scalar<long>("SELECT id FROM file"));

        await _work.ProcessAsync(file, default);
        var asked = _rig.Network.Requests.Count;
        await _work.ProcessAsync(file, default);
        Assert.That((_rig.Network.Requests.Count, _rig.Library.Count("SELECT count(*) FROM tidy_cover")), Is.EqualTo((asked, 0L)), "not at once, and nothing is decided");
        CoverPolicyTests.Image(_rig, front, CoverFixtures.Image(1200));
        _rig.Library.Time.Advance(TimeSpan.FromHours(7));

        Assert.That(await NextAsync(), Is.EqualTo(new[] { file }));
        await _work.ProcessAsync(file, default);
        Assert.That(_rig.Library.Read(c => CoverAlbum.Read(c, album))!.Side, Is.EqualTo(1200));
    }

    [TestCase("switch")]
    [TestCase("screen")]
    [TestCase("music")]
    [TestCase("tariff")]
    public async Task NothingIsDoneAtAnotherMoment(string obstacle)
    {
        var untidy = await _rig.ImportAsync("Song (Official Video)", "Artist", "Other", source: ProvenanceSource.LocalScan);
        Assert.That(await NextAsync(), Is.EqualTo(new[] { untidy.FileId }));
        switch (obstacle)
        {
            case "switch": _switches.Tidy = false; break;
            case "screen": _presence.IsVisible = true; break;
            case "music": _rig.Playing.Play(-1); break;
            default: _rig.Connectivity.IsUnmetered = false; break;
        }

        Assert.That(await NextAsync(), Is.Empty);
        await _work.ProcessAsync(untidy.FileId, default);
        Assert.That(PathOf(untidy.FileId), Is.EqualTo(untidy.Path));
        Assert.That(TitleOf(untidy.Path), Is.EqualTo("Song (Official Video)"));
    }

    [Test]
    public async Task ThePassIsAskedForWhenFilesArriveAndNotAboutTheOnesItRenamed()
    {
        _coordinator.Start();
        Assert.That(Passes, Is.EqualTo(1));

        var untidy = await _rig.ImportAsync("Song (Official Video)", "Artist", "Other", source: ProvenanceSource.LocalScan);
        await DownloadHarness.WaitUntilAsync(() => Passes == 2, "a pass for the new file");

        await _work.ProcessAsync(untidy.FileId, default);
        Assert.That(PathOf(untidy.FileId), Is.Not.EqualTo(untidy.Path));
        await _rig.ImportAsync("Another", "Artist", "Other", source: ProvenanceSource.LocalScan);
        await DownloadHarness.WaitUntilAsync(() => Passes >= 3, "a pass for the next file");
        Assert.That(Passes, Is.EqualTo(3), "none for the renamed one");
    }

    [Test]
    public async Task TheTwoServicesThatHearOfAFreeFileShareOnePassOverTheWaitingWrites()
    {
        var (fileId, _, _) = await _rig.ImportAsync("Tidy", "Artist", "Third", source: ProvenanceSource.LocalScan);
        await _rig.Coordinator.StartAsync();
        _coordinator.Start();
        await _rig.Rewriter.PlanOwnerEditAsync(fileId, new TagEdit { Genre = "Rock" }, default);
        _rig.Files.CopyFailure = new IOException("The volume is read-only");
        using var entered = new ManualResetEventSlim();
        using var goOn = new ManualResetEventSlim();
        _rig.Files.HashHook = _ =>
        {
            entered.Set();
            goOn.Wait(TimeSpan.FromSeconds(30));
        };

        var first = _rig.Rewriter.WriteWaitingAsync();
        Assert.That(entered.Wait(TimeSpan.FromSeconds(30)), Is.True);
        for (var i = 0; i < 5; i++)
        {
            _rig.Playing.Pause();
            _rig.Uploads.End();
        }

        var last = _rig.Rewriter.WriteWaitingAsync();
        goOn.Set();
        await first;
        await last;
        await _rig.Rewriter.RecoverAsync(default);

        Assert.That(_rig.Files.Copies, Is.EqualTo(2));
    }

    [Test]
    public void ThePassWaitsForTheScreenAndTheMusicAndForItsSwitch()
    {
        _presence.IsVisible = true;
        _coordinator.Start();
        Assert.That(Passes, Is.Zero, "the app is on the screen");
        _presence.IsVisible = false;
        Assert.That(Passes, Is.EqualTo(1));

        _switches.Tidy = false;
        _rig.Playing.Play(-1);
        _rig.Playing.Pause();
        Assert.That(Passes, Is.EqualTo(1), "off");
        _switches.Tidy = true;
        Assert.That(Passes, Is.EqualTo(2));
    }

    [Test]
    public async Task TheSwitchReleasesTheFilesThatWaitForAcoustId()
    {
        _coordinator.Start();
        var file = await _rig.ImportAsync("Song", "Artist", "Other", source: ProvenanceSource.LocalScan);
        await _rig.Library.Writer.ExecuteAsync(c => c.Execute("INSERT INTO tidy_name (file_id, state, created_at, updated_at) VALUES (@f, 'waiting', 0, 0)", ("@f", file.FileId)));

        _switches.Tidy = false;

        await DownloadHarness.WaitUntilAsync(() => _rig.Library.Count("SELECT count(*) FROM tidy_name") == 0, "no file waits");
    }

    [Test]
    public async Task AFileAPeerReceivesIsRenamedOnceThePeerHasIt()
    {
        _coordinator.Start();
        var untidy = await _rig.ImportAsync("Song (Official Video)", "Artist", "Other", source: ProvenanceSource.LocalScan);
        _rig.Uploads.Paths.Add(untidy.Path);
        await _work.ProcessAsync(untidy.FileId, default);
        Assert.That(PathOf(untidy.FileId), Is.EqualTo(untidy.Path));
        Assert.That(File.Exists(untidy.Path), Is.True);

        var before = Passes;
        _rig.Uploads.End();
        await DownloadHarness.WaitUntilAsync(() => Passes > before, "a pass after the transfer");
        await _rig.Batches.RunAsync(_work, default);

        Assert.That(PathOf(untidy.FileId), Is.Not.EqualTo(untidy.Path));
        Assert.That(TitleOf(PathOf(untidy.FileId)), Is.EqualTo("Song"));
    }

    [TestCase("screen")]
    [TestCase("music")]
    [TestCase("switch")]
    public async Task TheEndOfATransferIsNoPermissionToWrite(string obstacle)
    {
        _coordinator.Start();
        var untidy = await _rig.ImportAsync("Song (Official Video)", "Artist", "Other", source: ProvenanceSource.LocalScan);
        _rig.Uploads.Paths.Add(untidy.Path);
        await _work.ProcessAsync(untidy.FileId, default);
        switch (obstacle)
        {
            case "switch": _switches.Tidy = false; break;
            case "screen": _presence.IsVisible = true; break;
            default: _rig.Playing.Play(-1); break;
        }

        // The owner's own edit is written as soon as the peer has the file: it tells that the runner came by.
        var edited = await _rig.ImportAsync("Mine", "Artist", "Other", source: ProvenanceSource.LocalScan);
        _rig.Uploads.Paths.Add(edited.Path);
        await _rig.Rewriter.PlanOwnerEditAsync(edited.FileId, new Core.Metadata.Enrichment.TagEdit { Title = "My name" }, default);
        _rig.Uploads.End();
        await DownloadHarness.WaitUntilAsync(() => TitleOf(PathOf(edited.FileId)) == "My name", "the edit of the owner");

        Assert.That(PathOf(untidy.FileId), Is.EqualTo(untidy.Path));
        Assert.That(TitleOf(untidy.Path), Is.EqualTo("Song (Official Video)"));
        await _rig.Batches.RunAsync(_work, default);
        Assert.That(TitleOf(untidy.Path), Is.EqualTo("Song (Official Video)"), "the job asks too");
    }
}
