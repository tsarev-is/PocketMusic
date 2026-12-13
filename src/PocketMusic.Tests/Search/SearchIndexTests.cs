using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.Search;
using PocketMusic.Core.Search.Index;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.Search;

/// <summary>
/// Scenarios «Актуальность индекса», «Индекс строится» and «Ошибка поиска»: the index follows the library and rebuilds itself.
/// </summary>
public sealed class SearchIndexTests
{
    private TempLibrary _lib = null!;

    [SetUp]
    public async Task Create() => _lib = await TempLibrary.CreateAsync();

    [TearDown]
    public async Task Dispose() => await _lib.DisposeAsync();

    private static TagSnapshot Tags(string title, string artist = "Artist", string album = "Album", string? genre = null) => new()
    {
        Title = title, Artists = [artist], AlbumArtist = artist, Album = album, TrackNumber = 1, Genres = genre is null ? [] : [genre],
    };

    private async Task<SearchResults> Find(string text, SearchChip chip = SearchChip.All) => await _lib.Search.QueryAsync(text, chip);

    [Test]
    public async Task NewAlbum_IsFoundRightAfterImport()
    {
        await _lib.IndexAsync(_lib.Lib("Новая группа", "Свежий альбом", "01.mp3"), Tags("Первая песня", "Новая группа", "Свежий альбом", "Рок"));

        var r = await Find("свежий альбом");
        Assert.Multiple(() =>
        {
            Assert.That(r.Albums.Select(a => a.Title), Is.EqualTo(new[] { "Свежий альбом" }));
            Assert.That(r.Tracks.Select(t => t.Title), Does.Contain("Первая песня"));
            Assert.That(r.Folders.Select(f => f.Name), Does.Contain("Свежий альбом"));
        });
        Assert.That((await Find("новая группа", SearchChip.Artists)).Artists.Select(a => a.Name), Is.EqualTo(new[] { "Новая группа" }));
    }

    [Test]
    public async Task ChangedTags_ReplaceTheOldTitleInTheIndex()
    {
        var path = _lib.Lib("A", "Album", "01.mp3");
        await _lib.IndexAsync(path, Tags("Старое название"), sha256: null);
        await _lib.IndexAsync(path, Tags("Новое название") with { Album = "Album" });

        Assert.Multiple(async () =>
        {
            Assert.That((await Find("старое", SearchChip.Tracks)).Tracks, Is.Empty);
            Assert.That((await Find("новое", SearchChip.Tracks)).Tracks, Has.Count.EqualTo(1));
        });
    }

    [Test]
    public async Task TrashedTrack_StopsBeingFoundAndComesBackWhenRestored()
    {
        var outcome = await _lib.IndexAsync(_lib.Lib("A", "Album", "01.mp3"), Tags("Уникальный трек"));
        var id = outcome.TrackId!.Value;
        Assert.That((await Find("уникальный", SearchChip.Tracks)).Tracks, Has.Count.EqualTo(1));

        await _lib.Commands.TrashTracksAsync([id]);
        Assert.That((await Find("уникальный", SearchChip.Tracks)).Tracks, Is.Empty);

        await _lib.Commands.RestoreTracksAsync([id]);
        Assert.That((await Find("уникальный", SearchChip.Tracks)).Tracks, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task PurgedTrack_LeavesNoEntries()
    {
        var outcome = await _lib.IndexAsync(_lib.Lib("A", "Album", "01.mp3"), Tags("Удаляемый трек"));
        await _lib.Commands.TrashTracksAsync([outcome.TrackId!.Value]);
        await _lib.Purger.PurgeNowAsync([outcome.TrackId!.Value]);

        Assert.Multiple(() =>
        {
            Assert.That(_lib.Count("SELECT count(*) FROM track_fts"), Is.Zero);
            Assert.That(_lib.Count("SELECT count(*) FROM name_tri WHERE kind = 0"), Is.Zero);
        });
    }

    [Test]
    public async Task RenamedPlaylist_IsFoundUnderTheNewNameOnly()
    {
        var playlists = new PlaylistService(_lib.Writer, _lib.Time);
        var id = await playlists.CreateAsync("Старый плейлист");
        Assert.That((await Find("старый", SearchChip.Playlists)).Playlists, Has.Count.EqualTo(1));

        await playlists.EditAsync(id, "Новый плейлист", null, null);
        Assert.Multiple(async () =>
        {
            Assert.That((await Find("старый", SearchChip.Playlists)).Playlists, Is.Empty);
            Assert.That((await Find("новый плейлист", SearchChip.Playlists)).Playlists.Select(p => p.Id), Is.EqualTo(new[] { id }));
        });

        await playlists.DeleteAsync(id, Path.GetTempPath());
        Assert.That((await Find("новый плейлист", SearchChip.Playlists)).Playlists, Is.Empty);
    }

    [Test]
    public async Task Folder_DisappearsWhenItsLastFileGoes()
    {
        var outcome = await _lib.IndexAsync(_lib.Lib("A", "Album", "01.mp3"), Tags("Song"));
        Assert.That((await Find("album", SearchChip.All)).Folders.Select(f => f.Name), Does.Contain("Album"));

        await _lib.Writer.ExecuteAsync(c => c.Execute("DELETE FROM track_file WHERE file_id = @f; DELETE FROM file WHERE id = @f", ("@f", outcome.FileId)));
        Assert.That((await Find("album", SearchChip.All)).Folders, Is.Empty);
    }

    [Test]
    public async Task RowsWrittenWithPlainSql_AreIndexedToo()
    {
        await _lib.Writer.ExecuteAsync(c =>
        {
            c.Execute("INSERT INTO artist(id, name, name_norm, sort_name) VALUES (1, 'Plain Artist', 'plain artist', '1plain artist')");
            c.Execute("INSERT INTO recording(id, title) VALUES (1, 'Plain Song')");
            c.Execute("INSERT INTO track(id, recording_id, title_norm, added_at) VALUES (1, 1, 'plain song', 1)");
            c.Execute("INSERT INTO recording_artist(recording_id, artist_id) VALUES (1, 1)");
        });

        Assert.That((await Find("plain song", SearchChip.Tracks)).Tracks.Select(t => t.Artist), Is.EqualTo(new[] { "Plain Artist" }));
    }

    [Test]
    public async Task RolledBackTransaction_LeavesTheIndexUntouched()
    {
        var failing = _lib.Writer.ExecuteAsync(c =>
        {
            c.Execute("INSERT INTO artist(id, name, name_norm, sort_name) VALUES (5, 'Never Saved', 'never saved', '1never saved')");
            throw new InvalidOperationException("abort");
        });
        Assert.ThrowsAsync<InvalidOperationException>(async () => await failing);

        Assert.That(_lib.Count("SELECT count(*) FROM artist_fts"), Is.Zero);
        Assert.That(_lib.Count("SELECT count(*) FROM search_dirty"), Is.Zero);
    }

    [Test]
    public async Task NewIndexVersion_RebuildsInBatchesWithProgress()
    {
        var requests = Enumerable.Range(1, 23).Select(i => (Path: _lib.Lib("A", "Album", $"{i:00}.mp3"), Tags: Tags("Трек номер " + i, "Исполнитель", "Альбом")));
        foreach (var (path, tags) in requests)
        {
            await _lib.IndexAsync(path, tags);
        }

        await _lib.Writer.ExecuteAsync(c => SearchIndexWriter.SetMeta(c, "index_version", "0"));
        var maintainer = new SearchIndexMaintainer(_lib.Writer, _lib.Database, _lib.Storage, null, _lib.Log.For<SearchIndexMaintainer>()) { BatchSize = 5 };
        var progress = new List<double>();
        var partial = new List<int>();
        var building = new List<bool>();
        maintainer.AfterBatch = () =>
        {
            progress.Add(maintainer.Current.Progress);
            building.Add(maintainer.Current.IsBuilding);
            var search = new SearchService(_lib.Database, maintainer, _lib.Log.For<SearchService>());
            var found = search.QueryAsync("трек", SearchChip.Tracks).GetAwaiter().GetResult();
            partial.Add(found.Tracks.Count);
            Assert.That(found.IndexBuilding, Is.True, "the results say that the index is still being built");
        };

        await maintainer.EnsureAsync();

        Assert.Multiple(() =>
        {
            Assert.That(progress.Count, Is.GreaterThanOrEqualTo(5));
            Assert.That(progress, Is.Ordered);
            Assert.That(building, Has.All.True);
            Assert.That(partial.First(), Is.LessThan(23), "a partial result while the index is built");
            Assert.That(maintainer.Current.IsBuilding, Is.False);
            Assert.That(_lib.Read(c => SearchIndexWriter.Meta(c, "build_state")), Is.EqualTo("ready"));
            Assert.That(_lib.Read(c => SearchIndexWriter.Meta(c, "index_version")), Is.EqualTo(SearchSchema.IndexVersion.ToString()));
            Assert.That(_lib.Count("SELECT count(*) FROM track_fts"), Is.EqualTo(23));
        });
    }

    [Test]
    public async Task ReadyIndex_IsNotRebuiltAtEveryStart()
    {
        await _lib.IndexAsync(_lib.Lib("A", "Album", "01.mp3"), Tags("Song"));
        var rebuilt = false;
        _lib.SearchIndex.Changed += (_, _) => rebuilt = true;

        await _lib.SearchIndex.EnsureAsync();

        Assert.That(rebuilt, Is.False);
    }

    [Test]
    public async Task DamagedFtsTable_IsRebuiltAndSearchWorksAgain()
    {
        for (var i = 1; i <= 30; i++)
        {
            await _lib.IndexAsync(_lib.Lib("A", "Album", $"{i:00}.mp3"), Tags("Песня " + i, "Группа " + i % 5, "Альбом " + i % 3));
        }

        await _lib.Writer.ExecuteAsync(c => c.Execute("DELETE FROM track_fts_data WHERE id > 10"));

        var damaged = await _lib.Search.QueryAsync("песня", SearchChip.All);
        Assert.That(damaged.IndexBuilding, Is.True, "a damaged index reads as «indexing», not as «nothing found»");

        await WaitUntil(() => !_lib.SearchIndex.Current.IsBuilding);
        var healthy = await _lib.Search.QueryAsync("песня", SearchChip.Tracks);
        Assert.Multiple(() =>
        {
            Assert.That(healthy.IndexBuilding, Is.False);
            Assert.That(healthy.Tracks, Has.Count.EqualTo(30));
        });
    }

    [Test]
    public async Task FailedFlush_MarksTheIndexStaleWithoutLosingTheLibraryChange()
    {
        await _lib.IndexAsync(_lib.Lib("A", "Album", "01.mp3"), Tags("Song"));
        await _lib.Writer.ExecuteAsync(c => c.Execute("DELETE FROM track_fts_data WHERE id > 1"));

        await _lib.IndexAsync(_lib.Lib("A", "Album", "02.mp3"), Tags("Other song"));

        Assert.Multiple(() =>
        {
            Assert.That(_lib.Count("SELECT count(*) FROM track"), Is.EqualTo(2), "the track is in the library");
            Assert.That(_lib.Read(c => SearchIndexWriter.Meta(c, "build_state")), Is.EqualTo("stale"));
        });
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(20);
        while (!condition() && DateTime.UtcNow < until)
        {
            await Task.Delay(20);
        }

        Assert.That(condition(), Is.True, "timed out");
    }
}
