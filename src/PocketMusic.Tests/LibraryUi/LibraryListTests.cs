using PocketMusic.Core.Recommendations.Endless;
using System.Diagnostics;
using Microsoft.Data.Sqlite;
using PocketMusic.Core.DataSafety;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.Text;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.LibraryUi;

internal static class UiCollection
{
    internal static Task Seed(TempLibrary lib, int tracks = 24, int albums = 3) => lib.Writer.ExecuteAsync(c =>
    {
        c.Execute("""
            INSERT INTO artist(id,name,name_norm,sort_name) VALUES(1,'Земфира','земфира','0земфира'),(2,'Pearl Jam','pearl jam','1pearl jam');
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<@albums)
            INSERT INTO release(id,title,title_norm,album_artist_id,date,created_at)
            SELECT i,'Album '||i,'album '||i,1+(i%2),printf('%04d',2000+i),i FROM n;
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<@tracks)
            INSERT INTO recording(id,title,duration_ms) SELECT i,printf('Song %06d',i),60000+i FROM n;
            INSERT INTO track(id,recording_id,release_id,title_norm,disc_no,track_no,added_at)
            SELECT id,id,1+(id-1)%@albums,lower(title),1+id%2,id,id FROM recording;
            INSERT INTO recording_artist(recording_id,artist_id) SELECT id,1+id%2 FROM recording;
            INSERT INTO file(id,path,size,mtime,container,codec,bitrate,duration_ms,tags_read_at)
            SELECT id,@root||'/Artist/Album '||release_id||'/'||title_norm||'.mp3',10,1,'mp3',
               CASE id%3 WHEN 0 THEN 'flac' WHEN 1 THEN 'opus' ELSE 'mp3' END,320,60000+id,1 FROM track;
            INSERT INTO track_file(track_id,file_id,is_primary) SELECT id,id,1 FROM track;
            """, ("@tracks", tracks), ("@albums", albums), ("@root", lib.LibraryRoot));
    });
}

public sealed class LibraryListTests
{
    private TempLibrary lib = null!;
    private LibraryCatalogue catalog = null!;

    [SetUp]
    public async Task SetUp()
    {
        lib = await TempLibrary.CreateAsync();
        catalog = new(lib.Database);
    }

    [TearDown]
    public async Task TearDown() => await lib.DisposeAsync();

    [Test]
    public async Task VersionOneUpgradesWithIndexedSortAndOpenBackupTables()
    {
        var path = Path.Combine(lib.Root, "old.db");
        File.Copy(Path.Combine(TestContext.CurrentContext.TestDirectory, "Fixtures", "db", "library-v1.db"), path);
        using var c = new LibraryDatabase(path).OpenConnection();
        await new MigrationRunner().ApplyAsync(c, default);
        foreach (var table in new[] { "playlist", "playlist_item", "pin", "ui_list_state" })
        {
            Assert.That(TableClasses.ListTables(c), Does.Contain(table));
            Assert.That(TableClasses.Classify(table), Is.EqualTo(TableClass.Open));
        }
        var plan = c.Query("EXPLAIN QUERY PLAN SELECT id FROM track ORDER BY sort_key,id", r => r.GetString(3));
        Assert.That(string.Join(" ", plan), Does.Contain("ix_track_sort"));
        Assert.That(c.Scalar<int>("SELECT count(*) FROM track"), Is.EqualTo(6));
    }

    [Test]
    public async Task GeneratedKeysMatchFiveHundredNormalizedNames()
    {
        await UiCollection.Seed(lib, 500, 500);
        string[] stems = ["Ёлка", "Земфира", "The Beatles", "Muse", "5'nizza", "A Tribe", "An Apple",
            "…¡¿•Звук", "🎵Muse", "№ Band", "ªbc", "µtone", "ºrb", "¡Été", "Ґанок"];
        string[] prefixes = ["¡¿", "№ ", "…", "•", "🎶", "-", "¿…", "(", "♪", "the ", "a ", "an ", ""];
        const string initials = "абвгдежзийклмнопрстуфхцчшщъыьэюяabcdefghijklmnopqrstuvwxyz0123456789ієґéµºª";
        var names = Enumerable.Range(0, 500).Select(i => i < stems.Length ? stems[i]
            : $"{prefixes[i % prefixes.Length]}{initials[i % initials.Length]} {stems[i % stems.Length]} {i}").ToArray();
        await lib.Writer.ExecuteAsync(c =>
        {
            for (int i = 0; i < names.Length; i++)
            {
                var norm = NameNormalizer.Normalize(names[i]);
                c.Execute("""
                    INSERT INTO playlist(id,name,name_norm) VALUES(@id,@name,@norm);
                    UPDATE track SET title_norm=@norm WHERE id=@id;
                    UPDATE release SET title_norm=@norm WHERE id=@id;
                    """, ("@id", i + 1), ("@name", names[i]), ("@norm", norm));
            }
        });
        foreach (var table in new[] { "playlist", "release", "track" })
        {
            var keys = lib.Read(c => c.Query($"SELECT sort_key FROM {table} ORDER BY id", r => r.GetString(0)));
            Assert.That(keys, Is.EqualTo(names.Select(SortName.Compute)), table);
        }
        Assert.That(names.Take(5).OrderBy(SortName.Compute, StringComparer.Ordinal),
            Is.EqualTo(new[] { "Ёлка", "Земфира", "The Beatles", "Muse", "5'nizza" }));
    }

    [Test]
    public async Task AnAlbumNumbersItsTracksFromOne_AndTheOnesWithoutANumberGoOnAfterTheRest()
    {
        await UiCollection.Seed(lib, 12, 3);
        await lib.Writer.ExecuteAsync(c => c.Execute("""
            UPDATE track SET disc_no=NULL, track_no=NULL WHERE release_id=1;
            UPDATE track SET disc_no=1, track_no=CASE id WHEN 2 THEN 7 WHEN 5 THEN 3 WHEN 8 THEN 0 END WHERE release_id=2;
            UPDATE track SET disc_no=NULL WHERE id=11;
            UPDATE track SET hidden_at=1 WHERE id=1;
            """));
        async Task<List<(long, int, int)>> Read(long album, string query = "") =>
            (await new LibraryListSource(lib.Database, new(Section.Tracks, new(ListSort.Position), query, Album: album)).GetPageAsync(0))
                .Select(row => (row.Id, row.Disc, row.Number)).ToList();

        Assert.That(await Read(1), Is.EqualTo(new[] { (4L, 1, 1), (7L, 1, 2), (10L, 1, 3) }), "no track has a number");
        Assert.That(await Read(2), Is.EqualTo(new[] { (5L, 1, 3), (2L, 1, 7), (8L, 1, 8), (11L, 1, 9) }));
        var ids = await new LibraryListSource(lib.Database, new(Section.Tracks, new(ListSort.Position), Album: 2)).IdsAsync();
        Assert.That(ids, Is.EqualTo(new[] { 5L, 2L, 8L, 11L }), "the album plays in the order it is shown");
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task AlbumExpansionMatchesTheIndividualListsInTheirFirstOrder(bool playable)
    {
        await UiCollection.Seed(lib);
        await lib.Writer.ExecuteAsync(c => c.Execute("""
            UPDATE track SET track_no=NULL,disc_no=NULL WHERE id IN (2,4,10,14);
            UPDATE track SET track_no=0 WHERE id=5;
            UPDATE track SET hidden_at=1 WHERE id=11;
            DELETE FROM track_file WHERE track_id=7;
            UPDATE release SET hidden_at=1 WHERE id=3;
            """));
        long[] albums = [2, 1, 3, 1, 2];
        var expected = new List<long>();
        foreach (var album in albums)
            expected.AddRange(await catalog.List(new(Section.Tracks, new(ListSort.Position), Album: album)).IdsAsync(playable));
        Assert.That(await catalog.TrackIdsForAlbumsAsync(albums, playable), Is.EqualTo(expected.Distinct()));
    }

    [Test]
    public async Task HiddenTracksOfAnAlbumAreAListOfTheirOwn_AndTheAlbumIsReadAlsoWithoutVisibleOnes()
    {
        await UiCollection.Seed(lib, 12, 3);
        var visible = new ListSpec(Section.Tracks, new(ListSort.Position), Album: 1);
        var hidden = visible with { Hidden = true };
        var album = new ListSpec(Section.Albums, new(ListSort.Name), Album: 1);
        Assert.That(await catalog.List(hidden).CountAsync(), Is.Zero);

        await lib.Commands.HideTracksAsync([4, 7]);
        await lib.Commands.TrashTracksAsync([10]);
        var rows = await catalog.List(hidden).GetPageAsync(0);
        Assert.That(rows.Select(row => (row.Id, row.Status, row.Disc, row.Number)), Is.EqualTo(new[] { (4L, "hidden", 1, 4), (7L, "hidden", 2, 7) }));
        Assert.That(await catalog.List(visible).IdsAsync(), Is.EqualTo(new[] { 1L }));
        var card = (await catalog.List(album).GetPageAsync(0)).Single();
        Assert.That((card.Tracks, card.Status), Is.EqualTo((1, "visible")), "the card counts what is shown");
        Assert.That((await catalog.AlbumFactsAsync(1)).Discs, Is.EqualTo(2));

        await lib.Commands.HideTracksAsync([1]);
        Assert.That(await catalog.List(album).GetPageAsync(0), Is.Empty, "the album leaves the library with its last visible track");
        Assert.That((await catalog.List(album with { Hidden = true }).GetPageAsync(0)).Single().Status, Is.EqualTo("hidden"));
        await lib.Commands.TrashTracksAsync([1, 4, 7]);
        Assert.That(await catalog.List(album with { Hidden = true }).GetPageAsync(0), Is.Empty);
        await lib.Commands.HideReleaseAsync(2);
        Assert.That(await catalog.List(hidden with { Album = 2 }).CountAsync(), Is.EqualTo(4), "the tracks of an album hidden as a whole");
    }

    [Test]
    public async Task AnAlbumWithOneTrackOrWithGapsInItsNumbersIsPartial()
    {
        await UiCollection.Seed(lib, 12, 3);
        async Task<bool> With(string sql)
        {
            await lib.Writer.ExecuteAsync(c => c.Execute(sql));
            return (await catalog.AlbumFactsAsync(1)).Partial;
        }

        Assert.That(await With("UPDATE track SET disc_no=1, track_no=(id+2)/3 WHERE release_id=1"), Is.False, "1, 2, 3, 4");
        Assert.That(await With("UPDATE track SET track_no=5 WHERE id=10"), Is.True, "there is no 4");
        Assert.That(await With("UPDATE track SET track_no=100+(id+2)/3 WHERE release_id=1"), Is.False, "101 is the first track of the first disc");
        Assert.That(await With("UPDATE track SET track_no=NULL WHERE release_id=1"), Is.False, "nothing is known");
        await lib.Commands.TrashTracksAsync([4, 7, 10]);
        Assert.That((await catalog.AlbumFactsAsync(1)).Partial, Is.True, "one track");
    }

    [Test]
    public async Task TheRadioOfAPlaylistDoesNotStartFromItsHiddenTracks()
    {
        await UiCollection.Seed(lib, 4, 1);
        var playlist = await new PlaylistService(lib.Writer, lib.Time).CreateAsync("Дорога", [1, 2, 3]);
        await lib.Commands.HideTracksAsync([2]);
        var seed = lib.Read(c => SeedTracks.Read(c, new RadioSeed(RadioSeedKind.Playlist, playlist)));
        Assert.That(seed.TrackIds, Is.EquivalentTo(new[] { 1L, 3L }));
    }

    [Test]
    public async Task StatePersistsIndependentlyAndFiltersCountGroups()
    {
        var states = new ListStateStore(lib.Writer);
        var filters = new FilterSet(["flac", "opus"], WithLyrics: true);
        Assert.That(filters.Count, Is.EqualTo(2));
        foreach (var section in Enum.GetValues<Section>())
        {
            var fallback = SortCatalog.Default(section);
            Assert.That(await states.ReadAsync("library." + section, fallback), Is.EqualTo(fallback));
        }
        var state = new ListState(ListSort.Year, true, false, filters);
        await states.SaveAsync("library.albums", state);
        var read = await new ListStateStore(lib.Writer).ReadAsync("library.albums", new(ListSort.Name));
        Assert.That(read.Sort, Is.EqualTo(ListSort.Year));
        Assert.That(read.Active.Formats, Is.EqualTo(filters.Formats));
        Assert.That(read.Active.WithLyrics, Is.True);
        Assert.That(await states.ReadAsync("library.tracks", new(ListSort.Name)), Is.EqualTo(new ListState(ListSort.Name)));
        Assert.That(SortCatalog.Default(Section.Albums), Is.EqualTo(new ListState(ListSort.Added, true, true)));
        Assert.That(SortCatalog.Default(Section.Playlists).Sort, Is.EqualTo(ListSort.Modified));
        Assert.That(SortCatalog.Options(Section.Tracks), Has.Length.EqualTo(9));
    }

    [Test]
    public async Task EverySortPagesAndListeningNullsFollowPlayedTracksInBothDirections()
    {
        await UiCollection.Seed(lib);
        await lib.Writer.ExecuteAsync(c => c.Execute("INSERT INTO listen_stats VALUES(3,2,20),(6,4,50)"));
        foreach (var section in new[] { Section.Tracks, Section.Albums, Section.Artists, Section.Playlists })
            foreach (var sort in SortCatalog.Options(section))
            {
                var list = catalog.List(new(section, new(sort)));
                Assert.That(await list.GetPageAsync(0), Has.Count.EqualTo(await list.CountAsync()), section + " " + sort);
            }
        foreach (var desc in new[] { false, true })
        {
            var ids = await catalog.List(new(Section.Tracks, new(ListSort.LastPlayed, desc))).IdsAsync();
            Assert.That(ids.Take(2), Is.EqualTo(desc ? new[] { 6, 3 } : new[] { 3, 6 }));
            Assert.That(ids.Skip(2), Is.Ordered);
        }
    }

    [Test]
    public async Task FiltersAndInputVariantsCombineWithOrderAndTotals()
    {
        await UiCollection.Seed(lib);
        await lib.Writer.ExecuteAsync(c => c.Execute("""
            INSERT INTO lyrics(recording_id,plain,source,fetched_at,outcome) VALUES(4,'line','tag',1,'plain'),(3,'line','tag',1,'plain'),(2,'line','tag',1,'plain');
            INSERT INTO feedback(target_type,target_id,kind,created_at_utc,surface) VALUES('recording',3,'like',20,'tracks');
            """));
        var filtered = new ListSpec(Section.Tracks, new(ListSort.Duration, true, Filters: new(["flac", "opus"], WithLyrics: true)));
        Assert.That(await catalog.List(filtered).IdsAsync(), Is.EqualTo(new[] { 4, 3 }));
        Assert.That((await catalog.List(filtered).TotalsAsync()).Duration, Is.EqualTo(120007));
        Assert.That(await catalog.List(filtered with { Query = "zemfira" }).CountAsync(), Is.Positive);
        Assert.That(await catalog.List(filtered with { Query = "Зуфкд Огь" }).CountAsync(), Is.Positive);
        Assert.That(await catalog.List(filtered with { Query = "no match" }).CountAsync(), Is.Zero);
        Assert.That(await catalog.List(filtered with { State = new(ListSort.Name, Filters: new(OnlyFavorite: true)) }).IdsAsync(), Is.EqualTo(new[] { 3 }));
        Assert.That(await catalog.FormatsAsync(), Is.EquivalentTo(new[] { "flac", "opus", "mp3" }));
        Assert.That(new ListTotals(1240, (long)TimeSpan.FromMinutes(4570).TotalMilliseconds).Format(Section.Tracks),
            Is.EqualTo("1 240 треков · 3 сут 4 ч"));
    }

    [Test]
    public async Task LargeLibraryPagesBucketsSearchAndAnchor()
    {
        await UiCollection.Seed(lib, 20000, 1000);
        var spec = new ListSpec(Section.Tracks, new(ListSort.Name));
        var list = catalog.List(spec);
        Assert.That(await list.GetPageAsync(10000),Has.Count.EqualTo(200));
        Assert.That(await list.BucketsAsync(),Is.EqualTo(new Dictionary<string,int>{{"S",0}}));
        Assert.That(await catalog.List(spec with { Query="Song 019999" }).CountAsync(),Is.EqualTo(1));
        var rows = await list.GetPageAsync(10000);
        Assert.That(await list.GetPageAsync(10000), Is.SameAs(rows));
        Assert.That(await list.IndexOfAsync(rows[0].Id), Is.EqualTo(10000));
        await lib.Writer.ExecuteAsync(c => c.Execute("""
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<300)
            INSERT INTO track(recording_id,release_id,title_norm,added_at) SELECT 1,1,'ария',1 FROM n
            """));
        Assert.That(await catalog.List(spec).IndexOfAsync(rows[0].Id), Is.EqualTo(10300));
        Assert.That(await catalog.List(new(Section.Albums, new(ListSort.Name))).CountAsync(), Is.EqualTo(1000));
    }

    [Test, Category("Perf"), Explicit("Measure the design budgets on an idle host.")]
    public async Task LargeLibraryQueryBudgets()
    {
        await UiCollection.Seed(lib, 20000, 1000);
        var spec = new ListSpec(Section.Tracks, new(ListSort.Name));
        async Task Budget(int milliseconds, string operation, Func<Task> read)
        {
            // Use fresh list instances and the best of three samples to avoid charging scheduler pauses.
            var best = TimeSpan.MaxValue;
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var watch = Stopwatch.StartNew();
                await read();
                if (watch.Elapsed < best) best = watch.Elapsed;
            }
            TestContext.Out.WriteLine($"{operation}: {best.TotalMilliseconds:F1} ms");
            Assert.That(best.TotalMilliseconds, Is.LessThanOrEqualTo(milliseconds), operation);
        }
        await Budget(20, "Page at 10,000", async () => Assert.That(await catalog.List(spec).GetPageAsync(10000), Has.Count.EqualTo(200)));
        await Budget(30, "Buckets", async () => Assert.That(await catalog.List(spec).BucketsAsync(), Is.EqualTo(new Dictionary<string, int> { { "S", 0 } })));
        await Budget(50, "Search", async () => Assert.That(await catalog.List(spec with { Query = "Song 019999" }).CountAsync(), Is.EqualTo(1)));
    }

    [Test]
    public async Task FoldersHaveImmediateChildrenAndRecursivePlaybackInPathOrder()
    {
        await UiCollection.Seed(lib);
        var root = (await catalog.List(new(Section.Folders, new(ListSort.Name), Folder: lib.LibraryRoot)).GetPageAsync(0)).Single();
        Assert.That(root.Title, Is.EqualTo("Artist"));
        Assert.That(root.Tracks, Is.EqualTo(24));
        var albums = await catalog.List(new(Section.Folders, new(ListSort.Name), Folder: root.Path)).GetPageAsync(0);
        Assert.That(albums, Has.Count.EqualTo(3));
        var spec = new ListSpec(Section.Tracks, new(ListSort.Path), Folder: root.Path);
        Assert.That(await catalog.List(spec).IdsAsync(), Is.Empty);
        var rows = await catalog.List(spec with { Recursive = true }).GetPageAsync(0);
        Assert.That(rows.Select(r => r.Path), Is.Ordered.Using<string?>(StringComparer.Ordinal));
        Assert.That(rows.Count, Is.EqualTo(24));
    }

    [Test]
    public async Task MissingAlbumsOccupyOverviewPlacesAndAlbumSectionRemainsUnbounded()
    {
        await UiCollection.Seed(lib, 60, 60);
        await lib.Writer.ExecuteAsync(c => c.Execute("UPDATE file SET publish_state='missing' WHERE id=60"));
        var albums = new ListSpec(Section.Albums, SortCatalog.Default(Section.Albums));
        var preview = await catalog.List(albums with { Limit = 50 }).IdsAsync();
        Assert.That(preview, Has.Count.EqualTo(50));
        Assert.That(preview[0], Is.EqualTo(60));
        Assert.That(await catalog.List(albums).CountAsync(), Is.EqualTo(60));
    }

    [Test]
    public async Task SearchMatchesDifferentFieldsForEachWord()
    {
        await UiCollection.Seed(lib);
        var result = await catalog.List(new(Section.Tracks, new(ListSort.Name), "pearl 000005")).IdsAsync();
        Assert.That(result, Is.EqualTo(new[] { 5 }));
        Assert.That(await catalog.List(new(Section.Tracks, new(ListSort.Name), "000005 absent")).CountAsync(), Is.Zero);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task BucketsLocateFirstActualRowAcrossDisjointForeignLetters(bool descending)
    {
        string[] names = ["бета", "ґанок", "іскра", "a", "muse", "été", "5", "ария"];
        await UiCollection.Seed(lib, names.Length);
        await lib.Writer.ExecuteAsync(c =>
        {
            for (int i = 0; i < names.Length; i++)
                c.Execute("UPDATE track SET title_norm=@name WHERE id=@id", ("@name", names[i]), ("@id", i + 1));
        });
        var list = catalog.List(new(Section.Tracks, new(ListSort.Name, descending)));
        var ids = await list.IdsAsync();
        var expected = ids.Select((id, index) => (Initial: names[id - 1][0], Index: index))
            .GroupBy(row => row.Initial is >= 'а' and <= 'я' or >= 'a' and <= 'z'
                ? char.ToUpperInvariant(row.Initial).ToString() : "#")
            .ToDictionary(group => group.Key, group => group.First().Index);
        expected["#"] = ids.ToList().FindIndex(id => names[id - 1] == "5");
        Assert.That(await list.BucketsAsync(), Is.EqualTo(expected));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task TheSignOfTheLettersLeadsToTheNamesWithoutALetter(bool descending)
    {
        // A sign in front of a Latin letter puts a name before the "A"; digits and signs alone stand at the end.
        string[] names = ["эхо", "$ave", "(wrong)", "alpha", "zeta", "7 days", "99", "???"];
        await UiCollection.Seed(lib, names.Length);
        await lib.Writer.ExecuteAsync(c =>
        {
            for (var i = 0; i < names.Length; i++)
                c.Execute("UPDATE track SET title_norm=@name WHERE id=@id", ("@name", names[i]), ("@id", i + 1));
        });
        var list = catalog.List(new(Section.Tracks, new(ListSort.Name, descending)));

        var order = (await list.IdsAsync()).Select(id => names[id - 1]).ToList();
        var buckets = await list.BucketsAsync();

        string[] others = ["7 days", "99", "???"];
        Assert.Multiple(() =>
        {
            Assert.That(buckets["#"], Is.EqualTo(order.FindIndex(others.Contains)), string.Join(", ", order));
            Assert.That(buckets.Values, Is.Ordered, "The strip follows the list.");
            Assert.That(buckets.Keys.First(), Is.EqualTo(descending ? "#" : "Э"));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task LettersFollowTheSortStemEvenAfterAnArticleOrPunctuation(bool descending)
    {
        await UiCollection.Seed(lib, 5);
        await lib.Writer.ExecuteAsync(c => c.Execute("""
            UPDATE track SET title_norm=CASE id WHEN 1 THEN 'the beatles' WHEN 2 THEN 'a cat'
                WHEN 3 THEN '(wrong)' WHEN 4 THEN 'the tea' ELSE 'эхо' END
            """));
        var list = catalog.List(new(Section.Tracks, new(ListSort.Name, descending)));
        string[] letters = ["Э", "#", "B", "C", "T"];
        var buckets = await list.BucketsAsync();
        Assert.That(buckets.Keys, Is.EqualTo(descending ? letters.Reverse() : letters));
        Assert.That(buckets.Values, Is.EqualTo(Enumerable.Range(0, letters.Length)));
    }

    [Test]
    public async Task ArtistPlaybackPlacesUndatedEditionsLast()
    {
        await UiCollection.Seed(lib);
        await lib.Writer.ExecuteAsync(c => c.Execute("UPDATE release SET date=NULL WHERE id=2"));
        var rows = await catalog.List(new(Section.Tracks, new(ListSort.Position), Artist: 2)).GetPageAsync(0);
        Assert.That(rows.Select(r => r.ReleaseId).Distinct(), Is.EqualTo(new[] { 1, 3, 2 }));
    }

    [Test]
    public async Task ArtistPicksUseLatestReleaseThenLikesAndPlayCounts()
    {
        await UiCollection.Seed(lib);
        var initial = await catalog.ArtistPicksAsync(1);
        Assert.That(initial, Is.Not.Empty);
        Assert.That(initial.All(id => (id - 1) % 3 == 2), Is.True);
        await lib.Writer.ExecuteAsync(c => c.Execute("""
            INSERT INTO listen_stats VALUES(2,8,1),(4,7,2),(6,6,3),(8,5,4),(10,4,5),(12,3,6);
            """));
        Assert.That(await catalog.ArtistPicksAsync(1), Is.EqualTo(new[] { 2, 4, 6, 8, 10 }));
        await lib.Writer.ExecuteAsync(c => c.Execute("""
            INSERT INTO feedback(target_type,target_id,kind,created_at_utc,surface)
            VALUES('recording',12,'like',1,'tracks'),('recording',14,'like',2,'tracks')
            """));
        Assert.That(await catalog.ArtistPicksAsync(1), Is.EqualTo(new[] { 14, 12, 2, 4, 6 }));
    }
}
