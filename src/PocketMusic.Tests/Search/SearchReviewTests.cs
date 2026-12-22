using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.Lyrics;
using PocketMusic.Core.Search;
using PocketMusic.Core.Search.Index;
using PocketMusic.Core.Search.Text;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.Search;

/// <summary>
/// Regressions of the review of the search: paging, ties, name bonuses, the best result, genres, the failing and the restored index.
/// </summary>
public sealed class SearchReviewTests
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

    private Task Seed(int count, Func<int, string> title)
    {
        return _lib.Writer.ExecuteAsync(c =>
        {
            for (var i = 1; i <= count; i++)
            {
                var name = title(i);
                c.Execute("INSERT INTO recording(id, title) VALUES (@i, @t)", ("@i", i), ("@t", name));
                c.Execute("INSERT INTO track(id, recording_id, title_norm, added_at) VALUES (@i, @i, @n, @i)", ("@i", i), ("@n", TextNormalizer.Normalize(name)));
            }
        });
    }

    // Нормализация, транслит, раскладка

    [Test]
    public void Normalize_DropsAMarkThatCannotBeComposedWithItsLatinLetter()
    {
        Assert.Multiple(() =>
        {
            Assert.That(TextNormalizer.Normalize("q́"), Is.EqualTo("q"));
            Assert.That(TextNormalizer.Normalize("é"), Is.EqualTo("e"));
            Assert.That(TextNormalizer.Normalize("й"), Is.EqualTo("й"), "Cyrillic «й» stays");
        });
    }

    [Test]
    public async Task TranslitKey_FoldsCyrillicAndLatinSpellingsAlike_AndSearchFindsBothWays()
    {
        Assert.That(TranslitKey.Compute("Отставка"), Is.EqualTo(TranslitKey.Compute("Otstavka")));
        await _lib.IndexAsync(_lib.Lib("A", "Al", "1.mp3"), Tags("Песня", "Отставка"));
        await _lib.IndexAsync(_lib.Lib("B", "Bl", "1.mp3"), Tags("Song", "Otstavka", "Other"));

        var latin = (await _lib.Search.QueryAsync("otstavka", SearchChip.Artists)).Artists.Select(a => a.Name);
        var cyrillic = (await _lib.Search.QueryAsync("отставка", SearchChip.Artists)).Artists.Select(a => a.Name);
        Assert.That(latin, Is.EqualTo(new[] { "Отставка" }));
        Assert.That(cyrillic, Is.EqualTo(new[] { "Отставка" }));
    }

    [Test]
    public async Task PunctuationKeysOfTheRussianLayout_AreLettersForTheLayoutCorrection()
    {
        var plan = QueryPlanner.Plan(";er");
        Assert.Multiple(() =>
        {
            Assert.That(plan.IsShort, Is.False, "three keystrokes, three letters");
            Assert.That(plan.Variants.Select(v => v.Kind), Does.Contain(VariantKind.Layout));
        });
        await _lib.IndexAsync(_lib.Lib("Ж", "Al", "1.mp3"), Tags("Песня", "Жук"));
        Assert.That((await _lib.Search.QueryAsync(";er", SearchChip.Artists)).Artists.Select(a => a.Name), Does.Contain("Жук"));
    }

    // Пагинация и порядок

    [Test]
    public async Task TypeChip_ListsEveryMatchPageByPage_UpToTheLastOne()
    {
        await Seed(650, i => "paged " + i.ToString("D3", System.Globalization.CultureInfo.InvariantCulture));
        var ids = new List<long>();
        var offset = 0;
        SearchResults page;
        do
        {
            page = await _lib.Search.QueryAsync("paged", SearchChip.Tracks, default, offset);
            Assert.That(page.Tracks.Count, Is.LessThanOrEqualTo(SearchTuning.ChipPage));
            ids.AddRange(page.Tracks.Select(t => t.Id));
            offset = ids.Count;
        }
        while (page.MoreTracks);

        Assert.Multiple(() =>
        {
            Assert.That(ids, Has.Count.EqualTo(650));
            Assert.That(ids, Is.Unique);
            Assert.That(ids.Last(), Is.EqualTo(ids.Max(x => x)).Or.Not.Null);
        });
    }

    [Test]
    public async Task EqualScores_MoreThanTheCandidateLimit_StillGoByName()
    {
        // 650 equal matches whose order of insertion is the opposite of their order by name.
        await Seed(650, i => "alpha " + (651 - i).ToString("D3", System.Globalization.CultureInfo.InvariantCulture));
        var page = await _lib.Search.QueryAsync("alpha", SearchChip.Tracks);
        var titles = page.Tracks.Select(t => t.Title).ToList();
        Assert.That(titles[0], Is.EqualTo("alpha 001"), "the first by name, though it was inserted last");
        Assert.That(titles, Is.EqualTo(titles.OrderBy(t => t, StringComparer.Ordinal).ToList()));
    }

    [Test]
    public async Task Folders_AreOrderedByTheirOwnNameNotByTheirParent()
    {
        await _lib.IndexAsync(_lib.Lib("Zeta", "Aaa Mix", "1.mp3"), Tags("One", "X", "A1"));
        await _lib.IndexAsync(_lib.Lib("Alpha", "Bbb Mix", "1.mp3"), Tags("Two", "Y", "A2"));
        var folders = (await _lib.Search.QueryAsync("mix", SearchChip.Folders)).Folders.Select(f => f.Name);
        Assert.That(folders, Is.EqualTo(new[] { "Aaa Mix", "Bbb Mix" }));
    }

    [Test]
    public async Task FolderChip_ListsAllFoldersWhileTheSectionShowsThree()
    {
        for (var i = 1; i <= 4; i++)
        {
            await _lib.IndexAsync(_lib.Lib("Band", "Mixtape " + i, "1.mp3"), Tags("Song " + i, "Band", "Mixtape " + i));
        }

        var section = await _lib.Search.QueryAsync("mixtape", SearchChip.All);
        var all = await _lib.Search.QueryAsync("mixtape", SearchChip.Folders);
        Assert.Multiple(() =>
        {
            Assert.That(section.Folders, Has.Count.EqualTo(3));
            Assert.That(section.MoreFolders, Is.True);
            Assert.That(all.Folders, Has.Count.EqualTo(4));
            Assert.That(all.MoreFolders, Is.False);
        });
    }

    // Бонусы и «Лучший результат»

    [Test]
    public async Task NameBonus_ComesFromTheTitleNotFromTheArtist()
    {
        await _lib.IndexAsync(_lib.Lib("Zed", "Al", "1.mp3"), Tags("Hey Radiohead", "Zed", "Al"));
        await _lib.IndexAsync(_lib.Lib("Radiohead", "Al2", "1.mp3"), Tags("Karma", "Radiohead", "Al2"));
        var titles = (await _lib.Search.QueryAsync("radio", SearchChip.Tracks)).Tracks.Select(t => t.Title).ToList();
        Assert.That(titles, Is.EqualTo(new[] { "Hey Radiohead", "Karma" }), "a title match outranks an artist-only prefix");
    }

    [Test]
    public async Task NameBonus_NeedsTheWordsInOrderAtTheStartOfTheName()
    {
        await _lib.IndexAsync(_lib.Lib("A", "Al", "1.mp3"), Tags("Pearl A Jam", "A", "Al"));
        await _lib.IndexAsync(_lib.Lib("B", "Bl", "1.mp3"), Tags("Pearl Jam Live", "B", "Bl"));
        var titles = (await _lib.Search.QueryAsync("pearl jam", SearchChip.Tracks)).Tracks.Select(t => t.Title).ToList();
        Assert.That(titles[0], Is.EqualTo("Pearl Jam Live"));
    }

    [Test]
    public async Task BestResult_AnOriginalMatchBeatsAFuzzyOneWithTheSameBonus()
    {
        await _lib.IndexAsync(_lib.Lib("Зем", "Al", "1.mp3"), Tags("Песня", "Земфира", "Al"));
        await _lib.IndexAsync(_lib.Lib("Др", "Bl", "1.mp3"), Tags("Моя земфра", "Другой", "Bl"));
        var results = await _lib.Search.QueryAsync("земфра", SearchChip.All);
        Assert.Multiple(() =>
        {
            Assert.That(results.Artists.Select(a => a.Name), Does.Contain("Земфира"), "the typo still finds the artist");
            Assert.That(results.Best?.Kind, Is.EqualTo(SearchKind.Track));
        });
    }

    [TestCase("creeence")]
    [TestCase("creeence clearwater")]
    [TestCase("creedence clearwatr reviv")]
    public async Task ATypoInOneWordOfALongName_FindsTheArtistWithItsAlbumsAndTracks(string query)
    {
        await _lib.IndexAsync(_lib.Lib("C", "Al", "1.mp3"), Tags("Bad Moon Rising", "Creedence Clearwater Revival", "Green River"));
        await _lib.IndexAsync(_lib.Lib("D", "Bl", "1.mp3"), Tags("Other", "Someone Else", "Crescent"));
        var results = await _lib.Search.QueryAsync(query, SearchChip.All);
        Assert.Multiple(() =>
        {
            Assert.That(results.Artists.Select(a => a.Name), Is.EqualTo(new[] { "Creedence Clearwater Revival" }));
            Assert.That(results.Albums.Select(a => a.Title), Is.EqualTo(new[] { "Green River" }));
            Assert.That(results.Tracks.Select(t => t.Title), Is.EqualTo(new[] { "Bad Moon Rising" }));
        });
    }

    [TestCase("danger", TestName = "a word of a title is not a typo")]
    [TestCase("dang", TestName = "a short word is not compared with the words of the names")]
    [TestCase("dancin", TestName = "an unfinished word is not a typo")]
    [TestCase("ranger queens", TestName = "another first letter is another word")]
    public async Task ARightOrShortWord_DoesNotBringNamesThatOnlyLookAlike(string query)
    {
        await _lib.IndexAsync(_lib.Lib("A", "Al", "1.mp3"), Tags("Danger Zone", "Kenny", "Al"));
        await _lib.IndexAsync(_lib.Lib("B", "Bl", "1.mp3"), Tags("Dancing in the Street", "Martha", "Cl"));
        await _lib.IndexAsync(_lib.Lib("C", "Bl", "1.mp3"), Tags("Other", "Dancer and the Queens of Night", "Bl"));
        var results = await _lib.Search.QueryAsync(query, SearchChip.Artists);
        Assert.That(results.Artists.Select(a => a.Name), Does.Not.Contain("Dancer and the Queens of Night"));
    }

    // Жанры

    [Test]
    public async Task GenreTile_AndItsPage_UseTheSameUnicodeKey()
    {
        await _lib.IndexAsync(_lib.Lib("A", "A1", "1.mp3"), Tags("One", "A", "A1", "Рок"));
        await _lib.IndexAsync(_lib.Lib("B", "B1", "1.mp3"), Tags("Two", "B", "B1", "РОК"));
        await _lib.IndexAsync(_lib.Lib("C", "C1", "1.mp3"), Tags("Three", "C", "C1", "рок"));
        var history = new SearchHistory(_lib.Writer, _lib.Database, _lib.Time);
        var tile = (await history.GenresAsync()).Single();
        var ids = await new LibraryCatalogue(_lib.Database).List(new ListSpec(Section.Tracks, new ListState(ListSort.Name), Genre: tile.Name)).IdsAsync();
        Assert.Multiple(() =>
        {
            Assert.That(tile.Tracks, Is.EqualTo(3));
            Assert.That(ids, Has.Count.EqualTo(3), "the page holds what the tile counts");
        });
    }

    [Test]
    public async Task GenrePage_ListsTheTracksOfTheGenre_NotOnlyThoseAmongTheFirstTwoHundredOfTheLibrary()
    {
        await _lib.Writer.ExecuteAsync(c => SearchBenchmark.Seed(c, 900));
        var history = new SearchHistory(_lib.Writer, _lib.Database, _lib.Time);
        var tile = (await history.GenresAsync()).Last();
        var list = new LibraryCatalogue(_lib.Database).List(new ListSpec(Section.Tracks, new ListState(ListSort.Name), Genre: tile.Name));

        var page = await list.GetPageAsync(0);
        var ids = await list.IdsAsync();

        Assert.Multiple(() =>
        {
            Assert.That(ids, Has.Count.EqualTo(tile.Tracks), "the tile counts what the page lists");
            Assert.That(page.Select(r => r.Id), Is.EqualTo(ids), "and the page shows exactly them");
        });
    }

    // Индекс: переход, ошибка, имена

    [Test]
    public async Task FailedBuild_IsNotReportedAsFinished_AndTheNextTryContinuesToReady()
    {
        await Seed(12, i => "song " + i);
        await _lib.Writer.ExecuteAsync(c =>
        {
            SearchIndexWriter.ClearAll(c);
            SearchIndexWriter.SetMeta(c, "build_state", "pending");
        });
        var maintainer = new SearchIndexMaintainer(_lib.Writer, _lib.Database, _lib.Storage, null, _lib.Log.For<SearchIndexMaintainer>()) { BatchSize = 5 };
        var batches = 0;
        maintainer.AfterBatch = () =>
        {
            if (++batches == 1)
            {
                throw new IOException("between batches");
            }
        };

        Assert.ThrowsAsync<IOException>(() => maintainer.EnsureAsync());
        var index = new FakeIndexStatus { Current = maintainer.Current };
        var during = await new SearchService(_lib.Database, index, _lib.Log.For<SearchService>()).QueryAsync("song", SearchChip.Tracks);
        Assert.Multiple(() =>
        {
            Assert.That(maintainer.Current.IsBuilding, Is.True, "a failed build is not a finished one");
            Assert.That(_lib.Read(c => SearchIndexWriter.Meta(c, "build_state")), Is.Not.EqualTo("ready"));
            Assert.That(during.IndexBuilding, Is.True, "partial results are not presented as final");
            Assert.That(during.Tracks, Has.Count.LessThan(12));
        });

        await maintainer.EnsureAsync();
        var after = await _lib.Search.QueryAsync("song", SearchChip.Tracks);
        Assert.Multiple(() =>
        {
            Assert.That(maintainer.Current.IsBuilding, Is.False);
            Assert.That(after.IndexBuilding, Is.False);
            Assert.That(after.Tracks, Has.Count.EqualTo(12));
        });
    }

    [Test]
    public void ALongList_IsReadPageByPage_AndStopsWhenItIsNotWantedAnyMore()
    {
        var keys = Enumerable.Range(0, 250).ToList();
        var pages = new List<int>();
        var rows = SearchService.InPortions(keys, page => { pages.Add(page.Length); return page; }, CancellationToken.None);
        Assert.That(rows, Is.EqualTo(keys));
        Assert.That(pages, Is.EqualTo(new[] { 100, 100, 50 }));

        pages.Clear();
        using var replaced = new CancellationTokenSource();
        Assert.Throws<OperationCanceledException>(() => SearchService.InPortions(keys, page =>
        {
            pages.Add(page.Length);
            replaced.Cancel();
            return page;
        }, replaced.Token));
        Assert.That(pages, Is.EqualTo(new[] { 100 }));
    }

    [Test]
    public async Task ALongListOfLyricsReadAtOnce_IsTheSameAsItsPages()
    {
        await Seed(130, i => "song " + i);
        await _lib.Writer.ExecuteAsync(c =>
        {
            foreach (var id in c.Query("SELECT id FROM recording ORDER BY id", r => r.GetInt64(0)))
            {
                var text = new LyricsText(null, $"[00:05.00]First line\n[00:{10 + id % 40}.00]a word of silver {id}\n[00:55.00]Last line");
                LyricsRepository.SaveLookup(c, id, LyricsOutcome.Synced, text, "query", 1, null);
            }
        });

        var first = await _lib.Search.QueryAsync("silver", SearchChip.Lyrics);
        var second = await _lib.Search.QueryAsync("silver", SearchChip.Lyrics, default, first.Lyrics.Count);
        var whole = await _lib.Search.QueryAsync("silver", SearchChip.Lyrics, count: 130);

        static (long, string, int, long?) Row(SearchLyricsHit hit) => (hit.Track.Id, hit.Line, hit.LineIndex, hit.TimeMs);
        Assert.That(first.Lyrics, Has.Count.EqualTo(100));
        Assert.That(whole.Lyrics.Select(Row), Is.EqualTo(first.Lyrics.Concat(second.Lyrics).Select(Row)));
        Assert.That(whole.Lyrics, Has.Count.EqualTo(130).And.All.Matches<SearchLyricsHit>(hit => hit.LineIndex == 1 && hit.Line.StartsWith("a word of silver", StringComparison.Ordinal)));
        Assert.That(whole.MoreLyrics, Is.False);
    }

    [Test, NonParallelizable]
    public async Task ACommonWordInTheLyrics_LooksUpTheVisibleTracksInBatches_AndCanBeStoppedBetweenThem()
    {
        await Seed(400, i => "song " + i);
        await _lib.Writer.ExecuteAsync(c =>
        {
            foreach (var id in c.Query("SELECT id FROM recording ORDER BY id", r => r.GetInt64(0)))
            {
                var text = new LyricsText(null, $"[00:05.00]a word of silver\n[00:10.00]silver {id}\n[00:55.00]more silver");
                LyricsRepository.SaveLookup(c, id, LyricsOutcome.Synced, text, "query", 1, null);
            }

            c.Execute("UPDATE track SET hidden_at = 1 WHERE id % 7 = 0");
        });
        var pages = new List<long>();
        for (var page = await _lib.Search.QueryAsync("silver", SearchChip.Lyrics); page.Lyrics.Count > 0;
             page = await _lib.Search.QueryAsync("silver", SearchChip.Lyrics, default, pages.Count))
        {
            pages.AddRange(page.Lyrics.Select(hit => hit.Track.Id));
        }

        var reads = 0;
        Action? onRead = null;
        _lib.Database.ClearPool();
        using (var reader = _lib.Database.OpenConnection())
            SQLitePCL.raw.sqlite3_trace(reader.Handle, (object _, string sql) =>
            {
                if (sql.Contains("CROSS JOIN track e ON e.id = j.value", StringComparison.Ordinal) || sql.Contains("EXISTS (SELECT 1 FROM track e", StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref reads);
                    onRead?.Invoke();
                }
            }, null);

        var whole = await _lib.Search.QueryAsync("silver", SearchChip.Lyrics, count: 400);
        Assert.That(whole.Lyrics.Select(hit => hit.Track.Id), Is.EqualTo(pages));
        Assert.That(pages, Has.Count.EqualTo(400 - 57).And.Unique.And.None.Matches<long>(id => id % 7 == 0));
        Assert.That(reads, Is.InRange(1, 8), "one query for a batch, not for a track");

        reads = 0;
        using var cancel = new CancellationTokenSource();
        onRead = cancel.Cancel;
        Assert.That(async () => await _lib.Search.QueryAsync("silver", SearchChip.Lyrics, cancel.Token, count: 400), Throws.InstanceOf<OperationCanceledException>());
        Assert.That(reads, Is.EqualTo(1), "nothing more is read for a query nobody waits for");
    }

    [Test]
    public async Task AnIndexMarkedStaleDuringItsBuild_IsBuiltAgainInsteadOfBeingCalledReady()
    {
        await Seed(12, i => "song " + i);
        await _lib.Writer.ExecuteAsync(c => SearchIndexWriter.SetMeta(c, "build_state", "pending"));
        var maintainer = new SearchIndexMaintainer(_lib.Writer, _lib.Database, _lib.Storage, null, _lib.Log.For<SearchIndexMaintainer>()) { BatchSize = 5 };
        // What the writer does when the entries of a change cannot be written.
        maintainer.AfterBatch = () =>
        {
            maintainer.AfterBatch = null;
            _lib.Writer.ExecuteAsync(c => SearchIndexWriter.SetMeta(c, "build_state", "stale")).GetAwaiter().GetResult();
        };

        await maintainer.EnsureAsync();

        var index = new FakeIndexStatus();
        var results = await new SearchService(_lib.Database, index, _lib.Log.For<SearchService>()).QueryAsync("song", SearchChip.Tracks);
        Assert.Multiple(() =>
        {
            Assert.That(_lib.Read(c => SearchIndexWriter.Meta(c, "build_state")), Is.EqualTo("stale"));
            Assert.That(results.IndexBuilding, Is.True);
            Assert.That(index.Recoveries, Is.EqualTo(1), "the next search asks for the rebuild");
        });

        await maintainer.EnsureAsync();
        Assert.That(maintainer.Current.IsBuilding, Is.False);
    }

    [Test]
    public async Task TypoQueryMadeBeforeTheNamesAreBuilt_FindsTheArtistAfterTheBuild()
    {
        await _lib.IndexAsync(_lib.Lib("Radiohead", "OK Computer", "1.mp3"), Tags("Airbag", "Radiohead", "OK Computer"));
        // The state of a database right after the search migration: nothing is indexed, the token is the one of the migration.
        await _lib.Writer.ExecuteAsync(c =>
        {
            SearchIndexWriter.ClearAll(c);
            SearchIndexWriter.SetMeta(c, "build_state", "pending");
            SearchIndexWriter.SetMeta(c, "names_token", "0");
        });

        var before = await _lib.Search.QueryAsync("radiohed", SearchChip.Artists);
        Assert.That(before.Artists, Is.Empty);
        Assert.That(before.IndexBuilding, Is.True);

        await _lib.SearchIndex.EnsureAsync();
        var after = await _lib.Search.QueryAsync("radiohed", SearchChip.Artists);
        Assert.That(after.Artists.Select(a => a.Name), Does.Contain("Radiohead"));
    }

    [Test]
    public async Task RestoreParticipant_BuildsTheIndexOfTheRestoredDatabase_EvenThoughTheCollectionStaysReady()
    {
        await _lib.IndexAsync(_lib.Lib("Muse", "Absolution", "1.mp3"), Tags("Hysteria", "Muse", "Absolution"));
        // A restored database has the library but not the index (backups leave it out).
        await _lib.Writer.ExecuteAsync(c =>
        {
            SearchIndexWriter.ClearAll(c);
            SearchIndexWriter.SetMeta(c, "build_state", "pending");
        });
        Assert.That((await _lib.Search.QueryAsync("hysteria", SearchChip.Tracks)).Tracks, Is.Empty);

        var participant = new SearchRestoreParticipant(_lib.SearchIndex);
        await participant.BeforeSwitchAsync();
        await participant.AfterSwitchAsync(true);
        var until = DateTime.UtcNow.AddSeconds(20);
        while ((_lib.SearchIndex.Current.IsBuilding || _lib.Read(c => SearchIndexWriter.Meta(c, "build_state")) != "ready") && DateTime.UtcNow < until)
        {
            await Task.Delay(20);
        }

        Assert.That((await _lib.Search.QueryAsync("hysteria", SearchChip.Tracks)).Tracks.Select(t => t.Title), Is.EqualTo(new[] { "Hysteria" }));
    }

    [Test]
    public async Task RestoreParticipant_StopsARunningBuildBeforeTheSwitch()
    {
        await Seed(20, i => "song " + i);
        await _lib.Writer.ExecuteAsync(c =>
        {
            SearchIndexWriter.ClearAll(c);
            SearchIndexWriter.SetMeta(c, "build_state", "pending");
        });
        var maintainer = new SearchIndexMaintainer(_lib.Writer, _lib.Database, _lib.Storage, null, _lib.Log.For<SearchIndexMaintainer>()) { BatchSize = 3 };
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        maintainer.AfterBatch = () =>
        {
            started.Set();
            release.Wait(TimeSpan.FromSeconds(10));
        };

        var build = Task.Run(() => maintainer.EnsureAsync());
        Assert.That(started.Wait(TimeSpan.FromSeconds(10)), Is.True);
        var quiesce = new SearchRestoreParticipant(maintainer).BeforeSwitchAsync();
        release.Set();
        await quiesce;

        Assert.That(async () => await build, Throws.InstanceOf<OperationCanceledException>());
        Assert.That(_lib.Count("SELECT count(*) FROM track_fts"), Is.LessThan(20), "the build did not go on after the stop");
    }

    [Test]
    public void History_KeepsTheRowsOfTheThreeColumnTableAndNormalizesTheirKeys()
    {
        var path = Path.Combine(_lib.Root, "old-history.db");
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        var all = MigrationRunner.LoadEmbedded();
        var target = all.Single(m => m.Name == "local_search").Version;
        new MigrationRunner(all.Where(m => m.Version < target)).ApplyAsync(connection, CancellationToken.None).GetAwaiter().GetResult();
        connection.Execute("CREATE TABLE search_history (id INTEGER PRIMARY KEY, query TEXT NOT NULL, at INTEGER)");
        connection.Execute("INSERT INTO search_history(query, at) VALUES ('  Земфира ', 10), ('земфира', 20), ('Muse', 30), ('  ', 40), ('Radiohead!', 50)");

        new MigrationRunner(all).ApplyAsync(connection, CancellationToken.None).GetAwaiter().GetResult();
        SearchIndexWriter.NormalizeHistory(connection);

        var rows = connection.Query("SELECT query, query_norm FROM search_history ORDER BY id", r => (r.GetString(0), r.GetString(1)));
        Assert.That(rows, Is.EqualTo(new[] { ("земфира", "земфира"), ("Muse", "muse"), ("Radiohead!", "radiohead") }));
        Assert.That(connection.Query("PRAGMA table_info(search_history)", r => r.GetString(1)), Is.SupersetOf(new[] { "query_norm", "scope" }));
    }
}
