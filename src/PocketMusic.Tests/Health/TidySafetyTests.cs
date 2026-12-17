using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Library.Import;
using PocketMusic.Core.Metadata.CoverArt;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Core.Platform;
using PocketMusic.Tests.DataSafety;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Metadata;

namespace PocketMusic.Tests.Health;

/// <summary>
/// The files of the owner while names and covers are tidied one by one: what other programs, the player, the peers and the owner do meanwhile.
/// </summary>
public sealed class TidySafetyTests
{
    private AlbumRig _rig = null!;

    [SetUp]
    public async Task SetUp() => _rig = await AlbumRig.CreateAsync();

    [TearDown]
    public async Task TearDown() => await _rig.DisposeAsync();

    private FileRewriter Rewriter => _rig.Rig.Rewriter;

    private TidyFixes Fixes(bool musicBrainz = false) => new(_rig.Library.Writer, Rewriter, _rig.Library.Tags, _rig.Rig.Services, _rig.Library.Time, _rig.Library.Log.For<TidyFixes>(),
        musicBrainz ? _rig.Rig.Client : null, analysisOn: () => false);

    private Task<TidyStep> TidyAsync(AlbumRig.Added file, Func<bool>? mayGoOn = null) => Fixes().TidyAsync(file.File, AlbumRig.Intent, default, mayGoOn);

    private Task<AlbumRig.Added> UntidyAsync(string title = "Song (Official Video)", string? album = null, string name = "Music/a.mp3") =>
        _rig.AddAsync(name, new AlbumRig.Song("rec", "Song"), album, recognized: false, title: title);

    private string Tidy => _rig.Library.Lib("Music", "Song.mp3");

    private string? WriteOf(AlbumRig.Added file) => _rig.Library.Read(c => c.Scalar<string>("SELECT write_state FROM enrichment_item WHERE file_id = @f", ("@f", file.File)));

    private string Sha(string path) => new LocalFileSystem().ComputeSha256(path);

    private OwnerTagEditor Editor() => new(_rig.Library.Writer, Rewriter, _rig.Library.Tags, _rig.Rig.Files, _rig.Library.Storage,
        Path.Combine(_rig.Library.Root, "owner-covers"), _rig.Library.Time, _rig.Library.Log.For<OwnerTagEditor>());

    [TestCase(true)]
    [TestCase(false)]
    public async Task AFixThatWaitedIsNotForTheFileASyncClientPutThere(bool hashKnown)
    {
        var file = await UntidyAsync();
        if (!hashKnown)
        {
            await _rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE file SET sha256 = NULL"));
        }

        _rig.Rig.Uploads.Paths.Add(file.Path);
        Assert.That(await TidyAsync(file), Is.EqualTo(TidyStep.Fixed));
        File.Copy(AudioFiles.Tagged(Path.Combine(_rig.Library.Root, "other.mp3"), "Another song", "Somebody"), file.Path, overwrite: true);
        var foreign = Sha(file.Path);

        _rig.Rig.Uploads.Paths.Clear();
        await Rewriter.RunWaitingAsync(default, () => true);

        Assert.That(_rig.Disk(), Is.EqualTo(new[] { "Music/a.mp3" }));
        Assert.That(Sha(file.Path), Is.EqualTo(foreign));
        Assert.That(WriteOf(file), Is.Null);
        Assert.That(await Fixes().UndoAsync(file.File), Is.EqualTo(TidyUndoResult.Failed), "there is nothing of it to take back");
    }

    [Test]
    public async Task AFixThatDoesNotSayWhichBytesItIsForIsNotWritten()
    {
        var file = await UntidyAsync();
        var before = Sha(file.Path);
        await TidyAsync(file, () => false);
        Assert.That(WriteOf(file), Is.EqualTo("pending"));
        await _rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE enrichment_item SET write_source = NULL"));

        await Rewriter.RunWaitingAsync(default, () => true);

        Assert.That((Sha(file.Path), _rig.PathOf(file), WriteOf(file)), Is.EqualTo((before, file.Path, (string?)null)));
    }

    // The fix still waits when the owner edits the file: their words go into it in any case, the fix only into the bytes it was decided from.
    [TestCase(false)]
    [TestCase(true)]
    public async Task TheWordsOfTheOwnerGoIntoTheFileWithOrWithoutTheWaitingFix(bool another)
    {
        var file = await UntidyAsync();
        await TidyAsync(file, () => false);
        if (another)
        {
            File.Copy(AudioFiles.Tagged(Path.Combine(_rig.Library.Root, "other.mp3"), "Another song (Official Video)", "Somebody"), file.Path, overwrite: true);
        }

        var form = (await Editor().ReadAsync(file.Track))!;
        await Editor().SaveTrackAsync(file.Track, form.Tags with { Genre = "Rock" }, form.Tags);

        var tags = _rig.TagsOf(file);
        Assert.That((tags.Title, tags.Genres.Single(), WriteOf(file)), Is.EqualTo((another ? "Another song (Official Video)" : "Song", "Rock", (string?)null)));
    }

    [Test]
    public async Task AFileWithANameLikeACopyIsNotTouched()
    {
        var file = await UntidyAsync();
        var alike = _rig.Library.Lib("Music", ".Song.mp3.pocketmusic.rewrite");
        File.WriteAllText(alike, "somebody's");

        Assert.That(await TidyAsync(file), Is.EqualTo(TidyStep.Fixed));

        Assert.That(_rig.PathOf(file), Is.EqualTo(Tidy));
        Assert.That(File.ReadAllText(alike), Is.EqualTo("somebody's"));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task ANumberSetAfterTheFixIsNotTakenBackWithIt(bool inTheApp)
    {
        var file = await UntidyAsync("01 - Song", "Album", "Music/01 - Song.mp3");
        Assert.That(await TidyAsync(file), Is.EqualTo(TidyStep.Fixed));
        Assert.That(_rig.TagsOf(file).TrackNumber, Is.EqualTo(1));
        if (inTheApp)
        {
            var form = (await Editor().ReadAsync(file.Track))!;
            await Editor().SaveTrackAsync(file.Track, form.Tags with { TrackNumber = 7 }, form.Tags);
        }
        else
        {
            new ATL.Track(_rig.PathOf(file)) { TrackNumber = 7 }.Save();
        }

        Assert.That(await Fixes().UndoAsync(file.File), Is.EqualTo(TidyUndoResult.Changed));
        Assert.That((_rig.TagsOf(file).TrackNumber, _rig.TagsOf(file).Title), Is.EqualTo(((int?)7, "Song")));
    }

    [Test]
    public async Task UndoIsDoneOnlyWhenTheFileHasItsFormerNameToo()
    {
        var file = await UntidyAsync();
        await TidyAsync(file);
        File.WriteAllText(file.Path, "came later");

        Assert.That(await Fixes().UndoAsync(file.File), Is.EqualTo(TidyUndoResult.Busy));
        Assert.That(File.ReadAllText(file.Path), Is.EqualTo("came later"));

        File.Delete(file.Path);
        Assert.That(await Fixes().UndoAsync(file.File), Is.EqualTo(TidyUndoResult.Restored));
        Assert.That((_rig.PathOf(file), _rig.TagsOf(file).Title), Is.EqualTo((file.Path, "Song (Official Video)")));
    }

    [Test]
    public async Task AFileThePlayerOpensAfterTheLastCheckGoesWhenItIsClosed()
    {
        var file = await UntidyAsync();
        _rig.Rig.Files.AfterMove = (_, _) => _rig.Rig.Leases.Hold(null, file.Path);

        await TidyAsync(file);
        Assert.That(File.Exists(file.Path), "the player has it open");
        Assert.That(WriteOf(file), Is.EqualTo("swapped"));
        Assert.That(await _rig.SharedAsync(), Is.Empty, "half moved files are not shared");

        _rig.Rig.Leases.Clear();
        await Rewriter.RunWaitingAsync(default);

        Assert.That(_rig.Disk(), Is.EqualTo(new[] { "Music/Song.mp3" }));
        Assert.That(WriteOf(file), Is.Null);
    }

    [Test]
    public async Task TheRecoveryDoesNotTakeAFileAPeerReceives()
    {
        var file = await UntidyAsync();
        _rig.Build(FileRewriter.CrashRenamed);
        Assert.ThrowsAsync<SimulatedCrash>(() => TidyAsync(file));
        _rig.Build();
        _rig.Rig.Uploads.Paths.Add(file.Path);

        Assert.That(await Rewriter.RecoverAsync(default), Is.False);
        Assert.That(File.Exists(file.Path), "the peer reads it");

        _rig.Rig.Uploads.Paths.Clear();
        Assert.That(await Rewriter.RecoverAsync(default), Is.True);
        Assert.That(_rig.Disk(), Is.EqualTo(new[] { "Music/Song.mp3" }));
    }

    [Test]
    public async Task AnAutomaticWriteWaitsForTheWorkItBelongsTo()
    {
        var file = await UntidyAsync();
        var copies = 0;
        _rig.Rig.Files.CopyHook = () => copies++;

        Assert.That(await TidyAsync(file, () => copies < 2), Is.EqualTo(TidyStep.Fixed));
        Assert.That((copies, _rig.PathOf(file), WriteOf(file)), Is.EqualTo((2, file.Path, "pending")), "the moment was over once the copy was ready");
        Assert.That(_rig.Disk(), Has.Count.EqualTo(1));

        await Rewriter.RunWaitingAsync(default);
        Assert.That(_rig.PathOf(file), Is.EqualTo(file.Path), "the end of a track or of a transfer is no permission");

        await Rewriter.RunWaitingAsync(default, () => true);
        Assert.That(_rig.PathOf(file), Is.EqualTo(Tidy));
    }

    [Test]
    public async Task AFixOfTheOwnerDoesNotWaitForThatWork()
    {
        var file = await UntidyAsync("05 - Song");
        _rig.Rig.Uploads.Paths.Add(file.Path);
        Assert.That((await Fixes().FixAsync([file.File])).Fixed, Is.EqualTo(1));

        _rig.Rig.Uploads.Paths.Clear();
        await Rewriter.RunWaitingAsync(default);

        Assert.That(_rig.PathOf(file), Is.EqualTo(Tidy));
    }

    [Test]
    public async Task NamesTheOwnerKeepsAreNotReplacedByALookupThatWasOnItsWay()
    {
        var file = await UntidyAsync();
        await _rig.Library.Writer.ExecuteAsync(c => c.Execute("INSERT OR REPLACE INTO enrichment_item (file_id, outcome, created_at, updated_at) VALUES (@f, 'pending', 0, 0)", ("@f", file.File)));
        var edit = new TagEdit { Title = "Another name", Artist = "Another artist" };
        await Fixes().KeepAsync(file.File);

        Assert.That(await Rewriter.PlanAsync(file.File, edit, null, default, automatic: true), Is.EqualTo(FileRewriter.ApplyResult.Superseded));
        Assert.That((_rig.TagsOf(file).Title, WriteOf(file)), Is.EqualTo(("Song (Official Video)", (string?)null)));

        // «Искать снова» is a new word of the owner.
        await _rig.Rig.Store.RequeueFileAsync(file.File);
        Assert.That(await Rewriter.PlanAsync(file.File, edit, null, default, automatic: true), Is.EqualTo(FileRewriter.ApplyResult.Write));
    }

    [TestCase("a long name of a song (Remastered 2011) (Official Video)", TidyStep.Fixed, "A Long Name of a Song (Remastered 2011)")]
    [TestCase("a long name of a song Live (Official Video)", TidyStep.Offered, "a long name of a song Live (Official Video)")]
    public async Task TheFingerprintDoesNotTakeTheVersionOutOfATitle(string title, TidyStep step, string expected)
    {
        _rig.Knows("group", "Album", AlbumRig.Artist, ("edition", "2008", [[new AlbumRig.Song("rec", "A Long Name of a Song")]]));
        var file = await _rig.AddAsync("Music/a.mp3", new AlbumRig.Song("rec", "A Long Name of a Song"), title: title);

        Assert.That(await Fixes(musicBrainz: true).TidyAsync(file.File, AlbumRig.Intent, default), Is.EqualTo(step));

        Assert.That(_rig.TagsOf(file).Title, Is.EqualTo(expected));
    }

    // The name of the copy is in the journal, the copy is not there yet, and the process dies; or it dies in the middle of the copy.
    [TestCase(false)]
    [TestCase(true)]
    public async Task ARestartRemovesOnlyTheCopyTheJournalNames(bool half)
    {
        var file = await UntidyAsync();
        if (half)
        {
            _rig.Rig.Files.CrashCopyTo = to => to.StartsWith(_rig.Library.LibraryRoot, StringComparison.Ordinal);
        }
        else
        {
            _rig.Build(FileRewriter.CrashPlanned);
        }

        Assert.ThrowsAsync<SimulatedCrash>(() => TidyAsync(file));
        var part = _rig.Library.Read(c => c.Scalar<string>("SELECT write_part FROM enrichment_item WHERE write_part IS NOT NULL"))!;
        if (!half)
        {
            File.WriteAllText(part, "the only copy of somebody");
        }

        _rig.Rig.Files.CrashCopyTo = null;
        _rig.Build();
        Assert.That(await Rewriter.RecoverAsync(default), Is.True);

        Assert.That(File.Exists(part), "half a copy cannot be told from a file of somebody else");
        Assert.That(half || File.ReadAllText(part) == "the only copy of somebody");
        Assert.That(_rig.Disk(), Has.Count.EqualTo(2));
        Assert.That(Directory.GetFiles(Path.Combine(_rig.Library.Root, "album-pictures", "copies")), Is.Empty);
    }

    // Another program puts its file at the very name of the copy while the copy is being checked.
    [Test]
    public async Task AFileThatTookTheNameOfTheCopyIsNotDeletedWithTheFailedCopy()
    {
        var file = await UntidyAsync();
        var taken = default(string);
        _rig.Rig.Files.CopyHook = () =>
        {
            if (taken is null && _rig.Disk().FirstOrDefault(p => p.EndsWith(".pocketmusic.rewrite", StringComparison.Ordinal)) is { } part)
            {
                taken = _rig.Library.Lib(part.Split('/'));
                File.WriteAllText(taken, "the only copy of somebody");
            }
        };

        await TidyAsync(file);
        _rig.Build();
        await Rewriter.RecoverAsync(default);

        Assert.That(File.ReadAllText(taken!), Is.EqualTo("the only copy of somebody"));
        Assert.That(File.Exists(file.Path));
    }

    [Test]
    public async Task OtherBytesOfTheSameSizeAndTimeStopTheMove([Values] bool stopped)
    {
        var file = await UntidyAsync();
        var copies = 0;
        var came = string.Empty;
        _rig.Rig.Files.CopyHook = () =>
        {
            if (++copies == 2)
            {
                var time = File.GetLastWriteTimeUtc(file.Path);
                var bytes = File.ReadAllBytes(file.Path);
                bytes[^200] ^= 0xFF;
                File.WriteAllBytes(file.Path, bytes);
                File.SetLastWriteTimeUtc(file.Path, time);
                came = new LocalFileSystem().ComputeSha256(file.Path);
            }
        };

        await TidyAsync(file, () => !stopped || copies < 2);
        if (stopped)
        {
            // The work had to stop right then: the copy is not thrown away, and the next run puts it in order.
            await Rewriter.RunWaitingAsync(default, () => true);
        }

        Assert.That((copies, _rig.PathOf(file)), Is.EqualTo((2, _rig.Library.Lib("Music", "Song.mp3"))), "the track keeps its sound: the copy is all there is of it");
        Assert.That(_rig.Disk(), Is.EqualTo(new[] { "Music/Song.mp3", "Music/a.mp3" }), "what came stays where it is");
        Assert.That(new LocalFileSystem().ComputeSha256(file.Path), Is.EqualTo(came));
    }

    // «Оставить как есть» is pressed on the offer while the pass already writes the fix it found.
    [Test]
    public async Task LeaveItAsItIsDuringTheCopyStopsTheWriteAndTakesTheFixBack()
    {
        var file = await UntidyAsync();
        var before = Sha(file.Path);
        var keep = Task.CompletedTask;
        var moved = false;
        _rig.Rig.Files.AfterMove = (_, _) => moved = true;
        _rig.Rig.Files.CopyHook = () =>
        {
            if (keep == Task.CompletedTask)
            {
                keep = Task.Run(() => Fixes().KeepAsync(file.File));
                Assert.That(() => StateOf(file), Is.EqualTo("kept").After(5000, 10));
            }
        };

        await TidyAsync(file);
        await keep;

        Assert.That(moved, Is.False, "the fix did not get into the file even for a moment");
        Assert.That((Sha(file.Path), _rig.PathOf(file), StateOf(file), WriteOf(file)), Is.EqualTo((before, file.Path, "kept", (string?)null)));
        Assert.That(TitleOf(file), Is.EqualTo("Song (Official Video)"), "the library shows the file as it is");
        Assert.That(_rig.Disk(), Has.Count.EqualTo(1));
    }

    [Test]
    public async Task LeaveItAsItIsAfterTheFixTakesItBack()
    {
        var file = await UntidyAsync();
        await TidyAsync(file);
        Assert.That(_rig.PathOf(file), Is.EqualTo(Tidy));

        await Fixes().KeepAsync(file.File);

        Assert.That((_rig.PathOf(file), _rig.TagsOf(file).Title, TitleOf(file), StateOf(file)),
            Is.EqualTo((file.Path, "Song (Official Video)", "Song (Official Video)", "kept")));
    }

    private string? StateOf(AlbumRig.Added file) => _rig.Library.Read(c => c.Scalar<string>("SELECT state FROM tidy_name WHERE file_id = @f", ("@f", file.File)));

    private string? TitleOf(AlbumRig.Added file) => _rig.Library.Read(c => c.Scalar<string>(
        "SELECT r.title FROM track t JOIN recording r ON r.id = t.recording_id WHERE t.id = @t", ("@t", file.Track)));

    [Test]
    public async Task AnUndoThatTheStorageRefusesForGoodIsNotReportedAsDone()
    {
        var file = await UntidyAsync();
        await TidyAsync(file);
        _rig.Rig.Files.CopyFailure = new IOException("no space");
        Assert.That(await Fixes().UndoAsync(file.File), Is.EqualTo(TidyUndoResult.Busy));
        await _rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE enrichment_item SET write_failures = 4"));

        Assert.That(await Fixes().UndoAsync(file.File), Is.EqualTo(TidyUndoResult.Failed), "the last try failed and the write was given up");
        Assert.That((_rig.TagsOf(file).Title, StateOf(file)), Is.EqualTo(("Song", "fixed")));
    }

    // The owner edits a file whose fix still waits, the folder cannot be read, and they take the edit back: the fix waits again for the moment of its own work.
    [Test]
    public async Task AnEditTakenBackWithoutTheFolderLeavesTheWaitingFixAsItWas()
    {
        var file = await UntidyAsync();
        await TidyAsync(file, () => false);
        string? Waiting() => _rig.Library.Read(c => c.Query(
            "SELECT write_state || '|' || write_tags || '|' || write_automatic || '|' || write_source || '|' || outcome || '|' || (SELECT count(*) FROM owner_edit) FROM enrichment_item",
            r => r.GetString(0)).Single());
        var before = Waiting();
        Assert.That(before, Does.Contain("|1|" + Sha(file.Path) + "|").And.EndsWith("|0"));
        var form = (await Editor().ReadAsync(file.Track))!;
        _rig.Library.Storage.HasCollectionAccess = false;
        var edit = await Editor().SaveTrackAsync(file.Track, form.Tags with { Genre = "Rock" }, form.Tags);
        Assert.That(edit.Result, Is.EqualTo(OwnerTagResult.WaitingAccess));

        await edit.Undo.UndoAsync();

        Assert.That(Waiting(), Is.EqualTo(before));
        _rig.Library.Storage.HasCollectionAccess = true;
        await Rewriter.RunWaitingAsync(default);
        Assert.That(_rig.PathOf(file), Is.EqualTo(file.Path), "it is no write of the owner");
        await Rewriter.RunWaitingAsync(default, () => true);
        Assert.That(_rig.PathOf(file), Is.EqualTo(Tidy));
    }

    // Covers

    private TidyCovers Covers() => new(_rig.Library.Writer, _rig.Rig.Covers, new AlbumCoverPublisher(_rig.Library.Writer, _rig.Rig.Files, _rig.Library.Thumbnails, _rig.Library.Events,
        _rig.Library.Log.For<AlbumCoverPublisher>(), tags: _rig.Library.Tags), _rig.Rig.Services, _rig.Library.Events, _rig.Library.Time, _rig.Library.Log.For<TidyCovers>(),
        albums: _rig.Albums);

    private async Task<(long Release, string Path)> CoveredAsync()
    {
        CoverPolicyTests.Image(_rig.Rig, $"/release/{CoverPolicyTests.Release}/front-1200", CoverFixtures.Image(1200));
        var release = await CoverPolicyTests.AlbumAsync(_rig.Rig, picture: CoverFixtures.Image(300));
        return (release, _rig.Library.Read(c => c.Scalar<string>("SELECT path FROM file"))!);
    }

    private long Width(long release) => _rig.Library.Read(c => c.Scalar<long>("SELECT a.width FROM release r JOIN artwork a ON a.id = r.artwork_id WHERE r.id = @r", ("@r", release)));

    [TestCase(false)]
    [TestCase(true)]
    public async Task AProcessThatDiesAfterTheCoverIsShownGoesOnFromItsRecord(bool undo)
    {
        var (release, path) = await CoveredAsync();
        var before = _rig.Rig.TagsOf(path).Digest();
        void Die(object? sender, LibraryChange change) => throw new SimulatedCrash("published");
        _rig.Library.Events.Changed += Die;
        Assert.ThrowsAsync<SimulatedCrash>(() => Covers().CheckAsync(release, AlbumRig.Intent, default));
        _rig.Library.Events.Changed -= Die;
        _rig.Build();
        Assert.That(Width(release), Is.EqualTo(1200));

        if (!undo)
        {
            await _rig.Albums.RunPlannedAsync(ownerOnly: false, () => true, default);
            Assert.That(_rig.Rig.TagsOf(path).Artwork!.Width, Is.EqualTo(1200), "the files get it after the restart");
        }

        Assert.That(await Covers().UndoAsync(release), Is.EqualTo(TidyUndoResult.Restored));
        Assert.That((Width(release), _rig.Rig.TagsOf(path).Digest()), Is.EqualTo((300, before)));
    }

    [Test]
    public async Task AnUndoThatDiedBetweenTheFilesAndTheLibraryIsFinished()
    {
        var (release, path) = await CoveredAsync();
        var before = _rig.Rig.TagsOf(path).Digest();
        await Covers().CheckAsync(release, AlbumRig.Intent, default);
        Assert.That(await _rig.Albums.TakeCoverBackAsync(release), Is.EqualTo(TidyUndoResult.Restored), "the files have their pictures back, and the process dies");
        _rig.Build();

        Assert.That(await Covers().UndoAsync(release), Is.EqualTo(TidyUndoResult.Restored));
        Assert.That((Width(release), _rig.Rig.TagsOf(path).Digest()), Is.EqualTo((300, before)));
    }

    [Test]
    public async Task ACoverWhoseMomentIsOverIsNotPublishedInHalf()
    {
        var (release, path) = await CoveredAsync();

        Assert.That(await Covers().CheckAsync(release, AlbumRig.Intent, default, () => false), Is.False);

        Assert.That((Width(release), _rig.Rig.TagsOf(path).Artwork!.Width), Is.EqualTo((300, (int?)300)));
        Assert.That(await Covers().CheckAsync(release, AlbumRig.Intent, default, () => true), Is.True, "the album keeps its turn");
    }
}
