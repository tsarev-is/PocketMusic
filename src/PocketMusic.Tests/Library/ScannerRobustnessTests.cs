using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Scanning;

namespace PocketMusic.Tests.Library;

/// <summary>
/// Scanner edge cases: storage lost mid-scan, unreadable folders, scoped scans, replaced files and moves.
/// </summary>
public sealed class ScannerRobustnessTests
{
    private TempLibrary _library = null!;

    [SetUp]
    public async Task Create()
    {
        _library = await TempLibrary.CreateAsync(options: new ScannerOptions { BatchSize = 1 });
    }

    [TearDown]
    public async Task Dispose()
    {
        await _library.DisposeAsync();
    }

    [Test]
    public async Task AccessRevokedAfterListingBeforeCommit_WritesNothing()
    {
        AudioFiles.Tagged(_library.Lib("A", "01.mp3"), title: "Kept");
        await _library.ScanAsync();
        File.Delete(_library.Lib("A", "01.mp3"));
        AudioFiles.Tagged(_library.Lib("A", "02.mp3"), title: "New 2");
        AudioFiles.Tagged(_library.Lib("A", "03.mp3"), title: "New 3");
        _library.Progress.Changed += (_, state) =>
        {
            if (state.Phase == ScanPhase.Reading)
            {
                _library.Storage.HasCollectionAccess = false;
            }
        };

        var result = await _library.ScanAsync();

        var tracks = await _library.Queries.GetAllTracksAsync();
        Assert.Multiple(() =>
        {
            Assert.That(result.SkipReason, Is.EqualTo(ScanSkipReason.Interrupted));
            Assert.That(tracks.Select(t => t.Title), Is.EqualTo(new[] { "Kept" }));
            Assert.That(tracks.Single().Status, Is.EqualTo("visible"), "Nothing is marked missing.");
        });
    }

    [Test]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task UnreadableFolder_ItsTracksAreNotMarkedMissing()
    {
        AudioFiles.Tagged(_library.Lib("Locked", "Inner", "01.mp3"), title: "Deep");
        AudioFiles.Tagged(_library.Lib("Locked", "02.mp3"), title: "Shallow");
        await _library.ScanAsync();
        var locked = _library.Lib("Locked");
        File.SetUnixFileMode(locked, UnixFileMode.None);
        try
        {
            var result = await _library.ScanAsync();

            var tracks = await _library.Queries.GetAllTracksAsync();
            Assert.Multiple(() =>
            {
                Assert.That(result.MissingFiles, Is.Zero);
                Assert.That(tracks.Select(t => t.Status), Has.All.EqualTo("visible"));
            });
        }
        finally
        {
            File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Test]
    public async Task ScopedScanOfDotFolderOrOutsidePath_IndexesNothing()
    {
        AudioFiles.Tagged(_library.Lib(".stfolder", "01.mp3"), title: "Hidden");
        AudioFiles.Tagged(Path.Combine(_library.InboxRoot, "02.mp3"), title: "Inbox");
        AudioFiles.Tagged(_library.Lib("A", "03.mp3"), title: "Plain");

        await _library.Scanner.ScanAsync(ScanScope.ForFolders([
            _library.Lib(".stfolder"),
            _library.Lib("A", "..", "..", "Inbox"),
            _library.LibraryRoot + "-other",
        ]));

        Assert.That(_library.Count("SELECT count(*) FROM track"), Is.Zero);
    }

    [Test]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task FolderLinks_AreNotFollowed()
    {
        var outside = Path.Combine(_library.Root, "Elsewhere");
        AudioFiles.Tagged(Path.Combine(outside, "01.mp3"), title: "Outside");
        Directory.CreateSymbolicLink(_library.Lib("Linked"), outside);
        AudioFiles.Tagged(_library.Lib("Real", "02.mp3"), title: "Inside");

        await _library.ScanAsync();
        await _library.Scanner.ScanAsync(ScanScope.ForFolders([_library.Lib("Linked")]));

        Assert.That((await _library.Queries.GetAllTracksAsync()).Select(t => t.Title), Is.EqualTo(new[] { "Inside" }));
    }

    [Test]
    public void Indexer_RejectsPathsOutsideLibraryOrUnderDotFolders()
    {
        var tags = new PocketMusic.Core.Library.Tags.TagSnapshot { Title = "Song" };

        Assert.Multiple(() =>
        {
            Assert.ThrowsAsync<ArgumentException>(() => _library.IndexAsync(Path.Combine(_library.InboxRoot, "01.mp3"), tags));
            Assert.ThrowsAsync<ArgumentException>(() => _library.IndexAsync(_library.Lib(".hidden", "01.mp3"), tags));
            Assert.ThrowsAsync<ArgumentException>(() => _library.IndexAsync(_library.Lib("A", "..", "..", "x.mp3"), tags));
        });
        Assert.That(_library.Count("SELECT count(*) FROM track"), Is.Zero);
    }

    [Test]
    public async Task PathReservedAfterListing_IsNotIndexed()
    {
        var first = AudioFiles.Tagged(_library.Lib("A", "01.mp3"), title: "One");
        var second = AudioFiles.Tagged(_library.Lib("A", "02.mp3"), title: "Two");
        _library.Progress.Changed += (_, state) =>
        {
            if (state.Phase == ScanPhase.Reading)
            {
                _library.Reservations.Reserved.Add(second);
            }
        };

        await _library.ScanAsync();

        Assert.That((await _library.Queries.GetAllTracksAsync()).Select(t => t.PlayablePath), Is.EqualTo(new[] { first }));
    }

    [Test]
    public async Task AudioReplacedInPlaceByUnsupportedFile_ThenByAudioAgain()
    {
        var path = AudioFiles.Tagged(_library.Lib("A", "01.mp3"), title: "Song", artist: "Artist", album: "Album", trackNo: 1);
        await _library.ScanAsync();
        var id = (await _library.Queries.GetAllTracksAsync()).Single().Id;

        File.Delete(path);
        AudioFiles.Copy("audio.wma", path);
        await _library.ScanAsync();
        var afterWma = await _library.Queries.GetTrackAsync(id);
        var logged = _library.Log.WithCode(LibraryCodes.Unsupported).Count();
        await _library.ScanAsync();
        var loggedAgain = _library.Log.WithCode(LibraryCodes.Unsupported).Count();

        File.Delete(path);
        AudioFiles.Tagged(path, title: "Song", artist: "Artist", album: "Album", trackNo: 1);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(1));
        await _library.ScanAsync();
        var back = await _library.Queries.GetTrackAsync(id);

        Assert.Multiple(() =>
        {
            Assert.That(afterWma!.Status, Is.EqualTo("missing"), "The WMA is not playable as the old track.");
            Assert.That(afterWma.PlayablePath, Is.Null);
            Assert.That(logged, Is.EqualTo(1));
            Assert.That(loggedAgain, Is.EqualTo(1), "Unchanged rejected bytes are not read again.");
            Assert.That(back!.Status, Is.EqualTo("visible"));
            Assert.That(back.PlayablePath, Is.EqualTo(path));
            Assert.That(_library.Count("SELECT count(*) FROM track WHERE state = 'active'"), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task DamagedExtendedHeader_DoesNotStopTheScan()
    {
        var header = new byte[] { (byte)'I', (byte)'D', (byte)'3', 4, 0, 0x40, 0, 0, 0, 20 };
        var body = new byte[20];
        body[0] = body[1] = body[2] = body[3] = 0xFF;
        Directory.CreateDirectory(_library.Lib("A"));
        File.WriteAllBytes(_library.Lib("A", "01 Broken.mp3"), [.. header, .. body, .. File.ReadAllBytes(AudioFiles.Fixture("plain.mp3"))]);
        AudioFiles.Tagged(_library.Lib("A", "02.mp3"), title: "Fine");

        var result = await _library.ScanAsync();

        Assert.Multiple(async () =>
        {
            Assert.That(result.Ran, Is.True);
            Assert.That((await _library.Queries.GetAllTracksAsync()).Select(t => t.Title), Is.EquivalentTo(new[] { "Broken", "Fine" }));
        });
    }

    [Test]
    public async Task MoveWithGenreOnlyEdit_IsNewTrackAndOldOneMissing()
    {
        var path = AudioFiles.Tagged(_library.Lib("A", "01.mp3"), title: "Song", artist: "Artist", album: "Album", trackNo: 1);
        await _library.ScanAsync();
        var id = (await _library.Queries.GetAllTracksAsync()).Single().Id;

        File.Delete(path);
        var moved = AudioFiles.Tagged(_library.Lib("B", "01.mp3"), title: "Song", artist: "Artist", album: "Album", trackNo: 1);
        var track = new ATL.Track(moved);
        track.Genre = "Rock";
        Assert.That(track.Save(), Is.True);
        await _library.ScanAsync();

        var tracks = (await _library.Queries.GetAllTracksAsync()).ToDictionary(t => t.Id);
        Assert.Multiple(() =>
        {
            Assert.That(tracks, Has.Count.EqualTo(2), "Changed bytes are not recognised: a new track.");
            Assert.That(tracks[id].Status, Is.EqualTo("missing"));
            Assert.That(tracks[id].FileCount, Is.EqualTo(1), "The new file is not a copy of the vanished one.");
            Assert.That(tracks.Values.Single(t => t.Id != id).PlayablePath, Is.EqualTo(moved));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task AnotherFileOfAHiddenTrackWhoseFileIsGone_StaysHidden(bool missingBefore)
    {
        var path = AudioFiles.Tagged(_library.Lib("A", "01.mp3"), title: "Song", artist: "Artist", album: "Album", trackNo: 1);
        await _library.ScanAsync();
        var id = (await _library.Queries.GetAllTracksAsync()).Single().Id;
        await _library.Commands.HideTracksAsync([id]);

        File.Delete(path);
        if (missingBefore)
            await _library.ScanAsync();
        var other = AudioFiles.Tagged(_library.Lib("B", "01.mp3"), title: "Song", artist: "Artist", album: "Album", trackNo: 1, comment: "other bytes");
        await _library.ScanAsync();

        var track = (await _library.Queries.GetAllTracksAsync()).Single();
        Assert.That((track.Id, track.Status, track.PlayablePath), Is.EqualTo((id, "hidden", other)));
        Assert.That(_library.Read(c => c.Scalar<string>("SELECT f.path FROM track_file tf JOIN file f ON f.id=tf.file_id WHERE tf.is_primary=1")), Is.EqualTo(other));
    }

    [Test]
    public async Task BytesOfMissingTrackBReturnAtMissingTrackAsPath_RebindToB()
    {
        var pathA = AudioFiles.Tagged(_library.Lib("A", "01.mp3"), title: "Song A", artist: "Artist", album: "Album", trackNo: 1);
        var pathB = AudioFiles.Tagged(_library.Lib("A", "02.mp3"), title: "Song B", artist: "Artist", album: "Album", trackNo: 2, comment: "longer comment for another size");
        await _library.ScanAsync();
        await _library.ScanAsync();
        var tracks = await _library.Queries.GetAllTracksAsync();
        var idA = tracks.Single(t => t.Title == "Song A").Id;
        var idB = tracks.Single(t => t.Title == "Song B").Id;
        var keptB = Path.Combine(_library.Root, "b.mp3");
        File.Move(pathB, keptB);
        File.Move(pathA, Path.Combine(_library.Root, "a.mp3"));
        await _library.ScanAsync();

        File.Move(keptB, pathA);
        await _library.ScanAsync();

        var after = (await _library.Queries.GetAllTracksAsync()).ToDictionary(t => t.Id);
        Assert.Multiple(() =>
        {
            Assert.That(after, Has.Count.EqualTo(2));
            Assert.That(after[idB].Status, Is.EqualTo("visible"));
            Assert.That(after[idB].PlayablePath, Is.EqualTo(pathA));
            Assert.That(after[idB].Title, Is.EqualTo("Song B"));
            Assert.That(after[idA].Status, Is.EqualTo("missing"));
            Assert.That(after[idA].Title, Is.EqualTo("Song A"));
        });
    }

    [Test]
    public async Task UntaggedFileWithArabicIndicNumberPrefix_KeepsThePrefixInTheTitle()
    {
        AudioFiles.Copy("plain.mp3", _library.Lib("Album", "\u0661\u0662 - Song.mp3"));
        AudioFiles.Copy("plain.mp3", _library.Lib("Album", "03 - Other.mp3"));

        var result = await _library.ScanAsync();

        var tracks = await _library.Queries.GetAllTracksAsync();
        Assert.Multiple(() =>
        {
            Assert.That(result.Ran, Is.True);
            Assert.That(tracks.Select(t => t.Title), Is.EquivalentTo(new[] { "\u0661\u0662 - Song", "Other" }));
            Assert.That(tracks.Single(t => t.Title == "Other").TrackNo, Is.EqualTo(3));
        });
    }

    [Test]
    public void CancelledScan_StillRaisesCompleted()
    {
        AudioFiles.Tagged(_library.Lib("A", "01.mp3"), title: "One");
        AudioFiles.Tagged(_library.Lib("A", "02.mp3"), title: "Two");
        var completed = new List<ScanResult>();
        _library.Progress.Completed += (_, result) => completed.Add(result);
        using var cancellation = new CancellationTokenSource();
        _library.Events.Changed += (_, _) => cancellation.Cancel();

        Assert.CatchAsync<OperationCanceledException>(() => _library.Scanner.ScanAsync(ScanScope.Full, cancellation.Token));

        Assert.That(completed.Select(r => r.SkipReason), Is.EqualTo(new[] { ScanSkipReason.Interrupted }));
    }

    [Test]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task FileThatCannotBeReadForAWhile_KeepsItsTrackAndIsReadByTheNextScan()
    {
        var known = AudioFiles.Tagged(_library.Lib("A", "01.mp3"), title: "Before");
        await _library.ScanAsync();
        AudioFiles.Tagged(known, title: "After a change");
        File.SetLastWriteTimeUtc(known, DateTime.UtcNow.AddMinutes(-5));
        var added = AudioFiles.Tagged(_library.Lib("A", "02.mp3"), title: "New");
        File.SetUnixFileMode(known, UnixFileMode.None);
        File.SetUnixFileMode(added, UnixFileMode.None);

        await _library.ScanAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_library.Count("SELECT count(*) FROM file WHERE publish_state='published'"), Is.EqualTo(1), "A read error does not make a track missing.");
            Assert.That(_library.Count("SELECT count(*) FROM scan_skip WHERE code='LIB-UNREADABLE'"), Is.EqualTo(2), "The report of broken files names them meanwhile.");
        });

        File.SetUnixFileMode(known, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.SetUnixFileMode(added, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        await _library.ScanAsync();

        var tracks = await _library.Queries.GetAllTracksAsync();
        Assert.Multiple(() =>
        {
            Assert.That(tracks.Select(t => t.Title), Is.EquivalentTo(new[] { "After a change", "New" }), "The files did not change, only their access came back.");
            Assert.That(_library.Count("SELECT count(*) FROM scan_skip"), Is.Zero);
        });
    }

    [Test]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task UnlistableLibrary_EndsTheScanForItsListeners()
    {
        AudioFiles.Tagged(_library.Lib("A", "01.mp3"), title: "Kept");
        await _library.ScanAsync();
        var completed = new List<ScanSkipReason>();
        _library.Progress.Completed += (_, result) => completed.Add(result.SkipReason);
        File.SetUnixFileMode(_library.LibraryRoot, UnixFileMode.None);
        try
        {
            await _library.ScanAsync();
        }
        finally
        {
            File.SetUnixFileMode(_library.LibraryRoot, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        Assert.That(completed, Is.EqualTo(new[] { ScanSkipReason.LibraryUnavailable }));
        Assert.That((await _library.Queries.GetAllTracksAsync()).Single().Status, Is.EqualTo("visible"));
    }

    [Test]
    public async Task EmptyFile_IsReadOnceAndNotAgain()
    {
        Directory.CreateDirectory(_library.Lib("A"));
        File.WriteAllBytes(_library.Lib("A", "empty.mp3"), []);
        var first = await _library.ScanAsync();
        var kept = _library.Count("SELECT count(*) FROM scan_skip WHERE path LIKE '%/empty.mp3' AND code='LIB-UNREADABLE' AND size=0 AND mtime>0");

        var again = await _library.ScanAsync();

        Assert.Multiple(() =>
        {
            Assert.That(first.RejectedFiles, Is.EqualTo(1));
            Assert.That(kept, Is.EqualTo(1));
            Assert.That(again.RejectedFiles, Is.Zero, "A damaged file is a fact about its bytes: it waits for a change.");
        });
    }

    [Test]
    public async Task TagsCutOffByAReadError_DoNotReplaceWhatTheLibraryKnows()
    {
        var path = AudioFiles.Tagged(_library.Lib("A", "01.mp3"), title: "Before", artist: "Artist", album: "Album");
        await _library.ScanAsync();
        AudioFiles.Tagged(path, title: "After a change", artist: "Artist", album: "Album");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-5));
        var open = _library.Tags.OpenFile;
        _library.Tags.OpenFile = file => new UntaggedCompilationTests.FailingAfterRewind(open(file));

        await _library.ScanAsync();

        var known = (await _library.Queries.GetAllTracksAsync()).Single();
        Assert.That((known.Title, known.Status), Is.EqualTo(("Before", "visible")));

        _library.Tags.OpenFile = open;
        await _library.ScanAsync();

        Assert.That((await _library.Queries.GetAllTracksAsync()).Single().Title, Is.EqualTo("After a change"), "The file did not change since the failed read.");
    }

    [Test]
    public async Task FilesLeftOutByAnEarlierVersion_AreReadOnceMore()
    {
        async Task<string> LeaveOutAsync(string name)
        {
            var path = AudioFiles.Tagged(_library.Lib("A", name), title: name);
            var stamp = new Core.Platform.LocalFileSystem().GetStamp(path)!.Value;
            await _library.Writer.ExecuteAsync(c => c.Execute("INSERT INTO scan_skip (path, size, mtime, code) VALUES (@p, @s, @m, 'not-audio')",
                ("@p", path), ("@s", stamp.Size), ("@m", stamp.MtimeMs)));
            return path;
        }

        await LeaveOutAsync("01.mp3");
        await _library.ScanAsync();
        Assert.That((await _library.Queries.GetAllTracksAsync()).Select(t => t.Title), Is.EqualTo(new[] { "01.mp3" }));

        await LeaveOutAsync("02.mp3");
        await _library.ScanAsync();
        Assert.That(_library.Count("SELECT count(*) FROM track"), Is.EqualTo(1), "Only once: what this version leaves out stays out.");
    }
}
