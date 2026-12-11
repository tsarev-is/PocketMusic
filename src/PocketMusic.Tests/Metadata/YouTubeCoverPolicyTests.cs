using System.Net;
using System.Text.Json;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.DataSafety;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Metadata.CoverArt;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Networking;
using PocketMusic.Core.Sources.YouTube;
using PocketMusic.ViewModels;

namespace PocketMusic.Tests.Metadata;

public sealed class YouTubeCoverPolicyTests
{
    private const string SourceArt = "https://lh3.googleusercontent.com/album-art=w544-h544";
    private const string AlbumId = "MPREb_fixture";
    private const string VideoId = "fixture-song";
    private const string SearchPath = "/youtubei/v1/search";
    private const string BrowsePath = "/youtubei/v1/browse";

    internal static string Answer(string name) =>
        File.ReadAllText(Path.Combine(TestContext.CurrentContext.TestDirectory, "Fixtures", "cover-sources", name + ".json"));

    private static void Configure(CoverFixturesRoutes routes)
    {
        routes.Rig.Services.SetEnabled(OutboundProvider.CoverArtArchive, false);
        routes.Rig.Network.Route(FakeWeb.Path(SearchPath), request =>
        {
            routes.SearchBody = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return FakeWeb.JsonAnswer(Answer("search"));
        });
        routes.Rig.Network.Route(FakeWeb.Path(BrowsePath), request =>
        {
            routes.BrowseBody = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return FakeWeb.JsonAnswer(routes.DifferentTrack ? Answer("browse").Replace("\"Song\"", "\"Another song\"", StringComparison.Ordinal) : Answer("browse"));
        });
        CoverPolicyTests.Image(routes.Rig, "/album-art=w1200-h1200", CoverFixtures.Image(routes.Size));
    }

    [TestCase(1200, false, 1200, 0)]
    [TestCase(544, true, 1200, 1)]
    [TestCase(544, false, 0, 0)]
    [TestCase(0, false, 0, 0)]
    public async Task QueuedEditionUsesThePinnedBytesOrRequests1200OnlyWithConsent(int cached, bool enabled, int expected, int requests)
    {
        await using var rig = await MetadataRig.CreateAsync(withSources: true);
        rig.Services.SetEnabled(OutboundProvider.CoverArtArchive, false);
        await rig.Services.SetCoverFromSourcesAsync(enabled);

        if (cached != 0)
        {
            CoverPolicyTests.Image(rig, "/album-art=w544-h544", CoverFixtures.Image(cached));
            var intent = OutboundIntent.Search(true, SearchTrigger.Find, "Artist Album");
            Assert.That(await rig.SearchArt!.LoadAsync(intent, SourceArt, 544, default), Is.Not.Null);
        }

        var track = await rig.ImportAsync("Song", "Artist", "Album");
        var release = (await rig.CoverPolicy.ReleaseOfAsync(track.TrackId, default))!.Value;
        var edition = new DiscographyEdition(AlbumId, AlbumId, "Album", "Artist", null, null, true,
            [new(1, 1, 1, "Song", rig.DurationOf(track.Path), VideoId: VideoId)], CoverUrl: SourceArt);
        var sourceTrack = new AlbumCopyTrack(1, VideoId, "Song", rig.DurationOf(track.Path));
        var candidate = new AlbumCandidate(new AlbumCopy(AlbumId, "Album", "Artist", [sourceTrack], 1, IsPlaylist: false),
            new Dictionary<int, AlbumCopyTrack> { [1] = sourceTrack }, 1);
        var request = DiscographyDownloads.Request(new(edition, new(new Dictionary<int, OwnedTrack>(), 1), [candidate]),
            false, rig.YouTubeCovers);
        var store = new DownloadJobStore(rig.Library.Writer, rig.Library.Time, rig.Library.Log.For<DownloadJobStore>());
        var (job, _) = await store.EnqueueAsync(request);
        await rig.Library.Writer.ExecuteAsync(c =>
        {
            c.Execute("UPDATE download_job SET track_id=@track, state='imported' WHERE parent_id=@job", ("@track", track.TrackId), ("@job", job));
            c.Execute("UPDATE download_job SET state='downloading' WHERE id=@job", ("@job", job));
        });

        // Evict the artwork from the same LRU the search results use.
        if (cached != 0)
        {
            var thumbnail = CoverFixtures.Image(32);
            rig.Network.Route(u => u.AbsolutePath.StartsWith("/cache-fill-", StringComparison.Ordinal),
                _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(thumbnail) });
            var intent = OutboundIntent.Search(true, SearchTrigger.Find, "Artist Album");
            for (var i = 0; i < YouTubeArtwork.Capacity; i++)
                await rig.SearchArt!.LoadAsync(intent, $"https://lh3.googleusercontent.com/cache-fill-{i}", 64, default);
            Assert.That(rig.SearchArt!.CachedAlbumImage(SourceArt), Is.Null);
        }
        Assert.That(rig.Library.Read(c => c.Scalar<string>("SELECT album_id FROM download_cover WHERE job_id=@id", ("@id", job))), Is.EqualTo(AlbumId));
        Assert.That(rig.Library.Read(c => c.Scalar<long>("SELECT count(*) FROM download_cover WHERE bytes IS NOT NULL")), Is.EqualTo(cached == 0 ? 0 : 1));
        rig.Network.Requests.Clear();
        CoverPolicyTests.Image(rig, "/album-art=w1200-h1200", CoverFixtures.Image(1200));

        await rig.CoverPolicy.RefreshAsync([release]);

        Assert.That(rig.Library.Read(c => c.Scalar<int?>("SELECT width FROM cover_origin WHERE release_id=@release", ("@release", release))) ?? 0,
            Is.EqualTo(expected));
        Assert.That(rig.Network.Requests, Has.Count.EqualTo(requests));
        Assert.That(rig.Network.Requests.All(r => r.Uri.AbsolutePath.EndsWith("=w1200-h1200", StringComparison.Ordinal)), Is.True);
        if (expected > 0)
        {
            Assert.That(rig.Library.Count("SELECT count(*) FROM download_cover WHERE bytes IS NOT NULL"), Is.EqualTo(cached == 0 ? 0 : 1));
            await rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE download_job SET state='imported' WHERE id=@job", ("@job", job)));
            await rig.CoverPolicy.RefreshAsync([release]);
            Assert.That(rig.Library.Count("SELECT count(*) FROM download_cover WHERE bytes IS NOT NULL"), Is.Zero);
            Assert.That(rig.Network.Requests, Has.Count.EqualTo(requests));
        }
    }

    [TestCase(true, false, 1200, 3)]
    [TestCase(false, false, 0, 0)]
    [TestCase(true, true, 0, 2)]
    [TestCase(true, false, 400, 3)]
    public async Task ArtistAndAlbumLookupNeedsTracklistAndSize(bool enabled, bool wrongTrack, int responseSize, int calls)
    {
        await using var rig = await MetadataRig.CreateAsync(withSources: true);
        var routes = new CoverFixturesRoutes(rig) { DifferentTrack = wrongTrack, Size = responseSize == 0 ? 1200 : responseSize };
        Configure(routes);
        await rig.Services.SetCoverFromSourcesAsync(enabled);
        var id = await CoverPolicyTests.AlbumAsync(rig, mbid: null, group: null);

        await rig.CoverPolicy.RefreshAsync([id]);

        Assert.That(rig.Network.Requests, Has.Count.EqualTo(calls));
        Assert.That(rig.Network.CoverArtCalls, Is.Zero);
        var expected = enabled && !wrongTrack && responseSize >= 600 ? responseSize : 0;
        Assert.That(rig.Library.Read(c => c.Scalar<int?>("SELECT width FROM cover_origin WHERE release_id=@release", ("@release", id))) ?? 0,
            Is.EqualTo(expected));
        var journal = await rig.Journal.ReadAsync();
        if (!enabled)
        {
            Assert.That(journal, Is.Empty);
            return;
        }

        using var search = JsonDocument.Parse(routes.SearchBody!);
        using var browse = JsonDocument.Parse(routes.BrowseBody!);
        Assert.That(search.RootElement.GetProperty("query").GetString(), Is.EqualTo("Artist Album"));
        Assert.That(search.RootElement.EnumerateObject().Select(p => p.Name), Is.EquivalentTo(new[] { "context", "query", "params" }));
        Assert.That(browse.RootElement.GetProperty("browseId").GetString(), Is.EqualTo(AlbumId));
        Assert.That(browse.RootElement.EnumerateObject().Select(p => p.Name), Is.EquivalentTo(new[] { "context", "browseId" }));
        Assert.That(journal.Single().Operation, Is.EqualTo(OutboundOperation.CoverFromSources));
        Assert.That(journal.Single().Provider, Is.EqualTo(OutboundProvider.YouTubeMusic));
    }

    [Test]
    public async Task CoverlessAlbumWithAnUnmatchedTracklistIsSearchedOnceUntilTheMissExpires()
    {
        await using var rig = await MetadataRig.CreateAsync(withSources: true);
        Configure(new(rig) { DifferentTrack = true });
        var id = await CoverPolicyTests.AlbumAsync(rig, mbid: null, group: null);

        await rig.CoverPolicy.RefreshAsync([id]);
        await rig.CoverPolicy.RefreshAsync([id]);
        Assert.That(rig.Network.Requests.Select(r => r.Uri.AbsolutePath), Is.EqualTo(new[] { SearchPath, BrowsePath }));

        rig.Library.Time.Advance(TimeSpan.FromDays(31));
        await rig.CoverPolicy.RefreshAsync([id]);
        Assert.That(rig.Network.Requests.Select(r => r.Uri.AbsolutePath), Is.EqualTo(new[] { SearchPath, BrowsePath, SearchPath, BrowsePath }));
    }

    [Test]
    public async Task StaleGrantFailsAfterReenableAndAfterServiceRestart()
    {
        await using var rig = await MetadataRig.CreateAsync(withSources: true);
        await rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE operation_grant SET grant_epoch=3 WHERE operation='CoverFromSources'"));
        var old = await rig.Services.StartCoverRequestAsync(false, default);
        Assert.That(old!.GrantEpoch, Is.EqualTo(3));
        long observedOnCancel = -1;
        using var onCancel = old.OwnerCancellation.Register(() => observedOnCancel = rig.Library.Count(
            "SELECT grant_epoch FROM operation_grant WHERE operation='CoverFromSources' AND enabled=0"));

        await rig.Services.SetCoverFromSourcesAsync(false);
        var restarted = new ExternalServices(rig.Settings, rig.Library.Writer);
        await restarted.CoverPermissionsReady;
        Assert.That(restarted.CoverFromSourcesEnabled, Is.False);
        await restarted.SetCoverFromSourcesAsync(true);

        Assert.That(old.OwnerCancellation.IsCancellationRequested, Is.True);
        Assert.That(observedOnCancel, Is.EqualTo(4));
        Assert.That(restarted.IsCurrentCoverGrant(old), Is.False);
        var current = await restarted.StartCoverRequestAsync(false, default);
        Assert.That(current!.GrantEpoch, Is.EqualTo(5));
        Assert.That(restarted.IsCurrentCoverGrant(current!), Is.True);
    }

    [Test]
    public async Task PersistedRevocationSurvivesProcessDeathBeforeCancellationAndStaysOutOfSnapshots()
    {
        await using var rig = await MetadataRig.CreateAsync(withSources: true);
        var old = (await rig.Services.StartCoverRequestAsync(false, default))!;
        // The committed half of the switch, with no opportunity for its in-memory cancellation.
        await rig.Library.Writer.ExecuteAsync(c => c.Execute(
            "UPDATE operation_grant SET enabled=0, grant_epoch=grant_epoch+1 WHERE operation='CoverFromSources'"));
        Assert.That(old.OwnerCancellation.IsCancellationRequested, Is.False);

        var database = new LibraryDatabase(rig.Library.Database.Path);
        await using var reopened = new LibraryDbWriter(database, rig.Library.Log.For<LibraryDbWriter>());
        await reopened.MigrateAsync(new MigrationRunner());
        var restarted = new ExternalServices(rig.Settings, reopened);
        await restarted.CoverPermissionsReady;

        Assert.That(restarted.CoverFromSourcesEnabled, Is.False);
        Assert.That(restarted.IsCurrentCoverGrant(old), Is.False);
        Assert.That(database.Read(c => c.Scalar<long>("SELECT grant_epoch FROM operation_grant")), Is.EqualTo(old.GrantEpoch + 1));
        Assert.That(database.Read(TableClasses.FindUnclassified), Is.Empty);
        Assert.That(TableClasses.Classify("operation_grant"), Is.EqualTo(TableClass.Excluded));
    }

    [Test]
    public async Task DisableAfterBrowsePreventsDownloadingImage()
    {
        await using var rig = await MetadataRig.CreateAsync(withSources: true);
        Configure(new(rig));
        var id = await CoverPolicyTests.AlbumAsync(rig, mbid: null, group: null);
        rig.Network.Route(FakeWeb.Path(BrowsePath), _ =>
        {
            rig.Services.SetCoverFromSourcesAsync(false).GetAwaiter().GetResult();
            return FakeWeb.JsonAnswer(Answer("browse"));
        });

        await rig.CoverPolicy.RefreshAsync([id]);

        Assert.That(rig.Network.Requests.Select(r => r.Uri.AbsolutePath), Is.EqualTo(new[] { SearchPath, BrowsePath }));
        Assert.That(rig.Library.Count("SELECT count(*) FROM cover_origin"), Is.Zero);
    }

    [Test]
    public async Task ImageRedirectToUnregisteredHostIsLoggedAndNeverDispatched()
    {
        await using var rig = await MetadataRig.CreateAsync(withSources: true);
        Configure(new(rig));
        var id = await CoverPolicyTests.AlbumAsync(rig, mbid: null, group: null);
        rig.Network.Route(FakeWeb.Path("/album-art=w1200-h1200"), _ => new HttpResponseMessage(HttpStatusCode.Redirect)
        {
            Headers = { Location = new Uri("https://example.invalid/cover.jpg") },
        });

        await rig.CoverPolicy.RefreshAsync([id]);

        Assert.That(rig.Network.Requests, Has.Count.EqualTo(3));
        Assert.That((await rig.Journal.ReadAsync()).Single().Blocked, Is.True);
        Assert.That(rig.Library.Log.Entries.Any(e => e.Message.Contains("OUT-001", StringComparison.Ordinal)), Is.True);
        Assert.That(rig.Library.Count("SELECT count(*) FROM cover_origin"), Is.Zero);
    }

    [Test]
    public async Task ArchiveMissAllowsSourceLookupAndJournalUsesTheDisclosedOperationAndService()
    {
        await using var rig = await MetadataRig.CreateAsync(withSources: true);
        Configure(new(rig));
        rig.Services.SetEnabled(OutboundProvider.CoverArtArchive, true);
        var id = await CoverPolicyTests.AlbumAsync(rig, group: null);

        await rig.CoverPolicy.RefreshAsync([id]);

        Assert.That(rig.Network.Requests.Select(r => r.Uri.AbsolutePath), Is.EqualTo(new[]
        {
            $"/release/{CoverPolicyTests.Release}/front-1200",
            $"/release/{CoverPolicyTests.Release}/front-500",
            $"/release/{CoverPolicyTests.Release}/front-250",
            SearchPath, BrowsePath, "/album-art=w1200-h1200",
        }));
        var model = new OutboundLogViewModel(rig.Journal, rig.Library.Time, rig.Library.Log.For<OutboundLogViewModel>());
        await model.RefreshCommand.ExecuteAsync(null);
        var row = model.Rows.Single(entry => entry.Text == "Обложки из источников");
        Assert.That(row.Detail, Does.StartWith("YouTube Music · "));
        Assert.That(row.Detail, Does.Not.Contain("Artist Album"));
        Assert.That((await rig.CoverPolicy.CountsAsync()).Missing, Is.Zero);
    }

    [Test]
    public async Task AnExistingFolderCoverSkipsSourceLookupWithConsentEnabled()
    {
        await using var rig = await MetadataRig.CreateAsync(withSources: true);
        Configure(new(rig));
        var id = await CoverPolicyTests.AlbumAsync(rig, mbid: null, group: null);
        var track = rig.Library.Read(c => CoverAlbum.Read(c, id))!.Tracks.Single();
        var folder = Path.GetDirectoryName(track.Path)!;
        var path = Path.Combine(folder, "cover.jpg");
        var bytes = CoverFixtures.Image(300);
        File.WriteAllBytes(path, bytes);
        var hash = CoverImageFacts.ContentHash(bytes);
        await rig.Library.Writer.ExecuteAsync(c => LibraryIndexer.AttachFolderArtwork(c, folder,
            new FolderArtwork(path, new ArtworkFacts(hash, "image/jpeg", 300, 300))));

        await rig.CoverPolicy.RefreshAsync([id]);

        Assert.That(rig.Network.Requests, Is.Empty);
        Assert.That(File.ReadAllBytes(path), Is.EqualTo(bytes));
        Assert.That(rig.Library.Read(c => CoverAlbum.Read(c, id))!.Sha256, Is.EqualTo(hash));
    }

    [Test]
    public async Task DisablingSourceRevokesTheRestOfTheBatchEvenAfterReenableAndKeepsSavedArt()
    {
        await using var rig = await MetadataRig.CreateAsync(withSources: true);
        Configure(new(rig));
        var first = await CoverPolicyTests.AlbumAsync(rig, mbid: null, group: null);
        var second = await CoverPolicyTests.AlbumAsync(rig, album: "Second", mbid: null, group: null);
        var progress = new InlineProgress<(int Done, int Total)>(value =>
        {
            if (value.Done != 1)
                return;
            rig.Services.SetCoverFromSourcesAsync(false).GetAwaiter().GetResult();
            rig.Services.SetCoverFromSourcesAsync(true).GetAwaiter().GetResult();
        });

        await rig.CoverPolicy.RefreshAsync([first, second], progress);

        Assert.That(rig.Network.Requests.Select(r => r.Uri.AbsolutePath),
            Is.EqualTo(new[] { SearchPath, BrowsePath, "/album-art=w1200-h1200" }));
        Assert.That(rig.Library.Read(c => c.Query("SELECT release_id FROM cover_origin", row => row.GetInt64(0))),
            Is.EqualTo(new[] { first }));
    }

    [Test]
    public async Task AQueuedMaintenancePortionUsesTheGrantItStartedWith()
    {
        await using var rig = await MetadataRig.CreateAsync(withSources: true);
        Configure(new(rig));
        var album = await CoverPolicyTests.AlbumAsync(rig, mbid: null, group: null);
        var work = new CoverRefreshWork(rig.CoverPolicy, rig.Playing);
        await work.PrepareAsync(default);
        Assert.That(await work.NextAsync(null, 50, default), Does.Contain(album));

        await rig.Services.SetCoverFromSourcesAsync(false);
        await rig.Services.SetCoverFromSourcesAsync(true);
        await work.ProcessAsync(album, default);
        Assert.That(rig.Network.Requests, Is.Empty);

        await work.PrepareAsync(default);
        await work.ProcessAsync(album, default);
        Assert.That(rig.Network.Requests, Has.Count.EqualTo(3));
    }

    [Test]
    public async Task ReenablingSourceCoversRestartsMaintenanceWithAFreshGrant()
    {
        await using var rig = await MetadataRig.CreateAsync(withSources: true);
        Configure(new(rig));
        await CoverPolicyTests.AlbumAsync(rig, mbid: null, group: null);
        var second = await CoverPolicyTests.AlbumAsync(rig, album: "Second", mbid: null, group: null);
        var work = new CoverRefreshWork(rig.CoverPolicy, rig.Playing);
        using var coordinator = new EnrichmentCoordinator(rig.Store, rig.Work, rig.Engine, rig.Rewriter, rig.Batches, rig.Services,
            rig.Library.Events, rig.Playing, rig.Connectivity, rig.Library.Storage, rig.Library.Time,
            rig.Library.Log.For<EnrichmentCoordinator>(), work);
        await coordinator.StartAsync();
        var firstRequests = 0;
        rig.Network.Route(FakeWeb.Path(SearchPath), request =>
        {
            using var body = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            if (body.RootElement.GetProperty("query").GetString() == "Artist Second")
                return FakeWeb.JsonAnswer(Answer("search").Replace("\"Album\"", "\"Second\"", StringComparison.Ordinal));
            if (++firstRequests == 1)
            {
                rig.Services.SetCoverFromSourcesAsync(false).GetAwaiter().GetResult();
                rig.Services.SetCoverFromSourcesAsync(true).GetAwaiter().GetResult();
            }
            return FakeWeb.JsonAnswer("{\"tabbedSearchResultsRenderer\":{}}");
        });
        rig.Network.Json(FakeWeb.Path(BrowsePath), Answer("browse").Replace("\"Album\"", "\"Second\"", StringComparison.Ordinal));

        Assert.That(await rig.Batches.RunAsync(work, default), Is.EqualTo(MaintenanceOutcome.Done));
        Assert.That(firstRequests, Is.EqualTo(2));
        Assert.That(rig.Library.Read(c => CoverAlbum.Read(c, second))!.Provider, Is.EqualTo("ytmusic"));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task SourceMissKeepsAnIdentifiedAlbumPendingWhenArchiveIsOff(bool identifiedEdition)
    {
        await using var rig = await MetadataRig.CreateAsync(withSources: true);
        Configure(new(rig) { DifferentTrack = true });
        var album = await CoverPolicyTests.AlbumAsync(rig, mbid: identifiedEdition ? CoverPolicyTests.Release : null);

        Assert.That(await rig.CoverPolicy.RefreshOneAsync(album, OutboundIntent.AfterImport, default), Is.EqualTo(CoverRefreshResult.Disabled));
        Assert.That(rig.Network.Requests.Select(r => r.Uri.AbsolutePath), Is.EqualTo(new[] { SearchPath, BrowsePath }));
    }

    [Test]
    public async Task VideoThumbnailThatMeetsTheSizeFloorIsRejectedByTheSquareCheck()
    {
        await using var rig = await MetadataRig.CreateAsync(withSources: true);
        Configure(new(rig));
        const string thumbnail = "https://i.ytimg.com/vi/fixture/maxresdefault.jpg";
        rig.Network.Json(FakeWeb.Path(BrowsePath), Answer("browse").Replace(SourceArt, thumbnail, StringComparison.Ordinal));
        CoverPolicyTests.Image(rig, "/vi/fixture/maxresdefault.jpg", CoverFixtures.Image(1280, 720));
        var album = await CoverPolicyTests.AlbumAsync(rig, mbid: null, group: null);

        await rig.CoverPolicy.RefreshAsync([album]);

        Assert.That(rig.Network.Requests.Any(request => request.Uri.AbsoluteUri == thumbnail), Is.True);
        Assert.That(rig.Library.Read(c => CoverAlbum.Read(c, album))!.Sha256, Is.Null);
    }

    [Test]
    public void CoverOperationAdmitsOnlyItsRegisteredHostsAndEndpoints()
    {
        var op = OutboundOperation.CoverFromSources;
        var image = new Uri("https://lh3.googleusercontent.com/album-cover=w1200-h1200");
        Assert.That(OutboundRegistry.HttpProvider(op, image, HttpMethod.Get, true), Is.EqualTo(OutboundProvider.YouTubeMusic));
        Assert.That(OutboundRegistry.HttpProvider(op, new Uri("https://i.ytimg.com/vi/fixture/sddefault.jpg"), HttpMethod.Get, true),
            Is.EqualTo(OutboundProvider.YouTubeMusic));
        Assert.That(OutboundRegistry.HttpProvider(null, image, HttpMethod.Get, false), Is.Null);
        Assert.That(OutboundRegistry.HttpProvider((OutboundOperation)97, image, HttpMethod.Get, false), Is.Null);
        Assert.That(OutboundRegistry.HttpProvider(op, new Uri("https://lh3.googleusercontent.com.example/cover"), HttpMethod.Get, true), Is.Null);
        Assert.That(OutboundRegistry.HttpProvider(op, new Uri("https://music.youtube.com/youtubei/v1/player"), HttpMethod.Post, false), Is.Null);
        Assert.That(OutboundRegistry.HttpProvider(op, new Uri("https://coverartarchive.org/release/known/front-1200"), HttpMethod.Get, false), Is.Null);
        Assert.That(OutboundRegistry.AllowsProcess(op, OutboundProvider.YouTubeMusic), Is.True);
        Assert.That(OutboundRegistry.AllowsProcess(op, OutboundProvider.YouTube), Is.False);
    }

    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    private sealed class CoverFixturesRoutes(MetadataRig rig)
    {
        internal MetadataRig Rig { get; } = rig;
        internal string? SearchBody { get; set; }
        internal string? BrowseBody { get; set; }
        internal bool DifferentTrack { get; init; }
        internal int Size { get; init; } = 1200;
    }
}
