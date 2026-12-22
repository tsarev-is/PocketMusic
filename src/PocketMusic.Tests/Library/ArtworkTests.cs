using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Artwork;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Indexing;

namespace PocketMusic.Tests.Library;

/// <summary>
/// Scenarios «Обложка альбома» and «Кэш миниатюр».
/// </summary>
public sealed class ArtworkTests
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
    public async Task SameEmbeddedCoverInTwelveTracks_IsStoredOnce()
    {
        var red = Fixture("cover-red.jpg");
        for (var i = 1; i <= 12; i++)
        {
            AudioFiles.Tagged(_library.Lib("Album", $"{i:00}.mp3"), title: $"Song {i}", artist: "A", album: "Album", trackNo: i, picture: red);
        }

        await _library.ScanAsync();
        await _library.Thumbnails.Idle;

        var release = (await _library.Queries.GetReleasesAsync()).Single();
        Assert.Multiple(() =>
        {
            Assert.That(_library.Count("SELECT count(*) FROM artwork"), Is.EqualTo(1));
            Assert.That(release.ArtworkId, Is.Not.Null);
            Assert.That(Directory.GetFiles(_library.Thumbnails.Directory), Has.Length.EqualTo(ThumbnailSizes.All.Count), "One cover in the cache, in each size.");
        });
    }

    [Test]
    public async Task NoEmbeddedCover_FolderCoverJpgIsUsed()
    {
        AudioFiles.Tagged(_library.Lib("Album", "01.mp3"), title: "Song", artist: "A", album: "Album", trackNo: 1);
        AudioFiles.Copy("cover-red.jpg", _library.Lib("Album", "cover.jpg"));

        await _library.ScanAsync();

        Assert.Multiple(async () =>
        {
            Assert.That(await ReleaseCoverSourceAsync(), Is.EqualTo(("folder", _library.Lib("Album", "cover.jpg"))));
            Assert.That(await _library.Queries.GetAllTracksAsync(), Has.Count.EqualTo(1), "The image is not a track.");
        });
    }

    [Test]
    public async Task EmbeddedCoverWinsOverFolderPng()
    {
        var path = AudioFiles.Tagged(_library.Lib("Album", "01.mp3"), title: "Song", artist: "A", album: "Album", trackNo: 1, picture: Fixture("cover-red.jpg"));
        AudioFiles.Copy("cover-blue.png", _library.Lib("Album", "folder.png"));

        await _library.ScanAsync();

        Assert.That(await ReleaseCoverSourceAsync(), Is.EqualTo(("embedded", path)));
    }

    [Test]
    public async Task NoCover_ReleaseHasPlaceholder()
    {
        AudioFiles.Tagged(_library.Lib("Album", "01.mp3"), title: "Song", artist: "A", album: "Album", trackNo: 1);

        await _library.ScanAsync();

        Assert.That((await _library.Queries.GetReleasesAsync()).Single().ArtworkId, Is.Null);
    }

    [Test]
    public async Task BrokenFolderCover_PlaceholderAndLogged()
    {
        AudioFiles.Tagged(_library.Lib("Album", "01.mp3"), title: "Song", artist: "A", album: "Album", trackNo: 1);
        AudioFiles.Copy("broken.jpg", _library.Lib("Album", "cover.jpg"));

        await _library.ScanAsync();

        Assert.Multiple(async () =>
        {
            Assert.That((await _library.Queries.GetReleasesAsync()).Single().ArtworkId, Is.Null);
            Assert.That(_library.Log.WithCode(LibraryCodes.ArtworkBad).Select(e => e.Path), Does.Contain(_library.Lib("Album", "cover.jpg")));
        });
    }

    [Test]
    public async Task BrokenEmbeddedCover_PlaceholderAndLogged()
    {
        var path = AudioFiles.Tagged(_library.Lib("Album", "01.mp3"), title: "Song", artist: "A", album: "Album", trackNo: 1, picture: Fixture("broken.jpg"));

        await _library.ScanAsync();

        Assert.Multiple(async () =>
        {
            Assert.That((await _library.Queries.GetReleasesAsync()).Single().ArtworkId, Is.Null);
            Assert.That(_library.Log.WithCode(LibraryCodes.ArtworkBad).Select(e => e.Path), Does.Contain(path));
        });
    }

    [Test]
    public async Task ClearedCache_ThumbnailIsRecreatedOnRequestWithoutTouchingTheDatabase()
    {
        AudioFiles.Tagged(_library.Lib("Album", "01.mp3"), title: "Song", artist: "A", album: "Album", trackNo: 1, picture: Fixture("cover-red.jpg"));
        await _library.ScanAsync();
        await _library.Thumbnails.Idle;
        var artworkId = (await _library.Queries.GetReleasesAsync()).Single().ArtworkId!.Value;
        var databaseBefore = DatabaseDump();

        Directory.Delete(_library.Thumbnails.Directory, recursive: true);
        var small = await _library.Thumbnails.GetThumbnailAsync(artworkId, ThumbnailSizes.Small);
        var large = await _library.Thumbnails.GetThumbnailAsync(artworkId, ThumbnailSizes.Large);

        Assert.Multiple(() =>
        {
            Assert.That(small, Is.Not.Null);
            Assert.That(File.Exists(small), Is.True);
            Assert.That(File.Exists(large), Is.True);
            Assert.That(DatabaseDump(), Is.EqualTo(databaseBefore));
        });
    }

    [Test]
    public async Task CachedCoverIsAvailableWhileAnotherThumbnailIsRendering()
    {
        var red = Fixture("cover-red.jpg");
        var blue = Fixture("cover-blue.png");
        AudioFiles.Tagged(_library.Lib("First", "1.mp3"), title: "First", artist: "A", album: "First", picture: red);
        AudioFiles.Tagged(_library.Lib("Second", "2.mp3"), title: "Second", artist: "B", album: "Second", picture: blue);
        await _library.ScanAsync();
        var cache = _library.Thumbnails;
        await cache.Idle;
        var redHash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(red));
        var blueHash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(blue));
        File.Delete(cache.GetPath(blueHash, ThumbnailSizes.Small));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        _library.Renderer.Reject = _ =>
        {
            started.TrySetResult();
            release.Wait();
            return false;
        };
        try
        {
            cache.Enqueue([blueHash]);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var cover = await cache.GetThumbnailAsync(redHash, ThumbnailSizes.Small).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(cover, Is.EqualTo(cache.GetPath(redHash, ThumbnailSizes.Small)));
            Assert.That(cache.Idle.IsCompleted, Is.False);
        }
        finally
        {
            release.Set();
            await cache.Idle;
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task RetiringAnEditionCoverRestoresTheEmbeddedCover(bool replaceCacheFile)
    {
        AudioFiles.Tagged(_library.Lib("Album", "01.mp3"), title: "Song", artist: "A", album: "Album", picture: Fixture("cover-red.jpg"));
        await _library.ScanAsync();
        await _library.Thumbnails.Idle;
        var local = (await _library.Queries.GetReleasesAsync()).Single().ArtworkId!.Value;
        var path = _library.Lib("edition.png");
        var bytes = Fixture("cover-blue.png");
        File.WriteAllBytes(path, bytes);
        var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
        var cached = await _library.Writer.ExecuteAsync(c =>
        {
            var artwork = LibraryIndexer.EnsureArtwork(c, new(hash, "image/png", 64, 64), "folder", path);
            var release = c.Scalar<long>("SELECT id FROM release");
            c.Execute("UPDATE release SET edition_artwork_id=@art WHERE id=@id", ("@art", artwork), ("@id", release));
            LibraryIndexer.RecomputeReleaseArtwork(c, release);
            return artwork;
        });
        Assert.That((await _library.Queries.GetReleasesAsync()).Single().ArtworkId, Is.EqualTo(local));

        // A release may still display the cached cover selected before the embedded cover was indexed.
        await _library.Writer.ExecuteAsync(c => c.Execute("UPDATE release SET artwork_id=edition_artwork_id"));
        if (replaceCacheFile) File.WriteAllBytes(path, Fixture("cover-red.jpg"));
        else _library.Renderer.Reject = _ => true;
        Assert.That(await _library.Thumbnails.GetThumbnailAsync(cached, ThumbnailSizes.Small), Is.Null);
        Assert.That(_library.Count("SELECT count(*) FROM release WHERE edition_artwork_id IS NOT NULL"), Is.Zero);
        Assert.That((await _library.Queries.GetReleasesAsync()).Single().ArtworkId, Is.EqualTo(local));
    }

    [Test]
    public async Task ReplacedEmbeddedCover_ReleaseShowsTheNewOneAfterScan()
    {
        var paths = new[] { 1, 2 }
            .Select(i => AudioFiles.Tagged(_library.Lib("Album", $"{i:00}.mp3"), title: $"Song {i}", artist: "A", album: "Album", trackNo: i, picture: Fixture("cover-red.jpg")))
            .ToList();
        await _library.ScanAsync();

        // The thumbnails of the first scan are read from these files in the background: rewriting a file under the reader fails to
        // save its tags.
        await _library.Thumbnails.Idle;
        var before = (await _library.Queries.GetReleasesAsync()).Single().ArtworkId;

        // Another image: the red cover with a trailing byte after the end marker.
        var blue = Fixture("cover-red.jpg").Append((byte)0).ToArray();
        for (var i = 0; i < paths.Count; i++)
        {
            File.Delete(paths[i]);
            AudioFiles.Tagged(paths[i], title: $"Song {i + 1}", artist: "A", album: "Album", trackNo: i + 1, picture: blue);
            File.SetLastWriteTimeUtc(paths[i], DateTime.UtcNow.AddMinutes(5));
        }

        await _library.ScanAsync();
        var release = (await _library.Queries.GetReleasesAsync()).Single();
        var sha = _library.Read(c => PocketMusic.Core.Library.Data.Sql.Scalar<string>(c, "SELECT sha256 FROM artwork WHERE id = @a", ("@a", release.ArtworkId!.Value)));

        Assert.Multiple(() =>
        {
            Assert.That(release.ArtworkId, Is.Not.EqualTo(before));
            Assert.That(sha, Is.EqualTo(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(blue))));
        });
    }

    [Test]
    public async Task OriginalSourceGone_ThumbnailIsRebuiltFromAnotherFileWithTheSameCover()
    {
        var red = Fixture("cover-red.jpg");
        var first = AudioFiles.Tagged(_library.Lib("Album", "01.mp3"), title: "One", artist: "A", album: "Album", trackNo: 1, picture: red);
        AudioFiles.Tagged(_library.Lib("Album", "02.mp3"), title: "Two", artist: "A", album: "Album", trackNo: 2, picture: red);
        await _library.ScanAsync();
        await _library.Thumbnails.Idle;
        var artworkId = (await _library.Queries.GetReleasesAsync()).Single().ArtworkId!.Value;
        var source = _library.Read(c => PocketMusic.Core.Library.Data.Sql.Scalar<string>(c, "SELECT source_path FROM artwork WHERE id = @a", ("@a", artworkId)));
        Assert.That(source, Is.EqualTo(first));

        File.Delete(first);
        await _library.ScanAsync();
        Directory.Delete(_library.Thumbnails.Directory, recursive: true);
        var thumbnail = await _library.Thumbnails.GetThumbnailAsync(artworkId, ThumbnailSizes.Small);

        Assert.Multiple(() =>
        {
            Assert.That(thumbnail, Is.Not.Null);
            Assert.That(File.ReadAllBytes(thumbnail!), Is.EqualTo(red));
        });
    }

    [Test]
    public async Task FolderCoverAddedLater_IsGivenToTheAlbumByTheNextScanOfItsFolder()
    {
        AudioFiles.Tagged(_library.Lib("Album", "01.mp3"), title: "Song 1", artist: "A", album: "Album", trackNo: 1);
        AudioFiles.Tagged(_library.Lib("Album", "02.mp3"), title: "Song 2", artist: "A", album: "Album", trackNo: 2);
        await _library.ScanAsync();
        Assert.That((await _library.Queries.GetReleasesAsync()).Single().ArtworkId, Is.Null, "the album starts without a cover");
        var changes = new List<LibraryChange>();
        _library.Events.Changed += (_, change) => changes.Add(change);

        // Only the image arrives; the audio files stay as they are, and the watcher asks for a scan of the folder.
        AudioFiles.Copy("cover-red.jpg", _library.Lib("Album", "folder.jpg"));
        var result = await _library.Scanner.ScanAsync(PocketMusic.Core.Library.Scanning.ScanScope.ForFolders([_library.Lib("Album")]));
        await _library.Thumbnails.Idle;

        var tracks = (await _library.Queries.GetAllTracksAsync()).Select(t => t.Id).ToList();
        Assert.Multiple(async () =>
        {
            Assert.That(result.UpdatedFiles, Is.Zero, "no audio file was read again");
            Assert.That(await ReleaseCoverSourceAsync(), Is.EqualTo(("folder", _library.Lib("Album", "folder.jpg"))));
            Assert.That(changes.Where(c => c.Kind == LibraryChangeKind.Updated).SelectMany(c => c.TrackIds), Is.EquivalentTo(tracks),
                "the views, the player and the lock screen hear that the tracks have a cover");
            Assert.That(Directory.GetFiles(_library.Thumbnails.Directory), Is.Not.Empty, "its thumbnails are rendered");
        });

        // The image is replaced by another one: the album takes the new picture.
        File.Delete(_library.Lib("Album", "folder.jpg"));
        AudioFiles.Copy("cover-blue.png", _library.Lib("Album", "folder.png"));
        await _library.ScanAsync();
        var kind = _library.Read(c => PocketMusic.Core.Library.Data.Sql.Query(c,
            "SELECT a.source_path FROM release r JOIN artwork a ON a.id = r.artwork_id", r => r.GetString(0)).Single());
        Assert.That(kind, Is.EqualTo(_library.Lib("Album", "folder.png")));
    }

    [Test]
    public async Task FolderImageReplacedWithoutRescan_IsNotRenderedUnderTheOldCover()
    {
        AudioFiles.Tagged(_library.Lib("Album", "01.mp3"), title: "Song", artist: "A", album: "Album", trackNo: 1);
        AudioFiles.Copy("cover-red.jpg", _library.Lib("Album", "cover.jpg"));
        await _library.ScanAsync();
        await _library.Thumbnails.Idle;
        var artworkId = (await _library.Queries.GetReleasesAsync()).Single().ArtworkId!.Value;

        File.Delete(_library.Lib("Album", "cover.jpg"));
        AudioFiles.Copy("cover-blue.png", _library.Lib("Album", "cover.jpg"));
        Directory.Delete(_library.Thumbnails.Directory, recursive: true);
        var thumbnail = await _library.Thumbnails.GetThumbnailAsync(artworkId, ThumbnailSizes.Small);

        Assert.That(thumbnail, Is.Null, "The blue image is not the red cover this artwork stands for.");
    }

    [Test]
    public async Task CoverThatFailsToDecode_AlbumFallsBackToTheNextCover()
    {
        var red = Fixture("cover-red.jpg");
        AudioFiles.Tagged(_library.Lib("Album", "01.mp3"), title: "Song", artist: "A", album: "Album", trackNo: 1, picture: red);
        AudioFiles.Copy("cover-blue.png", _library.Lib("Album", "folder.png"));
        var looks = 0;
        _library.Renderer.Reject = bytes => bytes.AsSpan().SequenceEqual(red) && Interlocked.Increment(ref looks) > 0;
        bool? retired = null;
        _library.Progress.Changed += (_, state) =>
        {
            if (state.Phase == Core.Library.Scanning.ScanPhase.Hashing && retired is null)
            {
                // The cover is found broken before the pass that names the bytes reads the tags again.
                retired = _library.Thumbnails.Idle.Wait(TimeSpan.FromSeconds(10)) && _library.Count("SELECT count(*) FROM file WHERE artwork_id IS NULL") == 1;
            }
        };
        await _library.ScanAsync();
        Assert.That(retired, Is.True, "The cover was put aside before the hashes were read.");
        await _library.Thumbnails.Idle;

        // Nor does it come back with a change of the tags: the finding is kept, not made anew.
        _library.Renderer.Reject = bytes => bytes.AsSpan().SequenceEqual(red) && Interlocked.Increment(ref looks) < 0;
        AudioFiles.Tagged(_library.Lib("Album", "01.mp3"), title: "Song again", artist: "A", album: "Album", trackNo: 1, picture: red);
        File.SetLastWriteTimeUtc(_library.Lib("Album", "01.mp3"), DateTime.UtcNow.AddMinutes(-5));
        await _library.ScanAsync();
        await _library.Thumbnails.Idle;
        Assert.That((await _library.Queries.GetAllTracksAsync()).Single().Title, Is.EqualTo("Song again"));

        var release = (await _library.Queries.GetReleasesAsync()).Single();
        var kind = _library.Read(c => PocketMusic.Core.Library.Data.Sql.Scalar<string>(c, "SELECT source_kind FROM artwork WHERE id = @a", ("@a", release.ArtworkId!.Value)));
        Assert.Multiple(() =>
        {
            Assert.That(kind, Is.EqualTo("folder"), "The embedded cover that does not decode is no longer the album's cover.");
            Assert.That(_library.Log.WithCode(LibraryCodes.ArtworkBad), Is.Not.Empty);
            Assert.That(looks, Is.EqualTo(1), "One look is enough: no other size, no other scan.");
        });
    }

    [Test]
    public async Task FolderCoverAddedLater_GoesOnlyToTheFilesOfThatFolder()
    {
        foreach (var folder in new[] { "Album", "Album 2", "Album0", "album" })
        {
            AudioFiles.Tagged(_library.Lib(folder, "01.mp3"), title: folder, artist: "A", album: folder);
        }

        AudioFiles.Tagged(_library.Lib("Album", "CD1", "01.mp3"), title: "Inner", artist: "A", album: "Inner");
        await _library.ScanAsync();
        AudioFiles.Copy("cover-blue.png", _library.Lib("Album", "cover.png"));
        await _library.ScanAsync();

        var covered = _library.Read(c => PocketMusic.Core.Library.Data.Sql.Query(c, "SELECT path FROM file WHERE folder_artwork_id IS NOT NULL", r => r.GetString(0)));
        Assert.That(covered, Is.EqualTo(new[] { _library.Lib("Album", "01.mp3") }));
        var plan = _library.Read(c => PocketMusic.Core.Library.Data.Sql.Query(c, "EXPLAIN QUERY PLAN " + PocketMusic.Core.Library.Indexing.LibraryIndexer.FilesOfFolderSql,
            r => r.GetString(3), ("@p", "/a/"), ("@end", "/a0"), ("@sep", "/"), ("@a", null)));
        Assert.That(plan, Has.One.Contains("path>? AND path<?"), "Only the files below the folder are looked at.");
    }

    private static byte[] Fixture(string name)
    {
        return File.ReadAllBytes(AudioFiles.Fixture(name));
    }

    private async Task<(string Kind, string Path)> ReleaseCoverSourceAsync()
    {
        var release = (await _library.Queries.GetReleasesAsync()).Single();
        Assert.That(release.ArtworkId, Is.Not.Null);
        return _library.Read(c => PocketMusic.Core.Library.Data.Sql.Query(
            c,
            "SELECT source_kind, source_path FROM artwork WHERE id = @a",
            r => (r.GetString(0), r.GetString(1)),
            ("@a", release.ArtworkId!.Value)).Single());
    }

    private string DatabaseDump()
    {
        return _library.Read(c => string.Join('\n', PocketMusic.Core.Library.Data.Sql.Query(
            c,
            "SELECT 'artwork', id, sha256, source_kind, source_path FROM artwork UNION ALL SELECT 'release', id, artwork_id, title, '' FROM release ORDER BY 1, 2",
            r => string.Join('|', Enumerable.Range(0, r.FieldCount).Select(i => r.IsDBNull(i) ? "" : r.GetValue(i).ToString())))));
    }
}
