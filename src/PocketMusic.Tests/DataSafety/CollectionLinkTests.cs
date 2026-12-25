using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Platform;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.DataSafety;

/// <summary>
/// Nothing is deleted, truncated or written through a symbolic link that leads out of the music folder, and a temporary file never opens
/// what already has its name.
/// </summary>
public sealed class CollectionLinkTests
{
    private DataSafetyFixture _fx = null!;
    private string _outside = null!;

    [SetUp]
    public async Task Create()
    {
        _fx = await DataSafetyFixture.CreateAsync();
        _outside = Directory.CreateDirectory(Path.Combine(_fx.Library.Root, "Outside")).FullName;
    }

    [TearDown]
    public async Task Dispose() => await _fx.DisposeAsync();

    [Test]
    public async Task ALinkUnderTheNameOfTheTemporaryFile_IsNotWrittenThrough()
    {
        var precious = Path.Combine(_outside, "precious.txt");
        File.WriteAllText(precious, "mine");
        var part = _fx.Library.Lib("Кино", "Singles", ".Песня.mp3.pocketmusic.part");
        Directory.CreateDirectory(Path.GetDirectoryName(part)!);
        File.CreateSymbolicLink(part, precious);
        var source = _fx.Stage("Песня");

        var result = await _fx.Publisher.PublishAsync(_fx.Share(source));

        Assert.Multiple(() =>
        {
            Assert.That(File.ReadAllText(precious), Is.EqualTo("mine"));
            Assert.That(new FileInfo(part).LinkTarget, Is.EqualTo(precious), "The link is not the app's.");
            Assert.That(result.Outcome, Is.EqualTo(PublishOutcome.Published), "Another name is free.");
        });
    }

    [Test]
    public async Task AFileUnderTheNameOfTheTemporaryFile_IsNotOverwritten()
    {
        var part = _fx.Library.Lib("Кино", "Singles", ".Песня.mp3.pocketmusic.part");
        Directory.CreateDirectory(Path.GetDirectoryName(part)!);
        File.WriteAllText(part, "somebody writes here");

        var result = await _fx.Publisher.PublishAsync(_fx.Share(_fx.Stage("Песня")));

        Assert.Multiple(() =>
        {
            Assert.That(File.ReadAllText(part), Is.EqualTo("somebody writes here"));
            Assert.That(result.Outcome, Is.EqualTo(PublishOutcome.Published));
        });
    }

    [Test]
    public async Task AnArtistFolderThatIsALink_TakesNoNewFilesAndTheSourceStays()
    {
        Directory.CreateSymbolicLink(_fx.Library.Lib("Кино"), _outside);
        var source = _fx.External("Песня");

        var result = await _fx.Publisher.PublishAsync(new PublishRequest(PublishKind.Move, source, RemoveSourceAfterPublish: true));

        Assert.Multiple(() =>
        {
            Assert.That(result.ErrorCode, Is.EqualTo(PublishCodes.IoError));
            Assert.That(File.Exists(source), Is.True);
            Assert.That(Directory.EnumerateFileSystemEntries(_outside), Is.Empty);
        });
    }

    [Test]
    public async Task TheSweepOfTemporaryFiles_DoesNotFollowALinkOutOfTheLibrary()
    {
        var foreign = Path.Combine(_outside, ".Чужой.mp3.pocketmusic.part");
        File.WriteAllText(foreign, "another collection");
        Directory.CreateSymbolicLink(_fx.Library.Lib("Linked"), _outside);
        var linked = _fx.Library.Lib(".Ссылка.mp3.pocketmusic.part");
        File.CreateSymbolicLink(linked, foreign);
        var own = _fx.Library.Lib(".Свой.mp3.pocketmusic.part");
        File.WriteAllText(own, "x");

        await _fx.Reconciler.ReconcileAsync(CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(foreign), Is.True);
            Assert.That(new FileInfo(linked).LinkTarget, Is.EqualTo(foreign), "The app makes no links.");
            Assert.That(File.Exists(own), Is.False);
        });
    }

    [Test]
    public async Task ACollectionThatItselfLiesBehindALink_WorksAsBefore()
    {
        // The shared storage of a phone is such a folder.
        await using var library = await TempLibrary.CreateAsync();
        var real = Directory.CreateDirectory(Path.Combine(library.Root, "Real")).FullName;
        Directory.Move(library.CollectionRoot, Path.Combine(real, "PocketMusic"));
        Directory.CreateSymbolicLink(library.CollectionRoot, Path.Combine(real, "PocketMusic"));
        var fx = DataSafetyFixture.Over(library);
        var abandoned = library.Lib(".Забытый.mp3.pocketmusic.part");
        File.WriteAllText(abandoned, "x");

        var result = await fx.Publisher.PublishAsync(fx.Share(fx.Stage("Песня")));
        await fx.Reconciler.ReconcileAsync(CancellationToken.None);
        await library.ScanAsync();
        await library.Commands.TrashTracksAsync([result.TrackId!.Value]);
        var purged = await library.Commands.EmptyTrashAsync();

        Assert.Multiple(() =>
        {
            Assert.That(result.Outcome, Is.EqualTo(PublishOutcome.Published));
            Assert.That(File.Exists(abandoned), Is.False);
            Assert.That(purged.DeletedFiles, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task APlaylistFolderThatIsALink_IsNotWrittenInto()
    {
        var playlists = Path.Combine(_fx.Library.CollectionRoot, Core.DataSafety.Backup.M3u8Exporter.FolderName);
        Directory.CreateSymbolicLink(playlists, _outside);
        await _fx.Library.Writer.ExecuteAsync(c => c.Execute("INSERT INTO playlist (id, name, kind) VALUES (3, 'Дорога', 'manual')"));

        try
        {
            await _fx.Exporter().ExportAsync(_fx.Library.CollectionRoot);
        }
        catch (IOException)
        {
        }

        Assert.That(Directory.EnumerateFileSystemEntries(_outside), Is.Empty);
    }

    [Test]
    public void ACopy_NeverOpensWhatHasItsName()
    {
        var files = new LocalFileSystem();
        var source = Path.Combine(_outside, "source");
        var taken = Path.Combine(_outside, "taken");
        File.WriteAllText(source, "new");
        File.WriteAllText(taken, "old");

        Assert.Throws<IOException>(() => files.Copy(source, taken, null, CancellationToken.None));
        Assert.That(File.ReadAllText(taken), Is.EqualTo("old"));
    }
}
