using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;
using PocketMusic.Tests.DataSafety;

namespace PocketMusic.Tests.Health;

/// <summary>
/// The files of the owner while an album is gathered: other programs write into the same folder, the process dies at any step, the player and the peers hold
/// files, and the owner changes their mind.
/// </summary>
public sealed class AlbumSafetyTests
{
    private const string Folder = "Brad Sucks/2008 - Out of It/";
    private const string Edition = "5d1a2c1e-7f3b-4c59-8a53-0d5c8f1e2b10";
    private static readonly IReadOnlyList<AlbumRig.Song> Four = AlbumRig.Songs(4);
    private static readonly string[] Places = [Folder + "01 - rec song A.mp3", Folder + "02 - rec song B.mp3"];
    private AlbumRig _rig = null!;

    [SetUp]
    public async Task SetUp()
    {
        _rig = await AlbumRig.CreateAsync();
        _rig.Knows("group", "Out of It", AlbumRig.Artist, (Edition, "2008-09-01", [Four]));
    }

    [TearDown]
    public async Task TearDown() => await _rig.DisposeAsync();

    private async Task<AlbumRig.Added[]> ScatterAsync() =>
        [await _rig.AddAsync("Mess/a.mp3", Four[0]), await _rig.AddAsync("Mess/b.mp3", Four[1])];

    // Both tracks have their final names already: only tags are missing, so each file is replaced under its own name.
    private async Task<AlbumRig.Added[]> InPlaceAsync() =>
    [
        await _rig.AddAsync(Places[0], Four[0], "Out of It", 1, year: 2008, albumArtist: AlbumRig.Artist),
        await _rig.AddAsync(Places[1], Four[1], "Out of It", 2, year: 2008, albumArtist: AlbumRig.Artist),
    ];

    private string Place(int index) => _rig.Library.Lib(Places[index].Split('/'));

    private string Sha(string path) => new LocalFileSystem().ComputeSha256(path);

    private void AssertTheLibrarySaysWhatIsOnTheDisk(IEnumerable<AlbumRig.Added> files)
    {
        foreach (var file in files)
        {
            var path = _rig.PathOf(file);
            Assert.That(_rig.Library.Read(c => c.Scalar<string>("SELECT sha256 FROM file WHERE id = @f", ("@f", file.File))), Is.EqualTo(Sha(path)), path);
        }
    }

    private async Task RestartAsync()
    {
        _rig.Build();
        await _rig.Rig.Rewriter.RecoverAsync(default);
        await _rig.Albums.RunPlannedAsync(ownerOnly: false, null, default);
    }

    [TestCase(FileRewriter.CrashAlbumSwitched)]
    [TestCase(FileRewriter.CrashAside)]
    [TestCase(FileRewriter.CrashAlbumVerified)]
    [TestCase(FileRewriter.CrashAlbumRemoved)]
    [TestCase(PreviousCopies.CrashStored)]
    [TestCase(PreviousCopies.CrashCleared)]
    public async Task ACrashWhileFilesKeepTheirPlacesIsFinishedAndEveryOriginalIsAPreviousCopy(string step)
    {
        var files = await InPlaceAsync();
        var originals = files.Select(f => Sha(f.Path)).Order().ToList();
        _rig.Build(step);
        Assert.ThrowsAsync<SimulatedCrash>(_rig.PassAsync);
        Assert.That(originals, Is.SubsetOf(Directory.EnumerateFiles(_rig.Library.Storage.CollectionRoot, "*", SearchOption.AllDirectories).Select(Sha)), "every original is somewhere, whole");

        await RestartAsync();

        Assert.That(_rig.Disk(), Is.EqualTo(Places));
        Assert.That(files.Select(f => _rig.TagsOf(f).TrackTotal), Is.All.EqualTo(4), "the files have what the library says");
        AssertTheLibrarySaysWhatIsOnTheDisk(files);
        Assert.That(_rig.Library.Count("SELECT count(*) FROM album_change WHERE state = 'done'"), Is.EqualTo(1));
        Assert.That(PreviousCopiesOnDisk(), Is.EqualTo(originals));
        Assert.That(await _rig.Albums.UndoAsync(_rig.ChangeId()), Is.EqualTo(TidyUndoResult.Restored));
        Assert.That(originals, Is.SubsetOf(PreviousCopiesOnDisk()), "an undo writes the former tags and leaves the originals where they are");
        Assert.That(PreviousCopiesOnDisk(), Has.Count.EqualTo(4), "and the files it replaces are kept too");
    }

    // The hashes of the files in the store of previous copies, each of which the library can give back.
    private List<string> PreviousCopiesOnDisk()
    {
        var rows = _rig.Library.Read(c => c.Query("SELECT trash_path, expected_sha256 FROM file_swap WHERE state = 'done' AND displaced = 1",
            r => (Path: r.GetString(0), Sha: r.GetString(1))));
        Assert.That(rows.Select(r => Sha(r.Path)), Is.EqualTo(rows.Select(r => r.Sha)));
        return rows.Select(r => r.Sha).Order().ToList();
    }

    [Test]
    public async Task ATrackGoesWithItsOriginalWhenAnotherProgramTakesTheNameInsideTheReplacement()
    {
        var files = await InPlaceAsync();
        _rig.Build(FileRewriter.CrashAside);
        Assert.ThrowsAsync<SimulatedCrash>(_rig.PassAsync);
        var taken = Places.Select((_, i) => Place(i)).Single(path => !File.Exists(path));
        File.WriteAllText(taken, "the newer file of the owner");

        await RestartAsync();

        Assert.That(File.ReadAllText(taken), Is.EqualTo("the newer file of the owner"));
        Assert.That(_rig.Disk(), Has.Count.EqualTo(3));
        Assert.That(files.Select(_rig.PathOf), Has.None.EqualTo(taken));
        Assert.That(files.Select(f => _rig.TagsOf(f).TrackTotal), Is.All.EqualTo(4), "both tracks have their files and the tags of the album");
        AssertTheLibrarySaysWhatIsOnTheDisk(files);
        Assert.That(_rig.Library.Count("SELECT count(*) FROM album_change WHERE state = 'done'"), Is.EqualTo(1));
    }

    // It is written over the original between the last look at the original and its step aside.
    [Test]
    public async Task AFileOfAnotherProgramUnderTheSameNameSurvivesTheReplacement()
    {
        var files = await InPlaceAsync();
        var arrived = false;
        _rig.Rig.Files.BeforeMove = (from, _) =>
        {
            if (!arrived && from == files[0].Path)
            {
                arrived = true;
                File.WriteAllText(from, "the newer file of the owner");
            }
        };

        await _rig.PassAsync();
        await _rig.Rig.Rewriter.RecoverAsync(default);

        Assert.That(arrived);
        Assert.That(File.ReadAllText(files[0].Path), Is.EqualTo("the newer file of the owner"));
        AssertTheLibrarySaysWhatIsOnTheDisk(files);
        Assert.That(_rig.TagsOf(files[0]).TrackTotal, Is.EqualTo(4), "the gathered copy stands beside it");
    }

    [Test]
    public async Task APlanEndsWhenASyncClientPutAnotherFileUnderTheNameWhileItWaited()
    {
        var files = await ScatterAsync();
        _rig.Rig.Uploads.Paths.Add(files[0].Path);
        Assert.That(await _rig.PassAsync(), Is.Zero);

        File.Copy(AudioFiles("other.mp3"), files[1].Path, overwrite: true);
        var foreign = Sha(files[1].Path);
        _rig.Rig.Uploads.Paths.Clear();
        await _rig.Albums.RunPlannedAsync(ownerOnly: false, null, default);

        Assert.That(Sha(files[1].Path), Is.EqualTo(foreign), "the tags of the former recording are not for it");
        Assert.That(files.Select(_rig.PathOf), Is.EqualTo(files.Select(f => f.Path)));
        Assert.That(_rig.Library.Count("SELECT count(*) FROM album_change WHERE state = 'cancelled' AND problem = 'changed'"), Is.EqualTo(1));
        Assert.That(_rig.Disk(), Has.Count.EqualTo(2));
    }

    private string AudioFiles(string name) => Tests.Library.AudioFiles.Tagged(Path.Combine(_rig.Library.Root, name), "Other song", "Somebody");

    [TestCase(false)]
    [TestCase(true)]
    public async Task AFileWithANameLikeACopyIsNotTouched(bool occupied)
    {
        var files = await ScatterAsync();
        Directory.CreateDirectory(Path.GetDirectoryName(Place(0))!);
        var alike = Path.Combine(Path.GetDirectoryName(Place(0))!, "." + Path.GetFileName(Place(0)) + ".pocketmusic.album");
        File.WriteAllText(alike, "somebody's");
        if (occupied)
        {
            File.WriteAllText(Place(0), "taken");
        }

        Assert.That(await _rig.PassAsync(), Is.EqualTo(occupied ? 0 : 1));

        Assert.That(File.ReadAllText(alike), Is.EqualTo("somebody's"));
        Assert.That(files.Select(_rig.Relative), Is.EqualTo(occupied ? ["Mess/a.mp3", "Mess/b.mp3"] : Places));
    }

    [Test]
    public async Task APlaceThatAnotherFormOfTheSameLettersTakesIsOccupied()
    {
        const string Composed = "Caf\u00e9";
        const string Decomposed = "Cafe\u0301";
        _rig.Knows("cafe", "Night", AlbumRig.Artist, ("night", "2001", [[new AlbumRig.Song("cafe1", Composed), new AlbumRig.Song("cafe2", "Two")]]));
        var ours = await _rig.AddAsync($"Brad Sucks/2001 - Night/01 - {Decomposed}.mp3", new AlbumRig.Song("cafe1", Composed), "Night", 1, year: 2001, albumArtist: AlbumRig.Artist);
        var other = await _rig.AddAsync("Mess/two.mp3", new AlbumRig.Song("cafe2", "Two"));
        await _rig.ImportedTogetherAsync(ours, other);
        var foreign = _rig.Library.Lib("Brad Sucks", "2001 - Night", $"01 - {Composed}.mp3");
        File.WriteAllText(foreign, "another file");
        var sha = Sha(ours.Path);

        Assert.That(await _rig.PassAsync(), Is.Zero);

        Assert.That(File.ReadAllText(foreign), Is.EqualTo("another file"));
        Assert.That((_rig.PathOf(ours), Sha(ours.Path)), Is.EqualTo((ours.Path, sha)));
    }

    private OwnerTagEditor Editor() => new(_rig.Library.Writer, _rig.Rig.Rewriter, _rig.Library.Tags, _rig.Rig.Files, _rig.Library.Storage,
        Path.Combine(_rig.Library.Root, "covers"), _rig.Library.Time, _rig.Library.Log.For<OwnerTagEditor>());

    private async Task RenameAsync(AlbumRig.Added file, string title)
    {
        var form = (await Editor().ReadAsync(file.Track))!;
        await Editor().SaveTrackAsync(file.Track, form.Tags with { Title = title }, form.Tags);
    }

    private TidyFixes Names() => new(_rig.Library.Writer, _rig.Rig.Rewriter, _rig.Library.Tags, _rig.Rig.Services, _rig.Library.Time, _rig.Library.Log.For<TidyFixes>(),
        analysisOn: () => false, gathersAlbums: true);

    [Test]
    public async Task AnEditOfTheOwnerAfterAFixOfTheNamesKeepsTheTrackOutOfTheAlbum()
    {
        AlbumRig.Added[] files = [await _rig.AddAsync("Mess/a.mp3", Four[0], title: "rec song A (Official Video)"), await _rig.AddAsync("Mess/b.mp3", Four[1]), await _rig.AddAsync("Mess/c.mp3", Four[2])];
        Assert.That(await Names().TidyAsync(files[0].File, AlbumRig.Intent, default), Is.EqualTo(TidyStep.Fixed));
        await RenameAsync(files[0], "My own name");
        var (path, tags) = (_rig.PathOf(files[0]), _rig.TagsOf(files[0]).Digest());

        Assert.That(await _rig.PassAsync(), Is.EqualTo(1));

        Assert.That((_rig.PathOf(files[0]), _rig.TagsOf(files[0]).Digest()), Is.EqualTo((path, tags)));
        Assert.That(new[] { files[1], files[2] }.Select(_rig.Relative), Has.All.StartsWith(Folder));
    }

    // An edit of the name moves the file; the other two leave it where the plan expects it, and only the decision itself tells.
    [TestCase("name")]
    [TestCase("genre")]
    [TestCase("keep")]
    public async Task AnEditOfTheOwnerEndsTheGatheringTheyChoseBefore(string decision)
    {
        _rig.Knows("twice", "Twice", AlbumRig.Artist, ("short", "2001", [AlbumRig.Songs(3, "two")]), ("long", "2005", [AlbumRig.Songs(5, "two")]));
        var songs = AlbumRig.Songs(5, "two");
        AlbumRig.Added[] files = [await _rig.AddAsync("Mess/a.mp3", songs[0]), await _rig.AddAsync("Mess/b.mp3", songs[1])];
        await _rig.PassAsync();
        _rig.Rig.Playing.Play(files[0].Track);
        Assert.That(await _rig.Albums.ChooseAsync(_rig.ChangeId("offer"), new AlbumEdition("long", "Twice", 2005, "US", 1, 5, 2, "twice")), Is.EqualTo(AlbumGatherResult.Waiting));

        var title = _rig.TagsOf(files[1]).Title;
        if (decision == "name")
        {
            await RenameAsync(files[1], title = "My own name");
        }
        else if (decision == "genre")
        {
            var form = (await Editor().ReadAsync(files[1].Track))!;
            await Editor().SaveTrackAsync(files[1].Track, form.Tags with { Genre = "Polka" }, form.Tags);
        }
        else
        {
            await Names().KeepAsync(files[1].File);
        }

        var paths = files.Select(_rig.PathOf).ToList();
        _rig.Rig.Playing.Release();
        await _rig.Albums.RunPlannedAsync(ownerOnly: true, null, default);

        Assert.That(files.Select(_rig.PathOf), Is.EqualTo(paths));
        Assert.That((_rig.TagsOf(files[1]).Title, _rig.TagsOf(files[1]).Album), Is.EqualTo((title, (string?)null)));
    }

    [Test]
    public async Task LeaveItAsItIsDuringTheCopiesStopsTheSwitch()
    {
        var files = await ScatterAsync();
        _rig.Rig.Files.CopyHook = () => Names().KeepAsync(files[0].File).GetAwaiter().GetResult();

        Assert.That(await _rig.PassAsync(), Is.Zero);

        Assert.That(files.Select(_rig.PathOf), Is.EqualTo(files.Select(f => f.Path)));
        Assert.That(_rig.Disk(), Has.Count.EqualTo(2), "no copy is left");
    }

    [Test]
    public async Task TheWorkThatLosesItsMomentWhileTheCopiesAreMadeChangesNothing()
    {
        var files = await ScatterAsync();
        var copies = 0;
        _rig.Rig.Files.CopyHook = () => copies++;
        foreach (var (id, _) in await _rig.Albums.DueAsync(default))
        {
            await _rig.Albums.CheckAsync(id, AlbumRig.Intent, () => copies < 2, default);
        }

        Assert.That(copies, Is.EqualTo(2));
        Assert.That(files.Select(_rig.PathOf), Is.EqualTo(files.Select(f => f.Path)));
        Assert.That(_rig.Disk(), Has.Count.EqualTo(2));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task AFileThePlayerOpensAfterTheLastCheckStaysUntilItIsClosed(bool inPlace)
    {
        var files = inPlace ? await InPlaceAsync() : await ScatterAsync();
        var open = files[0].Path;
        var sha = Sha(open);
        var closed = false;

        // The library names the new files already, and the old ones are still there.
        _rig.Library.Events.Changed += (_, _) => Open(Directory.Exists(Path.GetDirectoryName(open)) && _rig.Library.Count("SELECT count(*) FROM album_change WHERE state = 'switched'") == 1 && !closed);

        void Open(bool now)
        {
            if (now)
            {
                _rig.Rig.Leases.Hold(null, open);
            }
        }

        Assert.That(await _rig.PassAsync(), Is.Zero, "the album is not done yet");
        Assert.That(Sha(open), Is.EqualTo(sha), "the player has it open");
        Assert.That(await _rig.SharedAsync(), Is.Empty);

        closed = true;
        _rig.Rig.Leases.Clear();
        await _rig.Albums.RunPlannedAsync(ownerOnly: true, null, default);

        Assert.That(_rig.Disk(), Is.EqualTo(Places));
        AssertTheLibrarySaysWhatIsOnTheDisk(files);
        Assert.That(_rig.Library.Count("SELECT count(*) FROM album_change WHERE state = 'done'"), Is.EqualTo(1));
    }

    [Test]
    public async Task TheRecoveryDoesNotTakeAFileAPeerReceives()
    {
        var files = await ScatterAsync();
        _rig.Build(FileRewriter.CrashAlbumSwitched);
        Assert.ThrowsAsync<SimulatedCrash>(_rig.PassAsync);
        _rig.Build();
        _rig.Rig.Uploads.Paths.Add(files[0].Path);

        Assert.That(await _rig.Rig.Rewriter.RecoverAsync(default), Is.False);
        Assert.That(File.Exists(files[0].Path), "the peer reads it");

        _rig.Rig.Uploads.Paths.Clear();
        Assert.That(await _rig.Rig.Rewriter.RecoverAsync(default), Is.True);
        Assert.That(_rig.Disk(), Is.EqualTo(Places));
    }

    [Test]
    public async Task ATrackIsDeletedForGoodOnlyAfterTheMoveOfItsAlbumEnded()
    {
        var files = await ScatterAsync();
        _rig.Build(FileRewriter.CrashAlbumSwitched);
        Assert.ThrowsAsync<SimulatedCrash>(_rig.PassAsync);
        _rig.Build();
        await _rig.Library.Commands.TrashTracksAsync([files[0].Track]);

        await _rig.Library.Purger.PurgeNowAsync([files[0].Track]);
        Assert.That(_rig.Library.Count("SELECT count(*) FROM track_file"), Is.EqualTo(2), "the files are not in order yet");
        await _rig.Rig.Rewriter.RecoverAsync(default);
        await _rig.Library.Purger.PurgeNowAsync([files[0].Track]);
        await _rig.Library.ScanAsync();

        Assert.That(_rig.Disk(), Is.EqualTo(Places.Skip(1)));
        Assert.That(_rig.Library.Count("SELECT count(*) FROM track WHERE state = 'active'"), Is.EqualTo(1));
    }

    [Test]
    public async Task AFileTakesThePlaceAnotherOfItsAlbumLeavesInOtherLetters()
    {
        AlbumRig.Added[] files = [await _rig.AddAsync(Folder + "02 - Rec Song B.mp3", Four[0]), await _rig.AddAsync("Mess/b.mp3", Four[1])];
        await _rig.ImportedTogetherAsync(files);

        Assert.That(await _rig.PassAsync(), Is.EqualTo(1));

        Assert.That(files.Select(_rig.Relative), Is.EqualTo(Places));
        Assert.That(_rig.Disk(), Is.EqualTo(Places));
    }

    [Test]
    public async Task AnAlbumInTheMiddleOfItsSwitchIsNotShared()
    {
        await ScatterAsync();
        _rig.Build(FileRewriter.CrashAlbumSwitched);
        Assert.ThrowsAsync<SimulatedCrash>(_rig.PassAsync);
        _rig.Build();
        Assert.That(await _rig.SharedAsync(), Is.Empty, "a start of the sharing before the recovery");

        await _rig.Rig.Rewriter.RecoverAsync(default);

        Assert.That(await _rig.SharedAsync(), Is.EqualTo(Places));
    }

    [Test]
    public async Task UndoAsksTheStorageWhetherAFormerPlaceIsTaken()
    {
        var files = await ScatterAsync();
        await _rig.PassAsync();

        // Only the document provider of the folder shows the file that came there.
        _rig.Rig.Files.ProviderOnly.Add(files[0].Path);

        Assert.That(await _rig.Albums.UndoAsync(_rig.ChangeId()), Is.EqualTo(TidyUndoResult.Changed));
        Assert.That(_rig.Disk(), Is.EqualTo(Places));
    }

    [Test]
    public async Task AnImportLookedAtWithoutMusicBrainzIsLookedAtAgainWithIt()
    {
        var files = await ScatterAsync();
        _rig.Rig.Services.SetEnabled(OutboundProvider.MusicBrainz, false);
        Assert.That(await _rig.PassAsync(), Is.Zero);
        Assert.That(await _rig.Albums.DueAsync(default), Is.Empty, "nothing more to do without it");

        _rig.Rig.Services.SetEnabled(OutboundProvider.MusicBrainz, true);

        Assert.That(await _rig.PassAsync(), Is.EqualTo(1));
        Assert.That(files.Select(_rig.Relative), Is.EqualTo(Places));
    }

    [Test]
    public async Task RecordingsOnlyTheTagsNameAreOfferedAndAContradictedOneIsNot()
    {
        AlbumRig.Added[] files = [await _rig.AddAsync("Mess/a.mp3", Four[0], recognized: false), await _rig.AddAsync("Mess/b.mp3", Four[1], recognized: false), await _rig.AddAsync("Mess/c.mp3", Four[2], recognized: false)];
        await _rig.Library.Writer.ExecuteAsync(c =>
        {
            foreach (var (file, song) in files.Zip(Four))
            {
                c.Execute("UPDATE recording SET mbid = @m WHERE id = (SELECT recording_id FROM track WHERE id = @t)", ("@m", song.Recording), ("@t", file.Track));
            }

            c.Execute("UPDATE file_analysis SET acoustid_state = 'other_recording', acoustid_recording_mbid = 'somewhere' WHERE file_id = @f", ("@f", files[2].File));
        });

        Assert.That(await _rig.PassAsync(), Is.Zero);

        Assert.That(files.Select(_rig.PathOf), Is.EqualTo(files.Select(f => f.Path)));
        Assert.That(_rig.Library.Read(c => c.Query("SELECT m.file_id FROM album_change g JOIN album_change_member m ON m.change_id = g.id WHERE g.state = 'offer' ORDER BY 1", r => r.GetInt64(0))),
            Is.EqualTo(files.Take(2).Select(f => f.File)));
    }

    // The name of a copy is in the journal, the copy is not there yet, and the process dies; or it dies in the middle of the copy.
    [TestCase(false)]
    [TestCase(true)]
    public async Task ARestartRemovesOnlyTheCopyTheJournalNames(bool half)
    {
        var files = await ScatterAsync();
        if (half)
        {
            _rig.Rig.Files.CrashCopyTo = to => to.EndsWith(".pocketmusic.album", StringComparison.Ordinal) && to.StartsWith(_rig.Library.LibraryRoot, StringComparison.Ordinal);
        }
        else
        {
            _rig.Build(FileRewriter.CrashAlbumPlanned);
        }

        Assert.ThrowsAsync<SimulatedCrash>(_rig.PassAsync);
        var part = _rig.Library.Read(c => c.Scalar<string>("SELECT part_path FROM album_change_member WHERE part_path IS NOT NULL"))!;
        if (!half)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(part)!);
            File.WriteAllText(part, "the only copy of somebody");
        }

        _rig.Rig.Files.CrashCopyTo = null;
        _rig.Build();
        Assert.That(await _rig.Rig.Rewriter.RecoverAsync(default), Is.True);

        Assert.That(File.Exists(part), "half a copy cannot be told from a file of somebody else");
        Assert.That(half || File.ReadAllText(part) == "the only copy of somebody");
        Assert.That(files.Select(f => File.Exists(f.Path)), Is.All.True);
        Assert.That(_rig.Disk(), Has.Count.EqualTo(3));
        Assert.That(Stages(), Is.Empty, "nothing is left in the private folder");
    }

    private string[] Stages() => Directory.Exists(Path.Combine(_rig.Library.Root, "album-pictures", "copies")) ? Directory.GetFiles(Path.Combine(_rig.Library.Root, "album-pictures", "copies")) : [];

    // After the switch another program took the place of the first track, and its old file is gone too: whose file that is only the scanner can tell.
    [TestCase("audio")]
    [TestCase("text")]
    [TestCase("gone")]
    public async Task AnAlbumIsDoneAndSharedOnlyWhenTheLibraryKnowsTheFileAnotherProgramPutThere(string what)
    {
        var files = await ScatterAsync();
        _rig.Build(FileRewriter.CrashAlbumSwitched);
        Assert.ThrowsAsync<SimulatedCrash>(_rig.PassAsync);
        File.Delete(files[0].Path);
        File.Delete(Place(0));
        if (what == "audio")
        {
            File.Copy(AudioFiles("foreign.mp3"), Place(0));
        }
        else if (what == "text")
        {
            File.WriteAllText(Place(0), "no music at all");
        }

        var foreign = File.Exists(Place(0)) ? Sha(Place(0)) : null;
        _rig.Build();

        string? Playable(AlbumRig.Added file) => _rig.Library.Read(c => c.Scalar<string>("SELECT path FROM v_track_playable_file WHERE track_id = @t", ("@t", file.Track)));

        Assert.That(await _rig.Rig.Rewriter.RecoverAsync(default), Is.False);
        Assert.That(_rig.Library.Count("SELECT count(*) FROM album_change WHERE state = 'done'"), Is.Zero);
        Assert.That(await _rig.SharedAsync(), Is.Empty, "a file nobody looked at is shared under no name");
        Assert.That((Playable(files[0]), Playable(files[1])), Is.EqualTo(((string?)null, Place(1))), "and is not played as the track");
        Assert.That(await _rig.Rig.Rewriter.RecoverAsync(default), Is.True, "the track is reported as missing, and the album is done without it");
        Assert.That(Playable(files[0]), Is.Null);
        Assert.That(await _rig.SharedAsync(), Is.EqualTo(Places[1..]));

        await _rig.Library.ScanAsync();
        Assert.That(await _rig.Rig.Rewriter.RecoverAsync(default), Is.True);
        Assert.That(Playable(files[0]), Is.Null, "other audio is a track of its own");

        Assert.That(_rig.Library.Count("SELECT count(*) FROM album_change WHERE state = 'done'"), Is.EqualTo(1));
        Assert.That(File.Exists(Place(0)) ? Sha(Place(0)) : null, Is.EqualTo(foreign));
        AssertTheLibrarySaysWhatIsOnTheDisk(files.Skip(1));
        Assert.That(await _rig.SharedAsync(), Is.EqualTo(what == "audio" ? Places : Places[1..]));
    }

    // Another program puts its file at the very name of a copy while the copy is being checked.
    [Test]
    public async Task AFileThatTookTheNameOfACopyIsNotDeletedWithTheFailedCopy()
    {
        await ScatterAsync();
        var taken = default(string);
        _rig.Rig.Files.CopyHook = () =>
        {
            if (taken is null && _rig.Disk().FirstOrDefault(p => p.EndsWith(".pocketmusic.album", StringComparison.Ordinal)) is { } part)
            {
                taken = _rig.Library.Lib(part.Split('/'));
                File.WriteAllText(taken, "the only copy of somebody");
            }
        };

        Assert.That(await _rig.PassAsync(), Is.Zero);
        _rig.Build();
        await _rig.Rig.Rewriter.RecoverAsync(default);

        Assert.That(File.ReadAllText(taken!), Is.EqualTo("the only copy of somebody"));
    }

    [Test]
    public async Task AnUndoWhoseOldFilesAreHeldIsBusyUntilItIsFinished()
    {
        var files = await ScatterAsync();
        await _rig.PassAsync();
        var held = true;
        _rig.Library.Events.Changed += (_, _) =>
        {
            if (held && _rig.Library.Count("SELECT count(*) FROM album_change WHERE state = 'switched'") == 1)
            {
                _rig.Rig.Leases.Hold(null, Place(0));
            }
        };

        var change = _rig.ChangeId();
        Assert.That(await _rig.Albums.UndoAsync(change), Is.EqualTo(TidyUndoResult.Busy));
        Assert.That(File.Exists(Place(0)), "the player has it open");
        Assert.That(await _rig.Albums.UndoAsync(change), Is.EqualTo(TidyUndoResult.Busy));

        held = false;
        _rig.Rig.Leases.Clear();
        Assert.That(await _rig.Albums.UndoAsync(change), Is.EqualTo(TidyUndoResult.Restored));
        Assert.That(_rig.Disk(), Is.EqualTo(new[] { "Mess/a.mp3", "Mess/b.mp3" }));
        Assert.That(files.Select(_rig.PathOf), Is.EqualTo(files.Select(f => f.Path)));
    }

    [Test]
    public async Task OtherBytesOfTheSameSizeAndTimeStopTheSwitch()
    {
        var files = await ScatterAsync();
        var copies = 0;
        var changed = string.Empty;
        _rig.Rig.Files.CopyHook = () =>
        {
            // Two copies of each of the two files: the last is being made.
            if (++copies == 4)
            {
                var time = File.GetLastWriteTimeUtc(files[0].Path);
                var bytes = File.ReadAllBytes(files[0].Path);
                bytes[^200] ^= 0xFF;
                File.WriteAllBytes(files[0].Path, bytes);
                File.SetLastWriteTimeUtc(files[0].Path, time);
                changed = Sha(files[0].Path);
            }
        };

        Assert.That(await _rig.PassAsync(), Is.Zero);

        Assert.That(copies, Is.EqualTo(4));
        Assert.That(Sha(files[0].Path), Is.EqualTo(changed));
        Assert.That(_rig.Disk(), Is.EqualTo(new[] { Places[0], "Mess/a.mp3", "Mess/b.mp3" }.Order()), "the copy of the bytes that are nowhere else any more stays, in its new place");

        await _rig.Library.ScanAsync();

        Assert.That(files.Select(_rig.PathOf), Is.EqualTo(new[] { Place(0), files[1].Path }), "the track follows its sound, and the file that came is another one");
    }

    // Music begins, or the app comes to the screen, after the first copy took its place, and after the last one did.
    [TestCase(true, 1)]
    [TestCase(true, 2)]
    [TestCase(false, 1)]
    [TestCase(false, 2)]
    public async Task TheSwitchDoesNotHappenWhenTheMomentEndsRightBeforeIt(bool player, int moves)
    {
        var files = await ScatterAsync();
        var begun = false;
        _rig.Rig.Files.AfterMove = (_, _) =>
        {
            if (--moves != 0)
            {
                return;
            }

            begun = true;
            if (player)
            {
                _rig.Rig.Leases.Hold(files[0].Path, null);
            }
        };

        foreach (var (id, _) in await _rig.Albums.DueAsync(default))
        {
            Assert.That(await _rig.Albums.CheckAsync(id, AlbumRig.Intent, () => player || !begun, default), Is.Zero);
        }

        Assert.That(begun);
        Assert.That(files.Select(_rig.PathOf), Is.EqualTo(files.Select(f => f.Path)));
        Assert.That(_rig.Disk(), Is.EqualTo(new[] { "Mess/a.mp3", "Mess/b.mp3" }));
    }

    // Each track has the place of the other: whoever asks the library for a path meanwhile must get the sound of that track.
    [Test]
    public async Task APathOfTheLibraryNeverLeadsToTheSoundOfAnotherTrack()
    {
        AlbumRig.Added[] files = [await _rig.AddAsync(Places[1], Four[0]), await _rig.AddAsync(Places[0], Four[1])];
        var looks = 0;
        var held = default(string);
        _rig.Library.Events.Changed += (_, _) =>
        {
            if (_rig.Library.Count("SELECT count(*) FROM album_change WHERE state = 'switched'") == 1)
            {
                looks++;
                AssertTheLibrarySaysWhatIsOnTheDisk(files);
                if (looks == 1)
                {
                    _rig.Rig.Leases.Hold(held = _rig.PathOf(files[0]), null);
                }
            }
        };

        Assert.That(await _rig.PassAsync(), Is.Zero, "the player has one of the copies open");
        Assert.That(looks, Is.GreaterThan(0));
        Assert.That((File.Exists(held), _rig.PathOf(files[0])), Is.EqualTo((true, held)));
        AssertTheLibrarySaysWhatIsOnTheDisk(files);
        await _rig.Library.ScanAsync();
        Assert.That(_rig.Library.Count("SELECT count(*) FROM file WHERE publish_state <> 'published'"), Is.Zero, "the scanner leaves it alone");

        _rig.Rig.Leases.Clear();
        await _rig.Albums.RunPlannedAsync(ownerOnly: false, null, default);

        Assert.That(files.Select(_rig.Relative), Is.EqualTo(Places));
        Assert.That(_rig.Disk(), Is.EqualTo(Places));
        AssertTheLibrarySaysWhatIsOnTheDisk(files);
    }
}
