using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Library.State;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Core.Platform;
using PocketMusic.Tests.DataSafety;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.Health;

/// <summary>
/// The audio of the owner is never lost with a fix of names or a gathered album: the original goes to the previous copies, every deletion and every undo
/// is for bytes that were checked, and a track follows a verified file or is reported as missing.
/// </summary>
public sealed class OriginalSafetyTests
{
    private const string Folder = "Brad Sucks/2008 - Out of It/";
    private static readonly string[] Places = [Folder + "01 - rec song A.mp3", Folder + "02 - rec song B.mp3"];
    private AlbumRig _rig = null!;

    [SetUp]
    public async Task SetUp() => _rig = await AlbumRig.CreateAsync();

    [TearDown]
    public async Task TearDown() => await _rig.DisposeAsync();

    private FileRewriter Rewriter => _rig.Rig.Rewriter;

    private string Tidy => _rig.Library.Lib("Music", "Song.mp3");

    private TidyFixes Fixes() => new(_rig.Library.Writer, Rewriter, _rig.Library.Tags, _rig.Rig.Services, _rig.Library.Time, _rig.Library.Log.For<TidyFixes>(), analysisOn: () => false);

    private Task<TidyStep> TidyAsync(AlbumRig.Added file, Func<bool>? mayGoOn = null) => Fixes().TidyAsync(file.File, AlbumRig.Intent, default, mayGoOn);

    private Task<AlbumRig.Added> UntidyAsync() => _rig.AddAsync("Music/a.mp3", new AlbumRig.Song("rec", "Song"), recognized: false, title: "Song (Official Video)");

    private OwnerTagEditor Editor() => new(_rig.Library.Writer, Rewriter, _rig.Library.Tags, _rig.Rig.Files, _rig.Library.Storage,
        Path.Combine(_rig.Library.Root, "owner-covers"), _rig.Library.Time, _rig.Library.Log.For<OwnerTagEditor>());

    private static string Sha(string path) => new LocalFileSystem().ComputeSha256(path);

    // Every file of the collection, the hidden ones and the previous copies too.
    private List<string> Everything() => [.. Directory.EnumerateFiles(_rig.Library.CollectionRoot, "*", SearchOption.AllDirectories).Select(Sha)];

    private List<(long Id, string Path, string Sha)> Previous() => _rig.Library.Read(c => c.Query(
        "SELECT id, trash_path, expected_sha256 FROM file_swap WHERE displaced = 1 AND state = 'done' AND previous_removed = 0 ORDER BY id",
        r => (r.GetInt64(0), r.GetString(1), r.GetString(2)))).ToList();

    private string? WriteOf(AlbumRig.Added file) => _rig.Library.Read(c => c.Scalar<string>("SELECT write_state FROM enrichment_item WHERE file_id = @f", ("@f", file.File)));

    private string StateOf(AlbumRig.Added file) => _rig.Library.Read(c => c.Scalar<string>("SELECT publish_state FROM file WHERE id = @f", ("@f", file.File)))!;

    private string? ShaOf(AlbumRig.Added file) => _rig.Library.Read(c => c.Scalar<string>("SELECT sha256 FROM file WHERE id = @f", ("@f", file.File)));

    private string? Playable(AlbumRig.Added file) => _rig.Library.Read(c => c.Scalar<string>("SELECT path FROM v_track_playable_file WHERE track_id = @t", ("@t", file.Track)));

    // Another recording with the very tags, size and time of a file.
    private static void Damage(string path)
    {
        var time = File.GetLastWriteTimeUtc(path);
        var bytes = File.ReadAllBytes(path);
        bytes[^200] ^= 0xFF;
        File.WriteAllBytes(path, bytes);
        File.SetLastWriteTimeUtc(path, time);
    }

    private string Foreign(string name = "foreign.mp3") => AudioFiles.Tagged(Path.Combine(_rig.Library.Root, name), "Other song", "Somebody");

    private async Task<AlbumRig.Added[]> AlbumAsync(params string[] names)
    {
        var songs = AlbumRig.Songs(2);
        _rig.Knows("group", "Out of It", AlbumRig.Artist, ("edition", "2008-09-01", [songs]));
        return [await _rig.AddAsync(names[0], songs[0]), await _rig.AddAsync(names[1], songs[1])];
    }

    // The previous copies

    [TestCase(false)]
    [TestCase(true)]
    public async Task TheOriginalOfAFixIsAPreviousCopyForThirtyDaysAndCanBePutBack(bool purged)
    {
        var file = await UntidyAsync();
        var original = Sha(file.Path);

        Assert.That(await TidyAsync(file), Is.EqualTo(TidyStep.Fixed));

        Assert.That(_rig.PathOf(file), Is.EqualTo(Tidy));
        var copy = Previous().Single();
        Assert.That((copy.Sha, Sha(copy.Path)), Is.EqualTo((original, original)));
        Assert.That(_rig.Disk(), Is.EqualTo(new[] { "Music/Song.mp3" }), "nothing hidden is left beside it");
        var swaps = DataSafetyFixture.Over(_rig.Library).Swaps();
        if (purged)
        {
            long Before(int days) => (_rig.Library.Time.GetUtcNow() - TrashPurger.RetentionPeriod + TimeSpan.FromDays(days)).ToUnixTimeMilliseconds();
            await swaps.PurgeCopiesAsync(null, Before(0), default);
            Assert.That(File.Exists(copy.Path), "its time has not come");
            await swaps.PurgeCopiesAsync(null, Before(31), default);
            Assert.That((File.Exists(copy.Path), File.Exists(Tidy)), Is.EqualTo((false, true)));
            return;
        }

        var back = await swaps.UndoAsync(copy.Id);

        Assert.That(back.Switched, back.Reason);
        Assert.That(Sha(Playable(file)!), Is.EqualTo(original), "the track plays the very file of the owner again");
    }

    // An ordinary edit deletes the file before it only when the new one has everything of it. The tag library spoils the UFID frame of the second file.
    [TestCase("plain.mp3", 0)]
    [TestCase("id3v23-utf16.mp3", 1)]
    public async Task AnOrdinaryEditKeepsTheOriginalUnlessNothingOfItIsLost(string fixture, int kept)
    {
        var path = AudioFiles.Copy(fixture, _rig.Library.Lib("Music", "Song.mp3"));
        await _rig.Library.ScanAsync();
        var original = Sha(path);
        var (track, file) = _rig.Library.Read(c => c.Query("SELECT track_id, file_id FROM track_file", r => (r.GetInt64(0), r.GetInt64(1)))).Single();
        var form = (await Editor().ReadAsync(track))!;

        if (kept > 0)
        {
            Rewriter.PreviousCopiesLimit = 10;
            await Editor().SaveTrackAsync(track, form.Tags with { Title = "Другое" }, form.Tags);
            Assert.That(Sha(path), Is.EqualTo(original), "there is no room to keep the original, so it is not replaced");
            Rewriter.PreviousCopiesLimit = QualityReplacements.PreviousCopiesLimit;
            await Rewriter.RunWaitingAsync(default);
        }
        else
        {
            await Editor().SaveTrackAsync(track, form.Tags with { Title = "Другое" }, form.Tags);
        }

        path = _rig.Library.Read(c => c.Scalar<string>("SELECT path FROM file WHERE id = @f", ("@f", file)))!;
        Assert.That(_rig.Library.Tags.Read(path, PocketMusic.Core.Library.Tags.ContainerSniffer.Sniff(path)).Title, Is.EqualTo("Другое"));
        Assert.That(Previous().Select(p => (p.Sha, Sha(p.Path))), Is.EqualTo(Enumerable.Repeat((original, original), kept)));
        Assert.That(Everything(), Has.Count.EqualTo(1 + kept));
    }

    [Test]
    public async Task TheUndoOfAFixKeepsTheFileItReplacesToo()
    {
        var file = await UntidyAsync();
        await TidyAsync(file);
        var tidied = Sha(Tidy);

        Assert.That(await Fixes().UndoAsync(file.File), Is.EqualTo(TidyUndoResult.Restored));

        Assert.That(Previous().Select(p => p.Sha).ToList(), Has.Count.EqualTo(2).And.Contains(tidied));
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task TheLastCopyOfASoundNeverExpiresAndGoesToAFreeName(bool foreign, bool scanned)
    {
        var file = await UntidyAsync();
        var original = Sha(file.Path);
        Assert.That(await TidyAsync(file), Is.EqualTo(TidyStep.Fixed));
        var copy = Previous().Single();
        if (foreign)
        {
            File.Copy(Foreign(), Tidy, overwrite: true);
        }
        else
        {
            File.Delete(Tidy);
        }

        if (scanned)
        {
            await _rig.Library.ScanAsync();
        }

        var other = foreign ? Sha(Tidy) : null;
        var swaps = DataSafetyFixture.Over(_rig.Library).Swaps();

        await swaps.PurgeCopiesAsync(null, (_rig.Library.Time.GetUtcNow() + TimeSpan.FromDays(1)).ToUnixTimeMilliseconds(), default);

        Assert.That((File.Exists(copy.Path), Previous().Count), Is.EqualTo((true, 1)), "the stored original may be the last copy");
        if (scanned)
        {
            Assert.That(_rig.Library.Read(swaps.ReadTrash).Single().TrackUndo!.State, Is.EqualTo("available"), "the trash offers it");
        }

        var back = await swaps.UndoAsync(copy.Id);

        Assert.That(back.Switched, back.Reason);
        Assert.That((Sha(Playable(file)!), Previous().Count, File.Exists(copy.Path)), Is.EqualTo((original, 0, false)));
        if (foreign)
        {
            Assert.That((Sha(Tidy), Playable(file)), Is.EqualTo((other, _rig.Library.Lib("Music", "a.mp3"))), "what came to its place is left alone");
        }

        await _rig.Library.ScanAsync();
        Assert.That(Sha(Playable(file)!), Is.EqualTo(original), "also after a scan");
    }

    [Test]
    public async Task AFixWaitsWhileThePreviousCopiesAreFull()
    {
        var file = await UntidyAsync();
        var before = Sha(file.Path);
        Rewriter.PreviousCopiesLimit = 10;

        await TidyAsync(file);
        Assert.That((Sha(file.Path), _rig.Disk().Count, WriteOf(file)), Is.EqualTo((before, 1, "pending")));

        Rewriter.PreviousCopiesLimit = QualityReplacements.PreviousCopiesLimit;
        await Rewriter.RunWaitingAsync(default, () => true);
        Assert.That((_rig.PathOf(file), Previous().Single().Sha), Is.EqualTo((Tidy, before)));
    }

    [Test]
    public async Task AnAlbumWaitsWhileThePreviousCopiesAreFull()
    {
        var files = await AlbumAsync("Mess/a.mp3", "Mess/b.mp3");
        Rewriter.PreviousCopiesLimit = new FileInfo(files[0].Path).Length;

        Assert.That(await _rig.PassAsync(), Is.Zero);
        Assert.That(_rig.Disk(), Is.EqualTo(new[] { "Mess/a.mp3", "Mess/b.mp3" }));

        Rewriter.PreviousCopiesLimit = QualityReplacements.PreviousCopiesLimit;
        await _rig.Albums.RunPlannedAsync(ownerOnly: false, null, default);
        Assert.That(files.Select(_rig.Relative), Is.EqualTo(Places));
    }

    [TestCase(FileRewriter.CrashSwapped)]
    [TestCase(FileRewriter.CrashRenamed)]
    [TestCase(FileRewriter.CrashIndexed)]
    [TestCase(FileRewriter.CrashAside)]
    [TestCase(FileRewriter.CrashRetired)]
    [TestCase(PreviousCopies.CrashStored)]
    [TestCase(PreviousCopies.CrashCleared)]
    public async Task AFixKilledAtAnyStepKeepsTheOriginalAndGoesOn(string step)
    {
        var file = await UntidyAsync();
        var original = Sha(file.Path);
        _rig.Build(step);
        Assert.ThrowsAsync<SimulatedCrash>(() => TidyAsync(file));
        Assert.That(Everything(), Does.Contain(original));

        _rig.Build();
        Assert.That(await Rewriter.RecoverAsync(default), Is.True);
        await Rewriter.RunWaitingAsync(default, () => true);

        Assert.That(_rig.PathOf(file), Is.EqualTo(Tidy));
        Assert.That((Previous().Single().Sha, Sha(Previous().Single().Path)), Is.EqualTo((original, original)));
        Assert.That(_rig.Disk(), Is.EqualTo(new[] { "Music/Song.mp3" }));
    }

    // The store cannot take it right now: the original waits under its hidden name, and the next pass of the running app stores it.
    [Test]
    public async Task AnOriginalTheStoreRefusedWaitsBesideItsFileUntilTheNextPass()
    {
        var file = await UntidyAsync();
        var original = Sha(file.Path);
        _rig.Rig.Files.BeforeMove = (_, to) =>
        {
            if (to.Contains(Path.DirectorySeparatorChar + ".trash" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                throw new IOException("The store is not available.");
            }
        };

        Assert.That(await TidyAsync(file), Is.EqualTo(TidyStep.Fixed));
        Assert.That(Previous(), Is.Empty);
        Assert.That(_rig.Disk().Select(p => Sha(_rig.Library.Lib(p.Split('/')))), Does.Contain(original));

        _rig.Rig.Files.BeforeMove = null;
        await Rewriter.RunWaitingAsync(default);

        Assert.That((Previous().Single().Sha, _rig.Disk().Single()), Is.EqualTo((original, "Music/Song.mp3")));
        Assert.That(Everything(), Has.Count.EqualTo(2), "no unfinished copy is left in the store");
    }

    // Each track has the place of the other, and the second copy does not hold: no original may have gone by then.
    [Test]
    public async Task OverlappingMovesKeepEveryOriginalUntilEveryPlaceIsChecked()
    {
        var files = await AlbumAsync(Places[1], Places[0]);
        var originals = files.Select(f => Sha(f.Path)).ToList();
        var placed = 0;
        var seen = new List<bool>();
        _rig.Rig.Files.AfterMove = (_, to) =>
        {
            seen.Add(originals.All(Everything().Contains));
            if (Places.Contains(Path.GetRelativePath(_rig.Library.LibraryRoot, to)) && ++placed == 2)
            {
                Damage(to);
            }
        };

        Assert.That(await _rig.PassAsync(), Is.Zero);

        Assert.That(placed, Is.GreaterThanOrEqualTo(2));
        Assert.That(seen, Is.All.True);
        Assert.That(_rig.Library.Count("SELECT (SELECT count(*) FROM displaced_file) + (SELECT count(*) FROM file_swap)"), Is.Zero, "nothing is retired before everything was checked");
        Assert.That(originals, Is.SubsetOf(Everything()));

        _rig.Rig.Files.AfterMove = null;
        _rig.Build();
        await Rewriter.RecoverAsync(default);
        await _rig.Albums.RunPlannedAsync(ownerOnly: false, null, default);

        Assert.That(originals, Is.SubsetOf(Everything()), "also after the next start");
        foreach (var file in files)
        {
            Assert.That(StateOf(file) == "missing" || Sha(_rig.PathOf(file)) == ShaOf(file), "the library says what is on the disk");
        }
    }

    // Deletions and the rows of the library after a crash

    // The copy is whole, and the original is not at its path any more: the copy is all there is of it.
    [TestCase(true)]
    [TestCase(false)]
    public async Task ACopyGoesOnlyWhenTheOriginalIsThere(bool original)
    {
        var file = await UntidyAsync();
        _rig.Build(FileRewriter.CrashCopied);
        Assert.ThrowsAsync<SimulatedCrash>(() => TidyAsync(file));
        var copy = _rig.Disk().Single(p => p != "Music/a.mp3");
        if (!original)
        {
            Damage(file.Path);
        }

        _rig.Build();
        await Rewriter.RecoverAsync(default);

        Assert.That((_rig.Disk().Contains(copy), File.Exists(file.Path)), Is.EqualTo((false, true)));
        if (original)
        {
            Assert.That((_rig.PathOf(file), WriteOf(file)), Is.EqualTo((file.Path, "pending")));
            return;
        }

        // A sync client replaced the original and kept its size and time.
        var (came, sound) = (Sha(file.Path), Sha(Tidy));
        Assert.That((_rig.PathOf(file), ShaOf(file), StateOf(file), sound != came), Is.EqualTo((Tidy, sound, "published", true)), "the track plays the copy of its original");

        await _rig.Library.ScanAsync();

        Assert.That((_rig.PathOf(file), ShaOf(file), Sha(file.Path)), Is.EqualTo((Tidy, sound, came)));
        Assert.That(_rig.Library.Count($"SELECT count(*) FROM file f JOIN track_file tf ON tf.file_id = f.id WHERE f.path = '{file.Path}' AND f.sha256 = '{came}' AND tf.track_id <> {file.Track}"),
            Is.EqualTo(1), "what came is a track of its own");
    }

    // The same, but the copy was not finished: no file answers for the track, and the one that came does not take its names.
    [Test]
    public async Task ARowWhoseOriginalWasReplacedBeforeItsCopyWasFinishedLeavesThePath()
    {
        var file = await UntidyAsync();
        _rig.Build(FileRewriter.CrashPlanned);
        Assert.ThrowsAsync<SimulatedCrash>(() => TidyAsync(file));
        Damage(file.Path);
        var came = Sha(file.Path);

        _rig.Build();
        await Rewriter.RecoverAsync(default);

        Assert.That((StateOf(file), Playable(file)), Is.EqualTo(("missing", (string?)null)));
        await _rig.Library.ScanAsync();
        Assert.That((StateOf(file), Sha(file.Path)), Is.EqualTo(("missing", came)));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task ATrackWhoseNewPlaceHasAnotherFileFollowsItsOriginalOrIsMissing(bool original)
    {
        var file = await UntidyAsync();
        var before = Sha(file.Path);
        var form = (await Editor().ReadAsync(file.Track))!;
        await TidyAsync(file, () => false);
        _rig.Build(FileRewriter.CrashIndexed);
        Assert.ThrowsAsync<SimulatedCrash>(() => Editor().SaveTrackAsync(file.Track, form.Tags with { Genre = "Rock" }, form.Tags));
        Assert.That(_rig.PathOf(file), Is.EqualTo(Tidy));
        File.Copy(Foreign(), Tidy, overwrite: true);
        var foreign = Sha(Tidy);
        if (!original)
        {
            File.Delete(file.Path);
        }

        _rig.Build();
        await Rewriter.RecoverAsync(default);
        await Rewriter.RunWaitingAsync(default, () => true);

        Assert.That(Sha(Tidy), Is.EqualTo(foreign), "nothing is written into a file nobody checked");
        Assert.That(StateOf(file), Is.EqualTo(original ? "published" : "missing"));
        if (original)
        {
            Assert.That(Sha(_rig.PathOf(file)), Is.EqualTo(ShaOf(file)));
            Assert.That(_rig.TagsOf(file).Genres, Is.EqualTo(new[] { "Rock" }), "the words of the owner went into the original");
            Assert.That(Everything(), Does.Contain(before));
        }
        else
        {
            Assert.That(_rig.Library.Read(c => c.Scalar<string>("SELECT edit_tags FROM owner_edit WHERE file_id = @f", ("@f", file.File))), Does.Contain("Rock"), "they wait for the file");
        }
    }

    // The scanner knows a file that came back by its hash alone: the same name and the same recording are not enough.
    [TestCase(true)]
    [TestCase(false)]
    public async Task AMissingTrackIsBackOnlyWithItsVeryBytes(bool same)
    {
        var file = await UntidyAsync();
        _rig.Build(FileRewriter.CrashIndexed);
        Assert.ThrowsAsync<SimulatedCrash>(() => TidyAsync(file));
        var kept = Path.Combine(_rig.Library.Root, "kept.mp3");
        File.Copy(Tidy, kept);
        File.Delete(file.Path);
        File.Copy(Foreign(), Tidy, overwrite: true);
        _rig.Build();
        await Rewriter.RecoverAsync(default);
        Assert.That(StateOf(file), Is.EqualTo("missing"));

        File.Delete(Tidy);
        File.Copy(kept, Tidy);
        if (!same)
        {
            Damage(Tidy);
        }

        await _rig.Library.ScanAsync();

        Assert.That(StateOf(file), Is.EqualTo(same ? "published" : "missing"));
        Assert.That(_rig.Library.Count($"SELECT count(*) FROM file WHERE id = {file.File} AND sha256 = '{Sha(Tidy)}'"), Is.EqualTo(same ? 1 : 0));
    }

    // Decisions and undo

    [Test]
    public async Task TheFirstHashOfAFileIsNotTakenFromAnotherFile()
    {
        var file = await UntidyAsync();
        var stamp = File.GetLastWriteTimeUtc(file.Path);
        var size = new FileInfo(file.Path).Length;
        await _rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE file SET sha256 = NULL"));
        File.Copy(AudioFiles.Tagged(Path.Combine(_rig.Library.Root, "other.mp3"), "Sung (Official Video)", "Somebody S", basis: "plain.mp3"), file.Path, overwrite: true);
        using (var stream = File.OpenWrite(file.Path))
        {
            stream.SetLength(size);
        }

        File.SetLastWriteTimeUtc(file.Path, stamp);
        var foreign = Sha(file.Path);

        Assert.That(await TidyAsync(file), Is.Not.EqualTo(TidyStep.Fixed), "nothing is decided from the tags of the former file");

        var named = _rig.Library.Read(c => c.Query("""
            SELECT f.path, f.sha256, r.title FROM file f JOIN track_file tf ON tf.file_id = f.id JOIN track t ON t.id = tf.track_id JOIN recording r ON r.id = t.recording_id
            WHERE f.sha256 IS NOT NULL
            """,
            r => (r.GetString(0), r.GetString(1), r.GetStringOrNull(2)))).Single();
        Assert.That(named, Is.EqualTo((file.Path, foreign, "Sung (Official Video)")), "the hash stands by the names of its own bytes");
        Assert.That(Sha(file.Path), Is.EqualTo(foreign));
    }

    // A WebM has no names of its own to tell one file from another: its sound is read together with its hash.
    [Test]
    public async Task TheFirstHashOfAWebMComesWithTheSoundOfItsBytes()
    {
        var path = _rig.Library.Lib("Music", "Clip.webm");
        AudioFiles.Copy("webm-opus.webm", path);
        await _rig.Library.ScanAsync();
        var known = Facts();
        Assert.That(known, Is.EqualTo((Sha(path), known.Duration)));

        // The file listed first was another one with the same size and time.
        await _rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE file SET sha256 = NULL, duration_ms = 1"));
        await _rig.Library.ScanAsync();

        Assert.That(Facts(), Is.EqualTo(known));

        (string? Sha, long Duration) Facts() => _rig.Library.Read(c => c.Query("SELECT sha256, duration_ms FROM file", r => (r.GetString(0), r.GetInt64(1)))).Single();
    }

    [Test]
    public async Task AFixIsTakenBackOnlyFromTheFileItLeft()
    {
        var file = await UntidyAsync();
        await TidyAsync(file);
        Damage(Tidy);
        var other = Sha(Tidy);

        Assert.That(await Fixes().UndoAsync(file.File), Is.EqualTo(TidyUndoResult.Changed));

        Assert.That((Sha(Tidy), _rig.TagsOf(file).Title), Is.EqualTo((other, "Song")));
    }

    // Only the place changes: no tag tells the files apart.
    [Test]
    public async Task AnAlbumIsTakenBackOnlyFromTheFilesItLeft()
    {
        var files = await AlbumAsync("Mess/a.mp3", "Mess/b.mp3");
        Assert.That(await _rig.PassAsync(), Is.EqualTo(1));
        Damage(_rig.PathOf(files[1]));
        var now = files.Select(f => Sha(_rig.PathOf(f))).ToList();

        Assert.That(await _rig.Albums.UndoAsync(_rig.ChangeId()), Is.EqualTo(TidyUndoResult.Changed));

        Assert.That(files.Select(_rig.Relative), Is.EqualTo(Places));
        Assert.That(files.Select(f => Sha(_rig.PathOf(f))), Is.EqualTo(now));
    }

    // The fix belongs to bytes that are not there any more and ends. The words of the owner do not end with it.
    [Test]
    public async Task AnEditSavedWithoutTheFolderOutlivesTheFixItWasMergedWith()
    {
        var file = await UntidyAsync();
        await TidyAsync(file, () => false);
        var form = (await Editor().ReadAsync(file.Track))!;
        _rig.Library.Storage.HasCollectionAccess = false;
        Assert.That((await Editor().SaveTrackAsync(file.Track, form.Tags with { Genre = "Rock" }, form.Tags)).Result, Is.EqualTo(OwnerTagResult.WaitingAccess));
        File.Copy(file.Path, Path.Combine(_rig.Library.Root, "kept.mp3"));
        File.Copy(Foreign(), file.Path, overwrite: true);
        var foreign = Sha(file.Path);
        _rig.Library.Storage.HasCollectionAccess = true;

        await Rewriter.RunWaitingAsync(default, () => true);

        Assert.That(Sha(file.Path), Is.EqualTo(foreign));
        Assert.That((WriteOf(file), _rig.Library.Count("SELECT count(*) FROM owner_edit WHERE edit_tags LIKE '%Rock%'")), Is.EqualTo(("pending", 1)), "the edit waits for its file");

        File.Copy(Path.Combine(_rig.Library.Root, "kept.mp3"), file.Path, overwrite: true);
        await Rewriter.RunWaitingAsync(default, () => true);

        Assert.That(_rig.TagsOf(file).Genres, Is.EqualTo(new[] { "Rock" }));
        Assert.That(_rig.TagsOf(file).Title, Is.EqualTo("Song (Official Video)"), "the fix is over");
        Assert.That(_rig.Library.Count("SELECT count(*) FROM owner_edit WHERE edit_tags IS NOT NULL"), Is.Zero);
    }
}
