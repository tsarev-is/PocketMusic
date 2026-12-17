using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Tests.DataSafety;
using PocketMusic.Tests.Metadata;

namespace PocketMusic.Tests.Health;

/// <summary>
/// Scattered tracks become an album on the disk and in the library, in one step that a crash, a player or a peer cannot leave half done, and that can be
/// taken back as a whole.
/// </summary>
public sealed class AlbumRegroupsTests
{
    private static readonly IReadOnlyList<AlbumRig.Song> Four = AlbumRig.Songs(4);
    private const string Edition = "5d1a2c1e-7f3b-4c59-8a53-0d5c8f1e2b10";
    private AlbumRig _rig = null!;

    [SetUp]
    public async Task SetUp()
    {
        _rig = await AlbumRig.CreateAsync();
        _rig.Knows("group", "Out of It", AlbumRig.Artist, (Edition, "2008-09-01", [Four]));
    }

    [TearDown]
    public async Task TearDown() => await _rig.DisposeAsync();

    // Three of the four tracks, each in its own mess.
    private async Task<AlbumRig.Added[]> ScatterAsync()
    {
        AlbumRig.Added[] files =
        [
            await _rig.AddAsync("Brad Sucks/Singles/one.mp3", Four[0]),
            await _rig.AddAsync("Music/track 2.mp3", Four[1], number: 7),
            await _rig.AddAsync("Brad/OUT OF IT/04.mp3", Four[3], album: "OUT OF IT", year: 2009),
        ];
        await _rig.ImportedTogetherAsync(files);
        return files;
    }

    private static readonly string[] Gathered =
    [
        "Brad Sucks/2008 - Out of It/01 - rec song A.mp3", "Brad Sucks/2008 - Out of It/02 - rec song B.mp3", "Brad Sucks/2008 - Out of It/04 - rec song D.mp3",
    ];

    private long Count(string sql) => _rig.Library.Count(sql);

    [Test]
    public async Task AnImportBecomesAnAlbumOnTheDiskInTheTagsInTheLibraryAndInTheShare()
    {
        var files = await ScatterAsync();
        var recordings = Count("SELECT count(*) FROM recording");

        Assert.That(await _rig.PassAsync(), Is.EqualTo(1));

        Assert.Multiple(() =>
        {
            Assert.That(_rig.Disk(), Is.EqualTo(Gathered), "the old folders are gone, nothing is left over");
            Assert.That(files.Select(_rig.AlbumOf).Distinct().Count(), Is.EqualTo(1));
            Assert.That(files.Select(_rig.AlbumOf), Has.None.Null);
            Assert.That(Count("SELECT count(*) FROM release"), Is.EqualTo(1), "no empty album stays");
            Assert.That(Count("SELECT count(*) FROM track"), Is.EqualTo(3));
            Assert.That(Count("SELECT count(*) FROM recording"), Is.EqualTo(recordings));
            Assert.That(Count("SELECT count(*) FROM file_analysis WHERE acoustid_state = 'confirmed' AND fingerprint IS NOT NULL AND file_id IN (SELECT file_id FROM track_file)"), Is.EqualTo(3), "what is known about the sound stays");
            foreach (var (file, number) in files.Zip([1, 2, 4]))
            {
                var tags = _rig.TagsOf(file);
                Assert.That((tags.Album, tags.AlbumArtist, tags.Year, tags.TrackNumber, tags.TrackTotal, tags.DiscNumber, tags.ReleaseMbid),
                    Is.EqualTo(("Out of It", AlbumRig.Artist, (int?)2008, (int?)number, (int?)4, (int?)1, Edition)));
            }
        });
        Assert.That(await _rig.SharedAsync(), Is.EqualTo(Gathered));
        Assert.That(await _rig.PassAsync(), Is.Zero, "the next pass has nothing to do");
        Assert.That(Count("SELECT count(*) FROM album_change"), Is.EqualTo(1));

        var scan = await _rig.Library.ScanAsync();
        Assert.That(Count("SELECT count(*) FROM track"), Is.EqualTo(3), $"the scanner finds nothing new: {scan}");
        Assert.That(Count("SELECT count(*) FROM file WHERE publish_state = 'published'"), Is.EqualTo(3));
        Assert.That(Count("SELECT count(*) FROM file_swap s JOIN file f ON f.id = s.expected_file_id AND f.path = s.trash_path"), Is.EqualTo(3), "the originals are previous copies");
    }

    [Test]
    public async Task TheWholeAlbumIsTakenBackAndLeftAlone()
    {
        var files = await ScatterAsync();
        var before = files.Select(f => (f.Path, _rig.TagsOf(f).Digest(), _rig.TagsOf(f).TrackTotal)).ToList();
        await _rig.PassAsync();

        Assert.That(await _rig.Albums.UndoAsync(_rig.ChangeId()), Is.EqualTo(TidyUndoResult.Restored));

        Assert.That(files.Select(f => (_rig.PathOf(f), _rig.TagsOf(f).Digest(), _rig.TagsOf(f).TrackTotal)), Is.EqualTo(before));
        Assert.That(_rig.Disk(), Has.Count.EqualTo(3));
        Assert.That(_rig.AlbumOf(files[0]), Is.Null);
        Assert.That(await _rig.PassAsync(), Is.Zero, "the owner wants it as it was");
        Assert.That(_rig.Disk(), Is.EqualTo(before.Select(b => Path.GetRelativePath(_rig.Library.LibraryRoot, b.Path)).Order(StringComparer.Ordinal)));
    }

    [Test]
    public async Task AnAlbumWithAnEditedTrackIsNotTakenBackInPart()
    {
        var files = await ScatterAsync();
        await _rig.PassAsync();
        var path = _rig.PathOf(files[1]);
        new ATL.Track(path) { Album = "My own" }.Save();

        Assert.That(await _rig.Albums.UndoAsync(_rig.ChangeId()), Is.EqualTo(TidyUndoResult.Changed));
        Assert.That(_rig.Disk(), Is.EqualTo(Gathered));
    }

    [TestCase(FileRewriter.CrashAlbumStaged)]
    [TestCase(FileRewriter.CrashAlbumInstalled)]
    [TestCase(FileRewriter.CrashAlbumReady)]
    public async Task ACrashBeforeTheSwitchLeavesEverythingAsItWas(string step)
    {
        var files = await ScatterAsync();
        _rig.Build(step);
        Assert.ThrowsAsync<SimulatedCrash>(_rig.PassAsync);
        _rig.Build();

        // The scanner may come before the recovery: it takes no copy for a new track.
        await _rig.Library.ScanAsync();
        Assert.That(Count("SELECT count(*) FROM track"), Is.EqualTo(3));
        await _rig.Rig.Rewriter.RecoverAsync(default);

        Assert.That(files.Select(_rig.PathOf), Is.EqualTo(files.Select(f => f.Path)));
        Assert.That(_rig.Disk(), Has.Count.EqualTo(3));
        Assert.That(files.Select(f => File.Exists(f.Path)), Is.All.True);

        await _rig.Albums.RunPlannedAsync(ownerOnly: false, null, default);
        Assert.That(_rig.Disk(), Is.EqualTo(Gathered), "and the change goes on");
    }

    [TestCase(FileRewriter.CrashAlbumSwitched)]
    [TestCase(FileRewriter.CrashAlbumRemoved)]
    public async Task ACrashAfterTheSwitchIsFinished(string step)
    {
        var files = await ScatterAsync();
        _rig.Build(step);
        Assert.ThrowsAsync<SimulatedCrash>(_rig.PassAsync);
        _rig.Build();

        await _rig.Library.ScanAsync();
        Assert.That(Count("SELECT count(*) FROM track WHERE state = 'active'"), Is.EqualTo(3), "an old file that is still there is no new track");
        await _rig.Rig.Rewriter.RecoverAsync(default);
        await _rig.Rig.Rewriter.RecoverAsync(default);

        Assert.That(_rig.Disk(), Is.EqualTo(Gathered));
        Assert.That(files.Select(_rig.Relative), Is.EqualTo(Gathered));
        Assert.That(Count("SELECT count(*) FROM album_change WHERE state = 'done'"), Is.EqualTo(1));
        Assert.That(await _rig.Albums.UndoAsync(_rig.ChangeId()), Is.EqualTo(TidyUndoResult.Restored));
        Assert.That(files.Select(_rig.PathOf), Is.EqualTo(files.Select(f => f.Path)));
    }

    [TestCase(FileRewriter.CrashAlbumReady, false)]
    [TestCase(FileRewriter.CrashAlbumSwitched, true)]
    public async Task ACrashOfTheUndoIsSettledToo(string step, bool undone)
    {
        var files = await ScatterAsync();
        await _rig.PassAsync();
        var change = _rig.ChangeId();
        _rig.Build(step);
        Assert.ThrowsAsync<SimulatedCrash>(() => _rig.Albums.UndoAsync(change));
        _rig.Build();

        await _rig.Rig.Rewriter.RecoverAsync(default);
        await _rig.Albums.RunPlannedAsync(ownerOnly: true, null, default);

        Assert.That(files.Select(_rig.PathOf), Is.EqualTo(files.Select(f => f.Path)), undone ? "finished" : "carried out at the next chance");
        Assert.That(_rig.Disk(), Has.Count.EqualTo(3));
    }

    [Test]
    public async Task NothingIsTouchedWhileATrackPlaysOrAPeerReceivesIt()
    {
        var files = await ScatterAsync();
        _rig.Rig.Playing.Play(files[1].Track);
        Assert.That(await _rig.PassAsync(), Is.Zero);
        Assert.That(files.Select(_rig.PathOf), Is.EqualTo(files.Select(f => f.Path)));

        _rig.Rig.Playing.Release();
        _rig.Rig.Uploads.Paths.Add(files[2].Path);
        await _rig.Albums.RunPlannedAsync(ownerOnly: false, null, default);
        Assert.That(files.Select(_rig.PathOf), Is.EqualTo(files.Select(f => f.Path)));

        _rig.Rig.Uploads.Paths.Clear();
        await _rig.Albums.RunPlannedAsync(ownerOnly: false, null, default);
        Assert.That(_rig.Disk(), Is.EqualTo(Gathered));
        Assert.That(_rig.Rig.Uploads.Held, Is.Empty);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task PlaybackOrATransferThatBeginsDuringTheCopiesStopsTheSwitch(bool playback)
    {
        var files = await ScatterAsync();
        var asked = 0;
        bool GoOn()
        {
            // Asked before each copy: the last one is being made when the owner presses play.
            if (++asked == 4)
            {
                if (playback)
                {
                    _rig.Rig.Playing.Play(files[0].Track);
                }
                else
                {
                    _rig.Rig.Uploads.Paths.Add(files[0].Path);
                }
            }

            return true;
        }

        foreach (var (id, _) in await _rig.Albums.DueAsync(default))
        {
            await _rig.Albums.CheckAsync(id, AlbumRig.Intent, GoOn, default);
        }

        Assert.That(asked, Is.GreaterThanOrEqualTo(4));
        Assert.That(files.Select(_rig.PathOf), Is.EqualTo(files.Select(f => f.Path)));
        Assert.That(_rig.Disk(), Has.Count.EqualTo(3), "no copy is left");
    }

    [Test]
    public async Task AnUndoWaitsForTheTrackAndSaysSo()
    {
        var files = await ScatterAsync();
        await _rig.PassAsync();
        _rig.Rig.Playing.Play(files[0].Track);

        Assert.That(await _rig.Albums.UndoAsync(_rig.ChangeId()), Is.EqualTo(TidyUndoResult.Busy));
        Assert.That(_rig.Disk(), Is.EqualTo(Gathered));

        _rig.Rig.Playing.Release();
        Assert.That(await _rig.Albums.UndoAsync(_rig.ChangeId()), Is.EqualTo(TidyUndoResult.Restored));
    }

    [Test]
    public async Task ATrackThatComesLaterJoinsItsAlbum()
    {
        var files = await ScatterAsync();
        await _rig.PassAsync();
        var album = _rig.AlbumOf(files[0]);
        var late = await _rig.AddAsync("Downloads/late.mp3", Four[2]);
        await _rig.ImportedTogetherAsync(late);

        Assert.That(await _rig.PassAsync(), Is.EqualTo(1));

        Assert.That(_rig.Relative(late), Is.EqualTo("Brad Sucks/2008 - Out of It/03 - rec song C.mp3"));
        Assert.That(_rig.AlbumOf(late), Is.EqualTo(album), "the same album of the library");
        Assert.That(files.Select(_rig.Relative), Is.EqualTo(Gathered), "the others stay where they are");

        Assert.That(await _rig.Albums.UndoAsync(_rig.ChangeId()), Is.EqualTo(TidyUndoResult.Restored));
        Assert.That(_rig.PathOf(late), Is.EqualTo(late.Path));
        Assert.That(files.Select(_rig.Relative), Is.EqualTo(Gathered));
    }

    [Test]
    public async Task ASingleStrangerIsLeftWhereItIs()
    {
        var alone = await _rig.AddAsync("Downloads/one.mp3", Four[2]);
        Assert.That(await _rig.PassAsync(), Is.Zero);
        Assert.That(_rig.PathOf(alone), Is.EqualTo(alone.Path));
    }

    [Test]
    public async Task ARecognizedTrackMakesThePassLookAgain()
    {
        var first = await _rig.AddAsync("Mix/a.mp3", Four[0]);
        var second = await _rig.AddAsync("Mix/b.mp3", Four[1], recognized: false);
        await _rig.PassAsync();
        Assert.That(_rig.PathOf(first), Is.EqualTo(first.Path));
        Assert.That(await _rig.Albums.DueAsync(default), Is.Empty);

        await _rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE file_analysis SET acoustid_state = 'confirmed', acoustid_recording_mbid = 'rec2' WHERE file_id = @f",
            ("@f", second.File)));

        Assert.That(await _rig.PassAsync(), Is.EqualTo(1));
        Assert.That(_rig.Disk(), Is.EqualTo(Gathered.Take(2)));
    }

    [Test]
    public async Task ATrackTheOwnerEditedStaysAndTheOthersAreGathered()
    {
        var files = await ScatterAsync();
        await _rig.Library.Writer.ExecuteAsync(c => c.Execute(
            "INSERT INTO enrichment_item (file_id, outcome, created_at, updated_at) VALUES (@f, 'kept', 0, 0) ON CONFLICT (file_id) DO UPDATE SET outcome = 'kept'", ("@f", files[1].File)));
        var tags = _rig.TagsOf(files[1]).Digest();

        Assert.That(await _rig.PassAsync(), Is.EqualTo(1));

        Assert.That(_rig.PathOf(files[1]), Is.EqualTo(files[1].Path));
        Assert.That(_rig.TagsOf(files[1]).Digest(), Is.EqualTo(tags));
        Assert.That(new[] { files[0], files[2] }.Select(_rig.Relative), Is.EqualTo(new[] { Gathered[0], Gathered[2] }));
        Assert.That(_rig.Library.Read(c => c.Query("SELECT matched, total FROM album_change", r => (r.GetInt32(0), r.GetInt32(1))).Single()), Is.EqualTo((2, 4)));
    }

    [Test]
    public async Task AFileWithoutAPlaceInTheLibraryInTheWayMakesTheAlbumWait()
    {
        var files = await ScatterAsync();
        var stranger = _rig.Library.Lib(Gathered[0].Split('/'));
        Directory.CreateDirectory(Path.GetDirectoryName(stranger)!);
        File.WriteAllText(stranger, "not music");

        Assert.That(await _rig.PassAsync(), Is.Zero);
        Assert.That(files.Select(_rig.PathOf), Is.EqualTo(files.Select(f => f.Path)));
        Assert.That(File.ReadAllText(stranger), Is.EqualTo("not music"));

        File.Delete(stranger);
        await _rig.Albums.RunPlannedAsync(ownerOnly: false, null, default);
        Assert.That(_rig.Disk(), Is.EqualTo(Gathered));
    }

    [Test]
    public async Task TwoTracksThatTradeTheirNumbersTradeTheirFiles()
    {
        var one = await _rig.AddAsync("Brad Sucks/2008 - Out of It/02 - same.mp3", Four[0] with { Title = "same" }, "Out of It", 2, year: 2008, albumArtist: AlbumRig.Artist);
        var two = await _rig.AddAsync("Brad Sucks/2008 - Out of It/01 - same.mp3", Four[1] with { Title = "same" }, "Out of It", 1, year: 2008, albumArtist: AlbumRig.Artist);
        var (first, second) = (File.ReadAllBytes(one.Path).Length, File.ReadAllBytes(two.Path).Length);

        Assert.That(await _rig.PassAsync(), Is.EqualTo(1));

        Assert.That((_rig.Relative(one), _rig.Relative(two)), Is.EqualTo(("Brad Sucks/2008 - Out of It/01 - same.mp3", "Brad Sucks/2008 - Out of It/02 - same.mp3")));
        Assert.That((_rig.TagsOf(one).TrackNumber, _rig.TagsOf(two).TrackNumber), Is.EqualTo(((int?)1, (int?)2)));
        Assert.That(_rig.Disk(), Has.Count.EqualTo(2), $"{first} {second}");

        Assert.That(await _rig.Albums.UndoAsync(_rig.ChangeId()), Is.EqualTo(TidyUndoResult.Restored));
        Assert.That((_rig.PathOf(one), _rig.PathOf(two)), Is.EqualTo((one.Path, two.Path)));
    }

    [TestCase(FileRewriter.CrashAlbumReady)]
    [TestCase(FileRewriter.CrashAlbumSwitched)]
    [TestCase(FileRewriter.CrashAlbumRemoved)]
    public async Task ACrashWhileFilesTradePlacesLosesNone(string step)
    {
        var one = await _rig.AddAsync("Brad Sucks/2008 - Out of It/02 - same.mp3", Four[0] with { Title = "same" }, "Out of It", 2, year: 2008, albumArtist: AlbumRig.Artist);
        var two = await _rig.AddAsync("Brad Sucks/2008 - Out of It/01 - same.mp3", Four[1] with { Title = "same" }, "Out of It", 1, year: 2008, albumArtist: AlbumRig.Artist);
        _rig.Build(step);
        Assert.ThrowsAsync<SimulatedCrash>(_rig.PassAsync);
        _rig.Build();
        await _rig.Rig.Rewriter.RecoverAsync(default);
        await _rig.Albums.RunPlannedAsync(ownerOnly: false, null, default);

        Assert.That((_rig.TagsOf(one).TrackNumber, _rig.TagsOf(two).TrackNumber), Is.EqualTo(((int?)1, (int?)2)));
        Assert.That(_rig.Disk(), Is.EqualTo(new[] { "Brad Sucks/2008 - Out of It/01 - same.mp3", "Brad Sucks/2008 - Out of It/02 - same.mp3" }));
        Assert.That(_rig.TagsOf(one).TrackNumber, Is.EqualTo(1));
    }

    [Test]
    public async Task NamesThatDifferByCaseByTheFormOfALetterOrWereCutGetTheirOwnFiles()
    {
        var longName = new string('я', 200);
        AlbumRig.Song[] songs = [new("n1", "Song"), new("n2", "SONG"), new("n3", "Caf\u00e9"), new("n4", "Cafe\u0301"), new("n5", longName + "1"), new("n6", longName + "2")];
        // No numbers in the names: one disc of an album whose numbers are all one is not possible, so each pair is told apart by its number.
        _rig.Knows("names", "Names", AlbumRig.Artist, ("names-e", "2001", [songs]));
        var files = new List<AlbumRig.Added>();
        foreach (var (song, index) in songs.Select((s, i) => (s, i)))
        {
            files.Add(await _rig.AddAsync($"Mess/{index}.mp3", song));
        }

        Assert.That(await _rig.PassAsync(), Is.EqualTo(1));

        var keys = files.Select(f => FileRewriter.PathKey(_rig.PathOf(f))).ToList();
        Assert.That(keys.Distinct().Count(), Is.EqualTo(6));
        Assert.That(files.Select(f => File.Exists(_rig.PathOf(f))), Is.All.True);
    }

    [Test]
    public void PlacesWithOneNameAreToldApart()
    {
        var root = _rig.Library.LibraryRoot;
        PocketMusic.Core.Library.Tags.TagSnapshot Tags(string title) => new() { Title = title, Artists = ["A"], Album = "B" };
        var targets = _rig.Rig.Rewriter.AlbumTargets(
        [
            (1, Path.Combine(root, "x/1.mp3"), Tags("Song")), (2, Path.Combine(root, "x/2.mp3"), Tags("SONG")), (3, Path.Combine(root, "x/3.mp3"), Tags("Caf\u00e9")),
            (4, Path.Combine(root, "x/4.mp3"), Tags("Cafe\u0301")), (5, Path.Combine(root, "x/5.mp3"), Tags(new string('я', 200) + "1")),
            (6, Path.Combine(root, "x/6.mp3"), Tags(new string('я', 200) + "2")), (7, Path.Combine(root, "x/7.flac"), Tags("Song")), (8, "/elsewhere/8.mp3", Tags("Song")),
        ]);

        Assert.That(targets.Values.Select(FileRewriter.PathKey).Distinct().Count(), Is.EqualTo(8));
        Assert.That(Path.GetFileName(targets[2]), Is.EqualTo("SONG (2).mp3"));
        Assert.That(Path.GetFileName(targets[7]), Is.EqualTo("Song.flac"));
        Assert.That(targets[8], Is.EqualTo("/elsewhere/8.mp3"), "a file outside the collection stays");
        Assert.That(targets.Values.Select(Path.GetFileName).Max(n => System.Text.Encoding.UTF8.GetByteCount(n!)), Is.LessThanOrEqualTo(255));
    }

    [Test]
    public async Task TwoQualitiesOfOneSongAreBothKeptAndPeersSeeTheBetter()
    {
        var mp3 = await _rig.AddAsync("Mess/a.mp3", Four[0]);
        var flac = await _rig.AddAsync("Mess/a.flac", Four[0], basis: "plain.flac");
        var other = await _rig.AddAsync("Mess/b.mp3", Four[1]);

        Assert.That(await _rig.PassAsync(), Is.EqualTo(1));

        string[] all = ["Brad Sucks/2008 - Out of It/01 - rec song A.flac", .. Gathered.Take(2)];
        Assert.That(_rig.Disk(), Is.EqualTo(all.Order(StringComparer.Ordinal)));
        Assert.That(await _rig.SharedAsync(), Is.EqualTo(new[] { all[0], Gathered[1] }));
        Assert.That(new[] { mp3, flac, other }.Select(_rig.AlbumOf).Distinct().Count(), Is.EqualTo(1));
        Assert.That(await _rig.PassAsync(), Is.Zero);

        Assert.That(flac.Track, Is.EqualTo(mp3.Track), "the library knew them as one track");

        Assert.That(await _rig.Albums.UndoAsync(_rig.ChangeId()), Is.EqualTo(TidyUndoResult.Restored));
        Assert.That(await _rig.SharedAsync(), Is.EqualTo(new[] { "Mess/a.mp3", "Mess/b.mp3" }));
        Assert.That(_rig.Disk(), Is.EqualTo(new[] { "Mess/a.flac", "Mess/a.mp3", "Mess/b.mp3" }));
    }

    [Test]
    public async Task TwoTracksOfOneSongAreToldApartInTheShareUntilTheBetterGoes()
    {
        var mp3 = await _rig.AddAsync("Mess/a.mp3", Four[0], title: "Other name");
        var flac = await _rig.AddAsync("Mess/a.flac", Four[0], basis: "plain.flac");
        await _rig.AddAsync("Mess/b.mp3", Four[1]);
        Assert.That(flac.Track, Is.Not.EqualTo(mp3.Track));

        Assert.That(await _rig.PassAsync(), Is.EqualTo(1));

        Assert.That(await _rig.SharedAsync(), Is.EqualTo(new[] { "Brad Sucks/2008 - Out of It/01 - rec song A.flac", Gathered[1] }));
        Assert.That(_rig.Disk(), Has.Count.EqualTo(3));
        await _rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE track SET state = 'trashed' WHERE id = @t", ("@t", flac.Track)));
        Assert.That(await _rig.SharedAsync(), Is.EqualTo(new[] { "Brad Sucks/2008 - Out of It/01 - Other name.mp3", Gathered[1] }));
    }

    [Test]
    public async Task AFormatWithoutWritableTagsIsMovedByItsPlace()
    {
        var wma = await _rig.AddAsync("Mess/a.wma", Four[0], basis: "audio.wma");
        var other = await _rig.AddAsync("Mess/b.mp3", Four[1]);
        var bytes = File.ReadAllBytes(wma.Path);

        var gathered = await _rig.PassAsync();

        TestContext.Out.WriteLine(string.Join('\n', _rig.Disk()));
        Assert.That(gathered, Is.EqualTo(1));
        Assert.That(File.ReadAllBytes(_rig.PathOf(wma)), Is.EqualTo(bytes));
        Assert.That(_rig.AlbumOf(wma), Is.EqualTo(_rig.AlbumOf(other)));
        Assert.That(await _rig.PassAsync(), Is.Zero);
    }

    [Test]
    public async Task EditionsThatFitEquallyAreOfferedAndTheChosenOneIsMade()
    {
        _rig.Knows("twice", "Twice", AlbumRig.Artist, ("short", "2001", [AlbumRig.Songs(3, "two")]), ("long", "2005", [AlbumRig.Songs(5, "two")]));
        var songs = AlbumRig.Songs(5, "two");
        var files = new[] { await _rig.AddAsync("Mess/a.mp3", songs[0]), await _rig.AddAsync("Mess/b.mp3", songs[1]) };

        Assert.That(await _rig.PassAsync(), Is.Zero);
        Assert.That(files.Select(_rig.PathOf), Is.EqualTo(files.Select(f => f.Path)));
        var offer = _rig.ChangeId("offer");
        var editions = System.Text.Json.JsonSerializer.Deserialize(_rig.Library.Read(c => c.Scalar<string>("SELECT candidates FROM album_change WHERE id = @i", ("@i", offer)))!,
            AlbumEditionJson.Default.ListAlbumEdition)!;
        Assert.That(editions.Select(e => (e.Id, e.Year, e.Matched, e.Total)), Is.EqualTo(new[] { ("short", (int?)2001, 2, 3), ("long", (int?)2005, 2, 5) }));

        // «Оставить как есть» and its undo.
        var undo = await _rig.Albums.KeepAsync(offer);
        Assert.That(Count("SELECT count(*) FROM album_change WHERE state = 'offer'"), Is.Zero);
        await undo.UndoAsync();
        Assert.That(Count("SELECT count(*) FROM album_change WHERE state = 'offer'"), Is.EqualTo(1));

        Assert.That(await _rig.Albums.ChooseAsync(offer, editions[1]), Is.EqualTo(AlbumGatherResult.Gathered));
        Assert.That(_rig.Disk(), Is.EqualTo(new[] { "Brad Sucks/2005 - Twice/01 - two song A.mp3", "Brad Sucks/2005 - Twice/02 - two song B.mp3" }));
        Assert.That(_rig.TagsOf(files[0]).TrackTotal, Is.EqualTo(5));
        Assert.That(Count("SELECT count(*) FROM album_change WHERE state = 'offer'"), Is.Zero);
        Assert.That(await _rig.PassAsync(), Is.Zero);
    }

    [Test]
    public async Task AChosenEditionWaitsForTheTrackThatPlays()
    {
        _rig.Knows("twice", "Twice", AlbumRig.Artist, ("short", "2001", [AlbumRig.Songs(3, "two")]), ("long", "2005", [AlbumRig.Songs(5, "two")]));
        var songs = AlbumRig.Songs(5, "two");
        var files = new[] { await _rig.AddAsync("Mess/a.mp3", songs[0]), await _rig.AddAsync("Mess/b.mp3", songs[1]) };
        await _rig.PassAsync();
        _rig.Rig.Playing.Play(files[0].Track);

        var choice = new AlbumEdition("long", "Twice", 2005, "US", 1, 5, 2, "twice");
        Assert.That(await _rig.Albums.ChooseAsync(_rig.ChangeId("offer"), choice), Is.EqualTo(AlbumGatherResult.Waiting));

        _rig.Rig.Playing.Release();
        await _rig.Albums.RunPlannedAsync(ownerOnly: true, null, default);
        Assert.That(_rig.Disk(), Is.EqualTo(new[] { "Brad Sucks/2005 - Twice/01 - two song A.mp3", "Brad Sucks/2005 - Twice/02 - two song B.mp3" }));
    }

    [Test]
    public async Task ACoherentAlbumInSeveralFoldersIsBroughtTogetherWithoutAskingAnyone()
    {
        var one = await _rig.AddAsync("Brad Sucks/2008 - Out of It/01 - rec song A.mp3", Four[0], "Own rip", 1, year: 2010, recognized: false, albumArtist: "Me");
        var two = await _rig.AddAsync("Downloads/x.mp3", Four[1], "Own rip", 2, year: 2010, recognized: false, albumArtist: "Me");
        var digests = new[] { _rig.TagsOf(one).Digest(), _rig.TagsOf(two).Digest() };

        Assert.That(await _rig.PassAsync(), Is.EqualTo(1));

        Assert.That(_rig.Disk(), Is.EqualTo(new[] { "Me/2010 - Own rip/01 - rec song A.mp3", "Me/2010 - Own rip/02 - rec song B.mp3" }));
        Assert.That(new[] { _rig.TagsOf(one).Digest(), _rig.TagsOf(two).Digest() }, Is.EqualTo(digests));
        Assert.That(_rig.Rig.Network.Requests, Is.Empty);
        Assert.That(await _rig.Albums.UndoAsync(_rig.ChangeId()), Is.EqualTo(TidyUndoResult.Restored));
        Assert.That((_rig.PathOf(one), _rig.PathOf(two)), Is.EqualTo((one.Path, two.Path)));
    }

    [Test]
    public async Task WithoutMusicBrainzTheImportWaitsAndIsGatheredLater()
    {
        var files = await ScatterAsync();
        _rig.Rig.Network.Offline = true;
        Assert.That(await _rig.PassAsync(), Is.Zero);
        Assert.That(await _rig.Albums.DueAsync(default), Has.Count.EqualTo(1), "it keeps its turn");
        Assert.That(files.Select(_rig.PathOf), Is.EqualTo(files.Select(f => f.Path)));

        _rig.Rig.Network.Offline = false;
        Assert.That(await _rig.PassAsync(), Is.EqualTo(1));
    }

    [Test]
    public async Task PlaylistsTheirFilesPinsAndTheResumePointFollowTheTracks()
    {
        var files = await ScatterAsync();
        await _rig.Library.Writer.ExecuteAsync(c =>
        {
            c.Execute("INSERT INTO playlist (id, name) VALUES (10, 'Test')");
            foreach (var (file, index) in files.Select((f, i) => (f, i)))
            {
                c.Execute("INSERT INTO playlist_item (playlist_id, pos, track_id) VALUES (10, @i, @t)", ("@t", file.Track), ("@i", index));
            }

            c.Execute("INSERT INTO pin (position, target_type, target_id, tap_action) VALUES (0, 'release', @r, 'open')", ("@r", _rig.AlbumOf(files[2])));
        });
        await _rig.Rig.Playlists.ExportAsync(_rig.Library.CollectionRoot);

        await _rig.PassAsync();

        var exported = await File.ReadAllTextAsync(Path.Combine(_rig.Library.CollectionRoot, "Playlists", "Test.m3u8"));
        Assert.Multiple(() =>
        {
            Assert.That(_rig.Library.Read(c => c.Query("SELECT track_id FROM playlist_item WHERE playlist_id = 10 ORDER BY pos", r => r.GetInt64(0))),
                Is.EqualTo(files.Select(f => f.Track)), "the tracks keep their numbers");
            Assert.That(Gathered.Select(exported.Contains), Is.All.True, exported);
            Assert.That(_rig.Library.Read(c => c.Scalar<long?>("SELECT target_id FROM pin")), Is.EqualTo(_rig.AlbumOf(files[0])));
        });
    }

    // The cover

    private void Front(string edition, int side) => CoverPolicyTests.Image(_rig.Rig, $"/release/{edition}/front-1200", CoverFixtures.Image(side));

    private string?[] PicturesOf(params AlbumRig.Added[] files) => [.. files.Select(f => _rig.TagsOf(f).Artwork?.Sha256)];

    [Test]
    public async Task DifferentCoversGiveWayToTheFrontOfTheEditionInTheFilesAndComeBack()
    {
        Front(Edition, 1200);
        AlbumRig.Added[] files =
        [
            await _rig.AddAsync("Mess/a.mp3", Four[0], picture: CoverFixtures.Image(300)), await _rig.AddAsync("Mess/b.mp3", Four[1]),
            await _rig.AddAsync("Mess/c.mp3", Four[2], picture: CoverFixtures.Image(900)),
        ];
        var before = PicturesOf(files);

        Assert.That(await _rig.PassAsync(), Is.EqualTo(1), () => string.Join('\n', _rig.Library.Log.Entries));

        var front = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(CoverFixtures.Image(1200)));
        Assert.That(PicturesOf(files), Is.All.EqualTo(front));
        Assert.That(_rig.Library.Read(c => c.Scalar<long>("SELECT a.width FROM release r JOIN artwork a ON a.id = r.artwork_id")), Is.EqualTo(1200));

        Assert.That(await _rig.Albums.UndoAsync(_rig.ChangeId()), Is.EqualTo(TidyUndoResult.Restored));
        Assert.That(PicturesOf(files), Is.EqualTo(before));
        await _rig.Albums.CleanAsync();
        Assert.That(await _rig.PassAsync(), Is.Zero);
    }

    // The library has no hash of the files. Another program changes one, with the same size and time, after its tags were read and before the album is planned.
    [TestCase(false)]
    [TestCase(true)]
    public async Task AnAlbumIsForTheBytesItsTagsWereReadFrom(bool undo)
    {
        AlbumRig.Added[] files = [await _rig.AddAsync("Mess/a.mp3", Four[0], picture: CoverFixtures.Image(300)), await _rig.AddAsync("Mess/b.mp3", Four[1])];
        if (undo)
        {
            Assert.That(await _rig.PassAsync(), Is.EqualTo(1));
        }

        await _rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE file SET sha256 = NULL"));
        var path = _rig.PathOf(files[0]);
        var changed = default(string);
        void Change()
        {
            if (changed is null)
            {
                var time = File.GetLastWriteTimeUtc(path);
                var bytes = File.ReadAllBytes(path);
                bytes[^200] ^= 0xFF;
                File.WriteAllBytes(path, bytes);
                File.SetLastWriteTimeUtc(path, time);
                changed = _rig.Rig.Files.ComputeSha256(path);
            }
        }

        if (undo)
        {
            // The last thing read before the undo is planned is the second file.
            var second = _rig.PathOf(files[1]);
            _rig.Rig.Files.HashHook = hashed =>
            {
                if (hashed == second)
                {
                    Change();
                }
            };
            Assert.That(await _rig.Albums.UndoAsync(_rig.ChangeId()), Is.Not.EqualTo(TidyUndoResult.Restored));
        }
        else
        {
            _rig.Rig.Network.Route(FakeWeb.Path($"/release/{Edition}/front-1200"), _ =>
            {
                Change();
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(CoverFixtures.Image(1200)) };
            });
            Assert.That(await _rig.PassAsync(), Is.Zero);
        }

        Assert.That(changed, Is.Not.Null);
        Assert.That((_rig.PathOf(files[0]), _rig.Rig.Files.ComputeSha256(path)), Is.EqualTo((path, changed)), "nothing was written over the newer bytes");
    }

    [Test]
    public async Task AFileTheLibraryHasNotReadSinceItChangedWaitsForTheScanner()
    {
        var files = await ScatterAsync();
        new ATL.Track(files[0].Path) { Genre = "Rock" }.Save();
        File.SetLastWriteTimeUtc(files[0].Path, DateTime.UtcNow.AddHours(1));
        var changed = _rig.Rig.Files.ComputeSha256(files[0].Path);

        await _rig.PassAsync();

        Assert.That((_rig.PathOf(files[0]), _rig.Rig.Files.ComputeSha256(files[0].Path)), Is.EqualTo((files[0].Path, changed)));
        Assert.That(await _rig.Albums.DueAsync(default), Is.Not.Empty, "the import keeps its turn");
    }

    // The owner chose a picture for one track of the mess, before anything was an album.
    [Test]
    public async Task ThePictureTheOwnerChoseForATrackKeepsOthersOutOfTheAlbum()
    {
        Front(Edition, 1200);
        AlbumRig.Added[] files =
        [
            await _rig.AddAsync("Mess/a.mp3", Four[0], picture: CoverFixtures.Image(300)), await _rig.AddAsync("Mess/b.mp3", Four[1], picture: CoverFixtures.Image(320)),
            await _rig.AddAsync("Mess/c.mp3", Four[2]),
        ];
        var before = PicturesOf(files);
        await _rig.Library.Writer.ExecuteAsync(c => c.Execute("INSERT INTO owner_edit (file_id, revision, updated_at, cover) VALUES (@f, 1, 1, 1)", ("@f", files[0].File)));

        Assert.That(await _rig.PassAsync(), Is.EqualTo(1));

        Assert.That(PicturesOf(files), Is.EqualTo(before));
        Assert.That(_rig.Rig.Network.CoverArtCalls, Is.Zero);
    }

    [Test]
    public async Task TheGoodCoverOfMostTracksIsSpreadWithoutTheArchive()
    {
        var picture = CoverFixtures.Image(900);
        AlbumRig.Added[] files =
        [
            await _rig.AddAsync("Mess/a.mp3", Four[0], picture: picture), await _rig.AddAsync("Mess/b.mp3", Four[1], picture: picture), await _rig.AddAsync("Mess/c.mp3", Four[2]),
        ];
        var good = PicturesOf(files)[0];

        await _rig.PassAsync();

        Assert.That(PicturesOf(files), Is.All.EqualTo(good));
    }

    [Test]
    public async Task OneGoodCoverIsLeftAlone()
    {
        Front(Edition, 1200);
        var picture = CoverFixtures.Image(900);
        AlbumRig.Added[] files = [await _rig.AddAsync("Mess/a.mp3", Four[0], picture: picture), await _rig.AddAsync("Mess/b.mp3", Four[1], picture: picture)];
        var before = PicturesOf(files);

        await _rig.PassAsync();

        Assert.That(PicturesOf(files), Is.EqualTo(before));
        Assert.That(_rig.Rig.Network.CoverArtCalls, Is.Zero);
    }

    private TidyCovers Covers() => new(_rig.Library.Writer, _rig.Rig.Covers, new PocketMusic.Core.Library.Import.AlbumCoverPublisher(_rig.Library.Writer, _rig.Rig.Files,
        _rig.Library.Thumbnails, _rig.Library.Events, _rig.Library.Log.For<PocketMusic.Core.Library.Import.AlbumCoverPublisher>(), tags: _rig.Library.Tags), _rig.Rig.Services,
        _rig.Library.Events, _rig.Library.Time, _rig.Library.Log.For<TidyCovers>(), albums: _rig.Albums);

    [TestCase(false)]
    [TestCase(true)]
    public async Task AReplacedCoverGoesIntoTheFilesAndUndoPutsTheOldPictureBack(bool played)
    {
        CoverPolicyTests.Image(_rig.Rig, $"/release/{CoverPolicyTests.Release}/front-1200", CoverFixtures.Image(1200));
        var release = await CoverPolicyTests.AlbumAsync(_rig.Rig, picture: CoverFixtures.Image(300));
        var (path, track) = _rig.Library.Read(c => c.Query("SELECT f.path, tf.track_id FROM file f JOIN track_file tf ON tf.file_id = f.id", r => (r.GetString(0), r.GetInt64(1))).Single());
        var before = _rig.Rig.TagsOf(path);
        if (played)
        {
            _rig.Rig.Playing.Play(track);
        }

        Assert.That(await Covers().CheckAsync(release, AlbumRig.Intent, default), Is.True);
        if (played)
        {
            Assert.That(_rig.Rig.TagsOf(path).Artwork, Is.EqualTo(before.Artwork), "the file waits for the track");
            _rig.Rig.Playing.Release();
            await _rig.Albums.RunPlannedAsync(ownerOnly: false, null, default);
        }

        var after = _rig.Rig.TagsOf(path);
        Assert.That((after.Artwork!.Width, after.Title, after.Album), Is.EqualTo(((int?)1200, before.Title, before.Album)));
        Assert.That(_rig.Library.Read(c => c.Scalar<long>("SELECT a.width FROM release r JOIN artwork a ON a.id = r.artwork_id WHERE r.id = @r", ("@r", release))), Is.EqualTo(1200));
        Assert.That(Count("SELECT count(*) FROM enrichment_item WHERE outcome = 'kept'"), Is.Zero, "the owner did not edit it");

        Assert.That(await Covers().UndoAsync(release), Is.EqualTo(TidyUndoResult.Restored));
        Assert.That(_rig.Rig.TagsOf(path).Digest(), Is.EqualTo(before.Digest()));
        Assert.That(_rig.Library.Read(c => c.Scalar<long>("SELECT a.width FROM release r JOIN artwork a ON a.id = r.artwork_id WHERE r.id = @r", ("@r", release))), Is.EqualTo(300));
    }

    [Test]
    public async Task AReplacedCoverLeavesTheBookletAndComesBackWithItsDescription()
    {
        CoverPolicyTests.Image(_rig.Rig, $"/release/{CoverPolicyTests.Release}/front-1200", CoverFixtures.Image(1200));
        var release = await CoverPolicyTests.AlbumAsync(_rig.Rig, picture: CoverFixtures.Image(300));
        var path = _rig.Library.Read(c => c.Scalar<string>("SELECT path FROM file"))!;
        TagWriterTests.AddPictures(path);
        await _rig.Library.ScanAsync();
        var before = TagWriterTests.PicturesOf(path);
        var old = TagWriterTests.Sha(CoverFixtures.Image(300));

        Assert.That(await Covers().CheckAsync(release, AlbumRig.Intent, default), Is.True);

        var after = TagWriterTests.PicturesOf(path);
        Assert.That(after.Select(p => p.Sha), Has.Member(TagWriterTests.Sha(CoverFixtures.Image(1200))).And.No.Member(old));
        Assert.That(before.Where(p => p.Sha != old), Is.SubsetOf(after));
        Assert.That(await Covers().UndoAsync(release), Is.EqualTo(TidyUndoResult.Restored));
        Assert.That(TagWriterTests.PicturesOf(path), Is.EqualTo(before));
    }

    // Together with the names

    private TidyFixes Names() => new(_rig.Library.Writer, _rig.Rig.Rewriter, _rig.Library.Tags, _rig.Rig.Services, _rig.Library.Time, _rig.Library.Log.For<TidyFixes>(),
        _rig.Rig.Client, analysisOn: () => false, gathersAlbums: true);

    [TestCase(false)]
    [TestCase(true)]
    public async Task AnAlbumDoesNotWaitForATidiedNameThatIsTaken(bool tagsToo)
    {
        var files = await ScatterAsync();
        var edit = new Core.Metadata.Enrichment.TagEdit { TargetPath = _rig.Library.Lib("Music", "taken.mp3"), Tidy = true, Title = tagsToo ? "Another title" : null };
        await _rig.Library.Writer.ExecuteAsync(c => c.Execute(
            "INSERT OR REPLACE INTO enrichment_item (file_id, outcome, write_state, write_tags, created_at, updated_at) VALUES (@f, 'found', 'pending', @t, 0, 0)",
            ("@f", files[1].File), ("@t", System.Text.Json.JsonSerializer.Serialize(edit, Core.Metadata.Enrichment.TagEditJson.Default.TagEdit))));

        Assert.That(await _rig.PassAsync(), Is.EqualTo(tagsToo ? 0 : 1), "tags that are not in the file yet come first");

        if (!tagsToo)
        {
            Assert.That(_rig.Disk(), Is.EqualTo(Gathered));
            Assert.That(Count("SELECT count(*) FROM enrichment_item WHERE write_state IS NOT NULL"), Is.Zero, "the place in the album gave it another name");
        }
    }

    [Test]
    public async Task TheAlbumWaitsForTheNamesAndUndoOfANameKeepsTheAlbum()
    {
        var untidy = await _rig.AddAsync("Mess/x.mp3", Four[0], title: "rec song A (Official Video)");
        var other = await _rig.AddAsync("Mess/y.mp3", Four[1]);
        Assert.That(await _rig.Albums.DueAsync(default), Is.Empty, "the names come first");

        Assert.That(await Names().TidyAsync(untidy.File, AlbumRig.Intent, default), Is.EqualTo(TidyStep.Fixed));
        Assert.That(_rig.TagsOf(untidy).Title, Is.EqualTo("rec song A"));
        Assert.That(await _rig.PassAsync(), Is.EqualTo(1));
        Assert.That(_rig.Disk(), Is.EqualTo(Gathered.Take(2)));

        Assert.That(await Names().UndoAsync(untidy.File), Is.EqualTo(TidyUndoResult.Restored));
        var tags = _rig.TagsOf(untidy);
        Assert.That((tags.Title, tags.Album, tags.TrackNumber), Is.EqualTo(("rec song A (Official Video)", "Out of It", (int?)1)));
        Assert.That(_rig.AlbumOf(untidy), Is.EqualTo(_rig.AlbumOf(other)));
        Assert.That(Path.GetDirectoryName(_rig.Relative(untidy)), Is.EqualTo("Brad Sucks/2008 - Out of It"), "the place in the album stays");
    }

    [Test]
    public async Task AfterTheAlbumIsTakenBackTheNameCanBeTakenBackToo()
    {
        var untidy = await _rig.AddAsync("Mess/x.mp3", Four[0], title: "rec song A (Official Video)");
        await _rig.AddAsync("Mess/y.mp3", Four[1]);
        var before = _rig.TagsOf(untidy).Digest();
        await Names().TidyAsync(untidy.File, AlbumRig.Intent, default);
        await _rig.PassAsync();

        Assert.That(await _rig.Albums.UndoAsync(_rig.ChangeId()), Is.EqualTo(TidyUndoResult.Restored));
        Assert.That(await Names().UndoAsync(untidy.File), Is.EqualTo(TidyUndoResult.Restored));

        Assert.That((_rig.PathOf(untidy), _rig.TagsOf(untidy).Digest()), Is.EqualTo((untidy.Path, before)));
    }

    private static readonly IReadOnlyList<AlbumRig.Song> Numbered =
        [new AlbumRig.Song("num1", "1 Rings"), new AlbumRig.Song("num2", "2 Rings"), new AlbumRig.Song("num3", "3 Rings"), new AlbumRig.Song("num4", "4 Rings")];

    private IReadOnlyList<TidyCandidate> Untidy() => [.. _rig.Library.Read(c => TidyNames.Read(c)).Where(n => n.Offered)];

    // The number of the track comes into the tags with the album, and the title begins with the same number.
    [Test]
    public async Task ANumberThatBelongsToTheTitleStaysWhenTheAlbumIsGathered()
    {
        _rig.Knows("numbered", "Rings", AlbumRig.Artist, ("7c0f4a1e-90c4-4a4f-8d55-2b8a3d6a7e01", "2008-03-02", [Numbered]));
        var files = new List<AlbumRig.Added>();
        foreach (var song in Numbered)
        {
            files.Add(await _rig.AddAsync($"Mess {song.Recording}/{song.Recording}.mp3", song));
        }

        await _rig.ImportedTogetherAsync([.. files]);
        await _rig.PassAsync();

        Assert.That(_rig.Disk(), Is.EqualTo(Enumerable.Range(1, 4).Select(i => $"Brad Sucks/2008 - Rings/0{i} - {i} Rings.mp3")));
        Assert.That(Untidy(), Is.Empty, "MusicBrainz names the tracks so");
        _rig.Rig.Network.Offline = true;
        foreach (var file in files)
        {
            Assert.That(await Names().TidyAsync(file.File, AlbumRig.Intent, default), Is.EqualTo(TidyStep.Nothing));
        }

        Assert.That(files.Select(f => _rig.TagsOf(f).Title), Is.EqualTo(Numbered.Select(s => s.Title)));
    }

    // The rules see a number of a track, MusicBrainz the title: there is nothing to fix, to show or to take back.
    [Test]
    public async Task ATitleMusicBrainzConfirmsIsNotCalledFixed()
    {
        _rig.Knows("numbered", "Rings", AlbumRig.Artist, ("7c0f4a1e-90c4-4a4f-8d55-2b8a3d6a7e01", "2008-03-02", [Numbered]));
        var file = await _rig.AddAsync("Mess/rings.mp3", Numbered[1], album: "Rings", number: 2);
        await _rig.AddAsync("Mess/other.mp3", Numbered[0], album: "Rings", number: 1);
        await _rig.AddAsync("Mess/third.mp3", Numbered[2], album: "Rings", number: 3);
        Assert.That(Untidy(), Is.Not.Empty);
        var before = _rig.TagsOf(file).Digest();

        Assert.That(await Names().TidyAsync(file.File, AlbumRig.Intent, default), Is.EqualTo(TidyStep.Nothing));

        Assert.Multiple(() =>
        {
            Assert.That(Untidy().Select(n => n.FileId), Has.None.EqualTo(file.File));
            Assert.That(_rig.Library.Read(c => HealthQueries.Items(c, HealthCategory.AutoFixed)), Is.Empty);
            Assert.That((_rig.PathOf(file), _rig.TagsOf(file).Digest()), Is.EqualTo((file.Path, before)));
        });
    }
}
