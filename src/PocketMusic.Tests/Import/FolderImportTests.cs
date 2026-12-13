using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library.Import;
using PocketMusic.Core.Platform;
using PocketMusic.Tests.DataSafety;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.Import;

public sealed class FolderFinderTests
{
    private string _root = null!;
    private FolderFinder _finder = null!;

    [SetUp]
    public void Create()
    {
        _root = Path.Combine(Path.GetTempPath(), "pocketmusic-find-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _finder = new FolderFinder(new FakeStorageAccess(Path.Combine(_root, "Music", "PocketMusic")), NullLogger<FolderFinder>.Instance);
    }

    [TearDown]
    public void Dispose()
    {
        Directory.Delete(_root, recursive: true);
    }

    private void Put(string relative, int size = 100)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[size]);
    }

    private List<FoundFolder> Find(CancellationToken token = default)
    {
        var found = new List<FoundFolder>();
        _finder.Find(found.Add, token);
        return found;
    }

    [Test]
    public void Find_GroupsByTheFolderTwoLevelsBelowTheRootWithCountsAndSizes()
    {
        for (var i = 0; i < 6; i++)
        {
            Put($"Download/Music/{i}.mp3", 1000);
        }

        Put("Download/Music/Album/deep/07.flac", 5000);
        Put("Download/Music/cover.jpg");
        Put("Telegram/Telegram Audio/a.opus", 200);
        Put("Telegram/Telegram Audio/b.m4a", 300);

        var found = Find();

        var music = found.Single(f => f.Name == Path.Combine("Download", "Music"));
        var telegram = found.Single(f => f.Name == Path.Combine("Telegram", "Telegram Audio"));
        Assert.Multiple(() =>
        {
            Assert.That(music.FileCount, Is.EqualTo(7), "audio files of the folder and of its subfolders");
            Assert.That(music.TotalBytes, Is.EqualTo(11000));
            Assert.That(telegram.FileCount, Is.EqualTo(2));
            Assert.That(telegram.TotalBytes, Is.EqualTo(500));
            Assert.That(found, Has.Count.EqualTo(2));
        });
    }

    [Test]
    public void Find_LeavesOutAndroidHiddenFoldersTheCollectionAndNonAudio()
    {
        Put("Android/data/com.app/files/a.mp3");
        Put("Download/.hidden/b.mp3");
        Put(".Trash/c.mp3");
        Put("Music/PocketMusic/Library/Кино/d.mp3");
        Put("Music/PocketMusic/Inbox/e.mp3");
        Put("Download/Docs/readme.txt");
        Put("Download/Docs/.f.mp3");
        Put("Music/Other/g.mp3");
        Put("loose-in-the-root.mp3");

        var found = Find();

        Assert.That(found.Select(f => f.Name), Is.EqualTo(new[] { Path.Combine("Music", "Other") }));
    }

    [Test]
    public void Find_FilesOfATopLevelFolderBelongToIt()
    {
        Put("Download/single.mp3");
        Put("Download/Music/x.mp3");

        var found = Find();

        Assert.That(found.Select(f => (f.Name, f.FileCount)).OrderBy(f => f.Name), Is.EqualTo(new[] { ("Download", 1), (Path.Combine("Download", "Music"), 1) }));
    }

    [Test]
    public void Find_Canceled_StopsAndReportsNothingMore()
    {
        for (var i = 0; i < 5; i++)
        {
            Put($"F{i}/G/a.mp3");
        }

        using var cts = new CancellationTokenSource();
        var found = new List<FoundFolder>();

        Assert.Throws<OperationCanceledException>(() => _finder.Find(
            folder =>
            {
                found.Add(folder);
                cts.Cancel();
            },
            cts.Token));
        Assert.That(found, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task FindAsync_ReportsFoldersAsTheyAreFoundOnABackgroundThread()
    {
        Put("A/B/a.mp3");
        Put("C/D/b.mp3");
        var threads = new List<int>();

        await _finder.FindAsync(_ => threads.Add(Environment.CurrentManagedThreadId), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(threads, Has.Count.EqualTo(2));
            Assert.That(threads, Has.None.EqualTo(Environment.CurrentManagedThreadId));
        });
    }

    [Test]
    public void Space_CopyThatDoesNotFit_SuggestsMoveWhenMoveFits()
    {
        var folder = new FoundFolder("/x", "x", [new FoundFile("/x/a.mp3", 600L * 1024 * 1024), new FoundFile("/x/b.mp3", 600L * 1024 * 1024)]);
        var free = 1000L * 1024 * 1024;

        var copy = FolderSpace.Estimate([new FolderChoice(folder, FolderAction.Copy)], free);
        var move = FolderSpace.Estimate([new FolderChoice(folder, FolderAction.Move)], free);

        Assert.Multiple(() =>
        {
            Assert.That(copy.Fits, Is.False);
            Assert.That(copy.SuggestMove, Is.True, "moving needs only the largest file");
            Assert.That(copy.NeededBytes, Is.GreaterThan(copy.FreeBytes));
            Assert.That(move.Fits, Is.True);
            Assert.That(move.SuggestMove, Is.False);
        });
    }

    [Test]
    public void Space_NothingChosen_NeedsOnlyTheReserve()
    {
        var estimate = FolderSpace.Estimate([], 10L * 1024 * 1024 * 1024);

        Assert.Multiple(() =>
        {
            Assert.That(estimate.Fits, Is.True);
            Assert.That(estimate.SuggestMove, Is.False);
        });
    }

    [Test]
    public void Space_NotEvenMoveFits_DoesNotSuggestIt()
    {
        var folder = new FoundFolder("/x", "x", [new FoundFile("/x/a.mp3", 2000L * 1024 * 1024)]);

        var copy = FolderSpace.Estimate([new FolderChoice(folder, FolderAction.Copy)], 1000L * 1024 * 1024);

        Assert.That(copy.SuggestMove, Is.False);
    }
}

public sealed class FolderImportTests
{
    private ImportFixture _fx = null!;

    [SetUp]
    public async Task Create()
    {
        _fx = await ImportFixture.CreateAsync();
    }

    [TearDown]
    public async Task Dispose()
    {
        await _fx.DisposeAsync();
    }

    private FoundFolder MakeFolder(string relative, int count, string album = "Сборник")
    {
        var folder = Path.Combine(_fx.Library.Root, relative);
        var files = new List<FoundFile>();
        for (var i = 1; i <= count; i++)
        {
            var path = AudioFiles.Tagged(Path.Combine(folder, $"{i:000}.mp3"), $"Трек {Path.GetFileName(relative)} {i}", "Исполнитель", album, trackNo: i);
            files.Add(new FoundFile(path, new FileInfo(path).Length));
        }

        File.WriteAllBytes(Path.Combine(folder, "cover.jpg"), File.ReadAllBytes(AudioFiles.Fixture("cover-red.jpg")));
        File.WriteAllText(Path.Combine(folder, "notes.txt"), "keep me");
        return new FoundFolder(folder, relative, files);
    }

    private static string Hash(string path)
    {
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)));
    }

    [Test]
    public async Task Move_PublishesEveryFileThenDeletesOnlyTheOriginalAudio()
    {
        var folder = MakeFolder("Download/Music", 12);

        await _fx.Service.ImportFoldersAsync([new FolderChoice(folder, FolderAction.Move)]);
        await _fx.Service.WaitIdleAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_fx.Tracks(), Is.EqualTo(12));
            Assert.That(Directory.EnumerateFiles(folder.Path, "*.mp3"), Is.Empty, "the originals are moved");
            Assert.That(Directory.Exists(folder.Path), Is.True, "the folder stays");
            Assert.That(File.Exists(Path.Combine(folder.Path, "cover.jpg")), Is.True, "other files stay");
            Assert.That(File.ReadAllText(Path.Combine(folder.Path, "notes.txt")), Is.EqualTo("keep me"));
            Assert.That(_fx.Data.LibraryFiles().Count(f => f.EndsWith(".mp3", StringComparison.Ordinal)), Is.EqualTo(12));
            Assert.That(_fx.Library.Count("SELECT COUNT(*) FROM provenance WHERE source = 'folder_move'"), Is.EqualTo(12));
            Assert.That(_fx.Summaries.Single().Added, Is.EqualTo(12));
        });
    }

    [Test]
    public async Task Copy_PublishesEveryFileAndLeavesTheFolderUntouched()
    {
        var folder = MakeFolder("Telegram/Telegram Audio", 5);
        var before = folder.Files.ToDictionary(f => f.Path, f => Hash(f.Path));

        await _fx.Service.ImportFoldersAsync([new FolderChoice(folder, FolderAction.Copy)]);
        await _fx.Service.WaitIdleAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_fx.Tracks(), Is.EqualTo(5));
            Assert.That(Directory.EnumerateFiles(folder.Path, "*.mp3").Count(), Is.EqualTo(5));
            Assert.That(folder.Files.All(f => Hash(f.Path) == before[f.Path]), Is.True);
            Assert.That(_fx.Library.Count("SELECT COUNT(*) FROM provenance WHERE source = 'folder_copy'"), Is.EqualTo(5));
        });
    }

    [Test]
    public async Task MoveAndCopyChosenTogether_AreTwoBatchesWithAllItemsRecordedAtOnce()
    {
        var moved = MakeFolder("Download/Music", 3, "Первый");
        var copied = MakeFolder("Telegram/Audio", 2, "Второй");
        _fx.Library.Storage.HasCollectionAccess = false;

        var batches = await _fx.Service.ImportFoldersAsync([new FolderChoice(moved, FolderAction.Move), new FolderChoice(copied, FolderAction.Copy)]);
        await _fx.Service.WaitIdleAsync();

        var items = await _fx.ItemsAsync();
        Assert.Multiple(() =>
        {
            Assert.That(batches, Has.Count.EqualTo(2));
            Assert.That(items, Has.Count.EqualTo(5), "every file is in the tables when the choice is confirmed");
            Assert.That(items.Select(i => i.State), Is.All.EqualTo(ImportItemState.WaitingAccess));
            Assert.That(_fx.Tracks(), Is.Zero);
        });
    }

    [Test]
    public async Task Move_KilledInTheMiddle_ContinuesAfterRestartWithoutLosingOrDuplicatingAnything()
    {
        var folder = MakeFolder("Download/Music", 12);
        var published = 0;
        _fx.Publishing.BeforePublish = _ =>
        {
            if (++published == 5)
            {
                // The fifth publication dies after the copy was made but before the track was recorded.
                _fx.Data.Restart(new ThrowingCrashPoint(CrashSteps.Copied));
            }
        };

        await _fx.Service.ImportFoldersAsync([new FolderChoice(folder, FolderAction.Move)]);
        await _fx.Service.WaitIdleAsync();
        Assert.That(_fx.Tracks(), Is.EqualTo(4));

        // No original is gone unless its copy is published.
        var remaining = Directory.EnumerateFiles(folder.Path, "*.mp3").Count();
        Assert.That(remaining, Is.EqualTo(8), "four were published and removed, the fifth waits with its source");

        _fx.Restart();
        await _fx.Service.ResumeAsync();
        await _fx.Service.WaitIdleAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_fx.Tracks(), Is.EqualTo(12));
            Assert.That(_fx.Files(), Is.EqualTo(12));
            Assert.That(Directory.EnumerateFiles(folder.Path, "*.mp3"), Is.Empty);
            Assert.That(File.Exists(Path.Combine(folder.Path, "cover.jpg")), Is.True);
            Assert.That(Directory.Exists(folder.Path), Is.True);
            Assert.That(_fx.Data.LibraryFiles().Count(f => f.EndsWith(".mp3", StringComparison.Ordinal)), Is.EqualTo(12));
            Assert.That(_fx.Library.Count("SELECT COUNT(*) FROM publish_job WHERE state <> 'published'"), Is.Zero);
        });
    }

    [Test]
    public async Task Copy_SourceGoneBeforeItsTurn_FailsAloneWithSourceMissing()
    {
        var folder = MakeFolder("Download/Music", 4);
        _fx.Library.Storage.HasCollectionAccess = false;
        await _fx.Service.ImportFoldersAsync([new FolderChoice(folder, FolderAction.Copy)]);
        await _fx.Service.WaitIdleAsync();

        File.Delete(folder.Files[1].Path);
        _fx.Library.Storage.HasCollectionAccess = true;
        _fx.Library.Storage.RaiseChanged();
        await _fx.Service.WaitIdleAsync();

        var items = await _fx.ItemsAsync();
        Assert.Multiple(() =>
        {
            Assert.That(_fx.Tracks(), Is.EqualTo(3));
            Assert.That(items[1].State, Is.EqualTo(ImportItemState.Failed));
            Assert.That(items[1].Reason, Is.EqualTo(ImportReasons.SourceMissing));
            Assert.That(_fx.Summaries.Single().Failed, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task Copy_TheSameFolderAgain_CreatesNoTrackAndNoSecondFile()
    {
        var folder = MakeFolder("Telegram/Telegram Audio", 6);
        await _fx.Service.ImportFoldersAsync([new FolderChoice(folder, FolderAction.Copy)]);
        await _fx.Service.WaitIdleAsync();
        var tracks = _fx.Tracks();
        var files = _fx.Data.LibraryFiles();
        var ids = _fx.Library.Count("SELECT SUM(id) FROM track");

        await _fx.Service.ImportFoldersAsync([new FolderChoice(folder, FolderAction.Copy)]);
        await _fx.Service.WaitIdleAsync();

        var items = await _fx.ItemsAsync();
        Assert.Multiple(() =>
        {
            Assert.That(_fx.Tracks(), Is.EqualTo(tracks));
            Assert.That(_fx.Data.LibraryFiles(), Is.EqualTo(files));
            Assert.That(_fx.Library.Count("SELECT SUM(id) FROM track"), Is.EqualTo(ids));
            Assert.That(items.Skip(6).Select(i => i.State), Is.All.EqualTo(ImportItemState.AlreadyInLibrary));
            Assert.That(Directory.EnumerateFiles(folder.Path, "*.mp3").Count(), Is.EqualTo(6), "a copy never touches the folder");
            Assert.That(_fx.Summaries[1].Added, Is.Zero);
        });
    }

    [Test]
    public async Task Move_UndeletableSource_KeepsTheTrackAndWarnsWithThePath()
    {
        var folder = MakeFolder("Download/Music", 2);
        _fx.Data.Files.Undeletable.Add(folder.Files[0].Path);

        await _fx.Service.ImportFoldersAsync([new FolderChoice(folder, FolderAction.Move)]);
        await _fx.Service.WaitIdleAsync();

        var item = (await _fx.ItemsAsync())[0];
        Assert.Multiple(() =>
        {
            Assert.That(_fx.Tracks(), Is.EqualTo(2));
            Assert.That(item.State, Is.EqualTo(ImportItemState.Done));
            Assert.That(item.Reason, Is.EqualTo(ImportReasons.SourceNotRemoved));
            Assert.That(item.Detail, Is.EqualTo(folder.Files[0].Path));
        });
    }

    [Test]
    public async Task Move_NotEnoughSpaceForTheCopy_FailsWithNoSpaceAndKeepsTheSource()
    {
        var folder = MakeFolder("Download/Music", 1);
        _fx.Data.Files.FreeSpace = 1024;

        await _fx.Service.ImportFoldersAsync([new FolderChoice(folder, FolderAction.Move)]);
        await _fx.Service.WaitIdleAsync();

        var item = (await _fx.ItemsAsync()).Single();
        Assert.Multiple(() =>
        {
            Assert.That(item.Reason, Is.EqualTo(ImportReasons.NoSpace));
            Assert.That(File.Exists(folder.Files[0].Path), Is.True);
            Assert.That(_fx.Tracks(), Is.Zero);
        });
    }
}
