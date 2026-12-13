using System.Text;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Layout;

namespace PocketMusic.Tests.Library;

/// <summary>
/// Scenarios «Имена файлов при раскладке».
/// </summary>
public sealed class LayoutTests
{
    [Test]
    public void AlbumTrack_GoesToArtistYearAlbumFolder()
    {
        var path = LibraryLayout.GetTargetPath("/Library", new LayoutRequest("Кино", "Группа крови", "mp3", Album: "Группа крови", Year: 1988, TrackNo: 1));

        Assert.That(path, Is.EqualTo("/Library/Кино/1988 - Группа крови/01 - Группа крови.mp3"));
    }

    [Test]
    public void AlbumWithoutYear_UsesAlbumFolder()
    {
        var path = LibraryLayout.GetRelativePath(new LayoutRequest("Кино", "Кукушка", ".MP3", Album: "Чёрный альбом", TrackNo: 3));

        Assert.That(path, Is.EqualTo(Path.Combine("Кино", "Чёрный альбом", "03 - Кукушка.mp3")));
    }

    [Test]
    public void AlbumArtist_NamesTheFolder()
    {
        var path = LibraryLayout.GetRelativePath(new LayoutRequest("Артист", "Песня", "m4a", AlbumArtist: "Various Artists", Album: "Сборник", Year: 2001, TrackNo: 7));

        Assert.That(path, Is.EqualTo(Path.Combine("Various Artists", "2001 - Сборник", "07 - Песня.m4a")));
    }

    [Test]
    public void MultiDiscAlbum_PrefixesDiscNumber()
    {
        var path = LibraryLayout.GetRelativePath(new LayoutRequest("A", "Title", "flac", Album: "Album", TrackNo: 3, DiscNo: 2, DiscCount: 2));

        Assert.That(Path.GetFileName(path), Does.StartWith("2-03 - "));
    }

    [Test]
    public void Single_GoesToSinglesFolder()
    {
        var path = LibraryLayout.GetRelativePath(new LayoutRequest("Земфира", "Хочешь?", "opus"));

        Assert.That(path, Is.EqualTo(Path.Combine("Земфира", "Singles", "Хочешь_.opus")));
    }

    [Test]
    public void ForbiddenCharactersAndLength_AreHandled()
    {
        var longTitle = string.Concat(Enumerable.Repeat("Очень длинное название ", 20));

        var path = LibraryLayout.GetRelativePath(new LayoutRequest("AC/DC", longTitle, "mp3", Album: "Back: in \"Black\"?", TrackNo: 1));
        var parts = path.Split(Path.DirectorySeparatorChar);

        Assert.Multiple(() =>
        {
            Assert.That(parts[0], Is.EqualTo("AC_DC"));
            Assert.That(parts[1], Is.EqualTo("Back_ in _Black__"));
            Assert.That(parts[2], Does.EndWith(".mp3"));
            Assert.That(Encoding.UTF8.GetByteCount(parts[2]), Is.LessThanOrEqualTo(LibraryLayout.MaxComponentBytes));
            Assert.That(parts[2], Does.StartWith("01 - Очень длинное"));
        });
    }

    [Test]
    public void ControlCharacters_BecomeUnderscores()
    {
        Assert.That(LibraryLayout.SanitizeComponent("a\tb\u0001c"), Is.EqualTo("a_b_c"));
    }

    [Test]
    public void TakenName_GetsNumberSuffixAndExistingStays()
    {
        var taken = new HashSet<string> { "/L/A/01 - T.mp3", "/L/A/01 - T (2).mp3" };

        var free = LibraryLayout.NextFreePath("/L/A/01 - T.mp3", taken.Contains);

        Assert.Multiple(() =>
        {
            Assert.That(free, Is.EqualTo("/L/A/01 - T (3).mp3"));
            Assert.That(LibraryLayout.NextFreePath("/L/A/02 - U.mp3", taken.Contains), Is.EqualTo("/L/A/02 - U.mp3"));
            Assert.That(LibraryLayout.NextFreePath("/L/A/01 - T (2).mp3".Replace(" (2)", "", StringComparison.Ordinal), _ => false), Is.EqualTo("/L/A/01 - T.mp3"));
        });
    }

    [Test]
    public void TakenLongName_SuffixKeepsTheLimit()
    {
        var name = LibraryLayout.SanitizeComponent(new string('я', 200), ".mp3");
        var path = "/L/" + name;

        var free = LibraryLayout.NextFreePath(path, p => p == path);

        Assert.Multiple(() =>
        {
            Assert.That(Path.GetFileName(free), Does.EndWith(" (2).mp3"));
            Assert.That(Encoding.UTF8.GetByteCount(Path.GetFileName(free)), Is.LessThanOrEqualTo(LibraryLayout.MaxComponentBytes));
        });
    }

    [Test]
    public void NamesStartingWithADot_GetAPathTheScannerIndexes()
    {
        var single = LibraryLayout.GetTargetPath("/Library", new LayoutRequest(".artist", ".song", "mp3"));
        var album = LibraryLayout.GetTargetPath("/Library", new LayoutRequest(".artist", ".song", "mp3", Album: ".album", TrackNo: null));

        Assert.Multiple(() =>
        {
            Assert.That(single, Is.EqualTo("/Library/_artist/Singles/_song.mp3"));
            Assert.That(album, Is.EqualTo("/Library/_artist/_album/_song.mp3"));
            Assert.That(CollectionPaths.IsInLibrary(single, "/Library", checkLinks: false), Is.True);
            Assert.That(CollectionPaths.IsInLibrary(album, "/Library", checkLinks: false), Is.True);
        });
    }
}
