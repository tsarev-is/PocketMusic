using System.Net;
using System.Net.Http.Headers;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.Bandcamp;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Metadata;
using PocketMusic.Tests.Search;
using static PocketMusic.Tests.Sources.Bandcamp.BandcampFixture;

namespace PocketMusic.Tests.Sources.Bandcamp;

public sealed class BandcampClientTests
{
    [Test]
    public async Task SearchReturnsOfficialTracksAlbumsArtistsAndLabels()
    {
        await using var work = await DownloadHarness.CreateAsync();
        var fixture = new BandcampFixture(work);
        fixture.Web.Json(FakeWeb.Path(BandcampAddresses.Search), Read("search"))
            .Json(Release("101"), Read("release-paid")).Json(Release("102"), Read("release-track-album"));
        var client = fixture.Client();

        var replies = await Collect(fixture.Search(client).SearchAsync("Atlas Field", SearchIntent(), CancellationToken.None));
        var last = replies[^1];
        var track = last.Tracks.Single().Primary.Raw;
        var album = last.Albums.Single().Raw;
        Assert.Multiple(() =>
        {
            Assert.That(last.Artists.Select(a => a.Raw.Title), Is.EqualTo(new[] { "Atlas Field", "Example Label" }));
            Assert.That(last.Artists.Single(a => a.Raw.IsLabel).Raw.SourcePage, Is.EqualTo("https://label-15.bandcamp.com/"));
            Assert.That(album.Title, Is.EqualTo("Signal Atlas"));
            Assert.That(album.TrackCount, Is.EqualTo(2));
            Assert.That(album.Officiality, Is.EqualTo(1));
            Assert.That(track.Officiality, Is.EqualTo(1));
            Assert.That(track.DurationMs, Is.GreaterThan(0));
            Assert.That(track.StreamAvailable, Is.True);
            Assert.That(track.Format, Is.EqualTo(new AudioFormat("mp3", 128)));
            Assert.That(track.Url, Does.StartWith("https://artist-11.bandcamp.com/track/"));
            Assert.That(track.ThumbnailUrl, Is.EqualTo("https://f4.bcbits.com/img/a0000010201_3.jpg"));
            Assert.That(album.ThumbnailUrl, Is.EqualTo("https://f4.bcbits.com/img/a0000000101_3.jpg"));
            Assert.That(last.Artists[0].Raw.ThumbnailUrl, Is.EqualTo("https://f4.bcbits.com/img/0000000011_23.jpg"));
            Assert.That(last.Sources.Single().Found, Is.EqualTo(4));
            Assert.That(replies.Any(r => r.Artists.Count > 0 && r.Tracks.Count == 0), Is.True);
        });
    }

    [Test]
    public async Task BrokenReleaseDetailsKeepTheBareResultAndOtherEnrichedResults()
    {
        await using var work = await DownloadHarness.CreateAsync();
        var fixture = new BandcampFixture(work);
        fixture.Web.Json(FakeWeb.Path(BandcampAddresses.Search), Read("search"))
            .Json(Release("101"), "{ broken")
            .Json(Release("102"), Read("release-track-album"));
        var client = fixture.Client();

        var intent = SearchIntent();
        var last = (await Collect(fixture.Search(client).SearchAsync("Atlas Field", intent, CancellationToken.None)))[^1];
        var boundary = new OutboundBoundary(fixture.Journal, fixture.Services, () => true, work.Library.Log.For<OutboundBoundary>());
        using var http = new PocketMusic.Core.Networking.OutboundHttpClientFactory(boundary)
            .CreateClient(new BandcampTransport((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))));
        using var image = new HttpRequestMessage(HttpMethod.Get, last.Albums.Single().Raw.ThumbnailUrl);
        image.Options.Set(PocketMusic.Core.Networking.OutboundHttpClientFactory.Operation, intent);
        using var response = await http.SendAsync(image);
        var entry = (await fixture.Journal.ReadAsync()).Single();

        Assert.Multiple(() =>
        {
            Assert.That(entry.Ok, Is.True);
            Assert.That(work.Library.Count("SELECT attempts FROM outbound_log"), Is.EqualTo(4));
            Assert.That(last.Albums.Single().Raw.TrackCount, Is.Null);
            Assert.That(last.Tracks.Single().Primary.Raw.StreamAvailable, Is.True);
            Assert.That(last.Sources.Single().Status, Is.EqualTo(SourceStatus.Done));
            Assert.That(last.Sources.Single().Found, Is.EqualTo(4));
            Assert.That(client.Failure, Is.Null);
        });
    }

    [TestCase("https://f4.bcbits.com/img/a0000000101_3.jpg", true)]
    [TestCase("https://f4.bcbits.com/img/0000000011_23.jpg", true)]
    [TestCase("https://f4.bcbits.com/img/aa0000000101_3.jpg", false)]
    [TestCase("https://f4.bcbits.com/img/a0000000101_3.jpg?extra=1", false)]
    public void ArtworkRegistryAcceptsReleaseAndBandImages(string url, bool allowed)
    {
        var address = new Uri(url);
        var provider = OutboundRegistry.HttpProvider(OutboundOperation.SourceSearch, address, HttpMethod.Get, redirect: false);
        Assert.That(provider, Is.EqualTo(allowed ? OutboundProvider.Bandcamp : (OutboundProvider?)null));
    }

    [TestCase("release-paid", "11", "101", false, 2)]
    [TestCase("release-free", "14", "105", true, 2)]
    [TestCase("release-name-your-price", "13", "104", true, 2)]
    [TestCase("release-purchase-only", "12", "103", false, 1)]
    public async Task ReleasePricingAndPlayableTracksComeFromTheRelease(string file, string band, string id, bool free, int available)
    {
        await using var work = await DownloadHarness.CreateAsync();
        var fixture = new BandcampFixture(work);
        fixture.Web.Json(Release(id), Read(file));
        var client = fixture.Client();
        var release = (await client.ReleaseAsync(band, id, "a", OutboundIntent.ArtistDiscography, CancellationToken.None))!;
        Assert.Multiple(() =>
        {
            Assert.That(release.Free, Is.EqualTo(free));
            Assert.That(release.Tracks.Count(t => t.Available), Is.EqualTo(available));
            Assert.That(release.Date, Does.Match(@"\d{4}-\d{2}-\d{2}"));
        });
    }

    [Test]
    public async Task CatalogUsesEachLabelCreditAndFiltersTheArtistFallback()
    {
        await using var work = await DownloadHarness.CreateAsync();
        var fixture = new BandcampFixture(work);
        fixture.Web.Json(Band("11"), Read("band-artist")).Json(Band("15"), Read("band-label"))
            .Json(Band("999"), Read("not-found")).Json(FakeWeb.Path(BandcampAddresses.Search), Read("search-artists"))
            .Json(Release("103"), Read("release-purchase-only"));
        var catalog = new BandcampDiscography(fixture.Client());
        var artist = await catalog.FindArtistAsync("Atlas Field", CancellationToken.None);
        var label = await catalog.CatalogAsync("15", CancellationToken.None);
        var edition = await catalog.EditionAsync(label[1], CancellationToken.None);
        Assert.ThrowsAsync<BandcampPageNotFoundException>(() => catalog.CatalogAsync("999", CancellationToken.None));
        Assert.Multiple(() =>
        {
            Assert.That(artist.Select(a => a.Title), Is.EqualTo(new[] { "Signal Atlas", "Second Signal" }));
            Assert.That(label.Select(x => x.Artist), Is.EqualTo(new[] { "Atlas Field", "Lunar Dial", "Lunar Dial" }));
            Assert.That(label[2].SourceType, Is.EqualTo("t"));
            Assert.That(edition!.Tracks, Has.Count.EqualTo(9));
            Assert.That(label[1].ArtworkUrl, Is.EqualTo("https://f4.bcbits.com/img/a0000002103_3.jpg"));
            Assert.That(edition.CoverUrl, Is.EqualTo(label[1].ArtworkUrl));
            Assert.That(BandcampDiscography.Candidates(edition).Single().Matches, Has.Count.EqualTo(1));
        });
    }

    [TestCase(HttpStatusCode.OK, "search-empty", SourceStatus.Done, null)]
    [TestCase(HttpStatusCode.OK, null, SourceStatus.Failed, SourceFailure.Broken)]
    [TestCase(HttpStatusCode.Forbidden, null, SourceStatus.Failed, SourceFailure.Blocked)]
    public async Task ASourceFailureOrEmptyResponseDoesNotAffectOtherSources(HttpStatusCode status, string? file,
        SourceStatus expected, SourceFailure? failure)
    {
        await using var work = await DownloadHarness.CreateAsync();
        var fixture = new BandcampFixture(work);
        fixture.Web.Route(FakeWeb.Path(BandcampAddresses.Search), _ => status == HttpStatusCode.OK
            ? FakeWeb.JsonAnswer(file is null ? "{ unexpected" : Read(file)) : new(status));
        var client = fixture.Client();
        var other = new FakeSource { Results = _ => [Raws.Track("track", "Other result", "Other artist")] };
        var last = (await Collect(fixture.Search(client, other).SearchAsync("Atlas Field", SearchIntent(), CancellationToken.None)))[^1];

        Assert.Multiple(() =>
        {
            Assert.That(last.Sources.Single(s => s.Name == "Bandcamp"), Is.EqualTo(new SourceState("Bandcamp", expected, failure, 0) { Id = SourceIds.Bandcamp }));
            Assert.That(last.Tracks.Single().Primary.Title, Is.EqualTo("Other result"));
            Assert.That(client.Failure, Is.EqualTo(failure));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task StalledFirstRequestReservesTimeForARetryUnlessTheOwnerCancels(bool ownerCancels)
    {
        await using var work = await DownloadHarness.CreateAsync();
        var fixture = new BandcampFixture(work);
        using var owner = new CancellationTokenSource();
        var attempts = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = fixture.Client(new BandcampTransport(async (_, token) =>
        {
            if (++attempts == 1)
            {
                started.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            return FakeWeb.JsonAnswer(Read("search-empty"));
        }));
        var intent = SearchIntent();
        var search = Collect(client.SearchAsync("Atlas Field", intent, owner.Token));
        await started.Task;
        if (ownerCancels)
        {
            await owner.CancelAsync();
            Assert.CatchAsync<OperationCanceledException>(async () => await search);
        }
        else
        {
            Assert.That(await search, Is.Empty);
        }

        var entry = (await fixture.Journal.ReadAsync()).Single();
        Assert.Multiple(() =>
        {
            Assert.That(attempts, Is.EqualTo(ownerCancels ? 1 : 2));
            Assert.That(entry.Ok, Is.EqualTo(!ownerCancels));
            Assert.That(entry.Cancelled, Is.EqualTo(ownerCancels));
            Assert.That(client.HasOutcome, Is.EqualTo(!ownerCancels));
        });
    }

    [Test]
    public async Task RateLimitRetriesAfterTheRequestedDelay()
    {
        await using var work = await DownloadHarness.CreateAsync();
        var fixture = new BandcampFixture(work);
        var attempts = 0;
        fixture.Web.Route(FakeWeb.Path(BandcampAddresses.Search), _ => ++attempts == 1
            ? new(HttpStatusCode.TooManyRequests) { Headers = { RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMilliseconds(350)) } }
            : FakeWeb.JsonAnswer(Read("search-empty")));
        await Collect(fixture.Client().SearchAsync("Atlas Field", SearchIntent(), CancellationToken.None));
        Assert.That(fixture.Web.Requests, Has.Count.EqualTo(2));
        Assert.That(fixture.Web.Requests[1].At - fixture.Web.Requests[0].At, Is.GreaterThanOrEqualTo(TimeSpan.FromMilliseconds(330)));
    }

    [Test]
    public async Task RetryAfterBeyondSearchBudgetBecomesUnreachable()
    {
        await using var work = await DownloadHarness.CreateAsync();
        var fixture = new BandcampFixture(work);
        fixture.Web.Route(FakeWeb.Path(BandcampAddresses.Search), _ =>
            new(HttpStatusCode.TooManyRequests) { Headers = { RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(1)) } });
        var search = new OnlineSearch([fixture.Client()], new CollectionMatcher(work.Library.Database, new AlbumTotals()),
            work.Network, TimeProvider.System, work.Library.Log.For<OnlineSearch>(), tuning: new(TimeSpan.FromMilliseconds(300)));
        var last = (await Collect(search.SearchAsync("Atlas Field", SearchIntent(), CancellationToken.None)))[^1];
        Assert.Multiple(() =>
        {
            Assert.That(last.Sources.Single().Failure, Is.EqualTo(SourceFailure.Unreachable));
            Assert.That(fixture.Web.Requests, Has.Count.EqualTo(1));
        });
    }

    [Test]
    public async Task AClockSetBackDoesNotStopTheRequests()
    {
        await using var work = await DownloadHarness.CreateAsync();
        var fixture = new BandcampFixture(work);
        fixture.Web.Json(FakeWeb.Path(BandcampAddresses.Search), Read("search-empty"));
        var clock = new SetBackClock();
        var client = fixture.Client(clock: clock);

        await Collect(client.SearchAsync("Atlas Field", SearchIntent(), CancellationToken.None));
        clock.Back = TimeSpan.FromDays(1);
        await Collect(client.SearchAsync("Atlas Field", SearchIntent(), CancellationToken.None));

        Assert.That(fixture.Web.Requests, Has.Count.EqualTo(2));
    }

    // The system clock whose time of the day is corrected while its monotonic time goes on.
    private sealed class SetBackClock : TimeProvider
    {
        public TimeSpan Back { get; set; }

        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() - Back;
    }

    [Test]
    public async Task OfflineSearchAndCatalogSendNothing()
    {
        await using var work = await DownloadHarness.CreateAsync();
        var fixture = new BandcampFixture(work);
        work.Network.IsConnected = false;
        var client = fixture.Client();
        var search = fixture.Search(client);
        Assert.That(search.HasNetwork, Is.False);
        var failure = Assert.ThrowsAsync<SourceSearchException>(() => Collect(client.SearchAsync("Atlas Field", SearchIntent(), CancellationToken.None)));
        Assert.ThrowsAsync<SourceSearchException>(() => client.CatalogAsync("11", OutboundIntent.ArtistDiscography, CancellationToken.None));
        var entries = await fixture.Journal.ReadAsync();
        Assert.Multiple(() =>
        {
            Assert.That(failure!.Failure, Is.EqualTo(SourceFailure.Unreachable));
            Assert.That(fixture.Web.Requests, Is.Empty);
            Assert.That(entries, Is.Empty);
            Assert.That(client.Failure, Is.Null);
        });
    }
}
