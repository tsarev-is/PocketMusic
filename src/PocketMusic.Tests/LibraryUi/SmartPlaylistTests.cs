using System.Diagnostics;
using PocketMusic.Core.DataSafety;
using PocketMusic.Core.DataSafety.Restore;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.SmartPlaylists;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Tests.DataSafety;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests.LibraryUi;

public sealed class SmartPlaylistTests
{
    private TempLibrary lib = null!;
    private PlaylistService playlists = null!;
    private SmartPlaylistService smart = null!;
    private PlayEventRepository journal = null!;
    private MemoryFavorites favorites = null!;

    [SetUp]
    public async Task SetUp()
    {
        lib = await TempLibrary.CreateAsync();
        playlists = new(lib.Writer, lib.Time);
        journal = new(lib.Writer);
        favorites = new();
        smart = new(lib.Writer, lib.Time, playlists, lib.Events, favorites, journal);
    }

    [TearDown]
    public async Task TearDown()
    {
        smart.Dispose();
        await lib.DisposeAsync();
    }

    private LibraryListSource List(long id) => new(lib.Database,
        new(Section.Tracks, new(ListSort.Position), Playlist: id), lib.Time);

    private List<long> Select(SmartRules rules) => lib.Read(c =>
    {
        var selection = SmartRuleCompiler.Compile(c, rules, lib.Time);
        return c.Query(selection.Sql, r => r.GetInt64(0), selection.Parameters);
    });

    [Test]
    public async Task UpgradePreservesOrdinaryPlaylistsAndClassifiesFolders()
    {
        var db = new LibraryDatabase(Path.Combine(lib.Root, "prior.db"));
        using var c = db.OpenConnection();
        await new MigrationRunner(MigrationRunner.LoadEmbedded().TakeWhile(m => m.Name != "smart_playlists")).ApplyAsync(c, default);
        c.Execute("INSERT INTO playlist(name) VALUES('Road')");
        var runner = new MigrationRunner();
        await runner.ApplyAsync(c, default);
        Assert.That(MigrationRunner.GetVersion(c), Is.EqualTo(runner.LatestVersion));
        Assert.That(c.Scalar<string>("SELECT name FROM playlist WHERE folder_id IS NULL AND rules_json IS NULL"), Is.EqualTo("Road"));
        Assert.That(TableClasses.FindUnclassified(c), Is.Empty);
        Assert.That(TableClasses.Classify("playlist_folder"), Is.EqualTo(TableClass.Open));
    }

    [Test]
    public async Task RestoreReevaluatesTheRulesWithOnlyTheRestoredData()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var library = fixture.Data.Library;
        var lists = new PlaylistService(library.Writer, library.Time);
        var service = new SmartPlaylistService(library.Writer, library.Time, lists, library.Events, favorites);
        var id = await service.SaveAsync("First", new("all", [new("last_played", "never")], new()));
        await lists.SetFolderAsync(id, await lists.CreateFolderAsync("Road"));
        Assert.That((await lists.FolderTracksAsync(1)).Count, Is.EqualTo(2));
        await fixture.Service.RunNowAsync();
        var rig = RestoreRig.For(fixture);
        var build = await rig.Builder.BuildAsync(rig.Latest(), null, includeHistory: false);
        Assert.That(build.Status, Is.EqualTo(RestoreStatus.Ready));
        var db = new LibraryDatabase(rig.RestoreDb);
        using var c = db.OpenConnection();
        Assert.That(c.Scalar<string>("SELECT f.name FROM playlist_folder f JOIN playlist p ON f.id=p.folder_id WHERE p.kind='smart'"), Is.EqualTo("Road"));
        Assert.That(c.Scalar<int>("SELECT count(*) FROM playlist_item WHERE playlist_id=@id", ("@id", id)), Is.Zero);
        Assert.That(await new LibraryCatalogue(db).List(new(Section.Tracks, new(ListSort.Position), Playlist: id)).CountAsync(), Is.EqualTo(3));
    }

    [Test]
    public async Task FieldsComparisonsAndOrderUseTheSameProjection()
    {
        await UiCollection.Seed(lib, 3);
        var manual = await playlists.CreateAsync("List", [2]);
        await lib.Writer.ExecuteAsync(c => c.Execute("""
            UPDATE release SET date='1990-03-01' WHERE id=1;
            UPDATE release SET date='1999' WHERE id=2;
            INSERT INTO feedback(target_type,target_id,kind,created_at_utc,surface)
            VALUES('recording',1,'like',0,'tracks'),('recording',3,'like',0,'tracks');
            INSERT INTO track_genre VALUES(1,'Рок'),(1,'Pop'),(3,'Rock');
            UPDATE track SET added_at=@now WHERE id=1;
            UPDATE file SET size=450000, bitrate=192 WHERE id<>2;
            UPDATE file SET size=450000 WHERE id=2;
            INSERT INTO listen_stats VALUES(1,3,@now),(2,1,1);
            """, ("@now", lib.Time.GetUtcNow().ToUnixTimeMilliseconds())));
        void Check(SmartRule rule, params long[] expected) =>
            Assert.That(Select(new("all", [rule], new())), Is.EqualTo(expected), rule.ToString());

        var loved = new SmartRule("favorite", "is_true");
        var years = SmartRule.Number("year", "between", 1990, 1999);
        Check(years, 1, 2);
        Check(loved, 1, 3);
        Check(new("favorite", "is_false"), 2);
        Check(SmartRule.Text("genre", "is", "рок"), 1);
        Check(SmartRule.Text("genre", "is_not", "рок"), 3, 2);
        Check(SmartRule.Text("artist", "contains", "ЗЕМ"), 2);
        Check(SmartRule.Text("artist", "is", "Pearl Jam"), 1, 3);
        Check(SmartRule.Text("album", "is_not", "Album 1"), 3, 2);
        Check(SmartRule.Text("album", "contains", "bum 3"), 3);
        Check(SmartRule.Text("format", "is", "MP3"), 2);
        Check(SmartRule.Text("format", "is_not", "FLAC"), 1, 2);
        Check(SmartRule.Number("duration", "gte", 61));
        Check(SmartRule.Number("bitrate", "lte", 192), 1, 3);
        Check(SmartRule.Number("added", "within_days", 30), 1);
        Check(SmartRule.Number("added", "not_within_days", 30), 3, 2);
        Check(SmartRule.Number("plays", "between", 0, 1), 3, 2);
        Check(SmartRule.Number("last_played", "within_days", 1), 1);
        Check(SmartRule.Number("last_played", "not_within_days", 1), 3, 2);
        Check(new("last_played", "never"), 3);
        Check(SmartRule.Number("playlist", "is", manual), 2);
        Check(SmartRule.Number("playlist", "is_not", manual), 1, 3);
        Check(SmartRule.Number("bpm", "gte", 120));
        Assert.That(await smart.TempoPercentAsync(), Is.Null);
        Assert.That(Select(new("all", [years, loved], new())), Is.EqualTo(new[] { 1 }));
        Assert.That(Select(new("any", [years, loved], new())), Is.EqualTo(new[] { 1, 3, 2 }));
        void Order(SmartLimit limit, params int[] expected) =>
            Assert.That(Select(new("any", [years, loved], limit)), Is.EqualTo(expected));
        Order(new("tracks", 2, "most_played"), 1, 2);
        Order(new("tracks", 2, "least_recent_played"), 3, 2);
        Order(new("tracks", 5, "least_recent_played"), 3, 2, 1);
        Order(new("minutes", 2, "least_played"), 3);
        Order(new("mb", 1, "least_recent_played"), 3, 2);
        Order(new("none", 0, "least_played"), 3, 2, 1);
        var id = await smart.SaveAsync("L", new("all", [years, loved], new()));
        Assert.That(await List(id).IdsAsync(true), Is.EqualTo(new[] { 1 }));
        Assert.That((await playlists.ItemsAsync(id)).Select(i => i.Track), Is.EqualTo(new[] { 1 }));
        Assert.That((await List(id).GetPageAsync(0)).Single().Title, Is.EqualTo("Song 000001"));
        Assert.ThrowsAsync<ArgumentException>(() => smart.SaveAsync("Cycle", new("all", [SmartRule.Number("playlist", "is_not", id)], new())));
        Assert.ThrowsAsync<InvalidOperationException>(() => playlists.AddAsync(id, [2]));
        Assert.That(await new LibraryCatalogue(lib.Database).List(new(Section.Playlists, new(ListSort.Name), EditablePlaylists: true)).IdsAsync(), Is.EqualTo(new[] { manual }));
    }

    [Test]
    public void UnknownVersionsAndInvalidValuesAreRejected()
    {
        var valid = new SmartRules("all", [SmartRule.Number("plays", "gte", 0)], new()).ToJson();
        Assert.That(SmartRules.Parse(valid)?.ToJson(), Is.EqualTo(valid));
        foreach (var invalid in new[] { "{}", "bad", valid.Replace("\"version\":1", "\"version\":2"),
            valid.Replace("gte", "never"), valid.Replace("plays", "unknown"), valid.Replace("gte", "between"),
            valid.Replace("recently_added", "other"), valid.Replace("\"value\":0", "\"value\":-1") })
            Assert.That(SmartRules.Parse(invalid), Is.Null, invalid);
    }

    [Test]
    public async Task AnyCannotBypassExclusions()
    {
        await UiCollection.Seed(lib, 8);
        await lib.Writer.ExecuteAsync(c => c.Execute("""
            UPDATE track SET hidden_at=42 WHERE id=1;
            UPDATE track SET state='trashed' WHERE id=3;
            UPDATE release SET hidden_at=42 WHERE id=2;
            INSERT INTO style(id,name,key) VALUES(1,'Rock','rock');
            INSERT INTO track_genre VALUES(7,'Rock');
            INSERT INTO feedback(target_type,target_id,kind,created_at_utc,surface)
            VALUES('recording',4,'never',0,'test'),('style',1,'never',0,'test');
            """));
        var rule = new SmartRules("any", [new("favorite", "is_false"), new("last_played", "never")], new());
        Assert.That(Select(rule), Is.EqualTo(new[] { 6 }));
        await lib.Writer.ExecuteAsync(c => c.Execute("INSERT INTO feedback(target_type,target_id,kind,created_at_utc,surface) VALUES('artist',1,'never',0,'test')"));
        Assert.That(Select(rule), Is.Empty);
    }

    [Test]
    public async Task SnapshotAndRefreshAfterCountedPlay()
    {
        await UiCollection.Seed(lib, 3);
        var id = await smart.SaveAsync("Fresh", new("all", [new("last_played", "never")], new()));
        var snapshot = await List(id).IdsAsync(true);
        var refreshes = 0;
        using var watch = smart.Watch(() => refreshes++);
        lib.Events.Raise(new([1], LibraryChangeKind.Added));
        lib.Time.Advance(TimeSpan.FromMilliseconds(1500));
        await favorites.AddAsync(1, "tracks");
        Assert.That(refreshes, Is.Zero);
        lib.Time.Advance(TimeSpan.FromMilliseconds(500));
        Assert.That(refreshes, Is.EqualTo(1));
        var entry = await journal.InsertOpenAsync(new(3, 3, "session", 1, 0, 60000, 0, "tracks", null, "user", EventRoute.Speaker, null, null));
        await lib.Writer.ExecuteAsync(c => c.Execute("UPDATE play_event SET excluded = 1 WHERE id = @id", ("@id", entry)));
        await journal.CloseAsync(entry, 50000, 49000, 49000, PlayEndReason.Stop);
        lib.Time.Advance(TimeSpan.FromSeconds(2));
        Assert.That(refreshes, Is.EqualTo(2));
        Assert.That(snapshot, Is.EqualTo(new[] { 3, 2, 1 }));
        Assert.That(await List(id).IdsAsync(true), Is.EqualTo(new[] { 2, 1 }));
        watch.Dispose();
        lib.Events.Raise(new([1], LibraryChangeKind.Added));
        lib.Time.Advance(TimeSpan.FromSeconds(3));
        Assert.That(refreshes, Is.EqualTo(2));
    }

    [Test]
    public async Task DailySelectionAndManualCopyHaveIndependentLifetimes()
    {
        await UiCollection.Seed(lib, 200);
        var rules = new SmartRules("all", [new("favorite", "is_false")], new("tracks", 50, "random"));
        var id = await smart.SaveAsync("Random", rules);
        var refreshed = 0;
        using var watch = smart.Watch(() => refreshed++);
        var first = await List(id).IdsAsync();
        Assert.That(first, Has.Count.EqualTo(50));
        Assert.That((await List(id).GetPageAsync(0)).Select(row => row.Id), Is.EqualTo(first));
        lib.Time.Advance(TimeSpan.FromHours(16) - TimeSpan.FromSeconds(1));
        Assert.That(await List(id).IdsAsync(), Is.EqualTo(first));
        Assert.That(refreshed, Is.Zero);
        lib.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.That(refreshed, Is.EqualTo(1));
        Assert.That(await List(id).IdsAsync(), Is.Not.EquivalentTo(first));
        var previous = await List(id).IdsAsync();
        await smart.SaveAsync("Random", rules with { Rules = [new("last_played", "never")] }, id);
        Assert.That(await List(id).IdsAsync(), Is.Not.EquivalentTo(previous));
        await smart.SaveAsync("Random", rules with { Limit = new("tracks", 40, "random") }, id);
        var saved = await List(id).IdsAsync();
        var copy = await smart.CopyAsync(id, "Copy");
        await smart.SaveAsync("Empty", new("all", [new("favorite", "is_true")], new()), id);
        Assert.That(await List(id).IdsAsync(), Is.Empty);
        Assert.That(saved, Has.Count.EqualTo(40));
        Assert.That(await List(copy).IdsAsync(), Is.EqualTo(saved));
        using var undo = await playlists.DeleteAsync(id, lib.Root);
        await undo.UndoAsync();
        Assert.That(await smart.ReadAsync(id), Is.Not.Null);
    }

    [TestCase("minutes")]
    [TestCase("mb")]
    public async Task RandomBudgetPreviewMatchesSavedTotalsAndPlayback(string kind)
    {
        await UiCollection.Seed(lib, 25);
        await lib.Writer.ExecuteAsync(c => c.Execute("""
            UPDATE recording SET duration_ms = 30000 * id;
            UPDATE file SET size = 500000 * id;
            """));
        var rules = new SmartRules("all", [new("favorite", "is_false")], new(kind, 25, "random"));
        var preview = await smart.PreviewAsync(rules);
        var id = await smart.SaveAsync("Random", rules);
        var list = List(id);
        Assert.That(await list.TotalsAsync(), Is.EqualTo(preview));
        Assert.That((await list.GetPageAsync(0)).Select(row => row.Id), Is.EqualTo(await list.IdsAsync()));
    }

    [Test]
    public async Task SearchDetailsAndContinueResolveDynamicMembership()
    {
        await UiCollection.Seed(lib, 3);
        var id = await smart.SaveAsync("Favourites", new("all", [new("favorite", "is_false")], new("tracks", 2)));
        var found = await lib.Search.QueryAsync("Favourites", Core.Search.SearchChip.Playlists);
        Assert.That(found.Playlists.Single(), Is.EqualTo(new Core.Search.SearchPlaylist(id, "Favourites", 2, null) { Smart = true }));
        Assert.That((await new DatabaseContinuePlaylistSource(lib.Database).GetPlaylistAsync(id))!.TrackIds, Is.EqualTo(new[] { 3, 2 }));
        Assert.That((await new ShellQueries(lib.Database).GetPlaylistsOfTrackAsync(2)).Single().Id, Is.EqualTo(id));
        Assert.That(await new ShellQueries(lib.Database).GetPlaylistsOfTrackAsync(1), Is.Empty);
    }

    [Test]
    public async Task ATempoRuleFollowsTheSoundAnalysis()
    {
        await using var rig = await Analysis.Sound.SoundRig.CreateAsync();
        using var service = new SmartPlaylistService(rig.Library.Writer, rig.Library.Time, new(rig.Library.Writer, rig.Library.Time), rig.Library.Events, favorites);
        for (var i = 1; i <= 2; i++) await rig.AddAsync(i, analyzed: true);
        rig.Answer = (path, _) => Analysis.Sound.SoundRig.Describe(path, path.EndsWith("1.mp3", StringComparison.Ordinal) ? 90 : 124);
        var id = await service.SaveAsync("Быстрое", new("all", [SmartRule.Number("bpm", "gte", 120)], new()));
        int Count() => rig.Library.Read(c => SmartPlaylistService.Count(c, id, rig.Library.Time, service));
        Assert.That(Count(), Is.Zero);
        Assert.That(await service.TempoPercentAsync(), Is.Null);

        await rig.Sound.RunAsync(default);

        Assert.That(Count(), Is.EqualTo(1), "the count kept for a minute is dropped");
        Assert.That(await service.TempoPercentAsync(), Is.EqualTo(100));
    }

    [Test]
    public async Task SharedCountsFollowEventsEvenWithoutAnOpenScreen()
    {
        await UiCollection.Seed(lib, 3);
        var id = await smart.SaveAsync("Tracks", new("all", [new("last_played", "never")], new()));
        var catalogue = new LibraryCatalogue(lib.Database, lib.Time, smart);
        var search = new Core.Search.SearchService(lib.Database, lib.SearchIndex, lib.Log.For<Core.Search.SearchService>(), lib.Time, smart);
        async Task<int> Count() => (await catalogue.List(new(Section.Playlists, new(ListSort.Name))).GetPageAsync(0)).Single().Tracks;
        Assert.That(await Count(), Is.EqualTo(3));
        // A write with its notification held back lets the two readers demonstrate reuse.
        await lib.Writer.ExecuteAsync(c => c.Execute("UPDATE track SET hidden_at=1 WHERE id=1"));
        Assert.That((await search.QueryAsync("Tracks", Core.Search.SearchChip.Playlists)).Playlists.Single().Tracks, Is.EqualTo(3));
        lib.Events.Raise(new([1], LibraryChangeKind.Added));
        Assert.That(await Count(), Is.EqualTo(2));
        await lib.Writer.ExecuteAsync(c => c.Execute("UPDATE track SET hidden_at=NULL WHERE id=1"));
        await favorites.AddAsync(1, "tracks");
        Assert.That(await Count(), Is.EqualTo(3));
        var entry = await journal.InsertOpenAsync(new(3, 3, "session", 1, 0, 60000, 0, "tracks", null, "user", EventRoute.Speaker, null, null));
        await lib.Writer.ExecuteAsync(c => c.Execute("UPDATE play_event SET excluded = 1 WHERE id = @id", ("@id", entry)));
        await journal.CloseAsync(entry, 50000, 49000, 49000, PlayEndReason.Stop);
        Assert.That(await Count(), Is.EqualTo(2));
        await smart.SaveAsync("Tracks", new("all", [new("favorite", "is_true")], new()), id);
        Assert.That(await Count(), Is.Zero);
    }

    [Test]
    public async Task UnlimitedMembershipRestrictsEvenAnAnyMatchToTheRequestedTrack()
    {
        await UiCollection.Seed(lib, 3);
        var id = await smart.SaveAsync("Tracks", new("any", [new("last_played", "never"), new("favorite", "is_false")], new()));
        Assert.That(lib.Read(c => SmartRuleCompiler.Load(c, id, lib.Time, 2)!.Tracks(c)), Is.EqualTo(new[] { 2 }));
        Assert.That((await new ShellQueries(lib.Database).GetPlaylistsOfTrackAsync(2)).Single().Id, Is.EqualTo(id));
    }

    [Test]
    public async Task TwentyThousandTracksWithinDesktopBudget()
    {
        await UiCollection.Seed(lib, 20000);
        await lib.Writer.ExecuteAsync(c => c.Execute("INSERT INTO listen_stats SELECT id, id%11, id FROM track WHERE id%2=0"));
        var rules = new SmartRules("all", [SmartRule.Number("plays", "lte", 2)], new("tracks", 50, "least_recent_played"));
        Assert.That(Select(rules), Has.Count.EqualTo(50));
        // Match the catalogue benchmarks and avoid counting an unrelated scheduler pause.
        var best = TimeSpan.MaxValue;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            var watch = Stopwatch.StartNew();
            var rows = Select(rules);
            watch.Stop();
            Assert.That(rows, Has.Count.EqualTo(50));
            if (watch.Elapsed < best) best = watch.Elapsed;
        }
        TestContext.Out.WriteLine($"20,000 tracks in {best.TotalMilliseconds:F1} ms");
        Assert.That(best.TotalMilliseconds, Is.LessThanOrEqualTo(100));
    }
}
