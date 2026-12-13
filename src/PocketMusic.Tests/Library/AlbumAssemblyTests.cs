using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Library.Tags;

namespace PocketMusic.Tests.Library;

/// <summary>
/// Scenarios «Сборка альбома», «Сборники», «Файлы без тегов» and «Издания не смешиваются».
/// </summary>
public sealed class AlbumAssemblyTests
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
    public async Task AlbumInTwoFolders_IsOneAlbum()
    {
        await _library.IndexAsync(_library.Lib("A", "CD1", "01.mp3"), Tags("One", "Кино", "Группа крови", 1));
        await _library.IndexAsync(_library.Lib("B", "Other", "02.mp3"), Tags("Two", "Кино", "Группа крови", 2));

        var releases = await _library.Queries.GetReleasesAsync();
        Assert.Multiple(async () =>
        {
            Assert.That(releases, Has.Count.EqualTo(1));
            Assert.That(await _library.Queries.GetReleaseTracksAsync(releases[0].Id), Has.Count.EqualTo(2));
        });
    }

    [Test]
    public async Task SameAlbumTitleOfTwoArtists_IsTwoAlbums()
    {
        await _library.IndexAsync(_library.Lib("1.mp3"), Tags("Song", "Artist One", "Greatest Hits", 1));
        await _library.IndexAsync(_library.Lib("2.mp3"), Tags("Song", "Artist Two", "Greatest Hits", 1));

        Assert.That(await _library.Queries.GetReleasesAsync(), Has.Count.EqualTo(2));
    }

    [Test]
    public async Task CaseYoDashesAndQuotes_DoNotSplitTheAlbum()
    {
        await _library.IndexAsync(_library.Lib("1.mp3"), Tags("A", "Группа", "Ёлка – «Live»", 1));
        await _library.IndexAsync(_library.Lib("2.mp3"), Tags("B", "группа", "елка - \"live\"", 2));

        Assert.That(await _library.Queries.GetReleasesAsync(), Has.Count.EqualTo(1));
    }

    [Test]
    public async Task TwoDiscs_OneAlbumOrderedByDiscThenNumber()
    {
        await _library.IndexAsync(_library.Lib("d2t1.mp3"), Tags("D2T1", "A", "Double", 1) with { DiscNumber = 2, DiscTotal = 2 });
        await _library.IndexAsync(_library.Lib("d1t2.mp3"), Tags("D1T2", "A", "Double", 2) with { DiscNumber = 1 });
        await _library.IndexAsync(_library.Lib("d1t1.mp3"), Tags("D1T1", "A", "Double", 1) with { DiscNumber = 1 });
        await _library.IndexAsync(_library.Lib("d2t2.mp3"), Tags("D2T2", "A", "Double", 2) with { DiscNumber = 2 });

        var release = (await _library.Queries.GetReleasesAsync()).Single();
        var order = (await _library.Queries.GetReleaseTracksAsync(release.Id)).Select(t => t.Title);

        Assert.Multiple(() =>
        {
            Assert.That(release.DiscCount, Is.EqualTo(2));
            Assert.That(order, Is.EqualTo(new[] { "D1T1", "D1T2", "D2T1", "D2T2" }));
        });
    }

    [Test]
    public async Task NoTrackNumbers_OrderByFileName()
    {
        await _library.IndexAsync(_library.Lib("Album", "track10.mp3"), Tags("Ten", "A", "Album", null));
        await _library.IndexAsync(_library.Lib("Album", "track2.mp3"), Tags("Two", "A", "Album", null));
        await _library.IndexAsync(_library.Lib("Album", "track1.mp3"), Tags("One", "A", "Album", null));

        var release = (await _library.Queries.GetReleasesAsync()).Single();
        var order = (await _library.Queries.GetReleaseTracksAsync(release.Id)).Select(t => t.Title);

        Assert.That(order, Is.EqualTo(new[] { "One", "Two", "Ten" }));
    }

    [Test]
    public async Task CompilationFlagWithoutAlbumArtist_IsOneVariousArtistsAlbumKeepingTrackArtists()
    {
        for (var i = 1; i <= 15; i++)
        {
            await _library.IndexAsync(_library.Lib("Hits", $"{i:00}.mp3"), Tags($"Song {i}", $"Artist {i}", "Хиты 90-х", i) with { IsCompilation = true });
        }

        var release = (await _library.Queries.GetReleasesAsync()).Single();
        var tracks = await _library.Queries.GetReleaseTracksAsync(release.Id);

        Assert.Multiple(() =>
        {
            Assert.That(release.AlbumArtist, Is.EqualTo("Various Artists"));
            Assert.That(release.AlbumArtistKind, Is.EqualTo("various"));
            Assert.That(tracks, Has.Count.EqualTo(15));
            Assert.That(tracks.Select(t => t.Artists.Single()).Distinct().Count(), Is.EqualTo(15));
        });
    }

    [Test]
    public async Task AlbumArtistVariousArtistsInAnyCase_JoinsTheSameCompilation()
    {
        await _library.IndexAsync(_library.Lib("1.mp3"), Tags("A", "X", "Сборник", 1) with { IsCompilation = true });
        await _library.IndexAsync(_library.Lib("2.mp3"), Tags("B", "Y", "Сборник", 2) with { AlbumArtist = "various artists" });

        var releases = await _library.Queries.GetReleasesAsync();
        Assert.Multiple(() =>
        {
            Assert.That(releases, Has.Count.EqualTo(1));
            Assert.That(releases[0].AlbumArtist, Is.EqualTo("Various Artists"));
        });
    }

    [Test]
    public async Task UntaggedFileInAlbumFolder_TakesTitleNumberFromNameAndAlbumFromFolder()
    {
        var outcome = await _library.IndexAsync(_library.Lib("Some Album", "03 - Song.mp3"), TagSnapshot.Empty);

        var track = await _library.Queries.GetTrackAsync(outcome.TrackId!.Value);
        Assert.Multiple(() =>
        {
            Assert.That(track!.Title, Is.EqualTo("Song"));
            Assert.That(track.TrackNo, Is.EqualTo(3));
            Assert.That(track.Artists, Is.EqualTo(new[] { "Неизвестный исполнитель" }));
            Assert.That(track.Album, Is.EqualTo("Some Album"));
        });
    }

    [TestCase]
    public async Task UntaggedFileInLibraryRootOrSingles_HasNoAlbum()
    {
        var root = await _library.IndexAsync(_library.Lib("Song.mp3"), TagSnapshot.Empty);
        var singles = await _library.IndexAsync(_library.Lib("Artist", "Singles", "Other.mp3"), TagSnapshot.Empty);

        Assert.Multiple(async () =>
        {
            Assert.That((await _library.Queries.GetTrackAsync(root.TrackId!.Value))!.ReleaseId, Is.Null);
            Assert.That((await _library.Queries.GetTrackAsync(singles.TrackId!.Value))!.ReleaseId, Is.Null);
        });
    }

    [Test]
    public async Task PartialTags_KeepTitleAndAlbumWithUnknownArtist()
    {
        var outcome = await _library.IndexAsync(_library.Lib("Folder", "x.mp3"), new TagSnapshot { Title = "Песня", Album = "Альбом" });

        var track = await _library.Queries.GetTrackAsync(outcome.TrackId!.Value);
        Assert.Multiple(() =>
        {
            Assert.That(track!.Title, Is.EqualTo("Песня"));
            Assert.That(track.Album, Is.EqualTo("Альбом"));
            Assert.That(track.Artists, Is.EqualTo(new[] { "Неизвестный исполнитель" }));
        });
    }

    [Test]
    public async Task FileNameWithoutLeadingNumber_IsTheWholeTitle()
    {
        var descriptor = TrackDescriptor.From(_library.Lib("1984.mp3"), TagSnapshot.Empty);

        Assert.Multiple(() =>
        {
            Assert.That(descriptor.Title, Is.EqualTo("1984"));
            Assert.That(descriptor.TrackNo, Is.Null);
        });
    }

    [Test]
    public async Task EditionsWithDifferentMbidOrTitle_AreSeparateAlbumsAndTracks()
    {
        var original = await _library.IndexAsync(_library.Lib("o.mp3"), Tags("Song", "A", "Album", 1) with { ReleaseMbid = "mbid-original" });
        var deluxe = await _library.IndexAsync(_library.Lib("d.mp3"), Tags("Song", "A", "Album", 1) with { ReleaseMbid = "mbid-deluxe" });
        var titled = await _library.IndexAsync(_library.Lib("t.mp3"), Tags("Song", "A", "Album (Deluxe)", 1));

        Assert.Multiple(async () =>
        {
            Assert.That(await _library.Queries.GetReleasesAsync(), Has.Count.EqualTo(3));
            Assert.That(new[] { original.TrackId, deluxe.TrackId, titled.TrackId }.Distinct().Count(), Is.EqualTo(3));
        });
    }

    private static TagSnapshot Tags(string title, string artist, string album, int? trackNo)
    {
        return new TagSnapshot { Title = title, Artists = [artist], Album = album, TrackNumber = trackNo };
    }
}
