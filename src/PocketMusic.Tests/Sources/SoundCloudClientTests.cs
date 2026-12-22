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
    private WatchedClock _clock = null!;
    private SoundCloudRig _rig = null!;

    // The time stands still until a test lets a wait of the client pass: no outcome depends on how fast the machine is.
    [SetUp]
    public async Task SetUp()
    {
        _clock = new WatchedClock();
        _rig = await SoundCloudRig.CreateAsync(clock: _clock);
    }

    [TearDown]
    public async Task TearDown() => await _rig.DisposeAsync();

    private static OutboundIntent Find(string text = "burial archangel") => OutboundIntent.Search(true, SearchTrigger.Find, text)!;

    private Task<string> GetAsync(string path = "search/tracks?q=x", OutboundIntent? intent = null) =>
        _rig.Client.GetAsync(path, intent ?? Find(), _rig.Client.Deadline(TimeSpan.FromSeconds(3)), CancellationToken.None);

    // A client whose first attempts at the web API are held until the given number were sent: the requests are refused together, each
    // with the key it took first. Without the gate a request that takes the key only after the others renewed it holds the renewed key,
    // and its refusal earns a renewal of its own.
    private SoundCloudClient Together(int requests)
    {
        var gate = new GatedWeb(_rig.Web, u => u.Host == SoundCloudClient.ApiHost) { OpensWhenWaiting = requests };
        return new SoundCloudClient(_rig.Http, _rig.Cache, _rig.Health, _clock,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<SoundCloudClient>.Instance, SoundCloudRig.Fast, _ => gate);
    }

    // The keys each query was sent with, in the order of its attempts.
    private Dictionary<string, string?[]> KeysByQuery() =>
        _rig.Api.GroupBy(SoundCloudRig.Query).ToDictionary(g => g.Key, g => g.Select(SoundCloudRig.KeyOf).ToArray());

    // When each request to the web API went, counted from the start of the operation.
    private TimeSpan[] ApiOffsets(DateTimeOffset start) =>
        _rig.Web.Requests.Where(r => r.Uri.Host == SoundCloudClient.ApiHost).Select(r => r.At - start).ToArray();

    private static TimeSpan[] Ms(params int[] values) => values.Select(v => TimeSpan.FromMilliseconds(v)).ToArray();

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
        var next = new SoundCloudClient(_rig.Http, _rig.Cache, _rig.Health, _clock,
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

        var client = Together(4);

        var bodies = await Task.WhenAll(Enumerable.Range(0, 4).Select(i =>
            client.GetAsync("search/tracks?q=" + i, Find(), client.Deadline(TimeSpan.FromSeconds(3)), CancellationToken.None)));

        Assert.That(bodies, Has.All.Contains("\"collection\""));
        Assert.That(_rig.KeyPages, Is.EqualTo(1), "the concurrent refusals share one extraction");
        Assert.That(KeysByQuery(), Is.EquivalentTo(Enumerable.Range(0, 4).ToDictionary(i => i.ToString(System.Globalization.CultureInfo.InvariantCulture),
            _ => new[] { "StaleKey000000000000000000000000", SoundCloudFixtures.Key })), "each query: the stale key, then the new one");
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
        var start = _clock.GetUtcNow();

        var operation = GetAsync();
        await _clock.PassAsync(TimeSpan.FromMilliseconds(10), operation);
        await _clock.PassAsync(TimeSpan.FromMilliseconds(20), operation);
        var body = await operation;

        Assert.That(body, Does.Contain("\"collection\""));
        Assert.That(ApiOffsets(start), Is.EqualTo(Ms(0, 10, 30)), "the waits of the backoff: 10 ms, then 20 ms");
    }

    [Test]
    public async Task A429ThatLastsLongerThanTheTimeOfTheSource_DidNotAnswer()
    {
        _rig.Web.Route(u => u.Host == SoundCloudClient.ApiHost, _ => new HttpResponseMessage(HttpStatusCode.TooManyRequests));

        var start = _clock.GetUtcNow();

        var operation = _rig.Client.GetAsync("search/tracks?q=x", Find(), _rig.Client.Deadline(TimeSpan.FromMilliseconds(60)), CancellationToken.None);
        await _clock.PassAsync(TimeSpan.FromMilliseconds(10), operation);
        await _clock.PassAsync(TimeSpan.FromMilliseconds(20), operation);
        var error = Assert.ThrowsAsync<SoundCloudException>(() => operation);

        Assert.That(error!.Error, Is.EqualTo(SoundCloudError.NoAnswer));
        Assert.That(error.Code, Is.EqualTo("rate_limited"));
        Assert.That(ApiOffsets(start), Is.EqualTo(Ms(0, 10, 30)), "the waits of 10 and 20 ms end inside the 60 ms of the source, the next one of 40 ms would not");
        Assert.That((await _rig.Journal.ReadAsync()).Single().Ok, Is.False);
    }

    [Test]
    public async Task ABrokenConnection_IsABlockOfTheNetwork()
    {
        _rig.Web.Offline = true;
        var start = _clock.GetUtcNow();

        var operation = _rig.Client.GetAsync("search/tracks?q=x", Find(), _rig.Client.Deadline(TimeSpan.FromMilliseconds(60)), CancellationToken.None);
        await _clock.PassAsync(TimeSpan.FromMilliseconds(10), operation);
        await _clock.PassAsync(TimeSpan.FromMilliseconds(20), operation);
        var error = Assert.ThrowsAsync<SoundCloudException>(() => operation);

        Assert.That(error!.Error, Is.EqualTo(SoundCloudError.Blocked));
        Assert.That(error.Failure, Is.EqualTo(Core.Sources.SourceFailure.Blocked));
        Assert.That(_rig.Web.Requests.Where(r => r.Uri.Host == "soundcloud.com").Select(r => r.At - start), Is.EqualTo(Ms(0, 10, 30)),
            "a broken connection is tried again in the time");
    }

    [Test]
    public async Task AResetConnection_IsTriedAgainAndTheAnswerComes()
    {
        await _rig.Cache.PutAsync("soundcloud-key", "client_id", SoundCloudFixtures.Key, null);
        var resets = 0;
        _rig.Web.Route(u => u.Host == SoundCloudClient.ApiHost, _ => resets++ < 1
            ? throw new HttpRequestException("Connection reset by peer", new IOException("reset"))
            : FakeWeb.JsonAnswer(SoundCloudFixtures.Read("search-tracks.json")));
        var start = _clock.GetUtcNow();

        var operation = GetAsync();
        await _clock.PassAsync(TimeSpan.FromMilliseconds(10), operation);
        var body = await operation;

        Assert.That(body, Does.Contain("\"collection\""));
        Assert.That(ApiOffsets(start), Is.EqualTo(Ms(0, 10)), "the reset was tried once more, after the first wait");
    }

    [Test]
    public async Task AConnectionResetEveryTime_IsBlockedAtTheEndOfTheTime()
    {
        await _rig.Cache.PutAsync("soundcloud-key", "client_id", SoundCloudFixtures.Key, null);
        _rig.Web.Route(u => u.Host == SoundCloudClient.ApiHost, _ => throw new HttpRequestException("Connection reset by peer", new IOException("reset")));

        var start = _clock.GetUtcNow();

        var operation = _rig.Client.GetAsync("search/tracks?q=x", Find(), _rig.Client.Deadline(TimeSpan.FromMilliseconds(60)), CancellationToken.None);
        await _clock.PassAsync(TimeSpan.FromMilliseconds(10), operation);
        await _clock.PassAsync(TimeSpan.FromMilliseconds(20), operation);
        var error = Assert.ThrowsAsync<SoundCloudException>(() => operation);

        Assert.That((error!.Error, error.Code), Is.EqualTo((SoundCloudError.Blocked, "connection")));
        Assert.That(ApiOffsets(start), Is.EqualTo(Ms(0, 10, 30)), "the reset was tried again while the time allowed, the wait of 40 ms would not fit");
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
        var client = Together(4);

        var errors = await Task.WhenAll(Enumerable.Range(0, 4).Select(async i =>
        {
            try
            {
                await client.GetAsync("search/tracks?q=" + i, Find(), client.Deadline(TimeSpan.FromSeconds(3)), CancellationToken.None);
                return null;
            }
            catch (SoundCloudException ex)
            {
                return ex;
            }
        }));

        Assert.That(errors.Select(e => (e?.Error, e?.Code)), Has.All.EqualTo(((SoundCloudError?)SoundCloudError.NoAnswer, (string?)"unauthorized")));
        Assert.That(_rig.KeyPages, Is.EqualTo(1), "the requests refused with one key wait for one new key, even when it is the same");
        Assert.That(KeysByQuery(), Is.EquivalentTo(Enumerable.Range(0, 4).ToDictionary(i => i.ToString(System.Globalization.CultureInfo.InvariantCulture),
            _ => new[] { SoundCloudFixtures.Key, SoundCloudFixtures.Key })), "each query: one attempt, one more with the new key");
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
    public async Task ACopyKnownOnlyByItsPage_IsResolvedByThePage()
    {
        _rig.Answer("/resolve", "track-downloadable.json");
        _rig.Web.Route(u => u.Host == SoundCloudClient.ApiHost && u.AbsolutePath.StartsWith("/media/", StringComparison.Ordinal), _ =>
            FakeWeb.JsonAnswer("{\"url\":\"https://playback.media-streaming.soundcloud.cloud/x/playlist.m3u8\"}"));
        _rig.Web.Route(u => u.Host == "playback.media-streaming.soundcloud.cloud", _ => new HttpResponseMessage(HttpStatusCode.PartialContent));
        var card = Core.Sharing.ShareLinks.Read(Core.Sharing.ShareLinks.Wrap("https://soundcloud.com/burial-uk-1/archangel", "Archangel", "Burial"))!.Card()!;

        var item = await new SoundCloudStreamResolver(_rig.Client, _rig.Services).ResolveAsync(card.Primary, CancellationToken.None);

        Assert.That(item.StreamUrl, Does.StartWith("https://playback.media-streaming.soundcloud.cloud/x/"));
        Assert.That(_rig.Web.Requests.Single(r => r.Uri.AbsolutePath == "/resolve").Uri.Query,
            Does.Contain(Uri.EscapeDataString("https://soundcloud.com/burial-uk-1/archangel")), "the card of a shared link knows the page, not the number");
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

    [TestCase(1000, 150, SoundCloudError.Blocked, TestName = "A hanging connection inside the time of the operation: blocked")]
    [TestCase(100, 100, SoundCloudError.NoAnswer, TestName = "A hanging connection at the end of the time of the operation: no answer")]
    public async Task AnAnswerThatNeverComes_IsGivenUpAtTheTimeout(int operationMs, int givenUpMs, SoundCloudError expected)
    {
        await _rig.Cache.PutAsync("soundcloud-key", "client_id", SoundCloudFixtures.Key, null);
        var hanging = new Hanging();
        var client = new SoundCloudClient(_rig.Http, _rig.Cache, _rig.Health, _clock,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<SoundCloudClient>.Instance, SoundCloudRig.Fast with { RequestTimeout = TimeSpan.FromMilliseconds(150) },
            _ => hanging);

        var operation = client.GetAsync("search/tracks?q=x", Find(), client.Deadline(TimeSpan.FromMilliseconds(operationMs)), CancellationToken.None);
        var transport = await hanging.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(10));
        _clock.Advance(TimeSpan.FromMilliseconds(givenUpMs - 1));
        Assert.That(transport.IsCancellationRequested, Is.False, "the request still waits a millisecond before its time");
        _clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.That(transport.IsCancellationRequested, Is.True, "the request is given up at its time on the clock of the client");

        var error = Assert.ThrowsAsync<SoundCloudException>(() => operation);
        Assert.That(error!.Error, Is.EqualTo(expected));
        Assert.That(error.Code, Is.EqualTo("timeout"));
    }

    [Test]
    public async Task TheOwnersCancel_ReachesAHangingConnectionAtOnce()
    {
        await _rig.Cache.PutAsync("soundcloud-key", "client_id", SoundCloudFixtures.Key, null);
        var hanging = new Hanging();
        var client = new SoundCloudClient(_rig.Http, _rig.Cache, _rig.Health, _clock,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<SoundCloudClient>.Instance, SoundCloudRig.Fast, _ => hanging);
        using var cancel = new CancellationTokenSource();
        var start = _clock.GetUtcNow();

        var operation = client.GetAsync("search/tracks?q=x", Find(), client.Deadline(TimeSpan.FromSeconds(3)), cancel.Token);
        var transport = await hanging.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(transport.IsCancellationRequested, Is.False);
        cancel.Cancel();

        Assert.That(transport.IsCancellationRequested, Is.True, "the cancel reaches the transport without any time passing");
        Assert.CatchAsync<OperationCanceledException>(() => operation);
        Assert.That(_clock.GetUtcNow(), Is.EqualTo(start));
    }

    // A connection that never answers; it hands the test the token of the request when the request arrives.
    private sealed class Hanging : HttpMessageHandler
    {
        public TaskCompletionSource<CancellationToken> Arrived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Arrived.TrySetResult(cancellationToken);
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
        var client = new SoundCloudClient(_rig.Http, _rig.Cache, _rig.Health, _clock,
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
    public void TheRequestsToOneHost_AreKeptHalfASecondApart()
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
        Assert.That(second.IsCompletedSuccessfully, Is.True, "the slot comes with the time, at once");
    }

    [Test]
    public void ACancelledRequest_DoesNotKeepItsSlotFromTheNextOnes()
    {
        var clock = new FakeTimeProvider();
        var pacer = new SoundCloudPacer(clock, TimeSpan.FromMilliseconds(500));
        using var search = new CancellationTokenSource();
        _ = pacer.WaitAsync(SoundCloudClient.ApiHost, search.Token);
        var given = Enumerable.Range(0, 5).Select(_ => pacer.WaitAsync(SoundCloudClient.ApiHost, search.Token)).ToList();

        search.Cancel();
        var next = pacer.WaitAsync(SoundCloudClient.ApiHost, CancellationToken.None);
        var after = pacer.WaitAsync(SoundCloudClient.ApiHost, CancellationToken.None);

        Assert.That(given.Select(t => t.IsCanceled), Has.All.True);
        clock.Advance(TimeSpan.FromMilliseconds(500));
        Assert.That(next.IsCompletedSuccessfully, Is.True, "the five of the search before it are gone");
        Assert.That(after.IsCompleted, Is.False, "the requests that go still keep apart");
        clock.Advance(TimeSpan.FromMilliseconds(500));
        Assert.That(after.IsCompletedSuccessfully, Is.True);
    }

    [Test]
    public void AClockSetBack_DoesNotStopTheRequests()
    {
        var clock = new SetBackClock();
        var pacer = new SoundCloudPacer(clock, TimeSpan.FromMilliseconds(500));
        _ = pacer.WaitAsync(SoundCloudClient.ApiHost, CancellationToken.None);

        clock.Back = TimeSpan.FromDays(1);
        clock.Advance(TimeSpan.FromMilliseconds(500));

        Assert.That(pacer.WaitAsync(SoundCloudClient.ApiHost, CancellationToken.None).IsCompletedSuccessfully, Is.True);
    }

    // A clock whose time of the day is corrected while its monotonic time goes on.
    private sealed class SetBackClock : FakeTimeProvider
    {
        public TimeSpan Back { get; set; }

        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() - Back;

        public override long GetTimestamp() => base.GetUtcNow().Ticks;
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
