using System.Globalization;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Import;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.Import;

/// <summary>
/// The rule «Сборник без признака» at import: the same decision as the scanner, before the path is chosen.
/// </summary>
public sealed class UntaggedCompilationImportTests
{
    private const string Chapter = "Majestic Casual - Chapter 3";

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

    private ImportSource Track(int number, string? artist = null, string album = Chapter, int? year = 2016, string? comment = null)
    {
        var n = number.ToString(CultureInfo.InvariantCulture);
        return _fx.Source($"{n}.mp3", _fx.Mp3("Track " + n, artist ?? "Artist " + n, album, number, year: year, comment: comment));
    }

    private List<string> LibraryFiles()
    {
        return _fx.Data.LibraryFiles().ToList();
    }

    private string Under(params string[] parts)
    {
        return _fx.Library.Lib(parts) + Path.DirectorySeparatorChar;
    }

    [Test]
    public async Task FortyFilesInOneBatch_GoToVariousArtists()
    {
        await _fx.ShareAsync(Enumerable.Range(1, 40).Select(n => Track(n)).ToArray());

        var files = LibraryFiles();
        Assert.Multiple(() =>
        {
            Assert.That(files, Has.Count.EqualTo(40));
            Assert.That(files.All(f => f.StartsWith(Under("Various Artists", "2016 - " + Chapter), StringComparison.Ordinal)), Is.True);
            Assert.That(Directory.GetDirectories(_fx.Library.LibraryRoot).Select(Path.GetFileName), Is.EqualTo(new[] { "Various Artists" }), "no folder of an artist is left");
            Assert.That(_fx.Tracks(), Is.EqualTo(40));
            Assert.That(_fx.Library.Count("SELECT COUNT(*) FROM release"), Is.EqualTo(1));
            Assert.That(_fx.Library.Count("SELECT COUNT(*) FROM release r JOIN artist a ON a.id = r.album_artist_id WHERE a.kind = 'various'"), Is.EqualTo(1));
            Assert.That(_fx.Summaries.Single().Added, Is.EqualTo(40));
            Assert.That(_fx.Summaries.Single().ReleaseIds, Has.Count.EqualTo(1), "«Открыть» leads to the one album");
        });
    }

    [Test]
    public async Task TwentyFilesThenTwentyMore_AreOneAlbum_AndTheFirstTwentyStay()
    {
        await _fx.ShareAsync(Enumerable.Range(1, 20).Select(n => Track(n)).ToArray());
        var first = LibraryFiles();
        await _fx.ShareAsync(Enumerable.Range(21, 20).Select(n => Track(n)).ToArray());

        var files = LibraryFiles();
        Assert.Multiple(() =>
        {
            Assert.That(files, Has.Count.EqualTo(40));
            Assert.That(files, Is.SupersetOf(first), "the first twenty stay where they are");
            Assert.That(files.All(f => f.StartsWith(Under("Various Artists", "2016 - " + Chapter), StringComparison.Ordinal)), Is.True);
            Assert.That(Directory.GetDirectories(_fx.Library.LibraryRoot).Length, Is.EqualTo(1));
            Assert.That(_fx.Library.Count("SELECT COUNT(*) FROM release"), Is.EqualTo(1));
            Assert.That(_fx.Tracks(), Is.EqualTo(40));
        });
    }

    [Test]
    public async Task TheFirstTwoFiles_StayWhereTheyAre_WhenTheThirdMakesACompilation()
    {
        await _fx.ShareAsync(Track(1), Track(2));
        var first = LibraryFiles();
        Assert.That(first, Does.Contain(_fx.Library.Lib("Artist 1", "2016 - " + Chapter, "01 - Track 1.mp3")), "two files are two albums");
        var ids = _fx.Library.Read(c => c.Query("SELECT id FROM track ORDER BY id", r => r.GetInt64(0)));

        await _fx.ShareAsync(Track(3));

        Assert.Multiple(() =>
        {
            Assert.That(_fx.Library.Count("SELECT COUNT(*) FROM release"), Is.EqualTo(1));
            Assert.That(_fx.Library.Count("SELECT COUNT(*) FROM release r JOIN artist a ON a.id = r.album_artist_id WHERE a.kind = 'various'"), Is.EqualTo(1));
            Assert.That(_fx.Library.Read(c => c.Query("SELECT id FROM track ORDER BY id LIMIT 2", r => r.GetInt64(0))), Is.EqualTo(ids), "the tracks of the first batch keep their IDs");
            Assert.That(LibraryFiles(), Is.SupersetOf(first), "the files of the first batch are not moved");
            Assert.That(LibraryFiles(), Does.Contain(_fx.Library.Lib("Various Artists", "2016 - " + Chapter, "03 - Track 3.mp3")), "the new file goes to «Various Artists»");
        });
    }

    [Test]
    public async Task OtherCopiesOfACompilation_DoNotSplitIt()
    {
        await _fx.ShareAsync(Enumerable.Range(1, 5).Select(n => Track(n)).ToArray());

        // The same tracks again from another rip: other bytes, the same slots.
        await _fx.ShareAsync(Enumerable.Range(1, 5).Select(n => Track(n, comment: "another rip")).ToArray());

        Assert.Multiple(() =>
        {
            Assert.That(_fx.Tracks(), Is.EqualTo(5));
            Assert.That(_fx.Files(), Is.EqualTo(10));
            Assert.That(_fx.Library.Count("SELECT COUNT(*) FROM release"), Is.EqualTo(1));
            Assert.That(LibraryFiles().All(f => f.StartsWith(Under("Various Artists", "2016 - " + Chapter), StringComparison.Ordinal)), Is.True);
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task LooseFilesAndAnArchiveOfOneCompilation_GoToOneFolder(bool archiveFirst)
    {
        var archive = _fx.Source("rest.zip", ZipBuilder.Create(("3.mp3", _fx.Mp3("Track 3", "Artist 3", Chapter, 3, year: 2016))));
        ImportSource[] sources = archiveFirst ? [archive, Track(1), Track(2)] : [Track(1), Track(2), archive];

        await _fx.ShareAsync(sources);

        var files = LibraryFiles();
        Assert.Multiple(() =>
        {
            Assert.That(files, Has.Count.EqualTo(3));
            Assert.That(files.All(f => f.StartsWith(Under("Various Artists", "2016 - " + Chapter), StringComparison.Ordinal)), Is.True);
            Assert.That(_fx.Library.Count("SELECT COUNT(*) FROM release"), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task LooseFilesWaitForAnArchiveThatCouldNotBeMarked_AndGoToOneFolderWithIt()
    {
        await _fx.Library.Writer.ExecuteAsync(c => c.Execute("CREATE TRIGGER refuse BEFORE UPDATE OF kind ON import_item WHEN new.kind='zip' BEGIN SELECT RAISE(ABORT,'disk full'); END"));
        await _fx.ShareAsync(Track(1), Track(2), _fx.Source("rest.zip", ZipBuilder.Create(("3.mp3", _fx.Mp3("Track 3", "Artist 3", Chapter, 3, year: 2016)))));

        await _fx.Library.Writer.ExecuteAsync(c => c.Execute("DROP TRIGGER refuse"));
        await _fx.ShareAsync(_fx.Source("other.mp3", _fx.Mp3("Other", "Somebody", "Elsewhere")));

        Assert.That(LibraryFiles().Count(f => f.StartsWith(Under("Various Artists", "2016 - " + Chapter), StringComparison.Ordinal)), Is.EqualTo(3), string.Join("\n", LibraryFiles()));
    }

    [Test]
    public async Task ANewFileOfAnAlbumWhoseFactsAreNotReadYet_IsJudgedTogetherWithIt()
    {
        // Two tracks indexed before the update: no facts yet, and the background pass of the scanner has not run.
        foreach (var n in new[] { 1, 2 })
        {
            var path = AudioFiles.Tagged(
                _fx.Library.Lib("Artist " + n, "2016 - " + Chapter, $"0{n} - Track {n}.mp3"), "Track " + n, "Artist " + n, Chapter, null, n, year: 2016);
            await _fx.Library.IndexAsync(path, _fx.Library.Tags.Read(path, PocketMusic.Core.Library.Tags.ContainerSniffer.Sniff(path)) with { AlbumArtist = "Artist " + n });
        }

        await _fx.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE file SET fact_album = NULL, fact_album_norm = NULL, fact_artist = NULL, facts_read_at = NULL"));

        await _fx.ShareAsync(Track(3));

        Assert.Multiple(() =>
        {
            Assert.That(LibraryFiles(), Does.Contain(_fx.Library.Lib("Various Artists", "2016 - " + Chapter, "03 - Track 3.mp3")));
            Assert.That(_fx.Library.Count("SELECT COUNT(*) FROM release"), Is.EqualTo(1));
            Assert.That(_fx.Library.Count("SELECT COUNT(*) FROM file WHERE facts_read_at IS NULL"), Is.Zero);
        });
    }

    [Test]
    public async Task EquivalentSpellingsInOneBatch_GoToOneFolder()
    {
        await _fx.ShareAsync(Track(1, album: "Елка"), Track(2, album: "Ёлка"), Track(3, album: "Елка"));

        Assert.Multiple(() =>
        {
            Assert.That(Directory.GetDirectories(_fx.Library.Lib("Various Artists")).Select(Path.GetFileName), Is.EqualTo(new[] { "2016 - Ёлка" }));
            Assert.That(LibraryFiles(), Has.Count.EqualTo(3));
            Assert.That(_fx.Library.Count("SELECT COUNT(*) FROM release"), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task AnotherSpellingInALaterImport_JoinsTheFolderOfTheAlbum()
    {
        await _fx.ShareAsync(Track(1, album: "Елка"), Track(2, album: "Елка"), Track(3, album: "Елка"));

        await _fx.ShareAsync(Track(4, album: "Ёлка"));

        Assert.Multiple(() =>
        {
            Assert.That(Directory.GetDirectories(_fx.Library.Lib("Various Artists")).Select(Path.GetFileName), Is.EqualTo(new[] { "2016 - Елка" }));
            Assert.That(LibraryFiles(), Has.Count.EqualTo(4));
            Assert.That(_fx.Library.Count("SELECT COUNT(*) FROM release"), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task AFileOfAnotherAlbum_IsNotDrawnIn()
    {
        await _fx.ShareAsync(Enumerable.Range(1, 5).Select(n => Track(n)).ToArray());

        await _fx.ShareAsync(Track(6, "Solo", "Another album", 2001));

        Assert.That(File.Exists(_fx.Library.Lib("Solo", "2001 - Another album", "06 - Track 6.mp3")), Is.True);
    }

    [Test]
    public async Task AnAlbumWithGuests_StaysUnderTheArtist()
    {
        await _fx.ShareAsync(
            Track(1, "ODESZA", "A Moment Apart", 2017),
            Track(2, "ODESZA", "A Moment Apart", 2017),
            Track(3, "ODESZA feat. Madelyn Grant", "A Moment Apart", 2017));

        var files = LibraryFiles();
        Assert.Multiple(() =>
        {
            Assert.That(files, Has.Count.EqualTo(3));
            Assert.That(files.All(f => f.StartsWith(Under("ODESZA", "2017 - A Moment Apart"), StringComparison.Ordinal)), Is.True);
            Assert.That(_fx.Library.Count("SELECT COUNT(*) FROM release"), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task ACompilationWithAFlagOrAnAlbumArtist_IsNotTouched()
    {
        var path = AudioFiles.Tagged(Path.Combine(_fx.Library.Root, "make", "flag.mp3"), "Flagged", "A", "Hits", null, 1, year: 2000, compilation: true);

        await _fx.ShareAsync(_fx.Source("flag.mp3", File.ReadAllBytes(path)));

        Assert.That(File.Exists(_fx.Library.Lib("Various Artists", "2000 - Hits", "01 - Flagged.mp3")), Is.True);
    }

    private ImportSource Hit(string artist, int number)
    {
        var n = number.ToString(CultureInfo.InvariantCulture);
        return _fx.Source($"{artist}-{n}.mp3", _fx.Mp3(artist + " " + n, artist, "Greatest Hits", number, year: 2000));
    }

    private static IEnumerable<(string Artist, int Number)> AllHits()
    {
        return new[] { "A", "B", "C" }.SelectMany(a => Enumerable.Range(1, 12).Select(n => (a, n)));
    }

    private void AssertThreeAlbumsOfTheirOwn(params string[] folders)
    {
        Assert.Multiple(() =>
        {
            Assert.That(_fx.Tracks(), Is.EqualTo(36));
            Assert.That(_fx.Library.Count("SELECT COUNT(*) FROM release"), Is.EqualTo(3));
            Assert.That(_fx.Library.Count("SELECT COUNT(*) FROM artist WHERE kind = 'various'"), Is.Zero);
            Assert.That(Directory.GetDirectories(_fx.Library.LibraryRoot).Select(Path.GetFileName).Order(), Is.EqualTo(folders.Length == 0 ? new[] { "A", "B", "C" } : folders));
            Assert.That(_fx.Library.Count("SELECT COUNT(*) FROM file WHERE publish_state <> 'published'"), Is.Zero);
        });
    }

    [Test]
    public async Task GreatestHits_ThreeFirstFilesAreNotLeftAsACompilation_WhenTheRestArrives()
    {
        await _fx.ShareAsync(Hit("A", 1), Hit("B", 2), Hit("C", 3));
        Assert.That(_fx.Library.Count("SELECT COUNT(*) FROM artist WHERE kind = 'various'"), Is.EqualTo(1), "three tracks of three artists are a compilation for the moment");
        var ids = _fx.Library.Read(c => c.Query("SELECT id FROM track ORDER BY id", r => r.GetInt64(0)));

        await _fx.ShareAsync(AllHits().Where(h => !(h.Artist == "A" && h.Number == 1) && !(h.Artist == "B" && h.Number == 2) && !(h.Artist == "C" && h.Number == 3))
            .Select(h => Hit(h.Artist, h.Number)).ToArray());

        // The three files of the first batch stay in the folder they were given; their tracks go back to the albums of their artists.
        AssertThreeAlbumsOfTheirOwn("A", "B", "C", "Various Artists");
        Assert.That(_fx.Library.Read(c => c.Query("SELECT id FROM track ORDER BY id LIMIT 3", r => r.GetInt64(0))), Is.EqualTo(ids), "the tracks of the first batch keep their IDs");
    }

    [Test]
    public async Task GreatestHits_InOneBatch_InAnyOrder_IsThreeAlbums()
    {
        var shuffled = AllHits().OrderBy(h => (h.Number * 7 + h.Artist[0]) % 11).ThenBy(h => h.Artist).ToList();

        await _fx.ShareAsync(shuffled.Select(h => Hit(h.Artist, h.Number)).ToArray());

        AssertThreeAlbumsOfTheirOwn();
    }

    [Test]
    public async Task GreatestHits_TheRestFirstAndTheThreeLast_IsThreeAlbums()
    {
        await _fx.ShareAsync(AllHits().Where(h => !(h.Artist == "A" && h.Number == 1) && !(h.Artist == "B" && h.Number == 2) && !(h.Artist == "C" && h.Number == 3))
            .Select(h => Hit(h.Artist, h.Number)).ToArray());
        await _fx.ShareAsync(Hit("A", 1), Hit("B", 2), Hit("C", 3));

        AssertThreeAlbumsOfTheirOwn();
    }
}
