using System.Security.Cryptography;
using System.Text;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.DataSafety;
using PocketMusic.Core.DataSafety.Backup;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Sources.Imports;
using PocketMusic.Tests.Discography;
using PocketMusic.Tests.Library;
using PocketMusic.Texts;
using static PocketMusic.Tests.Imports.AccountTransferTests;
using static PocketMusic.Tests.Imports.VkArchiveTests;

namespace PocketMusic.Tests.Imports;

public sealed class VkTransferTests
{
    private static long Count(HistoryLibrary library, string table) =>
        library.Database.Read(c => c.Scalar<long>("SELECT count(*) FROM " + table));

    private static string Rows(int count, string artist, string title) =>
        string.Concat(Enumerable.Repeat($"<li>{artist} - {title}</li>", count));

    [Test]
    public async Task ExampleUsesOccurrenceCountsAndNeverAsksForNetwork()
    {
        await using var library = await HistoryLibrary.Create();
        await library.SeedAsync(1, "Found", "Local");
        await library.SeedAsync(2, "Alpha", "Same", duration: 180000);
        await library.SeedAsync(3, "Alpha", "Same", duration: 180000);
        var pages = Enumerable.Range(1, 25).Select(i => ($"music/playlist{i}.html",
            $"<h1>Road {i}</h1>" + Rows(60, "Found", "Local") + Rows(i == 1 ? 6 : 1, "Alpha", "Same 3:00") +
            Rows(i == 1 ? 10 : 15, "Ocean", "Wave"))).ToList();
        pages.Add(("audio/audio1.html", string.Concat(Enumerable.Range(1, 3000).Select(i => $"<p>Fiction - Sky {i}</p>"))));
        pages.Add(("audio/unknown1.htm", "<h1>Unknown</h1>"));
        pages.Add(("audio/unknown2.htm", "<h1>Other</h1>"));
        var export = await Parse(pages.ToArray());
        var service = Service(library);
        var plan = await service.PlanAsync(export);
        Assert.That(plan.Numbers(), Is.EqualTo(new TransferPreviewNumbers(25, 1500, 30, 370, 3000, 0, 0, 0)));
        Assert.That(AccountTransferTexts.Summary(plan.Numbers(), export.Kind).Replace('\u00a0', ' '),
            Is.EqualTo("25 плейлистов · 1 500 треков найдено · 30 проверьте · 370 нет в коллекции · 3 000 сохранённых"));
        Assert.That(Count(library, "transfer_batch"), Is.Zero);
        var applied = (await service.ApplyAsync(plan, Select(plan)))!;
        Assert.That(applied.Counts.SkippedPages, Is.EqualTo(2));
        Assert.That(applied.Counts.Tracks, Is.EqualTo(1900));
        Assert.That(service.NetworkCreations, Is.Zero);
        Assert.That(Count(library, "outbound_log"), Is.Zero);
        Assert.That(Count(library, "history_import"), Is.Zero);
        Assert.That(Count(library, "play_event"), Is.Zero);
        foreach (var operation in Enum.GetValues<OutboundOperation>())
            foreach (var host in new[] { "vk.com", "api.vk.com", "sun1.userapi.com", "vk.ru" })
                foreach (var method in new[] { HttpMethod.Get, HttpMethod.Post })
                    Assert.That(OutboundRegistry.HttpProvider(operation, new Uri($"https://{host}/audio"), method, false), Is.Null);
    }

    [TestCase(true, true)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    public async Task SwitchesMissingPositionsAndDeduplicatedWishes(bool hearts, bool wishes)
    {
        await using var library = await HistoryLibrary.Create();
        await library.SeedAsync(1, "Found", "Local");
        var missing = string.Concat(Enumerable.Range(1, 6).Select(i => $"<li>Lost - Ocean {i}</li>"));
        var export = await Parse(("music/playlist1.html", "<h1>Road</h1>" + Rows(17, "Found", "Local") + missing + Rows(17, "Found", "Local")),
            ("music/playlist2.html", "<h1>Another</h1><p>Lost - Ocean 1</p>"),
            ("audio/audio.html", "<p>Found - Local</p><p>Lost - Ocean 1 3:30</p>"));
        var service = Service(library);
        var plan = await service.PlanAsync(export);
        var result = (await service.ApplyAsync(plan, Select(plan, switches: new(hearts, wishes))))!;
        Assert.That(result.Source, Is.EqualTo("vk"));
        Assert.That(result.Counts.Hearts, Is.EqualTo(hearts ? 1 : 0));
        Assert.That(Count(library, "feedback"), Is.EqualTo(hearts ? 1 : 0));
        Assert.That(Count(library, "playlist_item WHERE playlist_id=1"), Is.EqualTo(40));
        Assert.That(Count(library, "playlist_item WHERE playlist_id=1 AND track_id IS NULL AND pos BETWEEN 17 AND 22"), Is.EqualTo(6));
        var items = await library.Wishlist.ListAsync();
        Assert.That(items, Has.Count.EqualTo(wishes ? 6 : 0));
        if (wishes)
        {
            Assert.That(items.Select(item => item.ImportLabels), Is.All.EqualTo("Перенос из VK"));
            Assert.That(items.Single(item => item.Title == "Ocean 1").DurationMs, Is.EqualTo(210000));
        }
    }

    [Test]
    public async Task DurationOnSavedOccurrenceDisambiguatesPlaylistTrack()
    {
        await using var library = await HistoryLibrary.Create();
        await library.SeedAsync(1, "Alpha", "Same", duration: 180000);
        await library.SeedAsync(2, "Alpha", "Same", duration: 30000);
        var plan = await Service(library).PlanAsync(await Parse(("music/audio0.htm", "<p>Alpha - Same 3:00</p>"),
            ("music/playlist.htm", "<h1>Road</h1><p>Alpha - Same</p>")));
        var match = plan.Playlists.Single().Rows().Single().Match;
        Assert.That((match.Shown, match.TrackId), Is.EqualTo((MatchBand.Found, 1L)));
    }

    [Test]
    public async Task SpotifyAndVkShareOneWishWithIndependentLabels()
    {
        await using var library = await HistoryLibrary.Create();
        var service = Service(library);
        var spotify = await service.PlanAsync(Export(saved: [Track("Shared")]));
        await service.ApplyAsync(spotify, Select(spotify));
        var plan = await service.PlanAsync(await Parse(("music/audio.html", "<li>Kept - Shared</li>")));
        var batch = (await service.ApplyAsync(plan, Select(plan)))!;
        Assert.That((await library.Wishlist.ListAsync()).Single().ImportLabels, Does.Contain("Перенос из Spotify").And.Contain("Перенос из VK"));
        await service.RemoveAsync(batch.Batch);
        Assert.That((await library.Wishlist.ListAsync()).Single().ImportLabels, Is.EqualTo("Перенос из Spotify"));
    }

    [Test]
    public async Task StoredPlaylistKeyIsIndependentOfOwnerAndNoOwnerIdIsStored()
    {
        static async Task<string?> StoredKey(string owner)
        {
            await using var library = await HistoryLibrary.Create();
            var service = Service(library);
            var page = $"""
                <h1><a href="https://vk.com/music/playlist/{owner}_34">Road</a></h1>
                <div class="track" owner_id="{owner}">Ocean - Wave</div>
                """;
            var file = Zip(library, "vk.zip", ("index.html", ""), ("music/playlist.html", page));
            var plan = await service.PlanAsync(await ExportArchive.ReadLibraryAsync(file, null, default));
            await service.ApplyAsync(plan, Select(plan));

            var snapshot = Path.Combine(library.Root, "snapshot.db");
            PartBuilder.TakeSnapshot(library.Database.Path, snapshot);
            Assert.That(Encoding.UTF8.GetString(File.ReadAllBytes(snapshot)), Does.Not.Contain(owner));
            return library.Database.Read(c => c.Scalar<string>("SELECT source_key FROM transfer_playlist WHERE source='vk'"));
        }

        var key = await StoredKey("785434123");
        Assert.That(key, Is.EqualTo("vkh:" + Convert.ToHexStringLower(SHA256.HashData("34"u8))));
        Assert.That(await StoredKey("984561234"), Is.EqualTo(key));
    }

    [Test]
    public async Task OnlyMusicSurvivesOpenBackupAndRestoredBindingAddsFiveNewRows()
    {
        await using var library = await HistoryLibrary.Create();
        var service = Service(library);
        const string header = """<h1><a href="https://vk.com/music/playlist/7854341_9950432">Road</a></h1>""";
        const string rows = """
            <div class="owner">PrivateOwner</div><img src="https://sun.userapi.com/CoverSecret">
            <div class="track" owner_id="7854341" data-id="7987643">
            <a class="artist" href="https://vk.com/audio7854341_7987643">Ocean</a><span class="title">Wave</span>
            <span class="duration">3:20</span><time>2020-01-03</time></div><p>Snow - Winter</p>
            """;
        var file = Zip(library, "vk.zip", ("index.html", "PrivateOwner"), ("music/playlist1.html", header + rows),
            ("music/PrivatePage.html", "<h1>Unknown</h1>"), ("music/audio0.htm", "<li>bad</li><li>Star - Sky</li>"));
        var export = await ExportArchive.ReadLibraryAsync(file, null, default);
        var plan = await service.PlanAsync(export);
        Assert.That(export.FileHash, Has.Length.EqualTo(64));
        var batch = (await service.ApplyAsync(plan, Select(plan)))!;
        Assert.That(Select(await service.PlanAsync(export)).Count, Is.Zero);
        Assert.That(library.Database.Read(c => c.Scalar<string>("SELECT counts_json FROM transfer_batch")),
            Does.Contain("\"skipped_pages\":1").And.Contain("\"skipped_rows\":1"));
        Assert.That((await library.Wishlist.ListAsync()).Single(item => item.Title == "Wave").DurationMs, Is.EqualTo(200000));
        var manual = new PlaylistService(library.Writer, TimeProvider.System);
        var id = library.Database.Read(c => c.Scalar<long>("SELECT id FROM playlist"));
        using var removed = await manual.RemoveEntriesAsync(id, [(await manual.ItemsAsync(id))[1].EntryId]);

        var snapshot = Path.Combine(library.Root, "snapshot.db");
        var path = Path.Combine(library.Root, "open.db");
        PartBuilder.TakeSnapshot(library.Database.Path, snapshot);
        PartBuilder.BuildFromSnapshot(snapshot, TableClass.Open, path);
        foreach (var dbFile in new[] { snapshot, path })
        {
            var bytes = Encoding.UTF8.GetString(File.ReadAllBytes(dbFile));
            foreach (var value in new[] { "PrivateOwner", "7854341", "9950432", "7987643", "vk.com", "CoverSecret",
                "2020-01-03", "PrivatePage", "playlist1.html", "<h1>", "owner_id", "vk.zip" })
                Assert.That(bytes, Does.Not.Contain(value));
        }
        var db = new LibraryDatabase(path);
        await using var writer = new LibraryDbWriter(db, new TestLog().For<LibraryDbWriter>());
        await writer.MigrateAsync(new MigrationRunner());
        var wishlist = new WishlistStore(writer, TimeProvider.System);
        var restored = Service(library, db, writer, wishlist);
        Assert.That((await restored.PastAsync()).Single(), Is.EqualTo(batch));
        var newer = await Parse(("music/playlist2.html", header.Replace("Road", "Journey") + rows + Rows(5, "Ocean", "New")));
        var later = await restored.PlanAsync(newer);
        Assert.That(later.Playlists.Single().RequiresAnswer, Is.False);
        Assert.That(later.Playlists.Single().Rows().Select(r => r.Title), Is.EqualTo(Enumerable.Repeat("New", 5)));
        await restored.ApplyAsync(later, Select(later));
        Assert.That(db.Read(c => c.Scalar<string>("SELECT name FROM playlist")), Is.EqualTo("Road"));
        Assert.That(db.Read(c => c.Query("SELECT title FROM playlist_item ORDER BY pos", r => r.GetString(0))),
            Is.EqualTo(new[] { "Wave", "New", "New", "New", "New", "New" }));
        await restored.RemoveAsync(batch.Batch);
        Assert.That(db.Read(c => c.Scalar<long>("SELECT count(*) FROM playlist_item")), Is.EqualTo(5));
        Assert.That((await wishlist.ListAsync()).Single().Title, Is.EqualTo("New"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task NoIdUsesExactAliasOrAsksBeforeBinding(bool same)
    {
        await using var library = await HistoryLibrary.Create();
        var service = Service(library);
        const string navigation = """<a href="playlist2.html">Next</a>""";
        var first = await service.PlanAsync(await Parse(("music/playlist.html", $"<h1>Road</h1>{navigation}<p>A - One</p>")));
        Assert.That(first.Export.Playlists.Single().SourceId, Is.Null);
        await service.ApplyAsync(first, Select(first));
        Assert.That(Select(await service.PlanAsync(first.Export)).Count, Is.Zero);
        var title = same ? "Other" : "Road";
        var next = await service.PlanAsync(await Parse(("music/playlist.html", $"<h1>{title}</h1>{navigation}<p>A - One</p><p>A - Two</p>")));
        var list = next.Playlists.Single();
        Assert.That(list.RequiresAnswer, Is.True);
        Assert.That(await service.ApplyAsync(next, Select(next)), Is.Null);
        Assert.That(next.ChoosePlaylist(0, same ? list.Candidates.Single().Id : 0), Is.True);
        await service.ApplyAsync(next, Select(next));
        Assert.That(library.Database.Read(c => c.Query("SELECT name FROM playlist ORDER BY id", r => r.GetString(0))),
            Is.EqualTo(same ? new[] { "Road" } : new[] { "Road", "Road (2)" }));
        Assert.That(Select(await service.PlanAsync(next.Export)).Count, Is.Zero);
    }

    [Test]
    public async Task RemovalPreservesSearchAndManualRowsAndOffersRemovedUnchecked()
    {
        await using var library = await HistoryLibrary.Create();
        for (var i = 1; i <= 3; i++)
            await library.SeedAsync(i, $"Manual{i}", $"Track{i}");
        await library.Wishlist.AddAsync(new(0, "Test", "shared", null, "Wave", "Ocean", null, null, default));
        var service = Service(library);
        var plan = await service.PlanAsync(await Parse(("music/playlist.htm", "<h1>Road</h1><li>Ocean - Wave</li>"),
            ("audio/audio.htm", "<li>Manual1 - Track1</li><li>Manual2 - Track2</li>")));
        var skipped = plan.Items.Last();
        var initial = Select(plan) with { Items = new HashSet<(string, string)> { ("saved_track", plan.Items.First().Key) } };
        var batch = (await service.ApplyAsync(plan, initial))!;
        var manual = new PlaylistService(library.Writer, TimeProvider.System);
        var id = library.Database.Read(c => c.Scalar<long>("SELECT id FROM playlist"));
        await manual.AddAsync(id, [1, 2, 3]);
        var preview = await service.PreviewRemovalAsync(batch.Batch);
        Assert.That((preview.KeptPlaylists, preview.KeptWishes, preview.Hearts), Is.EqualTo((1, 1, 1)));
        await service.RemoveAsync(batch.Batch);
        Assert.That(Count(library, "feedback"), Is.Zero);
        Assert.That(Count(library, "playlist WHERE kind='manual'"), Is.EqualTo(1));
        Assert.That((await manual.ItemsAsync(id)).Select(item => item.Track), Is.EqualTo(new long[] { 1, 2, 3 }));
        var item = (await library.Wishlist.ListAsync()).Single();
        Assert.That((item.Origin, item.ImportLabels), Is.EqualTo(("search", "")));
        var retry = await service.PlanAsync(plan.Export);
        Assert.That(retry.Playlists.Single().Rows().Single().State, Is.EqualTo(TransferRowState.Removed));
        Assert.That(retry.Items.Single(row => row.Key != skipped.Key).State, Is.EqualTo(TransferRowState.Removed));
        Assert.That(retry.Items.Single(row => row.Key == skipped.Key).State, Is.EqualTo(TransferRowState.Skipped));
        Assert.That(Select(retry).Count, Is.Zero);
    }

    [Test]
    public async Task RestartSeesOnlyTheStartedMarkerDuringUncommittedApply()
    {
        await using var library = await HistoryLibrary.Create();
        var service = Service(library);
        var plan = await service.PlanAsync(await Parse(("music/playlist.htm", "<h1>Road</h1><li>Ocean - Wave</li>")));
        var snapshot = Path.Combine(library.Root, "interrupted.db");
        service.BeforeCommit = () =>
        {
            PartBuilder.TakeSnapshot(library.Database.Path, snapshot);
            throw new InvalidOperationException("Simulated interruption");
        };
        Assert.ThrowsAsync<InvalidOperationException>(async () => await service.ApplyAsync(plan, Select(plan)));
        var db = new LibraryDatabase(snapshot);
        await using var writer = new LibraryDbWriter(db, new TestLog().For<LibraryDbWriter>());
        await writer.MigrateAsync(new MigrationRunner());
        var restarted = Service(library, db, writer, new WishlistStore(writer, TimeProvider.System));
        Assert.That(await restarted.RecoverAsync(), Is.True);
        foreach (var table in new[] { "playlist", "playlist_item", "external_item", "transfer_batch", "transfer_entry" })
            Assert.That(db.Read(c => c.Scalar<long>("SELECT count(*) FROM " + table)), Is.Zero);
    }

    [Test]
    public async Task ExplicitCopySearchIsScopedToBatchAndUsesExistingOutboundOperation()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        var library = rig.Work.Library;
        rig.Metadata.Network.Route(u => u.AbsolutePath == "/youtubei/v1/search", _ =>
            Metadata.FakeWeb.JsonAnswer("""{"tabbedSearchResultsRenderer":{}}"""));
        await rig.Wishlist.AddAsync(WishlistTests.Track("unrelated"));
        var service = new AccountTransferService(library.Database, library.Writer, rig.Wishlist,
            new IdleImportNetworkFactory(), library.Log.For<AccountTransferService>());
        var plan = await service.PlanAsync(await Parse(("audio/audio.html", "<p>Fictional - Unavailable</p>")));
        var result = (await service.ApplyAsync(plan, Select(plan)))!;
        Assert.That(rig.Metadata.Network.Requests, Is.Empty);
        await rig.WishlistDownloads.FindTransferAsync(result.Batch);
        Assert.That(rig.Metadata.Network.Requests.Select(request => request.Uri.Host), Is.Not.Empty.And.All.EqualTo("music.youtube.com"));
        Assert.That((await rig.Metadata.Journal.ReadAsync()).Select(r => r.Operation), Is.All.EqualTo(OutboundOperation.CopyLookup));
        var items = await rig.Wishlist.ListAsync();
        Assert.That(items.Single(item => item.Title == "Unavailable").SearchState, Is.EqualTo(WishlistSearchState.NoSource));
        Assert.That(items.Single(item => item.Title == "Creep").LastSearchedAt, Is.Null);
    }
}
