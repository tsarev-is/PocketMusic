using System.Net;
using Microsoft.Extensions.Time.Testing;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Sources.SoundCloud;
using PocketMusic.Tests.Metadata;

namespace PocketMusic.Tests.Sources;

/// <summary>
/// The key of the web API, the pacing, the retries after 429 and the classes of errors, through the real outbound boundary.
/// </summary>
public sealed class SoundCloudClientTests
{
    private SoundCloudRig _rig = null!;

    [SetUp]
    public async Task SetUp() => _rig = await SoundCloudRig.CreateAsync();

    [TearDown]
    public async Task TearDown() => await _rig.DisposeAsync();

    private static OutboundIntent Find(string text = "burial archangel") => OutboundIntent.Search(true, SearchTrigger.Find, text)!;

    private Task<string> GetAsync(string path = "search/tracks?q=x", OutboundIntent? intent = null) =>
        _rig.Client.GetAsync(path, intent ?? Find(), _rig.Client.Deadline(TimeSpan.FromSeconds(3)), CancellationToken.None);

    [Test]
    public async Task TheKey_IsTakenFromTheLastScriptOfThePageAndKeptForTheNextRun()
    {
        _rig.Search("tracks", "search-tracks.json");

        await GetAsync();

        Assert.That(SoundCloudRig.KeyOf(_rig.Api.Single()), Is.EqualTo(SoundCloudFixtures.Key));
        Assert.That(_rig.Web.Requests.Count(r => r.Uri.Host == "a-v2.sndcdn.com"), Is.EqualTo(1), "the key is in the last script");
        Assert.That(_rig.Web.Requests.Where(r => r.Uri.Host != SoundCloudClient.ApiHost).Select(r => r.Uri.Query), Has.All.Empty,
            "nothing of the owner goes with the page");
        Assert.That((await _rig.Cache.TryGetAsync("soundcloud-key", "client_id"))?.Payload, Is.EqualTo(SoundCloudFixtures.Key));

        // A new process reads the stored key and does not load the page again.
        var next = new SoundCloudClient(_rig.Http, _rig.Cache, _rig.Health, TimeProvider.System,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<SoundCloudClient>.Instance, SoundCloudRig.Fast, _ => _rig.Web);
        await next.GetAsync("search/tracks?q=y", Find(), next.Deadline(TimeSpan.FromSeconds(3)), CancellationToken.None);
        Assert.That(_rig.KeyPages, Is.EqualTo(1));
    }

    [Test]
    public async Task ARefusedKey_IsRenewedOnceAndTheRequestRepeated()
    {
        await _rig.Cache.PutAsync("soundcloud-key", "client_id", "StaleKey000000000000000000000000", null);
        _rig.Web.Route(u => u.Host == SoundCloudClient.ApiHost, request => SoundCloudRig.KeyOf(request.RequestUri!) == SoundCloudFixtures.Key
            ? FakeWeb.JsonAnswer(SoundCloudFixtures.Read("search-tracks.json"))
            : new HttpResponseMessage(HttpStatusCode.Unauthorized));

        var body = await GetAsync();

        Assert.That(body, Does.Contain("\"collection\""));
        Assert.That(_rig.Api.Select(SoundCloudRig.KeyOf), Is.EqualTo(new[] { "StaleKey000000000000000000000000", SoundCloudFixtures.Key }));
        Assert.That(_rig.KeyPages, Is.EqualTo(1));
        Assert.That((await _rig.Cache.TryGetAsync("soundcloud-key", "client_id"))?.Payload, Is.EqualTo(SoundCloudFixtures.Key));
    }

    [Test]
    public async Task ASecondRefusal_EndsTheOperationAsNotAnswering()
    {
        await _rig.Cache.PutAsync("soundcloud-key", "client_id", "StaleKey000000000000000000000000", null);
        _rig.Web.Route(u => u.Host == SoundCloudClient.ApiHost, _ => new HttpResponseMessage(HttpStatusCode.Unauthorized));

        var error = Assert.ThrowsAsync<SoundCloudException>(() => GetAsync());

        Assert.That(error!.Error, Is.EqualTo(SoundCloudError.NoAnswer));
        Assert.That(_rig.Api, Has.Count.EqualTo(2), "one new key, one more attempt, no more");
        Assert.That(_rig.KeyPages, Is.EqualTo(1));
        Assert.That((await _rig.Health.ReadAsync()).Status, Is.EqualTo(SoundCloudStatus.Unknown), "a request is not an operation: its caller records");
    }

    [Test]
    public async Task RequestsRefusedTogether_WaitForOneNewKey()
    {
        await _rig.Cache.PutAsync("soundcloud-key", "client_id", "StaleKey000000000000000000000000", null);
        _rig.Web.Route(u => u.Host == SoundCloudClient.ApiHost, request =>
        {
            if (SoundCloudRig.KeyOf(request.RequestUri!) == SoundCloudFixtures.Key)
                return FakeWeb.JsonAnswer(SoundCloudFixtures.Read("search-tracks-empty.json"));
            return new HttpResponseMessage(HttpStatusCode.Unauthorized);
        });

        await Task.WhenAll(Enumerable.Range(0, 4).Select(i => GetAsync("search/tracks?q=" + i)));

        Assert.That(_rig.KeyPages, Is.EqualTo(1), "the concurrent refusals share one extraction");
    }

    [Test]
    public async Task APageWithoutTheKey_IsASiteChange()
    {
        _rig.Web.Route(u => u.Host == "soundcloud.com", _ => new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent(SoundCloudFixtures.Read("home-changed.html")) });

        var error = Assert.ThrowsAsync<SoundCloudException>(() => GetAsync());

        Assert.That(error!.Error, Is.EqualTo(SoundCloudError.SiteChanged));
        Assert.That(error.Failure, Is.EqualTo(Core.Sources.SourceFailure.SiteChanged));
        Assert.That(_rig.Api, Is.Empty, "without a key the web API is not asked");
    }

    [Test]
    public async Task A429_IsRepeatedAfterAWaitAndTheAnswerComes()
    {
        var refused = 0;
        _rig.Web.Route(u => u.Host == SoundCloudClient.ApiHost, _ => refused++ < 2
            ? new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            : FakeWeb.JsonAnswer(SoundCloudFixtures.Read("search-tracks.json")));

        var body = await GetAsync();

        Assert.That(body, Does.Contain("\"collection\""));
        Assert.That(_rig.Api, Has.Count.EqualTo(3));
    }

    [Test]
    public async Task A429ThatLastsLongerThanTheTimeOfTheSource_DidNotAnswer()
    {
        _rig.Web.Route(u => u.Host == SoundCloudClient.ApiHost, _ => new HttpResponseMessage(HttpStatusCode.TooManyRequests));

        var error = Assert.ThrowsAsync<SoundCloudException>(() =>
            _rig.Client.GetAsync("search/tracks?q=x", Find(), _rig.Client.Deadline(TimeSpan.FromMilliseconds(60)), CancellationToken.None));

        Assert.That(error!.Error, Is.EqualTo(SoundCloudError.NoAnswer));
        Assert.That(error.Code, Is.EqualTo("rate_limited"));
        Assert.That(_rig.Api.Count, Is.InRange(1, 3), "the waits end inside the time of the source");
        Assert.That((await _rig.Journal.ReadAsync()).Single().Ok, Is.False);
    }

    [Test]
    public async Task ABrokenConnection_IsABlockOfTheNetwork()
    {
        _rig.Web.Offline = true;

        var error = Assert.ThrowsAsync<SoundCloudException>(() => GetAsync());

        Assert.That(error!.Error, Is.EqualTo(SoundCloudError.Blocked));
        Assert.That(error.Failure, Is.EqualTo(Core.Sources.SourceFailure.Blocked));
        Assert.That(_rig.Web.Requests.Count(r => r.Uri.Host == "soundcloud.com"), Is.GreaterThan(1), "a broken connection is tried again in the time");
    }

    [Test]
    public async Task AResetConnection_IsTriedAgainAndTheAnswerComes()
    {
        await _rig.Cache.PutAsync("soundcloud-key", "client_id", SoundCloudFixtures.Key, null);
        var resets = 0;
        _rig.Web.Route(u => u.Host == SoundCloudClient.ApiHost, _ => resets++ < 1
            ? throw new HttpRequestException("Connection reset by peer", new IOException("reset"))
            : FakeWeb.JsonAnswer(SoundCloudFixtures.Read("search-tracks.json")));

        var body = await GetAsync();

        Assert.That(body, Does.Contain("\"collection\""));
        Assert.That(_rig.Api, Has.Count.EqualTo(2), "the reset was tried once more");
    }

    [Test]
    public async Task AConnectionResetEveryTime_IsBlockedAtTheEndOfTheTime()
    {
        await _rig.Cache.PutAsync("soundcloud-key", "client_id", SoundCloudFixtures.Key, null);
        _rig.Web.Route(u => u.Host == SoundCloudClient.ApiHost, _ => throw new HttpRequestException("Connection reset by peer", new IOException("reset")));

        var error = Assert.ThrowsAsync<SoundCloudException>(() =>
            _rig.Client.GetAsync("search/tracks?q=x", Find(), _rig.Client.Deadline(TimeSpan.FromMilliseconds(500)), CancellationToken.None));

        Assert.That((error!.Error, error.Code), Is.EqualTo((SoundCloudError.Blocked, "connection")));
        Assert.That(_rig.Api.Count, Is.GreaterThan(1), "the reset was tried again while the time allowed");
    }

    [Test]
    public async Task TheOwnersCancel_IsNotTriedAgain()
    {
        await _rig.Cache.PutAsync("soundcloud-key", "client_id", SoundCloudFixtures.Key, null);
        using var cancel = new CancellationTokenSource();
        _rig.Web.Route(u => u.Host == SoundCloudClient.ApiHost, _ =>
        {
            cancel.Cancel();
            throw new HttpRequestException("Connection reset by peer", new IOException("reset"));
        });

        Assert.CatchAsync<OperationCanceledException>(() =>
            _rig.Client.GetAsync("search/tracks?q=x", Find(), _rig.Client.Deadline(TimeSpan.FromSeconds(3)), cancel.Token));
        Assert.That(_rig.Api, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task EveryRequestRefusedWhileThePageGivesTheSameKey_SharesOneRefreshAndItsFailure()
    {
        await _rig.Cache.PutAsync("soundcloud-key", "client_id", SoundCloudFixtures.Key, null);
        _rig.Web.Route(u => u.Host == SoundCloudClient.ApiHost, _ => new HttpResponseMessage(HttpStatusCode.Unauthorized));

        var errors = await Task.WhenAll(Enumerable.Range(0, 4).Select(async i =>
        {
            try
            {
                await GetAsync("search/tracks?q=" + i);
                return null;
            }
            catch (SoundCloudException ex)
            {
                return ex;
            }
        }));

        Assert.That(errors, Has.All.Not.Null);
        Assert.That(_rig.KeyPages, Is.EqualTo(1), "the requests refused with one key wait for one new key, even when it is the same");
        Assert.That(_rig.Api, Has.Count.EqualTo(8), "each request: one attempt, one more with the new key");
    }

    [Test]
    public async Task AnAddressThatExpiredBeforeItsCheck_IsResolvedOnceMore()
    {
        _rig.Answer("/tracks/161335611", "track-downloadable.json");
        var resolutions = 0;
        _rig.Web.Route(u => u.Host == SoundCloudClient.ApiHost && u.AbsolutePath.StartsWith("/media/", StringComparison.Ordinal), _ =>
            FakeWeb.JsonAnswer("{\"url\":\"https://playback.media-streaming.soundcloud.cloud/x/" + ++resolutions + "/playlist.m3u8?Policy=p\"}"));
        _rig.Web.Route(u => u.Host == "playback.media-streaming.soundcloud.cloud", request =>
            new HttpResponseMessage(request.RequestUri!.AbsolutePath.Contains("/1/", StringComparison.Ordinal) ? HttpStatusCode.Forbidden : HttpStatusCode.PartialContent));
        var copy = Core.Search.Online.ResultNormalizer.Normalize(SoundCloudResults.Track(SoundCloudParser.Track(SoundCloudFixtures.Read("track-downloadable.json"))));

        var item = await new SoundCloudStreamResolver(_rig.Client, _rig.Services).ResolveAsync(copy, CancellationToken.None);

        Assert.That(item.StreamUrl, Does.Contain("/x/2/"), "the second address plays");
        Assert.That(resolutions, Is.EqualTo(2), "one fresh resolution, no more");
        Assert.That(item.Hls, Is.True);
        Assert.That((await _rig.Health.ReadAsync()).Status, Is.EqualTo(SoundCloudStatus.Working));
    }

    [Test]
    public async Task AnAddressThatIsRefusedTwice_FailsThePreview()
    {
        _rig.Answer("/tracks/161335611", "track-downloadable.json");
        _rig.Web.Route(u => u.Host == SoundCloudClient.ApiHost && u.AbsolutePath.StartsWith("/media/", StringComparison.Ordinal), _ =>
            FakeWeb.JsonAnswer("{\"url\":\"https://playback.media-streaming.soundcloud.cloud/x/playlist.m3u8\"}"));
        _rig.Web.Status(u => u.Host == "playback.media-streaming.soundcloud.cloud", HttpStatusCode.Forbidden);
        var copy = Core.Search.Online.ResultNormalizer.Normalize(SoundCloudResults.Track(SoundCloudParser.Track(SoundCloudFixtures.Read("track-downloadable.json"))));

        var error = Assert.ThrowsAsync<SoundCloudException>(() => new SoundCloudStreamResolver(_rig.Client, _rig.Services).ResolveAsync(copy, CancellationToken.None));

        Assert.That(error!.Code, Is.EqualTo("stream_403"));
        Assert.That(_rig.Web.Requests.Count(r => r.Uri.Host == "playback.media-streaming.soundcloud.cloud"), Is.EqualTo(2));
        Assert.That((await _rig.Health.ReadAsync()).Status, Is.EqualTo(SoundCloudStatus.Blocked));
    }

    [TestCase(1000, SoundCloudError.Blocked, TestName = "A hanging connection inside the time of the operation: blocked")]
    [TestCase(100, SoundCloudError.NoAnswer, TestName = "A hanging connection at the end of the time of the operation: no answer")]
    public async Task AnAnswerThatNeverComes_IsGivenUpAtTheTimeout(int operationMs, SoundCloudError expected)
    {
        await _rig.Cache.PutAsync("soundcloud-key", "client_id", SoundCloudFixtures.Key, null);
        var client = new SoundCloudClient(_rig.Http, _rig.Cache, _rig.Health, TimeProvider.System,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<SoundCloudClient>.Instance, SoundCloudRig.Fast with { RequestTimeout = TimeSpan.FromMilliseconds(150) },
            _ => new Hanging());

        var error = Assert.ThrowsAsync<SoundCloudException>(() =>
            client.GetAsync("search/tracks?q=x", Find(), client.Deadline(TimeSpan.FromMilliseconds(operationMs)), CancellationToken.None));

        Assert.That(error!.Error, Is.EqualTo(expected));
        Assert.That(error.Code, Is.EqualTo("timeout"));
    }

    private sealed class Hanging : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    [Test]
    public void TheWebApiAnswersTheSwitchOff_WithoutARequest()
    {
        _rig.Services.SetEnabled(OutboundProvider.SoundCloud, false);

        var error = Assert.ThrowsAsync<SoundCloudException>(() => GetAsync());

        Assert.That(error!.Error, Is.EqualTo(SoundCloudError.Disabled));
        Assert.That(_rig.Web.Requests, Is.Empty);
    }

    [Test]
    public async Task TheRequestsOfASearch_ShareOneTransportAndAskForHttp2()
    {
        _rig.Search("tracks", "search-tracks.json").Search("users", "search-users.json").Search("albums", "search-albums.json")
            .Search("playlists", "search-playlists.json");
        var transports = 0;
        var versions = new List<Version>();
        var client = new SoundCloudClient(_rig.Http, _rig.Cache, _rig.Health, TimeProvider.System,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<SoundCloudClient>.Instance, SoundCloudRig.Fast, _ =>
            {
                Interlocked.Increment(ref transports);
                return new Recording(_rig.Web, versions);
            });
        var search = new SoundCloudSearch(client, _rig.Services, Microsoft.Extensions.Logging.Abstractions.NullLogger<SoundCloudSearch>.Instance);

        await foreach (var _ in search.SearchAsync("Burial Archangel", Find(), CancellationToken.None))
        {
        }

        await foreach (var _ in search.SearchAsync("Burial", Find("burial"), CancellationToken.None))
        {
        }

        Assert.That(_rig.Api, Has.Count.EqualTo(8), "two searches of four kinds");
        Assert.That(transports, Is.EqualTo(1), "one pool of connections for every request: no new TLS connection per request");
        Assert.That(versions, Has.All.EqualTo(System.Net.HttpVersion.Version20));
    }

    private sealed class Recording(FakeWeb web, List<Version> versions) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (versions)
                versions.Add(request.Version);
            using var invoker = new HttpMessageInvoker(web, disposeHandler: false);
            return invoker.SendAsync(request, cancellationToken);
        }
    }

    [Test]
    public async Task TheRequestsToOneHost_AreKeptHalfASecondApart()
    {
        var clock = new FakeTimeProvider();
        var pacer = new SoundCloudPacer(clock, TimeSpan.FromMilliseconds(500));

        var first = pacer.WaitAsync(SoundCloudClient.ApiHost, CancellationToken.None);
        var second = pacer.WaitAsync(SoundCloudClient.ApiHost, CancellationToken.None);
        var other = pacer.WaitAsync("soundcloud.com", CancellationToken.None);

        Assert.That(first.IsCompleted, Is.True);
        Assert.That(other.IsCompleted, Is.True, "each host has its own pace");
        Assert.That(second.IsCompleted, Is.False);
        clock.Advance(TimeSpan.FromMilliseconds(499));
        Assert.That(second.IsCompleted, Is.False);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        await second.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Test]
    public void TheTuningOfTheApp_IsTheOneOfTheDesign()
    {
        var tuning = SoundCloudTuning.Default;

        Assert.Multiple(() =>
        {
            Assert.That(tuning.MinInterval, Is.EqualTo(TimeSpan.FromMilliseconds(500)), "not more than 2 requests per second to a host");
            Assert.That(tuning.Backoff.Take(3), Is.EqualTo(new[] { TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4) }));
            Assert.That(tuning.Backoff.Aggregate(TimeSpan.Zero, (a, b) => a + b), Is.LessThanOrEqualTo(TimeSpan.FromSeconds(60)));
            Assert.That(tuning.SearchTime, Is.EqualTo(TimeSpan.FromSeconds(5)));
            Assert.That(tuning.LongTime, Is.EqualTo(TimeSpan.FromSeconds(60)));
            Assert.That(tuning.SearchLimit, Is.EqualTo(20));
            Assert.That(tuning.PageSize, Is.EqualTo(50));
        });
    }
}
