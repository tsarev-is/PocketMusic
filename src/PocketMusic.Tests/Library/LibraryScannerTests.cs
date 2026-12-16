using System.Security.Cryptography;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Scanning;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Text;

namespace PocketMusic.Tests.Library;

/// <summary>
/// Scanner scenarios on real files in a temporary collection folder.
/// </summary>
public sealed class LibraryScannerTests
{
    private TempLibrary _library = null!;

    [SetUp]
    public async Task Create()
    {
        _library = await TempLibrary.CreateAsync();
    }

    [TearDown]
    public async Task Dispose()
    {
        await _library.DisposeAsync();
    }

    [Test]
    public async Task OnlyLibraryFolderIsScanned()
    {
        AudioFiles.Tagged(Path.Combine(_library.Root, "Download", "a.mp3"), title: "Download");
        AudioFiles.Tagged(Path.Combine(_library.Root, "Music", "Other", "b.mp3"), title: "Other");
        AudioFiles.Tagged(Path.Combine(_library.InboxRoot, "c.mp3"), title: "Inbox");
        AudioFiles.Tagged(Path.Combine(_library.CollectionRoot, ".backup", "d.mp3"), title: "Backup");
        AudioFiles.Tagged(_library.Lib("e.mp3"), title: "Library");

        await _library.ScanAsync();

        var titles = (await _library.Queries.GetAllTracksAsync()).Select(t => t.Title);
        Assert.That(titles, Is.EqualTo(new[] { "Library" }));
    }

    [Test]
    public async Task HiddenTemporaryAndReservedFiles_AreNotIndexed()
    {
        AudioFiles.Tagged(_library.Lib(".01 - Title.mp3.part"), title: "Part");
        AudioFiles.Tagged(_library.Lib(".stfolder", "x.mp3"), title: "Stfolder");
        AudioFiles.Tagged(_library.Lib("~syncthing~01 - Title.mp3.tmp"), title: "Syncthing");
        var reserved = AudioFiles.Tagged(_library.Lib("A", "01 - Reserved.mp3"), title: "Reserved");
        _library.Reservations.Reserved.Add(reserved);
        AudioFiles.Tagged(_library.Lib("A", "02 - Normal.mp3"), title: "Normal");

        await _library.ScanAsync();
        var first = (await _library.Queries.GetAllTracksAsync()).Select(t => t.Title).ToList();

        _library.Reservations.Reserved.Clear();
        await _library.ScanAsync();
        var afterPublication = (await _library.Queries.GetAllTracksAsync()).Select(t => t.Title).ToList();

        Assert.Multiple(() =>
        {
            Assert.That(first, Is.EqualTo(new[] { "Normal" }));
            Assert.That(afterPublication.Count(t => t == "Reserved"), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task FoldersAppearWithFilesUnderTheirNames()
    {
        var path = AudioFiles.Tagged(_library.Lib("Разное", "track1.mp3"), title: "Трек");

        await _library.ScanAsync();

        var track = (await _library.Queries.GetAllTracksAsync()).Single();
        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(path), Is.True);
            Assert.That(track.PlayablePath, Is.EqualTo(path));
        });
    }

    [Test]
    public async Task AReplacementCommittedAfterListingKeepsTheTrackPublished()
    {
        var path = AudioFiles.Tagged(_library.Lib("A", "track.mp3"), title: "Track");
        await _library.ScanAsync();
        var original = (await _library.Queries.GetAllTracksAsync()).Single();
        var replacementCommitted = false;
        var files = new ListingSnapshotFileSystem(path, () =>
        {
            File.WriteAllBytes(path, [.. File.ReadAllBytes(path), 0]);
            var stamp = new LocalFileSystem().GetStamp(path)!.Value;
            _library.Writer.ExecuteAsync(c => c.Execute("""
                UPDATE file SET size=@size,mtime=@mtime,sha256=@sha WHERE path=@path
                """, ("@size", stamp.Size), ("@mtime", stamp.MtimeMs), ("@sha", new LocalFileSystem().ComputeSha256(path)),
                ("@path", path))).GetAwaiter().GetResult();
            replacementCommitted = true;
        });
        using var scanner = new LibraryScanner(_library.Writer, _library.Tags, _library.Storage, _library.Reservations,
            _library.Reconciliation, _library.AppState, _library.Events, _library.Progress, _library.Thumbnails,
            _library.Time, _library.Log.For<LibraryScanner>(), files);

        await scanner.ScanAsync(ScanScope.Full);

        Assert.That(replacementCommitted, Is.True);
        Assert.That(_library.Count("SELECT COUNT(*) FROM file WHERE publish_state='published'"), Is.EqualTo(1));
        Assert.That((await _library.Queries.GetAllTracksAsync()).Single().Id, Is.EqualTo(original.Id));
        Assert.That(_library.Changes, Has.None.Matches<LibraryChange>(change => change.Kind == LibraryChangeKind.Missing));
    }

    [Test]
    public async Task FoldersListedEmptyWhileFilesStillOpen_NothingMarkedMissing()
    {
        var kept = AudioFiles.Tagged(_library.Lib("A", "01.mp3"), title: "Kept");
        var deleted = AudioFiles.Tagged(_library.Lib("A", "02.mp3"), title: "Deleted");
        await _library.ScanAsync();
        File.Delete(deleted);
        using var scanner = new LibraryScanner(_library.Writer, _library.Tags, _library.Storage, _library.Reservations,
            _library.Reconciliation, _library.AppState, _library.Events, _library.Progress, _library.Thumbnails,
            _library.Time, _library.Log.For<LibraryScanner>(), new EmptyListingFileSystem());

        var result = await scanner.ScanAsync(ScanScope.Full);

        var tracks = (await _library.Queries.GetAllTracksAsync()).ToDictionary(t => t.Title);
        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(kept), Is.True);
            Assert.That(result.MissingFiles, Is.EqualTo(1));
            Assert.That(tracks["Kept"].Status, Is.EqualTo("visible"));
            Assert.That(tracks["Deleted"].Status, Is.EqualTo("missing"));
        });
    }

    /// <summary>
    /// Lists every folder empty while files still open by path, as the stuck Android document provider does.
    /// </summary>
    private sealed class EmptyListingFileSystem : LocalFileSystem
    {
        public override IReadOnlyList<StorageEntry> List(string folder) => [];
    }

    private sealed class ListingSnapshotFileSystem(string path, Action afterListing) : LocalFileSystem
    {
        public override IReadOnlyList<StorageEntry> List(string folder)
        {
            var entries = base.List(folder);
            if (folder != Path.GetDirectoryName(path)) return entries;
            var snapshot = entries.Where(entry => entry.Path != path).ToList();
            afterListing();
            return snapshot;
        }
    }

    [Test]
    public async Task ScanningNeverChangesFiles()
    {
        foreach (var fixture in new[] { "id3v23-utf16.mp3", "id3v24-utf8.mp3", "cp1251-id3v23.mp3", "cp1251-id3v1.mp3", "latin1-id3v23.mp3",
                     "aac.m4a", "flac.flac", "opus.opus", "vorbis.ogg", "webm-opus.webm", "broken-tags.mp3", "truncated.mp3", "pcm.wav" })
        {
            AudioFiles.Copy(fixture, _library.Lib("All", fixture));
        }

        File.SetLastWriteTimeUtc(_library.Lib("All", "flac.flac"), new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc));
        var before = Fingerprints();

        await _library.ScanAsync();
        await _library.Thumbnails.Idle;

        Assert.That(Fingerprints(), Is.EqualTo(before));
    }

    [Test]
    public async Task SixSupportedFormats_AppearAndOthersAreLoggedOnce()
    {
        foreach (var fixture in new[] { "id3v23-utf16.mp3", "aac.m4a", "flac.flac", "opus.opus", "vorbis.ogg", "webm-opus.webm" })
        {
            AudioFiles.Copy(fixture, _library.Lib("Formats", fixture));
        }

        foreach (var fixture in new[] { "pcm.wav", "audio.wma", "alac.m4a" })
        {
            AudioFiles.Copy(fixture, _library.Lib("Rejected", fixture));
        }

        var result = await _library.ScanAsync();
        await _library.ScanAsync();

        var files = _library.Read(c => PocketMusic.Core.Library.Data.Sql.Query(c, "SELECT path FROM file", r => Path.GetFileName(r.GetString(0))));
        var unsupported = _library.Log.WithCode(LibraryCodes.Unsupported).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(files, Is.EquivalentTo(new[] { "id3v23-utf16.mp3", "aac.m4a", "flac.flac", "opus.opus", "vorbis.ogg", "webm-opus.webm" }));
            Assert.That(result.RejectedFiles, Is.EqualTo(3));
            Assert.That(unsupported, Has.Count.EqualTo(3), "One entry per file, not repeated on the second scan.");
            Assert.That(unsupported.Select(e => e.Message), Has.All.Contains("формат не поддерживается"));
            Assert.That(unsupported.Select(e => Path.GetFileName(e.Path)), Is.EquivalentTo(new[] { "pcm.wav", "audio.wma", "alac.m4a" }));
        });
    }

    [Test]
    public async Task FlacWithMp3Extension_IsIndexedAsFlac()
    {
        AudioFiles.Copy("flac-as.mp3", _library.Lib("x.mp3"));

        await _library.ScanAsync();

        var (container, codec) = _library.Read(c => PocketMusic.Core.Library.Data.Sql.Query(c, "SELECT container, codec FROM file", r => (r.GetString(0), r.GetString(1))).Single());
        Assert.That((container, codec), Is.EqualTo(("flac", "flac")));
    }

    [Test]
    public async Task DamagedTags_IndexAsUntagged_TruncatedFileIsLogged_ThenReplacedFileAppears()
    {
        AudioFiles.Copy("broken-tags.mp3", _library.Lib("Broken", "07 - Broken Song.mp3"));
        var truncated = AudioFiles.Copy("truncated.mp3", _library.Lib("Cut", "cut.mp3"));

        await _library.ScanAsync();
        var tracks = await _library.Queries.GetAllTracksAsync();
        var unreadable = _library.Log.WithCode(LibraryCodes.Unreadable).ToList();

        AudioFiles.Tagged(truncated, title: "Whole Again");
        File.SetLastWriteTimeUtc(truncated, DateTime.UtcNow.AddMinutes(1));
        await _library.ScanAsync();
        var after = (await _library.Queries.GetAllTracksAsync()).Select(t => t.Title);

        Assert.Multiple(() =>
        {
            Assert.That(tracks, Has.Count.EqualTo(1));
            Assert.That(tracks[0].Title, Is.EqualTo("Broken Song"));
            Assert.That(tracks[0].Artists, Is.EqualTo(new[] { "Неизвестный исполнитель" }));
            Assert.That(unreadable, Has.Count.EqualTo(1));
            Assert.That(unreadable[0].Message, Does.Contain("файл не читается"));
            Assert.That(after, Does.Contain("Whole Again"));
        });
    }

    [Test]
    public async Task Cp1251Fixture_IsStoredDecodedWithCyrillicSortKey()
    {
        AudioFiles.Copy("cp1251-id3v23.mp3", _library.Lib("Кино", "01.mp3"));
        AudioFiles.Copy("cp1251-id3v1.mp3", _library.Lib("Аквариум", "01.mp3"));
        AudioFiles.Copy("latin1-id3v23.mp3", _library.Lib("Motörhead", "01.mp3"));

        await _library.ScanAsync();

        var artists = await _library.Queries.GetArtistsAsync();
        var kino = artists.Single(a => a.Name == "Кино");
        var track = (await _library.Queries.GetAllTracksAsync()).Single(t => t.Artists.Contains("Кино"));
        Assert.Multiple(() =>
        {
            Assert.That(kino.NameNorm, Is.EqualTo("кино"));
            Assert.That(kino.SortName, Is.EqualTo(SortName.Compute("Кино")).And.StartWith("0"));
            Assert.That(track.Title, Is.EqualTo("Группа крови"));
            Assert.That(artists.Select(a => a.Name), Does.Contain("Аквариум").And.Contain("Motörhead"));
            Assert.That(artists.Select(a => a.Name).Take(2), Is.EquivalentTo(new[] { "Аквариум", "Кино" }), "Cyrillic names sort first.");
        });
    }

    [Test]
    public async Task NewFile_ChangedTags_DeletedFile_AndNothingChanged()
    {
        var keep = AudioFiles.Tagged(_library.Lib("A", "01.mp3"), title: "Keep", artist: "A", album: "Album", trackNo: 1);
        var edit = AudioFiles.Tagged(_library.Lib("A", "02.mp3"), title: "Before", artist: "A", album: "Album", trackNo: 2);
        var delete = AudioFiles.Tagged(_library.Lib("A", "03.mp3"), title: "Delete", artist: "A", album: "Album", trackNo: 3);
        await _library.ScanAsync();
        var ids = (await _library.Queries.GetAllTracksAsync()).ToDictionary(t => t.Title, t => t.Id);

        AudioFiles.Tagged(edit, title: "After", artist: "A", album: "Album", trackNo: 2);
        File.SetLastWriteTimeUtc(edit, DateTime.UtcNow.AddMinutes(1));
        File.Delete(delete);
        AudioFiles.Tagged(_library.Lib("A", "04.mp3"), title: "New", artist: "A", album: "Album", trackNo: 4);
        var result = await _library.ScanAsync();
        var tracks = (await _library.Queries.GetAllTracksAsync()).ToDictionary(t => t.Id);

        Assert.Multiple(() =>
        {
            Assert.That(result.AddedTracks, Is.EqualTo(1));
            Assert.That(result.UpdatedFiles, Is.EqualTo(1));
            Assert.That(result.MissingFiles, Is.EqualTo(1));
            Assert.That(tracks[ids["Before"]].Title, Is.EqualTo("After"), "Same ID, new tags.");
            Assert.That(tracks[ids["Delete"]].Status, Is.EqualTo("missing"));
            Assert.That(tracks[ids["Keep"]].Status, Is.EqualTo("visible"));
            Assert.That(tracks.Values.Count(t => t.Title == "New"), Is.EqualTo(1));
            Assert.That(File.Exists(keep), Is.True);
        });

        var progress = new List<ScanProgressState>();
        _library.Progress.Changed += (_, state) => progress.Add(state);
        var unchanged = await _library.ScanAsync();
        Assert.Multiple(() =>
        {
            Assert.That(unchanged.HadReading, Is.False);
            Assert.That(unchanged.UpdatedFiles + unchanged.AddedTracks, Is.Zero);
            Assert.That(progress.Select(p => p.Phase), Does.Not.Contain(ScanPhase.Reading));
        });
    }

    [Test]
    public async Task MissingFileThatReturnsToItsPath_IsNormalAgain()
    {
        var path = AudioFiles.Tagged(_library.Lib("A", "01.mp3"), title: "Song");
        await _library.ScanAsync();
        var backup = path + ".bak";
        File.Move(path, Path.Combine(_library.Root, "kept.mp3"));
        await _library.ScanAsync();
        var missing = (await _library.Queries.GetAllTracksAsync()).Single();

        File.Move(Path.Combine(_library.Root, "kept.mp3"), path);
        await _library.ScanAsync();
        var back = (await _library.Queries.GetAllTracksAsync()).Single();

        Assert.Multiple(() =>
        {
            Assert.That(missing.Status, Is.EqualTo("missing"));
            Assert.That(back.Status, Is.EqualTo("visible"));
            Assert.That(back.Id, Is.EqualTo(missing.Id));
            Assert.That(File.Exists(backup), Is.False);
        });
    }

    [Test]
    public async Task RenameBeforeHashIsKnown_KeepsTrackId()
    {
        var path = AudioFiles.Tagged(_library.Lib("A", "01.mp3"), title: "Song", artist: "Artist");
        await _library.Writer.ExecuteAsync(_ => { });
        await _library.ScanAsync();
        await _library.Writer.ExecuteAsync(c => c.CreateCommand().Apply("UPDATE file SET sha256 = NULL"));
        var id = (await _library.Queries.GetAllTracksAsync()).Single().Id;

        File.Move(path, _library.Lib("A", "renamed.mp3"));
        var result = await _library.ScanAsync();
        var track = (await _library.Queries.GetAllTracksAsync()).Single();

        Assert.Multiple(() =>
        {
            Assert.That(track.Id, Is.EqualTo(id));
            Assert.That(track.Status, Is.EqualTo("visible"));
            Assert.That(track.PlayablePath, Is.EqualTo(_library.Lib("A", "renamed.mp3")));
            Assert.That(result.MissingFiles, Is.Zero);
        });
    }

    [Test]
    public async Task AFileWithTheArtistsOfACreditMovedBeforeItsHashIsKnownAfterTheUpgrade_KeepsItsTrack()
    {
        var path = AudioFiles.Tagged(_library.Lib("A", "01.mp3"), title: "Song", artist: "A & B");
        new Core.Metadata.Enrichment.TagWriter(Microsoft.Extensions.Logging.Abstractions.NullLogger<Core.Metadata.Enrichment.TagWriter>.Instance, new LocalFileSystem()).Write(path,
            new Core.Metadata.Enrichment.TagEdit { ArtistMbid = "A-ID/B-ID" });
        await _library.ScanAsync();
        var tags = _library.Tags.Read(path, ContainerSniffer.Sniff(path));
        Assert.That(tags.CreditedArtists, Is.EqualTo(new[] { new CreditedArtist("A", "A-ID"), new CreditedArtist("B", "B-ID") }));
        var earlier = (tags with { CreditedArtists = [], ArtistMbid = "A-ID/B-ID" }).Digest();
        await _library.Writer.ExecuteAsync(c => c.Execute("UPDATE file SET sha256 = NULL, tag_digest = @d", ("@d", earlier)));
        var id = (await _library.Queries.GetAllTracksAsync()).Single().Id;

        File.Move(path, _library.Lib("A", "renamed.mp3"));
        await _library.ScanAsync();

        var track = (await _library.Queries.GetAllTracksAsync()).Single();
        Assert.Multiple(() =>
        {
            Assert.That((track.Id, track.Status), Is.EqualTo((id, "visible")));
            Assert.That(_library.Read(c => c.Scalar<string>("SELECT tag_digest FROM file")), Is.EqualTo(tags.Digest()), "the digest of this version from now on");
        });
    }

    [Test]
    public async Task MoveToAnotherFolder_KeepsTrackIdByHash()
    {
        var path = AudioFiles.Tagged(_library.Lib("A", "01.mp3"), title: "Song", artist: "Artist");
        await _library.ScanAsync();
        Assert.That(_library.Count("SELECT count(*) FROM file WHERE sha256 IS NOT NULL"), Is.EqualTo(1), "The hash pass ran.");
        var id = (await _library.Queries.GetAllTracksAsync()).Single().Id;

        var target = _library.Lib("B", "Deep", "01.mp3");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Copy(path, target);
        File.Delete(path);
        await _library.ScanAsync();

        var tracks = await _library.Queries.GetAllTracksAsync();
        Assert.Multiple(() =>
        {
            Assert.That(tracks, Has.Count.EqualTo(1));
            Assert.That(tracks[0].Id, Is.EqualTo(id));
            Assert.That(tracks[0].Status, Is.EqualTo("visible"));
            Assert.That(_library.Count("SELECT count(*) FROM file"), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task MoveWithTagEdit_IsNewTrackAndOldOneMissing()
    {
        var path = AudioFiles.Tagged(_library.Lib("A", "01.mp3"), title: "Song", artist: "Artist");
        await _library.ScanAsync();
        var id = (await _library.Queries.GetAllTracksAsync()).Single().Id;

        File.Delete(path);
        AudioFiles.Tagged(_library.Lib("B", "01.mp3"), title: "Song (edited)", artist: "Artist", comment: "changed");
        await _library.ScanAsync();

        var tracks = (await _library.Queries.GetAllTracksAsync()).ToDictionary(t => t.Id);
        Assert.Multiple(() =>
        {
            Assert.That(tracks, Has.Count.EqualTo(2));
            Assert.That(tracks[id].Status, Is.EqualTo("missing"));
            Assert.That(tracks.Values.Single(t => t.Id != id).Title, Is.EqualTo("Song (edited)"));
        });
    }

    [Test]
    public async Task DeletedFileReturnedElsewhere_RebindsByHash()
    {
        var path = AudioFiles.Tagged(_library.Lib("A", "01.mp3"), title: "Song", artist: "Artist");
        await _library.ScanAsync();
        var id = (await _library.Queries.GetAllTracksAsync()).Single().Id;
        var kept = Path.Combine(_library.Root, "kept.mp3");
        File.Move(path, kept);
        await _library.ScanAsync();

        Directory.CreateDirectory(_library.Lib("Returned"));
        File.Copy(kept, _library.Lib("Returned", "song.mp3"));
        await _library.ScanAsync();

        var track = (await _library.Queries.GetAllTracksAsync()).Single();
        Assert.Multiple(() =>
        {
            Assert.That(track.Id, Is.EqualTo(id));
            Assert.That(track.Status, Is.EqualTo("visible"));
        });
    }

    [Test]
    public async Task CancelledHalfway_NextScanFinishesWithoutDuplicatesAndHashesEverything()
    {
        await using var library = await TempLibrary.CreateAsync(options: new ScannerOptions { BatchSize = 10 });
        for (var i = 1; i <= 40; i++)
        {
            AudioFiles.Tagged(library.Lib("Album", $"{i:00}.mp3"), title: $"Song {i}", artist: "Artist", album: "Album", trackNo: i);
        }

        using var cancel = new CancellationTokenSource();
        library.Progress.Changed += (_, state) =>
        {
            if (state.Phase == ScanPhase.Reading && state.Processed >= 20)
            {
                cancel.Cancel();
            }
        };
        library.Time.AutoAdvanceAmount = TimeSpan.FromSeconds(1);

        Assert.CatchAsync<OperationCanceledException>(() => library.Scanner.ScanAsync(ScanScope.Full, cancel.Token));
        var partial = library.Count("SELECT count(*) FROM track");

        await library.ScanAsync();

        Assert.Multiple(() =>
        {
            Assert.That(partial, Is.InRange(1, 39));
            Assert.That(library.Count("SELECT count(*) FROM track"), Is.EqualTo(40));
            Assert.That(library.Count("SELECT count(*) FROM file"), Is.EqualTo(40));
            Assert.That(library.Count("SELECT count(*) FROM file WHERE sha256 IS NULL"), Is.Zero);
        });
    }

    [TestCase(false, true)]
    [TestCase(true, false)]
    public async Task NoAccessOrNotMounted_ScanWritesNothing(bool access, bool mounted)
    {
        AudioFiles.Tagged(_library.Lib("A", "01.mp3"), title: "Song");
        await _library.ScanAsync();
        var path = _library.Lib("A", "01.mp3");
        File.Delete(path);
        AudioFiles.Tagged(_library.Lib("A", "02.mp3"), title: "New");
        var before = Dump();

        _library.Storage.HasCollectionAccess = access;
        _library.Storage.IsMounted = mounted;
        var result = await _library.ScanAsync();

        var tracksAfter = await _library.Queries.GetAllTracksAsync();
        Assert.Multiple(() =>
        {
            Assert.That(result.Ran, Is.False);
            Assert.That(result.SkipReason, Is.EqualTo(access ? ScanSkipReason.NotMounted : ScanSkipReason.NoAccess));
            Assert.That(Dump(), Is.EqualTo(before), "The database does not change.");
            Assert.That(tracksAfter.Single().Status, Is.EqualTo("visible"), "Nothing is marked missing.");
        });
    }

    [Test]
    public async Task FirstRunNotPassedOrReconciliationPending_ScanDoesNotRun()
    {
        await using var fresh = await TempLibrary.CreateAsync(firstRunDone: false);
        AudioFiles.Tagged(fresh.Lib("01.mp3"), title: "Song");

        var firstRun = await fresh.ScanAsync();
        await fresh.AppState.SetAsync(PocketMusic.Core.Library.Data.AppStateStore.AccessStepDone, "1");
        fresh.Reconciliation.IsComplete = false;
        var reconciliation = await fresh.ScanAsync();

        Assert.Multiple(() =>
        {
            Assert.That(firstRun.SkipReason, Is.EqualTo(ScanSkipReason.FirstRunPending));
            Assert.That(reconciliation.SkipReason, Is.EqualTo(ScanSkipReason.ReconciliationPending));
            Assert.That(fresh.Count("SELECT count(*) FROM file"), Is.Zero);
        });
    }

    [Test]
    public async Task LibraryFolderGone_NothingMarkedMissing()
    {
        AudioFiles.Tagged(_library.Lib("A", "01.mp3"), title: "Song");
        await _library.ScanAsync();

        Directory.Move(_library.LibraryRoot, _library.LibraryRoot + "-away");
        var result = await _library.ScanAsync();

        Assert.Multiple(async () =>
        {
            Assert.That(result.SkipReason, Is.EqualTo(ScanSkipReason.LibraryUnavailable));
            Assert.That((await _library.Queries.GetAllTracksAsync()).Single().Status, Is.EqualTo("visible"));
        });
    }

    [Test]
    public async Task EmptyLibrary_ScanCompletes()
    {
        var result = await _library.ScanAsync();

        Assert.Multiple(() =>
        {
            Assert.That(result.Ran, Is.True);
            Assert.That(result.AddedTracks, Is.Zero);
            Assert.That(_library.Count("SELECT count(*) FROM track"), Is.Zero);
        });
    }

    [Test]
    public async Task FindsAppearInBatchesDuringTheScan()
    {
        await using var library = await TempLibrary.CreateAsync(options: new ScannerOptions { BatchSize = 5 });
        for (var i = 1; i <= 15; i++)
        {
            AudioFiles.Tagged(library.Lib("Album", $"{i:00}.mp3"), title: $"Song {i}", album: "Album", trackNo: i);
        }

        var seen = new List<long>();
        library.Events.Changed += (_, change) =>
        {
            if (change.Kind == LibraryChangeKind.Added)
            {
                lock (seen)
                {
                    seen.Add(library.Count("SELECT count(*) FROM track"));
                }
            }
        };
        await library.ScanAsync();

        Assert.That(seen, Is.EqualTo(new long[] { 5, 10, 15 }));
    }

    [Test]
    public async Task ProgressReportsReadingOnlyForNewFilesAndFirstScanFlag()
    {
        AudioFiles.Tagged(_library.Lib("01.mp3"), title: "One");
        AudioFiles.Tagged(_library.Lib("02.mp3"), title: "Two");
        var states = new List<ScanProgressState>();
        var completed = new List<ScanResult>();
        _library.Progress.Changed += (_, s) => states.Add(s);
        _library.Progress.Completed += (_, r) => completed.Add(r);

        await _library.ScanAsync();

        var reading = states.Where(s => s.Phase == ScanPhase.Reading).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(states.First().Phase, Is.EqualTo(ScanPhase.Checking));
            Assert.That(reading, Is.Not.Empty);
            Assert.That(reading[0].Discovered, Is.EqualTo(2));
            Assert.That(reading.All(s => s.IsFirstScan), Is.True);
            Assert.That(states.Last().Phase, Is.EqualTo(ScanPhase.Idle));
            Assert.That(completed.Single().HadReading, Is.True);
        });
    }

    [Test]
    public async Task RequestsDuringScan_MergeIntoOneFollowUpScan()
    {
        AudioFiles.Tagged(_library.Lib("01.mp3"), title: "One");
        await _library.Scanner.PauseAsync();
        var running = _library.Scanner.RequestScanAsync(ScanScope.Full);
        await WaitUntil(() => _library.Scanner.IsRunning);

        var second = _library.Scanner.RequestScanAsync(ScanScope.ForFolders([_library.Lib("A")]));
        var third = _library.Scanner.RequestScanAsync(ScanScope.Full);
        _library.Scanner.Resume();
        await Task.WhenAll(running, second, third);

        Assert.Multiple(() =>
        {
            Assert.That(second, Is.SameAs(third), "Requests made during a scan share one follow-up scan.");
            Assert.That(running, Is.Not.SameAs(second));
            Assert.That(_library.Count("SELECT count(*) FROM track"), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task PauseHoldsTheScanUntilResume()
    {
        AudioFiles.Tagged(_library.Lib("01.mp3"), title: "One");
        await _library.Scanner.PauseAsync();

        var scan = _library.Scanner.RequestScanAsync(ScanScope.Full);
        await WaitUntil(() => _library.Scanner.IsRunning);
        await Task.Delay(100);
        var whilePaused = _library.Count("SELECT count(*) FROM track");
        _library.Scanner.Resume();
        await scan;

        Assert.Multiple(() =>
        {
            Assert.That(whilePaused, Is.Zero);
            Assert.That(_library.Count("SELECT count(*) FROM track"), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task EnqueuedFolder_IsScannedWithoutTheRest()
    {
        await _library.ScanAsync();
        AudioFiles.Tagged(_library.Lib("A", "01.mp3"), title: "In A");
        AudioFiles.Tagged(_library.Lib("B", "01.mp3"), title: "In B");

        await _library.Scanner.RequestScanAsync(ScanScope.ForFolders([_library.Lib("A")]));

        Assert.That((await _library.Queries.GetAllTracksAsync()).Select(t => t.Title), Is.EqualTo(new[] { "In A" }));
    }

    private string Dump()
    {
        return _library.Read(c => string.Join('\n', new[] { "track", "file", "track_file", "release", "artist", "recording", "scan_skip" }
            .SelectMany(table => PocketMusic.Core.Library.Data.Sql.Query(c, $"SELECT * FROM {table} ORDER BY rowid", r =>
                table + ":" + string.Join('|', Enumerable.Range(0, r.FieldCount).Select(i => r.IsDBNull(i) ? "∅" : Convert.ToString(r.GetValue(i), System.Globalization.CultureInfo.InvariantCulture)))))));
    }

    private Dictionary<string, (string Sha, long Size, DateTime Mtime)> Fingerprints()
    {
        return Directory.EnumerateFiles(_library.LibraryRoot, "*", SearchOption.AllDirectories).ToDictionary(
            p => p,
            p => (Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(p))), new FileInfo(p).Length, File.GetLastWriteTimeUtc(p)));
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++)
        {
            await Task.Delay(10);
        }

        Assert.That(condition(), Is.True, "Condition not reached.");
    }
}
