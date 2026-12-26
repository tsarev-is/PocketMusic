using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Background;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Import;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Platform;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.DataSafety;
using PocketMusic.Tests.Metadata;

namespace PocketMusic.Tests.Health;

/// <summary>
/// The pass that gathers albums: when it may work, what makes it begin, and that it comes to an end.
/// </summary>
public sealed class AlbumRegroupWorkTests
{
    private static readonly IReadOnlyList<AlbumRig.Song> Songs = AlbumRig.Songs(3);
    private readonly AppPresence _presence = new();
    private AlbumRig _rig = null!;
    private BackgroundSwitches _switches = null!;
    private AlbumRegroupWork _work = null!;
    private TidyWork _tidy = null!;
    private BackgroundCalm _calm = null!;
    private TidyCoordinator _coordinator = null!;

    [SetUp]
    public async Task SetUp()
    {
        _rig = await AlbumRig.CreateAsync();
        _rig.Knows("group", "Out of It", AlbumRig.Artist, ("edition", "2008", [Songs]));
        _presence.IsVisible = false;
        _switches = new BackgroundSwitches(new MemorySettings());
        var (rig, library) = (_rig.Rig, _rig.Library);
        var calm = new BackgroundCalm(_presence, rig.Playing, rig.Connectivity);
        _calm = calm;
        _work = new AlbumRegroupWork(_rig.Albums, _switches, calm, library.Log.For<AlbumRegroupWork>());
        var fixes = new TidyFixes(library.Writer, rig.Rewriter, library.Tags, rig.Services, library.Time, library.Log.For<TidyFixes>(), rig.Client, analysisOn: () => false,
            gathersAlbums: true);
        var covers = new TidyCovers(library.Writer, rig.Covers, new AlbumCoverPublisher(library.Writer, rig.Files, library.Thumbnails, library.Events,
            library.Log.For<AlbumCoverPublisher>(), tags: library.Tags), rig.Services, library.Events, library.Time, library.Log.For<TidyCovers>(), albums: _rig.Albums);
        _tidy = new TidyWork(library.Writer, fixes, covers, _switches, calm, library.Log.For<TidyWork>(), rig.Rewriter);
        _coordinator = new TidyCoordinator(_tidy, rig.Batches, _switches, rig.Services, library.Events, library.Writer, rig.Playing, library.Time,
            library.Log.For<TidyCoordinator>(), _presence, rig.Rewriter, rig.Uploads, _work, _rig.Albums, enrichment: rig.Work);
    }

    [TearDown]
    public async Task TearDown()
    {
        _coordinator.Dispose();
        await _rig.DisposeAsync();
    }

    private async Task<AlbumRig.Added[]> ScatterAsync() =>
        [await _rig.AddAsync("Mess/a.mp3", Songs[0]), await _rig.AddAsync("Mess/b.mp3", Songs[1], title: "rec song B (Official Video)")];

    private Task<MaintenanceOutcome> RunAsync(IMaintenanceWork work) => _rig.Rig.Batches.RunAsync(work, default);

    private int Passes => _rig.Rig.Scheduler.Scheduled.Count(name => name == AlbumRegroupWork.WorkName);

    private bool IsGathered(params AlbumRig.Added[] files) => files.All(f => _rig.Relative(f).StartsWith("Brad Sucks/2008 - Out of It/", StringComparison.Ordinal));

    [Test]
    public async Task CopiesDoNotWaitForTheAlbumsMusicBrainzDoesNotAnswerAbout()
    {
        var library = _rig.Library;
        await ScatterAsync();
        await library.TrackAsync("Copy", album: "A");
        await library.TrackAsync("Copy", album: "B");
        var merger = new DuplicateMerger(library.Writer, library.Events, new HealthSignals(), library.Time);
        var work = new AlbumRegroupWork(_rig.Albums, _switches, _calm, library.Log.For<AlbumRegroupWork>(),
            new DuplicateCopies(library.Writer, merger, _rig.Rig.Playing, new HealthSignals(), library.Log.For<DuplicateCopies>()));

        Assert.That(await work.NextAsync(null, 1, default), Has.Count.EqualTo(1), "an album still waits");
        Assert.That(library.Read(c => c.Scalar<long>("SELECT count(*) FROM duplicate_merge WHERE automatic = 1")), Is.EqualTo(1));

        _presence.IsVisible = true;
        await library.TrackAsync("Copy", album: "C");
        Assert.That(await work.NextAsync(null, 1, default), Is.Empty);
        Assert.That(library.Read(c => c.Scalar<long>("SELECT count(*) FROM duplicate_merge WHERE automatic = 1")), Is.EqualTo(1), "the app is on the screen");
    }

    [Test]
    public async Task TheNamesAreTidiedFirstThenTheAlbumIsGathered()
    {
        _coordinator.Start();
        var files = await ScatterAsync();

        Assert.That(await RunAsync(_work), Is.EqualTo(MaintenanceOutcome.Done));
        Assert.That(IsGathered(files), Is.False, "the names come first");

        var before = Passes;
        Assert.That(await RunAsync(_tidy), Is.EqualTo(MaintenanceOutcome.Done));
        Assert.That(Passes, Is.GreaterThan(before), "the end of the names begins the albums");
        Assert.That(await RunAsync(_work), Is.EqualTo(MaintenanceOutcome.Done));

        Assert.That(IsGathered(files), Is.True);
        Assert.That(_rig.TagsOf(files[1]).Title, Is.EqualTo("rec song B"));
        Assert.That(await _work.NextAsync(null, 50, default), Is.Empty);
    }

    [TestCase("switch")]
    [TestCase("screen")]
    [TestCase("music")]
    [TestCase("tariff")]
    public async Task NothingIsGatheredAtAnotherMoment(string obstacle)
    {
        AlbumRig.Added[] files = [await _rig.AddAsync("Mess/a.mp3", Songs[0]), await _rig.AddAsync("Mess/b.mp3", Songs[1])];
        var due = await _work.NextAsync(null, 50, default);
        Assert.That(due, Has.Count.EqualTo(1));
        switch (obstacle)
        {
            case "switch": _switches.Tidy = false; break;
            case "screen": _presence.IsVisible = true; break;
            case "music": _rig.Rig.Playing.Play(-1); break;
            default: _rig.Rig.Connectivity.IsUnmetered = false; break;
        }

        await _work.ProcessAsync(due[0], default);
        Assert.That(await _work.NextAsync(null, 50, default), Is.Empty);
        Assert.That(await RunAsync(_work), Is.EqualTo(MaintenanceOutcome.Done));
        Assert.That(files.Select(_rig.PathOf), Is.EqualTo(files.Select(f => f.Path)));
    }

    // The owner asks for the order by hand, and the Wi-Fi goes in the middle: the passes would step over the rest and call it their end.
    [TestCase(false)]
    [TestCase(true)]
    public async Task TheOrderAskedForByHand_StopsWhereTheWifiWent_AndIsNotCalledDone(bool comesBackAtOnce)
    {
        AlbumRig.Added[] files = [.. await ScatterAsync(), await _rig.AddAsync("Mess/c.mp3", Songs[2], title: "rec song C (Official Video)")];
        var (rig, library, network) = (_rig.Rig, _rig.Library, _rig.Rig.Connectivity);
        string[] Titles() => [.. files.Select(f => rig.TagsOf(_rig.PathOf(f)).Title!)];
        void Lose(object? sender, LibraryChange change)
        {
            library.Events.Changed -= Lose;
            network.IsUnmetered = false;
            network.Raise();
            network.IsUnmetered = comesBackAtOnce;
            network.Raise();
        }

        library.Events.Changed += Lose;
        Assert.That(await OwnerTidy.RunAsync(rig.Batches, _tidy, _work, _calm, _switches, default), Is.EqualTo(BackgroundResult.Later));
        Assert.That(Titles()[2], Does.Contain("Official Video"), "it did not come to the last file");
        Assert.That(rig.Batches.CursorOf(TidyWork.WorkName) ?? 0, Is.LessThan(files[2].File), "the file it did not come to is not passed over");
        Assert.That(IsGathered(files), Is.False, "the albums need all the names");

        network.IsUnmetered = true;
        network.Raise();
        Assert.That(await OwnerTidy.RunAsync(rig.Batches, _tidy, _work, _calm, _switches, default), Is.EqualTo(BackgroundResult.Done));
        Assert.That(Titles(), Has.None.Contains("Official Video"));
        Assert.That(IsGathered(files), Is.True);
    }

    // A computer: the window is open and music plays, and the album is gathered all the same, except for a file that plays.
    [Test]
    public async Task OnAComputerTheAlbumIsGatheredBesideTheApp()
    {
        var presence = new AppPresence { WorksBeside = true, IsVisible = true };
        var calm = new BackgroundCalm(presence, _rig.Rig.Playing, _rig.Rig.Connectivity);
        var work = new AlbumRegroupWork(_rig.Albums, _switches, calm, _rig.Library.Log.For<AlbumRegroupWork>());
        AlbumRig.Added[] files = [await _rig.AddAsync("Mess/a.mp3", Songs[0]), await _rig.AddAsync("Mess/b.mp3", Songs[1])];
        _rig.Rig.Playing.Play(files[0].Track);

        await RunAsync(work);
        Assert.That(files.Select(_rig.PathOf), Is.EqualTo(files.Select(f => f.Path)), "one of them plays");

        _rig.Rig.Playing.Release();
        _rig.Rig.Playing.Play(-1);
        await RunAsync(work);
        Assert.That(IsGathered(files), Is.True);

        _rig.Rig.Connectivity.IsUnmetered = false;
        Assert.That((calm.IsCalm, calm.MayWork), Is.EqualTo((false, true)));
    }

    [Test]
    public async Task AnAlbumWhoseSongWaitsForAnAnswerIsGatheredAfterIt()
    {
        AlbumRig.Added[] files = [await _rig.AddAsync("Mess/a.mp3", Songs[0]), await _rig.AddAsync("Mess/b.mp3", Songs[1])];
        await _rig.Library.Writer.ExecuteAsync(c => c.Execute(
            "INSERT OR REPLACE INTO enrichment_item (file_id, outcome, created_at, updated_at) VALUES (@f, 'pending', 0, 0)", ("@f", files[0].File)));
        _coordinator.Start();
        await RunAsync(_work);
        Assert.That(IsGathered(files), Is.False);

        await _rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE enrichment_item SET outcome = 'not_found' WHERE file_id = @f", ("@f", files[0].File)));
        var before = Passes;
        await RunAsync(_rig.Rig.Work);
        Assert.That(Passes, Is.GreaterThan(before), "the end of the answers begins the albums");
        await RunAsync(_work);
        Assert.That(IsGathered(files), Is.True);
    }

    [Test]
    public async Task AnImportThatCannotBeLookedUpEndsTheRunAndKeepsItsTurn()
    {
        AlbumRig.Added[] files = [await _rig.AddAsync("Mess/a.mp3", Songs[0]), await _rig.AddAsync("Mess/b.mp3", Songs[1])];
        _rig.Rig.Network.Offline = true;

        Assert.That(await RunAsync(_work).WaitAsync(TimeSpan.FromSeconds(30)), Is.EqualTo(MaintenanceOutcome.Done));
        Assert.That(IsGathered(files), Is.False);

        _rig.Rig.Network.Offline = false;
        await RunAsync(_work);
        Assert.That(IsGathered(files), Is.True);
    }

    [Test]
    public async Task AnAlbumThatWaitsForAPeerIsGatheredInTheNextRun()
    {
        AlbumRig.Added[] files = [await _rig.AddAsync("Mess/a.mp3", Songs[0]), await _rig.AddAsync("Mess/b.mp3", Songs[1])];
        _coordinator.Start();
        _rig.Rig.Uploads.Paths.Add(files[0].Path);
        await RunAsync(_work);
        Assert.That(IsGathered(files), Is.False);

        var before = _rig.Rig.Scheduler.Scheduled.Count;
        _rig.Rig.Uploads.End();
        await DownloadHarness.WaitUntilAsync(() => _rig.Rig.Scheduler.Scheduled.Count > before, "a run after the transfer");
        await RunAsync(_work);

        Assert.That(IsGathered(files), Is.True);
    }

    [Test]
    public async Task WhatTheOwnerChoseIsCarriedOutWhenTheTrackEndsAlsoWithTheSwitchOff()
    {
        _rig.Knows("twice", "Twice", AlbumRig.Artist, ("short", "2001", [AlbumRig.Songs(3, "two")]), ("long", "2005", [AlbumRig.Songs(5, "two")]));
        var songs = AlbumRig.Songs(5, "two");
        AlbumRig.Added[] files = [await _rig.AddAsync("Mess/a.mp3", songs[0]), await _rig.AddAsync("Mess/b.mp3", songs[1])];
        await RunAsync(_work);
        _coordinator.Start();
        _switches.Tidy = false;
        _rig.Rig.Playing.Play(files[0].Track);
        Assert.That(await _rig.Albums.ChooseAsync(_rig.ChangeId("offer"), new AlbumEdition("long", "Twice", 2005, "US", 1, 5, 2, "twice")), Is.EqualTo(AlbumGatherResult.Waiting));

        _rig.Rig.Playing.Release();

        await DownloadHarness.WaitUntilAsync(() => _rig.Relative(files[0]) == "Brad Sucks/2005 - Twice/01 - two song A.mp3", "the chosen album");
    }

    [Test]
    public async Task ARecognizedTrackAsksForAPass()
    {
        _coordinator.Start();
        var before = Passes;
        var file = await _rig.AddAsync("Mess/a.mp3", Songs[0]);
        _rig.Library.Events.RaiseAnalysis([file.Track], false);
        await DownloadHarness.WaitUntilAsync(() => Passes > before, "a pass over the albums");
    }
}
