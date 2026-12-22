using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.Outbound;
using static PocketMusic.Tests.Discography.EditionAndCandidateTests;

namespace PocketMusic.Tests.Discography;

public sealed class WishlistTests
{
    internal static WishlistItem Track(string id, string title = "Creep", long? duration = 239_000) =>
        new(0, "YouTubeMusic", id, null, title, "Radiohead", "Pablo Honey", duration, default);

    [Test]
    public async Task ImportedAlbumWaitsForChoiceAndSurvivesTransferRemovalUntilPublished()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        rig.Metadata.Network.Route(u => u.AbsolutePath == "/youtubei/v1/search", _ =>
            Metadata.FakeWeb.JsonAnswer(DiscographyRig.SearchPage("rick-albums.json")));
        rig.Metadata.Network.Route(u => u.AbsolutePath == "/youtubei/v1/browse", _ =>
            Metadata.FakeWeb.JsonAnswer(DiscographyRig.SearchPage("hold-album-page.json")));
        var library = rig.Work.Library;
        var id = await library.Writer.ExecuteAsync(c => WishlistStore.AddImportedRelease(c, "transfer-test", "Перенос из Spotify",
            "Spotify", "spotify:album:synthetic", "Rick Astley", "Hold Me in Your Arms", 1));
        var item = (await rig.Wishlist.ListAsync()).Single();
        Assert.That(item.Edition, Is.Null);
        Assert.That(rig.Metadata.Network.Requests, Is.Empty);

        await rig.WishlistDownloads.FindAsync(item);
        item = (await rig.Wishlist.ListAsync()).Single();
        Assert.That(item.Id, Is.EqualTo(id));
        Assert.That(item.SearchState, Is.EqualTo(WishlistSearchState.NeedsChoice));
        Assert.That(await rig.WishlistDownloads.DownloadFoundAsync(item, allowChoice: true), Is.EqualTo(WishlistOutcome.NeedsChoice));
        Assert.That(await rig.Work.Store.GetAllAsync(), Is.Empty);
        var chosen = (await rig.WishlistDownloads.AlbumChoicesAsync(item)).First();
        rig.Work.Files.Free = _ => 2_000_000_000;
        Assert.That(await rig.WishlistDownloads.DownloadAlbumChoiceAsync(item, chosen.Id), Is.EqualTo(WishlistOutcome.Started));
        var queued = (await rig.Work.Store.GetAllAsync()).Single(job => job.ParentId is null);
        Assert.That(queued.Discography?.Edition?.Id, Is.EqualTo(chosen.Id));
        Assert.That(library.Database.Read(c => c.Scalar<string>("SELECT url FROM download_cover WHERE job_id=@id", ("@id", queued.Id))), Is.Not.Null);
        await library.Writer.ExecuteAsync(c => WishlistStore.RemoveImport(c, "transfer-test"));
        Assert.That((await rig.Wishlist.ListAsync()).Single().Id, Is.EqualTo(id));
        await rig.SeedAlbumAsync(chosen, chosen.Tracks.Count, tagged: false);
        await rig.WishlistDownloads.RemoveAcquiredAsync();
        Assert.That(await rig.Wishlist.ListAsync(), Is.Empty);
    }

    [Test]
    public async Task ReadingTwentyWishesNeverAsksTheNetworkAndExplicitSearchDoes()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        rig.Metadata.Network.Route(u => u.AbsolutePath == "/youtubei/v1/search", request =>
        {
            var body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return Metadata.FakeWeb.JsonAnswer(body.Contains("EgWKAQIIAWoM", StringComparison.Ordinal)
                ? DiscographyRig.SearchPage("radiohead-songs.json") : DiscographyRig.SearchPage("radiohead-videos.json"));
        });
        for (var i = 0; i < 20; i++)
            await rig.Wishlist.AddAsync(Track($"wish{i}"));

        var items = await rig.Wishlist.ListAsync();
        await rig.WishlistDownloads.RemoveAcquiredAsync();
        foreach (var item in items)
            Assert.That(await rig.WishlistDownloads.DownloadFoundAsync(item), Is.EqualTo(WishlistOutcome.NoSource));
        Assert.That(rig.Metadata.Network.Requests, Is.Empty);

        await rig.WishlistDownloads.FindAsync(items[0]);
        Assert.Multiple(() =>
        {
            Assert.That(rig.Metadata.Network.Requests, Has.Count.EqualTo(2));
            Assert.That(rig.Runtime.Calls, Is.Empty);
        });
        var result = (await rig.Wishlist.ListAsync()).Single(i => i.Id == items[0].Id);
        Assert.That(result.LastSearchedAt, Is.Not.Null);
        Assert.That(result.SearchState, Is.EqualTo(WishlistSearchState.Found));
        Assert.That((await rig.Metadata.Journal.ReadAsync()).All(r => r.Operation == OutboundOperation.CopyLookup), Is.True);
        Assert.That(await rig.Work.Store.GetAllAsync(), Is.Empty);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task AlbumWishFindsAndRemembersCopiesAndQueuesWithTheOwnersWifiSetting(bool wifiOnly)
    {
        await using var rig = await DiscographyRig.CreateAsync();
        var edition = Edition(2);
        rig.ChannelPlaylists(Copy(edition, "OLAK5uy_ok"));
        await rig.Wishlist.AddAsync(WishlistItem.ForEdition(edition));
        var item = (await rig.Wishlist.ListAsync()).Single();
        Assert.That(rig.Runtime.Calls, Is.Empty);

        await rig.WishlistDownloads.FindAsync(item);
        item = (await rig.Wishlist.ListAsync()).Single();
        Assert.That((item.SearchState, item.CopyCount), Is.EqualTo((WishlistSearchState.Found, 1)));
        var calls = (rig.Runtime.Calls.Count, rig.Metadata.Network.Requests.Count);

        await rig.Work.Coordinator.SetWifiOnlyAsync(wifiOnly);
        rig.Work.Files.Free = _ => 1;
        Assert.That(await rig.WishlistDownloads.DownloadFoundAsync(item), Is.EqualTo(WishlistOutcome.NoSpace));
        Assert.That(await rig.Work.Store.GetAllAsync(), Is.Empty);

        rig.Work.Files.Free = _ => 2_000_000_000;
        Assert.That(await rig.WishlistDownloads.DownloadFoundAsync(item), Is.EqualTo(WishlistOutcome.Started));
        Assert.That((await rig.Work.Store.GetAllAsync()).Select(j => j.WifiOnly), Has.All.EqualTo(wifiOnly));
        Assert.That((rig.Runtime.Calls.Count, rig.Metadata.Network.Requests.Count), Is.EqualTo(calls));
    }

    [Test]
    public async Task OwnershipWaitsUntilTheBurstOfLibraryChangesHasSettled()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        var library = rig.Work.Library;
        using var ownership = new WishlistOwnership(rig.WishlistDownloads, library.Events, library.Time, library.Log.For<WishlistOwnership>());
        var edition = Edition(2);
        await rig.Wishlist.AddAsync(WishlistItem.ForEdition(edition));
        ownership.Start();

        for (var i = 0; i < 4; i++)
        {
            library.Time.Advance(TimeSpan.FromMilliseconds(200));
            // A change without tracks is not raised at all: the burst would not hold the first check back, and that check, slowed
            // down by a busy machine, could read the album seeded below.
            library.Events.Raise(new LibraryChange([1], LibraryChangeKind.Updated));
        }
        await rig.SeedAlbumAsync(edition, 2);
        library.Time.Advance(TimeSpan.FromMilliseconds(250));
        Assert.That(await rig.Wishlist.ListAsync(), Has.Count.EqualTo(1));

        var removed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Wishlist.Changed += () => removed.TrySetResult();
        library.Time.Advance(TimeSpan.FromMilliseconds(50));
        await removed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(await rig.Wishlist.ListAsync(), Is.Empty);
        Assert.That(rig.Metadata.Network.Requests, Is.Empty);
    }

    [Test]
    public async Task BulkDownloadsQueueTheFiveCertainCopiesFromCacheAndLeaveTheTwoAmbiguousOnes()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        for (var i = 1; i <= 7; i++)
        {
            var item = Track("wish" + i, "Wanted " + i);
            await rig.Wishlist.AddAsync(item);
            var id = (await rig.Wishlist.ListAsync()).Single(w => w.SourceId == item.SourceId).Id;
            await rig.Wishlist.SaveSearchAsync(id, i <= 5 ? WishlistSearchState.Found : WishlistSearchState.NeedsChoice, i <= 5 ? 1 : 2);
            var payload = System.Text.Json.JsonSerializer.Serialize(new DownloadRequest(DownloadKind.Track,
                Acquisition.DownloadHarness.Item("picked" + i, item.Title)), DiscographyJson.Default.DownloadRequest);
            await rig.Metadata.Cache.PutAsync("wishlist", item.Source + ":" + item.SourceId, payload, null);
        }

        foreach (var item in await rig.Wishlist.ListAsync())
            await rig.WishlistDownloads.DownloadFoundAsync(item);
        Assert.That(await rig.Work.Store.GetAllAsync(), Has.Count.EqualTo(5));
        Assert.That((await rig.Wishlist.ListAsync()).Count(i => i.SearchState == WishlistSearchState.NeedsChoice), Is.EqualTo(2));
        Assert.That(await rig.Wishlist.ListAsync(), Has.Count.EqualTo(7), "queued work remains until publication");
        Assert.That(rig.Metadata.Network.Requests, Is.Empty);
    }

    [Test]
    public async Task ReleaseWishesDeduplicateAndUndoKeepsTheOriginalTimeAndStatus()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        var original = Edition(id: "original");
        var wish = WishlistItem.ForEdition(original);
        Assert.That(await rig.Wishlist.AddAsync(wish), Is.True);
        Assert.That(await rig.Wishlist.AddAsync(wish), Is.False);
        var id = (await rig.Wishlist.ListAsync()).Single().Id;
        await rig.Wishlist.SaveSearchAsync(id, WishlistSearchState.Found, 2);
        rig.Work.Library.Time.Advance(TimeSpan.FromMinutes(1));
        await rig.Wishlist.AddAsync(Track("later"));
        var before = (await rig.Wishlist.ListAsync())[1];
        await rig.Wishlist.RemoveAsync(before.Id);

        await rig.Wishlist.RestoreAsync(before);

        var restored = (await rig.Wishlist.ListAsync())[1];
        Assert.Multiple(() =>
        {
            Assert.That(restored.Edition!.Id, Is.EqualTo(original.Id));
            Assert.That(restored.Origin, Is.EqualTo("discography"));
            Assert.That(restored.LastSearchedAt, Is.EqualTo(before.LastSearchedAt));
            Assert.That(restored.CopyCount, Is.EqualTo(2));
            Assert.That(restored.CreatedAt, Is.EqualTo(before.CreatedAt));
        });
    }

    [Avalonia.Headless.NUnit.AvaloniaTest]
    public async Task UndoKeepsTheDownloadOfTheWish()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        await rig.Wishlist.AddAsync(Track("wish"));
        using var model = new PocketMusic.Downloads.DownloadsViewModel(rig.Work.Coordinator, new PocketMusic.Shell.ShellNavigator(new PocketMusic.Shell.PageRegistry()), rig.Work.Settings,
            time: rig.Work.Library.Time, wishlistStore: rig.Wishlist);
        var shown = (await rig.Wishlist.ListAsync()).Single();
        // The page is not told of the download: it still shows the wish as it was read.
        var job = await rig.Work.Coordinator.EnqueueWishlistAsync(
            new DownloadRequest(DownloadKind.Track, Acquisition.DownloadHarness.Item("picked", "Creep")), shown.Id);
        Assert.That(shown.ActiveDownloadId, Is.Null);

        var removed = await model.RemoveWishlistAsync(shown);
        Assert.That(await rig.Wishlist.ListAsync(), Is.Empty);
        await model.UndoRemoveWishlistAsync(removed!);

        Assert.That((await rig.Wishlist.ListAsync()).Single().ActiveDownloadId, Is.EqualTo(job));
    }

    [Test]
    public async Task AFailedDownloadKeepsItsLengthInTheWishlist()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        var job = await rig.Work.JobAsync(await rig.Work.EnqueueTrackAsync("v1", "Creep", durationMs: 239_000));

        await new PocketMusic.Downloads.WishlistSink(rig.Wishlist, rig.Work.Library.Time).AddAsync(job);

        Assert.That((await rig.Wishlist.ListAsync()).Single().DurationMs, Is.EqualTo(239_000));
    }

    [Test]
    public async Task PublishedTracksAndCompleteEditionsDisappearWhilePartialEditionsStay()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        var album = Edition(3);
        var firstTrack = album.Tracks[0];
        await rig.Wishlist.AddAsync(Track("localcopy", firstTrack.Title, firstTrack.DurationMs) with { Album = album.Title });
        await rig.Wishlist.AddAsync(WishlistItem.ForEdition(album));
        await rig.SeedAlbumAsync(album, 1);

        await rig.WishlistDownloads.RemoveAcquiredAsync();

        Assert.That((await rig.Wishlist.ListAsync()).Single().Edition!.Id, Is.EqualTo(album.Id));
        await rig.SeedAlbumAsync(album, 3);
        await rig.WishlistDownloads.RemoveAcquiredAsync();

        Assert.That(await rig.Wishlist.ListAsync(), Is.Empty);
        Assert.That(rig.Metadata.Network.Requests, Is.Empty);
    }

    [Test]
    public async Task MigratingTheExistingWishlistKeepsTheOriginalRowsAndClassifiesTheTable()
    {
        using var root = new TestPath();
        await using var writer = new LibraryDbWriter(new LibraryDatabase(Path.Combine(root.Path, "test.db")),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<LibraryDbWriter>.Instance);
        var migrations = new MigrationRunner(DataSafety.TestSchema.Migrations().Where(m => m.Version <= 16).ToArray());
        await writer.MigrateAsync(migrations);
        await writer.ExecuteAsync(c => c.Execute("""
            INSERT INTO wishlist_item(id,source,source_id,title,artist,created_at)
            VALUES(13,'YouTubeMusic','old','Creep','Radiohead',1000)
            """));
        await writer.MigrateAsync(new MigrationRunner(DataSafety.TestSchema.Migrations()));
        var item = (await new WishlistStore(writer, TimeProvider.System).ListAsync()).Single();
        Assert.That((item.Id, item.Title, item.Origin, item.SearchState), Is.EqualTo((13L, "Creep", "search", WishlistSearchState.New)));
        Assert.That(await writer.Database.ReadAsync(PocketMusic.Core.DataSafety.TableClasses.FindUnclassified), Is.Empty);
    }

    private sealed class TestPath : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("pm-discography-migrate-").FullName;
        public void Dispose() => Directory.Delete(Path, true);
    }
}
