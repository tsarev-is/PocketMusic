using PocketMusic.Core.DataSafety;
using PocketMusic.Core.DataSafety.Backup;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Search;
using PocketMusic.Core.Search.Index;
using PocketMusic.Tests.DataSafety;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.Search;

/// <summary>
/// Scenarios «Недавние запросы», «Недавно открытое» and «Очистка истории поиска».
/// </summary>
public sealed class SearchHistoryTests
{
    private TempLibrary _lib = null!;
    private SearchHistory _history = null!;

    [SetUp]
    public async Task Create()
    {
        _lib = await TempLibrary.CreateAsync();
        _history = new SearchHistory(_lib.Writer, _lib.Database, _lib.Time);
        await GoldenCollection.LoadAsync(_lib);
    }

    [TearDown]
    public async Task Dispose() => await _lib.DisposeAsync();

    private async Task<List<string>> Queries() => (await _history.QueriesAsync()).Select(q => q.Query).ToList();

    [Test]
    public async Task RecordedQuery_StandsFirst()
    {
        await _history.RecordQueryAsync("radiohead");
        await _history.RecordQueryAsync("земфира");
        Assert.That(await Queries(), Is.EqualTo(new[] { "земфира", "radiohead" }));
    }

    [Test]
    public async Task SameQueryAfterNormalisation_MovesUpWithoutADouble()
    {
        await _history.RecordQueryAsync("Земфира");
        await _history.RecordQueryAsync("radiohead");
        await _history.RecordQueryAsync("  земфира!  ");
        Assert.That(await Queries(), Is.EqualTo(new[] { "земфира!", "radiohead" }));
    }

    [Test]
    public async Task OnlyTwentyQueriesAreKept()
    {
        for (var i = 1; i <= 25; i++)
        {
            await _history.RecordQueryAsync("запрос " + i);
        }

        var queries = await Queries();
        Assert.Multiple(() =>
        {
            Assert.That(queries, Has.Count.EqualTo(20));
            Assert.That(queries[0], Is.EqualTo("запрос 25"));
            Assert.That(queries[^1], Is.EqualTo("запрос 6"));
        });
    }

    [Test]
    public async Task BlankQuery_IsNotRecorded()
    {
        await _history.RecordQueryAsync("  ");
        await _history.RecordQueryAsync("!!");
        Assert.That(await Queries(), Is.Empty);
    }

    [Test]
    public async Task Remove_DeletesJustThatQuery()
    {
        await _history.RecordQueryAsync("один");
        await _history.RecordQueryAsync("два");
        var one = (await _history.QueriesAsync()).Single(q => q.Query == "один");
        await _history.RemoveQueryAsync(one.Id);
        Assert.That(await Queries(), Is.EqualTo(new[] { "два" }));
    }

    [Test]
    public async Task OpenedAlbum_StandsFirstInRecentlyOpened()
    {
        var artist = (await _lib.Search.QueryAsync("Radiohead", SearchChip.Artists)).Artists[0];
        var album = (await _lib.Search.QueryAsync("OK Computer", SearchChip.Albums)).Albums[0];
        await _history.RecordObjectAsync(SearchKind.Artist, artist.Id);
        await _history.RecordObjectAsync(SearchKind.Album, album.Id);
        await _history.RecordObjectAsync(SearchKind.Artist, artist.Id);
        await _history.RecordObjectAsync(SearchKind.Album, album.Id);

        var objects = await _history.ObjectsAsync();
        Assert.That(objects.Select(o => (o.Kind, o.Title)), Is.EqualTo(new[] { (SearchKind.Album, "OK Computer"), (SearchKind.Artist, "Radiohead") }));
    }

    [Test]
    public async Task OnlyTenObjectsAreKeptAndTracksAreNotRecorded()
    {
        var albums = (await _lib.Search.QueryAsync("а", SearchChip.Albums)).Albums;
        var all = _lib.Read(c => c.Query("SELECT id FROM release ORDER BY id", r => r.GetInt64(0)));
        foreach (var id in all.Take(12))
        {
            await _history.RecordObjectAsync(SearchKind.Album, id);
        }

        await _history.RecordObjectAsync(SearchKind.Track, 1);
        Assert.Multiple(async () =>
        {
            Assert.That(albums, Is.Not.Null);
            Assert.That(await _history.ObjectsAsync(), Has.Count.EqualTo(10));
        });
    }

    [Test]
    public async Task HiddenOrDeletedObjects_DisappearFromTheList()
    {
        var album = (await _lib.Search.QueryAsync("Surfacing", SearchChip.Albums)).Albums[0];
        var playlist = (await _lib.Search.QueryAsync("Дорога", SearchChip.Playlists)).Playlists[0];
        var folder = (await _lib.Search.QueryAsync("Surfacing", SearchChip.All)).Folders[0];
        await _history.RecordObjectAsync(SearchKind.Album, album.Id);
        await _history.RecordObjectAsync(SearchKind.Playlist, playlist.Id);
        await _history.RecordObjectAsync(SearchKind.Folder, folder.Id, folder.Path);
        Assert.That(await _history.ObjectsAsync(), Has.Count.EqualTo(3));

        var ids = _lib.Read(c => c.Query("SELECT id FROM track WHERE release_id = @r", r => r.GetInt64(0), ("@r", album.Id)));
        await _lib.Commands.HideTracksAsync(ids);
        Assert.That((await _history.ObjectsAsync()).Select(o => o.Kind), Is.EqualTo(new[] { SearchKind.Playlist }));

        await _lib.Writer.ExecuteAsync(c => c.Execute("DELETE FROM playlist_item; DELETE FROM playlist WHERE id = @id", ("@id", playlist.Id)));
        Assert.That(await _history.ObjectsAsync(), Is.Empty);
    }

    [Test]
    public async Task Clear_RemovesBothListsAndCancelDoesNothing()
    {
        var album = (await _lib.Search.QueryAsync("OK Computer", SearchChip.Albums)).Albums[0];
        await _history.RecordQueryAsync("radiohead");
        await _history.RecordObjectAsync(SearchKind.Album, album.Id);
        Assert.Multiple(async () =>
        {
            Assert.That(await _history.QueriesAsync(), Has.Count.EqualTo(1), "nothing is removed until the owner confirms");
            Assert.That(await _history.ObjectsAsync(), Has.Count.EqualTo(1));
        });

        await _history.ClearAsync();
        Assert.Multiple(async () =>
        {
            Assert.That(await _history.QueriesAsync(), Is.Empty);
            Assert.That(await _history.ObjectsAsync(), Is.Empty);
        });
    }

    [Test]
    public async Task Genres_AreListedByTrackCount()
    {
        var genres = await _history.GenresAsync();
        Assert.Multiple(() =>
        {
            Assert.That(genres[0].Tracks, Is.GreaterThanOrEqualTo(genres[^1].Tracks));
            Assert.That(genres.Select(g => g.Name), Is.SupersetOf(new[] { "Rock", "Рок", "Metal" }));
            Assert.That(genres.Single(g => g.Name == "Metal").Tracks, Is.GreaterThan(0));
        });
    }

    [Test]
    public async Task AGenre_ShowsTheThreeNewestOfItsOwnCovers()
    {
        await _lib.Writer.ExecuteAsync(c =>
        {
            for (var i = 1; i <= 5; i++)
            {
                c.Execute("INSERT INTO artwork(id, sha256, source_kind, source_path, mime) VALUES (@a, @s, 'embedded', '', 'image/jpeg')", ("@a", 9000 + i), ("@s", "cover" + i));
                c.Execute("INSERT INTO release(id, title, title_norm, album_artist_id, artwork_id, created_at) VALUES (@a, @s, @s, (SELECT min(id) FROM artist), @a, 1)", ("@a", 9000 + i), ("@s", "album" + i));
                c.Execute("INSERT INTO recording(id, title) VALUES (@a, 'x')", ("@a", 9000 + i));
                c.Execute("INSERT INTO track(id, recording_id, release_id, title_norm, added_at) VALUES (@a, @a, @a, 'x', @t)", ("@a", 9000 + i), ("@t", i));
                c.Execute("INSERT INTO track_genre(track_id, genre) VALUES (@a, @g)", ("@a", 9000 + i), ("@g", i == 5 ? "Polka" : i % 2 == 0 ? "ZOUK" : "Zouk"));
            }
        });

        var genres = await _history.GenresAsync();

        Assert.Multiple(() =>
        {
            var zouk = genres.Single(g => string.Equals(g.Name, "zouk", StringComparison.OrdinalIgnoreCase));
            Assert.That(zouk.Tracks, Is.EqualTo(4));
            Assert.That(zouk.Covers, Is.EqualTo(new[] { "cover4", "cover3", "cover2" }));
            Assert.That(genres.Single(g => g.Name == "Polka").Covers, Is.EqualTo(new[] { "cover5" }));
        });
    }

    [Test]
    public async Task ACoverOfAGenreCountsOnce_ByItsNewestTrack_AndCoversOfOneTimeGoByTheirHash()
    {
        // Releases 1 and 5 share the picture «d»: its newest track is the newest of all. «c», «a» and «b» came at one time.
        (string Cover, int Added)[] releases = [("d", 1), ("c", 5), ("a", 5), ("b", 5), ("d", 9)];
        await _lib.Writer.ExecuteAsync(c =>
        {
            for (var i = 0; i < releases.Length; i++)
            {
                var id = 9100 + i;
                c.Execute("INSERT OR IGNORE INTO artwork(id, sha256, source_kind, source_path, mime) VALUES (@a, @s, 'embedded', '', 'image/jpeg')", ("@a", id), ("@s", releases[i].Cover));
                c.Execute("INSERT INTO release(id, title, title_norm, album_artist_id, artwork_id, created_at) VALUES (@a, @t, @t, (SELECT min(id) FROM artist), (SELECT id FROM artwork WHERE sha256 = @s), 1)",
                    ("@a", id), ("@t", "album" + i), ("@s", releases[i].Cover));
                c.Execute("INSERT INTO recording(id, title) VALUES (@a, 'x')", ("@a", id));
                c.Execute("INSERT INTO track(id, recording_id, release_id, title_norm, added_at) VALUES (@a, @a, @a, 'x', @t)", ("@a", id), ("@t", releases[i].Added));
                c.Execute("INSERT INTO track_genre(track_id, genre) VALUES (@a, 'Zouk')", ("@a", id));
            }
        });

        Assert.That((await _history.GenresAsync()).Single(g => g.Name == "Zouk").Covers, Is.EqualTo(new[] { "d", "a", "b" }));
    }

    [Test]
    public async Task ARecentPlaylist_KnowsItsOwnCover_AndWhatItsMosaicIsMadeOf()
    {
        var playlists = new PocketMusic.Core.Library.Ui.PlaylistService(_lib.Writer, _lib.Time);
        var id = await playlists.CreateAsync("Вечер");
        await _history.RecordObjectAsync(SearchKind.Playlist, id);
        async Task<RecentObject> Read() => (await _history.ObjectsAsync()).Single(o => o.Kind == SearchKind.Playlist);
        var empty = await Read();

        await _lib.Writer.ExecuteAsync(c =>
        {
            c.Execute("INSERT INTO artwork(id, sha256, source_kind, source_path, mime) VALUES (9200, 'mosaic', 'embedded', '', 'image/jpeg')");
            c.Execute("UPDATE release SET artwork_id = 9200");
        });
        await playlists.AddAsync(id, [_lib.Read(c => c.Scalar<long>("SELECT min(id) FROM track WHERE release_id IS NOT NULL"))]);
        var filled = await Read();
        Assert.That(filled, Is.Not.EqualTo(empty), "the row is drawn anew");
        Assert.That(filled.Cover, Is.Null);
        Assert.That(filled.Mosaic, Is.EqualTo("mosaic"));

        await _lib.Writer.ExecuteAsync(c => c.Execute("UPDATE playlist SET cover_path = '/own.png' WHERE id = @i", ("@i", id)));
        var own = await Read();
        Assert.That(own.Cover, Is.EqualTo("/own.png"));
        Assert.That(own.Mosaic, Is.Null, "the covers of its tracks are not looked up for nothing");
    }

    [Test]
    public async Task HistoryIsPrivate_NotInTheOpenPartOfABackup()
    {
        var album = (await _lib.Search.QueryAsync("OK Computer", SearchChip.Albums)).Albums[0];
        await _history.RecordQueryAsync("тайный запрос");
        await _history.RecordObjectAsync(SearchKind.Album, album.Id);
        Directory.CreateDirectory(Path.Combine(_lib.Root, "work"));
        var open = Path.Combine(_lib.Root, "work", "open.db");
        var priv = Path.Combine(_lib.Root, "work", "private.db");

        PartBuilder.BuildDatabase(_lib.Database.Path, TableClass.Open, open);
        PartBuilder.BuildDatabase(_lib.Database.Path, TableClass.Private, priv);

        Assert.Multiple(() =>
        {
            Assert.That(BackupFixture.Count(open, "SELECT COUNT(*) FROM search_history"), Is.Zero);
            Assert.That(BackupFixture.Count(open, "SELECT COUNT(*) FROM search_recent_object"), Is.Zero);
            Assert.That(BackupFixture.Count(open, "SELECT COUNT(*) FROM track_fts"), Is.Zero, "the index is rebuilt, not backed up");
            Assert.That(BackupFixture.Count(priv, "SELECT COUNT(*) FROM search_history"), Is.EqualTo(1));
            Assert.That(BackupFixture.Count(priv, "SELECT COUNT(*) FROM search_recent_object"), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task FirstStart_ReadsWaitForTheMigrationsAndGiveEmptyLists()
    {
        await using var library = TempLibrary.CreateUnmigrated();
        var history = new SearchHistory(library.Writer, library.Database, library.Time);

        var queries = history.QueriesAsync();
        var objects = history.ObjectsAsync();
        var genres = history.GenresAsync();
        await Task.Delay(50);
        Assert.That(queries.IsCompleted || objects.IsCompleted || genres.IsCompleted, Is.False, "nothing is read before the schema exists");

        await library.Writer.MigrateAsync(new MigrationRunner());

        Assert.That(await queries, Is.Empty);
        Assert.That(await objects, Is.Empty);
        Assert.That(await genres, Is.Empty);
    }
}
