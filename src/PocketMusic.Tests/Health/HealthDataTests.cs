using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using Microsoft.Data.Sqlite;
using PocketMusic.Core.DataSafety;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Health;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Analysis;
using PocketMusic.Core.Platform;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Analysis;
using PocketMusic.Tests.Import;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.Health;

/// <summary>
/// The data of «Здоровье библиотеки»: the migration, the unsupported files of the scanner and the queries of the categories.
/// </summary>
public sealed class HealthDataTests
{
    private TempLibrary _library = null!;

    [SetUp]
    public async Task Create() => _library = await TempLibrary.CreateAsync();

    [TearDown]
    public async Task Dispose() => await _library.DisposeAsync();

    [Test]
    public async Task TheMigrationAddsTheTablesOverADatabaseOfThePreviousRelease()
    {
        var path = Path.Combine(_library.Root, "previous.db");
        var builder = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false };
        using var connection = new SqliteConnection(builder.ToString());
        connection.Open();
        await new MigrationRunner(MigrationRunner.LoadEmbedded().Where(m => m.Version <= 34)).ApplyAsync(connection, CancellationToken.None);
        connection.Execute("""
            INSERT INTO scan_skip (path, size, mtime, code) VALUES ('/x/a.wma', 1, 1, 'LIB-UNSUPPORTED'), ('/x/b.mp3', 1, 1, 'LIB-UNREADABLE');
            INSERT INTO file (path, size, mtime, container, codec, tags_read_at) VALUES ('/x/c.mp3', 1, 1, 'mp3', 'mp3', 1);
            """);

        await new MigrationRunner().ApplyAsync(connection, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(MigrationRunner.GetVersion(connection), Is.EqualTo(new MigrationRunner().LatestVersion));
            foreach (var table in new[] { "unsupported_file", "health_dismissal", "replacement_rejection", "duplicate_merge", "duplicate_merge_move",
                         "health_batch_item", "clip_counterpart", "health_recognize" })
            {
                Assert.That(connection.Scalar<long>("SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = @n", ("@n", table)), Is.EqualTo(1), table);
            }

            Assert.That(connection.Query("SELECT path FROM scan_skip", r => r.GetString(0)), Is.EqualTo(new[] { "/x/b.mp3" }),
                "the files skipped as unsupported are looked at again, so that they reach the report");
            Assert.That(connection.Query("SELECT fact_title, facts_read_at FROM file", r => (r.IsDBNull(0), r.IsDBNull(1))).Single(), Is.EqualTo((true, true)),
                "a file of the previous release is not judged until the facts pass reads it again");
        });
    }

    [Test]
    public async Task AnUnchangedFileWithoutATitleOfThePreviousReleaseReachesNoTagsAfterTheFactsAreReadAgain()
    {
        var untitled = AudioFiles.Copy("plain.mp3", _library.Lib("Artist", "untitled.mp3"));
        new ATL.Track(untitled) { Title = "", Artist = "Artist", Album = "Album" }.Save();
        var titled = AudioFiles.Copy("plain.mp3", _library.Lib("Artist", "titled.mp3"));
        new ATL.Track(titled) { Title = "Song", Artist = "Artist", Album = "Album" }.Save();
        await _library.ScanAsync();

        // The state the migration leaves over a library of the previous release: the title fact is unknown and the facts are read again.
        await _library.Writer.ExecuteAsync(c => c.Execute("UPDATE file SET fact_title = NULL; UPDATE file SET facts_read_at = NULL;"));
        Assert.That(await NoTagsPathsAsync(), Is.Empty, "an unknown fact is not judged");

        await _library.ScanAsync();

        var listed = await NoTagsPathsAsync();
        Assert.Multiple(() =>
        {
            Assert.That(listed, Is.EqualTo(new[] { untitled }), "the scan reads the facts of the unchanged file again");
            Assert.That(_library.Count("SELECT count(*) FROM file WHERE fact_title IS NULL"), Is.Zero);
        });
    }

    private async Task<List<string>> NoTagsPathsAsync() =>
        (await _library.Queries().ReadItemsAsync(HealthCategory.NoTags)).Select(i => _library.Read(c =>
            c.Scalar<string>("SELECT path FROM file WHERE id = @f", ("@f", i.FileId)))!).ToList();

    [Test]
    public void TheNewTablesAreClassifiedForTheBackup()
    {
        Assert.Multiple(() =>
        {
            Assert.That(TableClasses.Classify("health_dismissal"), Is.EqualTo(TableClass.Open));
            Assert.That(TableClasses.Classify("replacement_rejection"), Is.EqualTo(TableClass.Open));
            Assert.That(TableClasses.Classify("clip_counterpart"), Is.EqualTo(TableClass.Open));
            Assert.That(TableClasses.Classify("unsupported_file"), Is.EqualTo(TableClass.Excluded));
            Assert.That(TableClasses.Classify("duplicate_merge"), Is.EqualTo(TableClass.Excluded));
            Assert.That(TableClasses.Classify("duplicate_merge_move"), Is.EqualTo(TableClass.Excluded));
            Assert.That(TableClasses.Classify("health_batch_item"), Is.EqualTo(TableClass.Excluded));
            Assert.That(TableClasses.Classify("health_recognize"), Is.EqualTo(TableClass.Excluded));
        });
    }

    [Test]
    public async Task TheScannerListsUnsupportedFilesOfLibraryAndInboxAndForgetsThemWhenTheyAreGone()
    {
        AudioFiles.Copy("audio.wma", _library.Lib("Artist", "Song.wma"));
        AudioFiles.Copy("pcm.wav", _library.Lib("Artist", "Take.wav"));
        File.WriteAllBytes(_library.Lib("Artist", "Album.ape"), [.. "MAC "u8.ToArray(), .. new byte[64]]);
        AudioFiles.Tagged(_library.Lib("Artist", "Good.mp3"), title: "Good", artist: "Artist");
        File.WriteAllBytes(Path.Combine(_library.InboxRoot, "Song.ape"), [.. "MAC "u8.ToArray(), .. new byte[64]]);

        await _library.ScanAsync();
        var items = await _library.Queries().ReadItemsAsync(HealthCategory.Unsupported);

        Assert.Multiple(() =>
        {
            Assert.That(items.Select(i => (i.Title, i.Format)), Is.EquivalentTo(new[]
            {
                ("Song.wma", "WMA"), ("Take.wav", "WAV"), ("Album.ape", "APE"), ("Song.ape", "APE"),
            }));
            Assert.That(items.Single(i => i.Path!.StartsWith(_library.InboxRoot, StringComparison.Ordinal)).Title, Is.EqualTo("Song.ape"));
            Assert.That(_library.Count("SELECT count(*) FROM track"), Is.EqualTo(1), "only the MP3 becomes a track");
            Assert.That(File.Exists(Path.Combine(_library.InboxRoot, "Song.ape")), Is.True, "nothing is moved out of Inbox");
            Assert.That(items.All(i => i.Size > 0), Is.True);
        });

        File.Delete(_library.Lib("Artist", "Song.wma"));
        File.Delete(Path.Combine(_library.InboxRoot, "Song.ape"));
        await _library.ScanAsync();

        Assert.That((await _library.Queries().ReadItemsAsync(HealthCategory.Unsupported)).Select(i => i.Title),
            Is.EquivalentTo(new[] { "Take.wav", "Album.ape" }));
    }

    [Test]
    public async Task ADeletedInboxTakesItsRowsAlongAndEveryChangeOfTheUnsupportedFilesIsSignalled()
    {
        AudioFiles.Tagged(_library.Lib("Artist", "Good.mp3"), title: "Good", artist: "Artist");
        await _library.ScanAsync();
        var signals = 0;
        _library.Events.UnsupportedChanged += () => Interlocked.Increment(ref signals);

        Directory.CreateDirectory(Path.Combine(_library.InboxRoot, "Sub"));
        File.WriteAllBytes(Path.Combine(_library.InboxRoot, "Sub", "Song.ape"), [.. "MAC "u8.ToArray(), .. new byte[64]]);
        await _library.ScanAsync();
        var found = await _library.Queries().ReadItemsAsync(HealthCategory.Unsupported);
        Assert.Multiple(() =>
        {
            Assert.That(signals, Is.EqualTo(1), "a new unsupported file without any change of the tracks still reaches the report");
            Assert.That(found, Has.Count.EqualTo(1));
        });

        await _library.ScanAsync();
        Assert.That(signals, Is.EqualTo(1), "a scan that changes nothing is silent");

        Directory.Delete(_library.InboxRoot, recursive: true);
        await _library.ScanAsync();
        var gone = await _library.Queries().ReadItemsAsync(HealthCategory.Unsupported);
        Assert.Multiple(() =>
        {
            Assert.That(gone, Is.Empty, "the whole Inbox is gone, its rows too");
            Assert.That(signals, Is.EqualTo(2));
        });
    }

    [Test]
    public async Task AnInboxOnAStorageThatWentAwayKeepsItsRows()
    {
        File.WriteAllBytes(Path.Combine(_library.InboxRoot, "Song.ape"), [.. "MAC "u8.ToArray(), .. new byte[64]]);
        AudioFiles.Tagged(_library.Lib("Artist", "Good.mp3"), title: "Good", artist: "Artist");
        await _library.ScanAsync();
        Directory.Delete(_library.InboxRoot, recursive: true);
        _library.Storage.HasCollectionAccess = false;

        await _library.ScanAsync();
        _library.Storage.HasCollectionAccess = true;

        Assert.That(await _library.Queries().ReadItemsAsync(HealthCategory.Unsupported), Has.Count.EqualTo(1), "no access: nothing is concluded");
    }

    [Test]
    public async Task ASharedWmaIsSkippedByTheImportAndNeverReachesTheReport()
    {
        await using var import = await ImportFixture.CreateAsync();
        await import.ShareAsync(import.Source("old.wma", File.ReadAllBytes(AudioFiles.Fixture("audio.wma"))));
        await import.Library.ScanAsync();

        var item = (await import.ItemsAsync()).Single();
        Assert.Multiple(() =>
        {
            Assert.That(item.Reason, Is.EqualTo(PocketMusic.Core.Library.Import.ImportReasons.UnsupportedFormat));
            Assert.That(import.Library.Count("SELECT count(*) FROM unsupported_file"), Is.Zero);
        });
    }

    [Test]
    public async Task AnEmptyLibraryHasNoTracksAndNoProblems()
    {
        var report = await _library.Queries().ReadReportAsync();

        Assert.Multiple(() =>
        {
            Assert.That(report.Tracks, Is.Zero);
            Assert.That(report.Clean, Is.True);
            Assert.That(report.Analysis.Complete, Is.True);
        });
    }

    [Test]
    public async Task CategoriesCountTheirProblemsAndTheAnalysisProgress()
    {
        var untagged = await _library.TrackAsync("Untitled", artist: null, album: "Unknown");
        var broken = await _library.TrackAsync("Broken");
        var flac = await _library.TrackAsync("Flac");
        var weak = await _library.TrackAsync("Weak");
        var pending = await _library.TrackAsync("Pending");
        await _library.AnalysedAsync(untagged.File);
        await _library.AnalysedAsync(broken.File, state: "failed");
        await _library.AnalysedAsync(flac.File, codec: "flac", kbps: 900, band: 16000);
        await _library.AnalysedAsync(weak.File, codec: "aac", kbps: 128);
        _ = pending;

        var report = await _library.Queries().ReadReportAsync();

        Assert.Multiple(() =>
        {
            Assert.That(report.Tracks, Is.EqualTo(5));
            Assert.That(report.Analysis, Is.EqualTo(new HealthAnalysis(4, 5)));
            Assert.That(report.Analysis.Complete, Is.False);
            Assert.That(report[HealthCategory.NoTags].Count, Is.EqualTo(1));
            Assert.That(report[HealthCategory.Broken].Count, Is.EqualTo(1));
            Assert.That(report[HealthCategory.Upscale].Count, Is.EqualTo(1));
            Assert.That(report[HealthCategory.BelowTarget].Count, Is.EqualTo(1));
            Assert.That(report[HealthCategory.NoCover].Count, Is.EqualTo(2), "two albums without a cover: «Unknown» and «Album»");
            Assert.That(report[HealthCategory.Duplicates].NeedsAnalysis, Is.True);
            Assert.That(report[HealthCategory.NoLyrics].Count, Is.Zero);
            Assert.That(report[HealthCategory.NoLyrics].Unchecked, Is.EqualTo(5), "no track was looked up in LRCLIB");
        });
    }

    [Test]
    public async Task NoTagsListsUnknownArtistsAndUntitledFilesWithTheirEnrichmentState()
    {
        var unknown = await _library.TrackAsync("Song", artist: null);
        var untitled = await _library.TrackAsync("Named");
        await _library.TrackAsync("Tagged");
        await _library.Writer.ExecuteAsync(c =>
        {
            c.Execute("UPDATE file SET fact_title = 0 WHERE id = @f", ("@f", untitled.File));
            c.Execute("INSERT INTO enrichment_item (file_id, outcome, created_at, updated_at) VALUES (@f, 'needs_review', 1, 1)", ("@f", unknown.File));
        });

        var items = await _library.Queries().ReadItemsAsync(HealthCategory.NoTags);

        Assert.Multiple(() =>
        {
            Assert.That(items.Select(i => i.TrackId), Is.EquivalentTo(new long?[] { unknown.Track, untitled.Track }));
            Assert.That(items.Single(i => i.TrackId == unknown.Track).Note, Is.EqualTo(HealthNote.NeedsReview));
        });
    }

    [Test]
    public async Task CheckAgainDecodesTheFileAgainAndTheTrashIsUndone()
    {
        var broken = await _library.TrackAsync("Broken");
        var analysis = new AnalysisStore(_library.Writer, _library.Time, _library.Events);
        var decoder = new AnalysisWorkTests.Decoder { Measure = _ => throw new InvalidDataException("bad frame") };
        var device = new AnalysisWorkTests.Device { CanRead = true, Charging = true };
        var work = new AnalysisWork(analysis, decoder, device, device.Power.Calm, _library.Time,
            NullLogger<AnalysisWork>.Instance);
        var fixes = new HealthFixes(_library.Writer, _library.Commands, null, analysis, null, new FakeNetwork(), _library.Time);
        await work.RunAsync(priority: false, default);
        Assert.That((await BrokenAsync()).Single().FileId, Is.EqualTo(broken.File), "the decoder failed on it");

        // «Проверить снова»: the file is decoded once more, and this time it decodes.
        decoder.Measure = _ => AnalysisWorkTests.Measure();
        await fixes.CheckAgainAsync(broken.File);
        Assert.That(await BrokenAsync(), Is.Empty, "queued: no longer a known failure");
        await work.RunAsync(priority: true, default);
        var decoded = await BrokenAsync();
        Assert.Multiple(() =>
        {
            Assert.That(decoder.Calls, Has.Count.EqualTo(2));
            Assert.That(decoded, Is.Empty, "it decodes now");
        });

        // It fails again, and goes to the trash with «Отменить».
        decoder.Measure = _ => throw new InvalidDataException("bad frame");
        await fixes.CheckAgainAsync(broken.File);
        await work.RunAsync(priority: true, default);
        Assert.That(await BrokenAsync(), Has.Count.EqualTo(1));
        var undo = await fixes.TrashAsync([broken.Track]);
        Assert.That(await BrokenAsync(), Is.Empty);
        await undo.UndoAsync();
        Assert.That((await BrokenAsync()).Single().TrackId, Is.EqualTo(broken.Track));
    }

    [Test]
    public async Task AFileTheScannerCouldNotReadIsBrokenAndCheckAgainScansItAgain()
    {
        var path = AudioFiles.Copy("truncated.mp3", _library.Lib("Folder", "song.mp3"));
        await _library.ScanAsync();
        var item = (await BrokenAsync()).Single();
        Assert.Multiple(() =>
        {
            Assert.That((item.Path, item.TrackId), Is.EqualTo((path, (long?)null)), "no track, the path of the file");
            Assert.That(_library.Count("SELECT count(*) FROM track"), Is.Zero);
        });

        var fixes = new HealthFixes(_library.Writer, _library.Commands, null, null, null, new FakeNetwork(), _library.Time, scanner: _library.Scanner);
        await fixes.RescanAsync(path);
        Assert.That((await BrokenAsync()).Single().Path, Is.EqualTo(path), "still unreadable: back in the list after the scan");

        File.Copy(AudioFiles.Fixture("plain.mp3"), path, overwrite: true);
        await fixes.RescanAsync(path);
        var after = await BrokenAsync();
        Assert.Multiple(() =>
        {
            Assert.That(after, Is.Empty);
            Assert.That(_library.Count("SELECT count(*) FROM track"), Is.EqualTo(1), "it reads now and becomes a track");
        });
    }

    [TestCase("published")]
    [TestCase("missing")]
    public async Task AFileOfATrackThatCouldNotBeReadForAMomentIsNoBrokenFileToThrowAway(string state)
    {
        var path = AudioFiles.Copy("plain.mp3", _library.Lib("Folder", "song.mp3"));
        await _library.ScanAsync();
        await _library.Writer.ExecuteAsync(c => c.Execute("INSERT INTO scan_skip (path, size, mtime, code) VALUES (@p, 1, -1, 'LIB-UNREADABLE')", ("@p", path)));
        await _library.Writer.ExecuteAsync(c => c.Execute("UPDATE file SET publish_state = @s", ("@s", state)));
        var fixes = new HealthFixes(_library.Writer, _library.Commands, null, null, null, new FakeNetwork(), _library.Time, scanner: _library.Scanner,
            files: new LocalFileSystem(), directories: new AppDirectories(_library.Root, Path.Combine(_library.Root, "nobackup")));

        var listed = await BrokenAsync();
        var undo = await fixes.TrashFileAsync(path);

        Assert.Multiple(() =>
        {
            Assert.That(listed, Is.Empty);
            Assert.That(_library.Read(c => HealthQueries.Count(c, HealthCategory.Broken)), Is.Zero);
            Assert.That(undo, Is.Null);
            Assert.That(File.Exists(path), Is.True, "A page opened before keeps its row; the action looks again.");
        });
    }

    [Test]
    public async Task AFileThatBecomesATrackWhileItIsCopiedToTheTrashStays()
    {
        var path = AudioFiles.Copy("plain.mp3", _library.Lib("Folder", "song.mp3"));
        var files = new DataSafety.FaultyFileSystem { CopyHook = () => _library.ScanAsync().GetAwaiter().GetResult() };
        var fixes = new HealthFixes(_library.Writer, _library.Commands, null, null, null, new FakeNetwork(), _library.Time, scanner: _library.Scanner,
            files: files, directories: new AppDirectories(_library.Root, Path.Combine(_library.Root, "nobackup")));

        var undo = await fixes.TrashFileAsync(path);

        Assert.Multiple(() =>
        {
            Assert.That(_library.Count("SELECT count(*) FROM track"), Is.EqualTo(1));
            Assert.That(undo, Is.Null);
            Assert.That(File.Exists(path), Is.True);
        });
    }

    private HealthFixes TrashOfFiles(LocalFileSystem files) => new(_library.Writer, _library.Commands, null, null, null, new FakeNetwork(), _library.Time,
        scanner: _library.Scanner, files: files, directories: new AppDirectories(Path.Combine(_library.Root, "files"), Path.Combine(_library.Root, "no-backup")));

    [Test]
    public async Task AGoodFileThatTookThePlaceOfABrokenOneIsNotThrownAwayForIt()
    {
        var path = AudioFiles.Copy("truncated.mp3", _library.Lib("Folder", "song.mp3"));
        var stamp = new LocalFileSystem().GetStamp(path)!.Value;
        await _library.Writer.ExecuteAsync(c => c.Execute("INSERT INTO scan_skip (path, size, mtime, code) VALUES (@p, @s, @m, 'LIB-UNREADABLE')",
            ("@p", path), ("@s", stamp.Size), ("@m", stamp.MtimeMs)));
        File.Copy(AudioFiles.Fixture("plain.mp3"), path, overwrite: true);

        var undo = await TrashOfFiles(new LocalFileSystem()).TrashFileAsync(path);

        Assert.That(File.Exists(path), Is.True, "The list was read before the file was replaced.");
        Assert.That(undo, Is.Null);
    }

    [Test]
    public async Task UndoOfTheTrashOfAFileKeepsAnotherFileThatTookItsName()
    {
        var path = AudioFiles.Copy("truncated.mp3", _library.Lib("Folder", "song.mp3"));
        var broken = await File.ReadAllBytesAsync(path);
        var undo = (await TrashOfFiles(new LocalFileSystem()).TrashFileAsync(path))!;
        Assert.That(File.Exists(path), Is.False);

        // The owner put a good copy there before «Отменить».
        File.Copy(AudioFiles.Fixture("plain.mp3"), path);
        var good = await File.ReadAllBytesAsync(path);
        await undo.UndoAsync();

        var others = Directory.GetFiles(Path.GetDirectoryName(path)!).Where(file => file != path).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(good), "the new file is not overwritten");
            Assert.That(others, Has.Count.EqualTo(1), "the old one comes back under a free name");
            Assert.That(File.ReadAllBytes(others.Single()), Is.EqualTo(broken));
        });
    }

    [Test]
    public async Task UndoOfTheTrashOfAFileThatFailsHalfWayLeavesNoHalfFileAndSaysSo()
    {
        var path = AudioFiles.Copy("truncated.mp3", _library.Lib("Folder", "song.mp3"));
        var broken = await File.ReadAllBytesAsync(path);
        var files = new HalfCopy();
        var undo = (await TrashOfFiles(files).TrashFileAsync(path))!;
        files.Fails = true;

        Assert.That(undo.UndoAsync, Throws.InstanceOf<IOException>(), "the screen tells the failure");
        Assert.Multiple(() =>
        {
            Assert.That(Directory.GetFiles(Path.GetDirectoryName(path)!), Is.Empty, "no half of a file in the collection");
            Assert.That(Kept().Count(file => File.ReadAllBytes(file).SequenceEqual(broken)), Is.EqualTo(1), "the file itself is still kept");
        });
    }

    [Test]
    public async Task AFileWhoseUndoFailedOutlivesTheCleanUpAndGoesBackAtTheNextStart()
    {
        var path = AudioFiles.Copy("truncated.mp3", _library.Lib("Folder", "song.mp3"));
        var other = AudioFiles.Copy("plain.mp3", _library.Lib("Other", "other.mp3"));
        var broken = await File.ReadAllBytesAsync(path);
        var files = new HalfCopy();
        var undo = (await TrashOfFiles(files).TrashFileAsync(path))!;
        files.Fails = true;
        Assert.That(undo.UndoAsync, Throws.InstanceOf<IOException>());

        // The next process: the disk is still full at first, and the owner sends another file to the trash.
        var next = TrashOfFiles(files);
        await next.RecoverAsync();
        files.Fails = false;
        Assert.That(await next.TrashFileAsync(other), Is.Not.Null);
        Assert.That(Kept().Count(file => File.ReadAllBytes(file).SequenceEqual(broken)), Is.EqualTo(1), "the only copy outlives the clean-up");

        await TrashOfFiles(files).RecoverAsync();
        Assert.Multiple(() =>
        {
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(broken), "the file is back in its place");
            Assert.That(File.Exists(other), Is.False, "a file whose undo nobody asked for stays in the trash");
            Assert.That(Kept().Count(file => File.ReadAllBytes(file).SequenceEqual(broken)), Is.Zero);
        });
    }

    [Test]
    public async Task AFileThatIsAlreadyBackIsNotPutBackTwice()
    {
        var path = AudioFiles.Copy("truncated.mp3", _library.Lib("Folder", "song.mp3"));
        var broken = await File.ReadAllBytesAsync(path);
        var files = new HalfCopy();
        var undo = (await TrashOfFiles(files).TrashFileAsync(path))!;
        files.Fails = true;
        Assert.That(undo.UndoAsync, Throws.InstanceOf<IOException>());
        await File.WriteAllBytesAsync(path, broken);
        files.Fails = false;

        await TrashOfFiles(files).RecoverAsync();
        Assert.Multiple(() =>
        {
            Assert.That(Directory.GetFiles(Path.GetDirectoryName(path)!), Is.EqualTo(new[] { path }));
            Assert.That(Kept(), Is.Empty);
        });
    }

    [AvaloniaTest]
    public async Task TheFilesOfTheTrashAreCopiedOffTheThreadOfTheScreen()
    {
        var path = AudioFiles.Copy("truncated.mp3", _library.Lib("Folder", "song.mp3"));
        var files = new ThreadWatch();
        var undo = (await TrashOfFiles(files).TrashFileAsync(path))!;
        await undo.UndoAsync();
        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(path), Is.True);
            Assert.That(files.Work, Is.GreaterThan(3));
            Assert.That(files.OnScreen, Is.Zero);
        });
    }

    private string[] Kept() => Directory.GetFiles(Path.Combine(_library.Root, "no-backup", "health-trash"), "*", SearchOption.AllDirectories);

    // Counts the long file work, and how much of it ran on the thread of the screen.
    private sealed class ThreadWatch : LocalFileSystem, IPublishFileSystem
    {
        private int _work;
        private int _onScreen;

        public int Work => _work;

        public int OnScreen => _onScreen;

        public override void Copy(string source, string destination, Action<long>? onChunk, CancellationToken cancellationToken)
        {
            Note();
            base.Copy(source, destination, onChunk, cancellationToken);
        }

        string IPublishFileSystem.ComputeSha256(string path)
        {
            Note();
            return ComputeSha256(path);
        }

        private void Note()
        {
            Interlocked.Increment(ref _work);
            if (Dispatcher.UIThread.CheckAccess())
            {
                Interlocked.Increment(ref _onScreen);
            }
        }
    }

    // The storage runs out of space in the middle of a copy.
    private sealed class HalfCopy : LocalFileSystem
    {
        public bool Fails { get; set; }

        public override void Copy(string source, string destination, Action<long>? onChunk, CancellationToken cancellationToken)
        {
            if (Fails)
            {
                File.WriteAllBytes(destination, [1, 2, 3]);
                throw new IOException("no space");
            }

            base.Copy(source, destination, onChunk, cancellationToken);
        }
    }

    private Task<IReadOnlyList<HealthItem>> BrokenAsync() => _library.Queries().ReadItemsAsync(HealthCategory.Broken);

    [Test]
    public async Task UpscaleIsAnObservationTheOwnerCanHidePerFile()
    {
        var flac = await _library.TrackAsync("Flac");
        var lossy = await _library.TrackAsync("Lossy");
        await _library.AnalysedAsync(flac.File, codec: "flac", kbps: 900, band: 16000);
        await _library.AnalysedAsync(lossy.File, codec: "mp3", kbps: 128, band: 16000);
        var items = await _library.Queries().ReadItemsAsync(HealthCategory.Upscale);
        Assert.That(items.Select(i => (i.TrackId, i.CutoffHz)), Is.EqualTo(new[] { ((long?)flac.Track, (int?)16000) }),
            "a low bitrate with its usual cutoff is not suspected");

        var dismissals = new HealthDismissals(_library.Writer, _library.Time, new HealthSignals());
        var undo = await dismissals.HideAsync(DismissalKind.Upscale, [items[0].Sha256!]);
        Assert.That(await _library.Queries().ReadItemsAsync(HealthCategory.Upscale), Is.Empty);
        Assert.That(_library.Count("SELECT count(*) FROM file_analysis WHERE band_limit_hz = 16000"), Is.EqualTo(2), "the marks of the file stay");

        await undo.UndoAsync();
        Assert.That(await _library.Queries().ReadItemsAsync(HealthCategory.Upscale), Has.Count.EqualTo(1));
    }

    [Test]
    public async Task AFileHiddenBeforeItsHashWasKnownStaysHiddenAfterTheHashPass()
    {
        var flac = await _library.TrackAsync("Flac");
        await _library.AnalysedAsync(flac.File, codec: "flac", kbps: 900, band: 16000);
        var sha = _library.Read(c => c.Scalar<string>("SELECT sha256 FROM file WHERE id = @f", ("@f", flac.File)));

        // The scanner cleared the hash of a touched file; the analysis keeps its last known digest until the hash pass.
        await _library.Writer.ExecuteAsync(c => c.Execute("UPDATE file SET sha256 = NULL WHERE id = @f", ("@f", flac.File)));
        var item = (await _library.Queries().ReadItemsAsync(HealthCategory.Upscale)).Single();
        Assert.That(HealthQueries.UpscaleKey(item), Is.EqualTo("file:" + flac.File));

        var dismissals = new HealthDismissals(_library.Writer, _library.Time, new HealthSignals());
        var undo = await dismissals.HideAsync(DismissalKind.Upscale, [HealthQueries.UpscaleKey(item)]);
        await _library.Writer.ExecuteAsync(c => c.Execute("UPDATE file SET sha256 = @sha WHERE id = @f", ("@sha", sha), ("@f", flac.File)));

        var after = await _library.Queries().ReadItemsAsync(HealthCategory.Upscale);
        Assert.Multiple(() =>
        {
            Assert.That(after, Is.Empty, "the hash pass does not bring the row back");
            Assert.That(_library.Read(c => c.Scalar<string>("SELECT subject_key FROM health_dismissal WHERE kind = 'upscale'")), Is.EqualTo(sha),
                "the dismissal follows the file to its hash, so that it also holds for a copy of the same bytes");
        });

        await undo.UndoAsync();
        Assert.That(await _library.Queries().ReadItemsAsync(HealthCategory.Upscale), Has.Count.EqualTo(1), "«Отменить» still works");
    }

    [Test]
    public async Task BelowTargetFollowsTheTableOfTheQualityTarget()
    {
        var aac = await _library.TrackAsync("AAC 128");
        var opus = await _library.TrackAsync("Opus 132");
        var edge = await _library.TrackAsync("Opus 126");
        var clip = await _library.TrackAsync("Opus 160 clip");
        var transcode = await _library.TrackAsync("FLAC transcode");
        var v0 = await _library.TrackAsync("MP3 V0");
        var unmeasured = await _library.TrackAsync("Not analysed");
        await _library.AnalysedAsync(aac.File, codec: "aac", kbps: 128);
        await _library.AnalysedAsync(opus.File, codec: "opus", kbps: 132);
        await _library.AnalysedAsync(edge.File, codec: "opus", kbps: 126);
        _ = edge;
        await _library.AnalysedAsync(clip.File, codec: "opus", kbps: 160);
        await _library.AnalysedAsync(transcode.File, codec: "flac", kbps: 900, transcodeConfirmed: true);
        await _library.AnalysedAsync(v0.File, codec: "mp3", kbps: 230, mode: "LameV0");
        await _library.Writer.ExecuteAsync(c => c.Execute("INSERT INTO clip_counterpart (file_id, file_sha256, album_video_id, found_at) SELECT id, sha256, 'album', 1 FROM file WHERE id = @f", ("@f", clip.File)));
        _ = unmeasured;

        var items = await _library.Queries().ReadItemsAsync(HealthCategory.BelowTarget);

        Assert.That(items.Select(i => (i.TrackId, i.Reason, i.Format)), Is.EquivalentTo(new[]
        {
            ((long?)aac.Track, (BelowTargetReason?)BelowTargetReason.Bitrate, (string?)"AAC 128"),
            (clip.Track, BelowTargetReason.Clip, "Opus 160"),
            (transcode.Track, BelowTargetReason.Transcode, "FLAC"),
        }));
    }

    [TestCase(125.40, true, TestName = "AnOpusMeasuredAt125_4IsBelowTheTarget")]
    [TestCase(125.60, false, TestName = "AnOpusMeasuredAt125_6ReachesTheTarget")]
    [TestCase(127.60, false, TestName = "AnOpusMeasuredAt127_6ReachesTheTarget")]
    public async Task TheTargetIsCheckedOnTheMeasuredBitrateAsItIsStored(double measuredKbps, bool below)
    {
        // 128 x 0,98 = 125,44 kbit/s; the measurement is stored rounded to whole kbit/s (125,4 -> 125, 125,6 -> 126).
        var track = await _library.TrackAsync("Opus");
        await _library.Writer.ExecuteAsync(c => c.Execute("UPDATE file SET codec = 'opus' WHERE id = @f", ("@f", track.File)));
        var analysis = new AnalysisStore(_library.Writer, _library.Time, _library.Events);
        var generation = _library.Read(c => c.Scalar<long>("SELECT generation FROM file_analysis WHERE file_id = @f", ("@f", track.File)));
        const double milliseconds = 200_000;
        var bytes = (long)Math.Round(measuredKbps * milliseconds / 8);
        var measured = AnalysisWorkTests.Measure() with
        {
            Profile = AudioFileProfile.FromPackets(bytes, milliseconds, new NominalAudioProfile("opus", 128)),
        };
        await analysis.CompleteAsync(track.File, generation, measured, "done", default);

        var items = await _library.Queries().ReadItemsAsync(HealthCategory.BelowTarget);
        Assert.That(items.Any(i => i.TrackId == track.Track), Is.EqualTo(below));
    }

    [Test]
    public async Task AClipLinkHoldsOnlyForTheBytesItWasLearntFor()
    {
        var clip = await _library.TrackAsync("Clip");
        await _library.AnalysedAsync(clip.File, codec: "opus", kbps: 160);
        await _library.Writer.ExecuteAsync(c => c.Execute(
            "INSERT INTO clip_counterpart (file_id, file_sha256, album_video_id, found_at) SELECT id, sha256, 'album', 1 FROM file WHERE id = @f",
            ("@f", clip.File)));
        Assert.That((await _library.Queries().ReadItemsAsync(HealthCategory.BelowTarget)).Single().Reason, Is.EqualTo(BelowTargetReason.Clip));

        // The file was replaced by another copy (a new hash): the old link says nothing about it.
        await _library.Writer.ExecuteAsync(c => c.Execute("UPDATE file SET sha256 = 'replaced' WHERE id = @f", ("@f", clip.File)));
        await _library.AnalysedAsync(clip.File, codec: "opus", kbps: 160);
        Assert.That(await _library.Queries().ReadItemsAsync(HealthCategory.BelowTarget), Is.Empty);
    }

    [Test]
    public async Task NoLyricsSeparatesNotFoundFromUncheckedAndSkipsInstrumentals()
    {
        var none = await _library.TrackAsync("No text");
        var instrumental = await _library.TrackAsync("Instrumental");
        await _library.TrackAsync("Unchecked");
        await _library.Writer.ExecuteAsync(c =>
        {
            foreach (var (track, outcome) in new[] { (none.Track, "none"), (instrumental.Track, "instrumental") })
            {
                c.Execute("INSERT INTO lyrics (recording_id, source, fetched_at, outcome) SELECT recording_id, 'lrclib', 1, @o FROM track WHERE id = @t",
                    ("@o", outcome), ("@t", track));
            }
        });

        var report = await _library.Queries().ReadReportAsync();
        var items = await _library.Queries().ReadItemsAsync(HealthCategory.NoLyrics);

        Assert.Multiple(() =>
        {
            Assert.That(items.Select(i => (i.TrackId, i.Note)), Is.EqualTo(new[] { ((long?)none.Track, HealthNote.NotInLrclib) }));
            Assert.That(report[HealthCategory.NoLyrics].Unchecked, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task UnsupportedFilesCanBeHiddenAndShownAgain()
    {
        AudioFiles.Copy("audio.wma", _library.Lib("Artist - Song.wma"));
        await _library.ScanAsync();
        var item = (await _library.Queries().ReadItemsAsync(HealthCategory.Unsupported)).Single();
        var dismissals = new HealthDismissals(_library.Writer, _library.Time, new HealthSignals());

        var undo = await dismissals.HideAsync(DismissalKind.Unsupported, [item.Path!]);
        Assert.That(await _library.Queries().ReadItemsAsync(HealthCategory.Unsupported), Is.Empty);
        await undo.UndoAsync();
        Assert.That(await _library.Queries().ReadItemsAsync(HealthCategory.Unsupported), Has.Count.EqualTo(1));
        Assert.That(File.Exists(item.Path), Is.True);
    }

    [Test]
    public async Task TheSearchQueryOfATrackIsItsArtistAndTitle()
    {
        var track = await _library.TrackAsync("Song", artist: "Artist");
        var unknown = await _library.TrackAsync("Alone", artist: null);

        Assert.That(await _library.Queries().SearchQueryAsync(track.Track), Is.EqualTo("Artist Song"));
        Assert.That(await _library.Queries().SearchQueryAsync(unknown.Track), Is.EqualTo("Alone"));
    }
}
