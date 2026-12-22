using PocketMusic.Core.DataSafety;
using PocketMusic.Core.DataSafety.Backup;
using PocketMusic.Core.Library.Data;
using SQLitePCL;

namespace PocketMusic.Tests.Library;

/// <summary>
/// A list of albums costs as much as the library is large, not its square: counted in the steps of SQLite, not in time.
/// </summary>
public sealed class QueryStatisticsTests
{
    private const int Albums = 700;

    [Test]
    public async Task TheAlbumsOfALargeLibraryAreReadThroughTheirOwnTracks()
    {
        await using var library = await TempLibrary.CreateAsync();

        // This connection goes back to the pool: it must not be read through with the statistics of the empty library.
        Assert.That(Steps(library).Albums, Is.Zero);
        await AddAsync(library, tracksPerAlbum: 2);
        await library.Writer.ExecuteAsync(_ => { });

        var (albums, steps) = Steps(library);
        TestContext.Out.WriteLine($"{steps} steps");
        Assert.That(albums, Is.EqualTo(Albums));
        Assert.That(steps, Is.LessThan(Albums * 100));
        Assert.That(library.Count("SELECT count(*) FROM sqlite_stat1 WHERE tbl = 'track'"), Is.Positive);
    }

    [Test]
    public async Task WhatWasCountedIsNotCountedAgainUntilTheLibraryHasGrownMuchLarger()
    {
        await using var library = await TempLibrary.CreateAsync();
        await AddAsync(library, tracksPerAlbum: 2);
        await library.Writer.ExecuteAsync(_ => { });
        Assert.That(await RefreshAsync(library), Is.False);
        await AddAsync(library, tracksPerAlbum: 2);
        Assert.That(await RefreshAsync(library), Is.False);
        await library.Writer.ExecuteAsync(c => c.Execute("DELETE FROM sqlite_stat1 WHERE tbl = 'track'"));
        library.Database.ClearPool();
        using var connection = library.Database.OpenConnection();
        Assert.That(QueryStatistics.Refresh(connection), Is.True);
        Assert.That(QueryStatistics.Refresh(connection), Is.False);
    }

    [Test]
    public async Task ALibraryThatHasGrownFourTimesIsCountedAgain()
    {
        await using var library = await TempLibrary.CreateAsync();
        await AddAsync(library, tracksPerAlbum: 2);
        await library.Writer.ExecuteAsync(_ => { });
        Assert.That(Counted(library, "ix_track_position"), Does.StartWith("1400 "));
        await AddAsync(library, tracksPerAlbum: 6);
        await RefreshAsync(library);
        Assert.That(Counted(library, "ix_track_position"), Does.Not.StartWith("1400 "));
    }

    [Test]
    public async Task HashesThatComeAfterTheFilesAreCounted()
    {
        await using var library = await TempLibrary.CreateAsync();
        await AddAsync(library, tracksPerAlbum: 2);
        await library.Writer.ExecuteAsync(c => c.Execute("""
            INSERT INTO file (path, size, mtime, container, codec, tags_read_at) SELECT 'Song ' || id || '.mp3', 10, 1, 'mp3', 'mp3', 1 FROM track
            """));
        await RefreshAsync(library);
        Assert.That(int.Parse(Counted(library, "ix_file_sha256")!.Split(' ')[1]), Is.GreaterThanOrEqualTo(1000));
        await library.Writer.ExecuteAsync(c => c.Execute("UPDATE file SET sha256 = printf('%064d', id)"));
        Assert.That(await RefreshAsync(library), Is.True);
        Assert.That(Counted(library, "ix_file_sha256"), Is.EqualTo("1400 1"));
        Assert.That(await RefreshAsync(library), Is.False);
    }

    [Test]
    public async Task ABackupTakesNoStatisticsAlong()
    {
        await using var library = await TempLibrary.CreateAsync();
        await AddAsync(library, tracksPerAlbum: 2);
        await RefreshAsync(library);
        foreach (var part in new[] { TableClass.Open, TableClass.Private })
        {
            var path = Path.Combine(library.Root, part + ".db");
            PartBuilder.BuildDatabase(library.Database.Path, part, path);
            using var copy = new LibraryDatabase(path).OpenConnection();
            Assert.That(copy.Query("SELECT name FROM sqlite_master WHERE name LIKE 'sqlite_stat%'", row => row.GetString(0)), Is.Empty);
        }
    }

    [Test]
    public async Task ASmallLibraryNeedsNoStatistics()
    {
        await using var library = await TempLibrary.CreateAsync();
        await AddAsync(library, tracksPerAlbum: 1);
        await library.Writer.ExecuteAsync(_ => { });
        Assert.That(library.Count("SELECT count(*) FROM sqlite_master WHERE name = 'sqlite_stat1'"), Is.Zero);
    }

    // In an outer join SQLite puts the files of the whole library together first, for one track too.
    [Test]
    public void TheFileOfATrackIsLookedUpForThatTrackAlone()
    {
        var folders = new[] { "PocketMusic.Core", "PocketMusic", "PocketMusic.Android" }.Select(name => RepositoryPaths.File("src", name));
        var files = folders.SelectMany(folder => Directory.EnumerateDirectories(folder).Where(d => Path.GetFileName(d) is not ("bin" or "obj")))
            .SelectMany(folder => Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories)).ToArray();
        Assert.That(files, Is.Not.Empty);
        Assert.That(files.Where(file => File.ReadAllText(file).Contains("LEFT JOIN v_track_playable_file", StringComparison.OrdinalIgnoreCase)), Is.Empty);
    }

    // Outside a transaction, as the writer does it.
    private static async Task<bool> RefreshAsync(TempLibrary library)
    {
        await library.Writer.ExecuteAsync(_ => { });
        using var connection = library.Database.OpenConnection();
        return QueryStatistics.Refresh(connection);
    }

    private static string? Counted(TempLibrary library, string index) =>
        library.Read(c => c.Scalar<string>("SELECT stat FROM sqlite_stat1 WHERE idx = @i", ("@i", index)));

    private static (long Albums, int Steps) Steps(TempLibrary library) => library.Read(c =>
    {
        var steps = 0;
        raw.sqlite3_progress_handler(c.Handle, 100, _ =>
        {
            steps += 100;
            return 0;
        }, null);
        try
        {
            return (c.Scalar<long>("SELECT count(*) FROM release r WHERE EXISTS (SELECT 1 FROM v_track_visible v WHERE v.release_id = r.id)"), steps);
        }
        finally
        {
            raw.sqlite3_progress_handler(c.Handle, 0, null, null);
        }
    });

    private static Task AddAsync(TempLibrary library, int tracksPerAlbum) => library.Writer.ExecuteAsync(c =>
    {
        var name = "artist " + c.Scalar<long>("SELECT count(*) FROM artist");
        var artist = c.Insert("INSERT INTO artist (name, name_norm, sort_name, kind) VALUES (@n, @n, @n, 'normal')", ("@n", name));
        for (var album = 0; album < Albums; album++)
        {
            var release = c.Insert("INSERT INTO release (title, title_norm, album_artist_id, created_at) VALUES (@t, @t, @a, 1)",
                ("@t", $"Album {artist} {album}"), ("@a", artist));
            for (var number = 1; number <= tracksPerAlbum; number++)
            {
                var recording = c.Insert("INSERT INTO recording (title) VALUES (@t)", ("@t", $"Song {album} {number}"));
                c.Insert("INSERT INTO track (recording_id, release_id, track_no, title_norm, state, added_at) VALUES (@r, @l, @n, 'song', 'active', 1)",
                    ("@r", recording), ("@l", release), ("@n", number));
            }
        }
    });
}
