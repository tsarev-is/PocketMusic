using System.Globalization;
using System.Net;
using PocketMusic.Core.Metadata;
using PocketMusic.Core.Metadata.Lrclib;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Networking;

namespace PocketMusic.Tests.Metadata;

/// <summary>
/// The client of LRCLIB on saved answers: the lookup, the search that follows it, the tolerance of the duration, the instrumental
/// mark, the failures, and the record in the journal of outbound operations.
/// </summary>
public sealed class LrclibClientTests
{
    private static readonly LyricsQuery Tram = new("Утренний трамвай", "Северный ветер", "Первый снег", 285_000);

    private MetadataRig _rig = null!;

    [SetUp]
    public async Task SetUp()
    {
        _rig = await MetadataRig.CreateAsync();
    }

    [TearDown]
    public async Task TearDown()
    {
        await _rig.DisposeAsync();
    }

    internal static string Answer(string name) => File.ReadAllText(Path.Combine(TestContext.CurrentContext.TestDirectory, "Fixtures", "lrclib", name));

    [Test]
    public async Task Lookup_ReturnsTheSynchronizedText_AndAsksOnce_WithTheTagsAndTheDuration()
    {
        _rig.Network.Json(FakeWeb.Path("/api/get"), Answer("get-synced.json"));

        var answer = await _rig.Lrclib.FindAsync(Tram, OutboundIntent.AfterImport, default);

        var request = _rig.Network.Requests.Single();
        Assert.Multiple(() =>
        {
            Assert.That(answer.Kind, Is.EqualTo(LyricsAnswerKind.Synced));
            Assert.That(answer.SyncedLrc, Does.StartWith("[00:12.40] Утренний трамвай идёт на кольцо"));
            Assert.That(answer.Plain, Does.StartWith("Утренний трамвай идёт на кольцо"));
            Assert.That(request.Uri.Host, Is.EqualTo("lrclib.net"));
            Assert.That(Uri.UnescapeDataString(request.Uri.Query), Is.EqualTo("?artist_name=Северный ветер&track_name=Утренний трамвай&album_name=Первый снег&duration=285"));
            Assert.That(request.UserAgent, Is.EqualTo("PocketMusic/0.3.0 ( https://example.org/pocketmusic )"), "the app, its version and the repository; nothing about the owner");
        });
    }

    [Test]
    public async Task Lookup_IsRecordedInTheJournal_AsFileEnrichmentToLrclib()
    {
        _rig.Network.Json(FakeWeb.Path("/api/get"), Answer("get-synced.json"));

        await _rig.Lrclib.FindAsync(Tram, OutboundIntent.AfterImport, default);

        var entry = (await _rig.Journal.ReadAsync()).Single();
        Assert.Multiple(() =>
        {
            Assert.That(entry.Operation, Is.EqualTo(OutboundOperation.FileEnrichment));
            Assert.That(entry.Provider, Is.EqualTo(OutboundProvider.Lrclib));
            Assert.That(entry.Ok, Is.True);
            Assert.That(entry.Blocked, Is.False);
        });
    }

    [Test]
    public async Task ALookupWithoutAnAnswer_IsFollowedByTheSearch_AndTheRecordWithTheFittingDurationWins()
    {
        _rig.Network.Route(FakeWeb.Path("/api/get"), _ => new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent(Answer("get-not-found.json")) });
        _rig.Network.Json(FakeWeb.Path("/api/search"), Answer("search-editions.json"));

        var answer = await _rig.Lrclib.FindAsync(Tram, OutboundIntent.AfterImport, default);

        Assert.Multiple(() =>
        {
            Assert.That(_rig.Network.Requests.Select(r => r.Uri.AbsolutePath), Is.EqualTo(new[] { "/api/get", "/api/search" }));
            Assert.That(Uri.UnescapeDataString(_rig.Network.Requests[1].Uri.Query), Is.EqualTo("?track_name=Утренний трамвай&artist_name=Северный ветер"));
            Assert.That(answer.Kind, Is.EqualTo(LyricsAnswerKind.Synced));
            Assert.That(answer.SyncedLrc, Does.Not.Contain("Концертная версия"), "341 s is another master");
            Assert.That(answer.SyncedLrc, Does.Not.Contain("Чужие слова"), "another title is another track");
            Assert.That(answer.SyncedLrc, Does.StartWith("[00:12.40]"), "286 s is within two seconds of 285 s");
        });
    }

    [Test]
    public async Task ADurationBeyondTheTolerance_GivesOnlyThePlainText()
    {
        _rig.Network.Status(FakeWeb.Path("/api/get"), HttpStatusCode.NotFound);
        _rig.Network.Json(FakeWeb.Path("/api/search"), Answer("search-other-master.json"));

        var answer = await _rig.Lrclib.FindAsync(Tram, OutboundIntent.AfterImport, default);

        Assert.Multiple(() =>
        {
            Assert.That(answer.Kind, Is.EqualTo(LyricsAnswerKind.Plain));
            Assert.That(answer.SyncedLrc, Is.Null, "timings of a recording 56 s longer would run apart");
            Assert.That(answer.Plain, Does.StartWith("Концертная версия"));
        });
    }

    [TestCase(283_000, LyricsAnswerKind.Synced)]
    [TestCase(287_000, LyricsAnswerKind.Synced)]
    [TestCase(287_600, LyricsAnswerKind.Plain)]
    [TestCase(282_400, LyricsAnswerKind.Plain)]
    public void TheToleranceOfTheDuration_IsTwoSeconds(long durationMs, LyricsAnswerKind expected)
    {
        var record = LrclibParser.ParseRecord(Answer("get-synced.json"))!;

        var answer = LrclibParser.Evaluate(record, Tram with { DurationMs = durationMs }, MetadataTuning.Default.LyricsDurationTolerance);

        Assert.That(answer.Kind, Is.EqualTo(expected));
    }

    [Test]
    public void SynchronizedLyricsWithoutAPlainText_AndAnotherDuration_GiveNoText()
    {
        var record = LrclibParser.ParseRecord(Answer("get-synced.json"))! with { PlainLyrics = null };

        var answer = LrclibParser.Evaluate(record, Tram with { DurationMs = 200_000 }, TimeSpan.FromSeconds(2));

        Assert.Multiple(() =>
        {
            Assert.That(answer.Kind, Is.EqualTo(LyricsAnswerKind.None), "only a plain text LRCLIB gave is kept; none is made out of the timed one");
            Assert.That(answer.Plain, Is.Null);
            Assert.That(answer.SyncedLrc, Is.Null);
        });
    }

    [TestCase("/api/get", "<html>502 Bad Gateway</html>")]
    [TestCase("/api/get", "[]")]
    [TestCase("/api/get", "")]
    [TestCase("/api/search", "{\"code\":500}")]
    [TestCase("/api/search", "not json")]
    public void ABodyThatIsNotLyrics_IsUnavailable_NotAnAbsenceOfLyrics(string path, string body)
    {
        if (path == "/api/search")
        {
            _rig.Network.Status(FakeWeb.Path("/api/get"), HttpStatusCode.NotFound);
        }

        _rig.Network.Route(FakeWeb.Path(path), _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });

        Assert.ThrowsAsync<MetadataUnavailableException>(() => _rig.Lrclib.FindAsync(Tram, OutboundIntent.AfterImport, default),
            "a broken answer is retried by the pause of «сервис недоступен»; it is never remembered as «текста нет» for 30 days");
    }

    [Test]
    public async Task ARequestThatWaitsForItsTurn_IsNotSent_WhenTheOwnerSwitchesLrclibOffMeanwhile()
    {
        var web = new FakeWeb(_rig.Library.Time);
        web.Json(FakeWeb.Path("/api/get"), Answer("get-synced.json"));
        var boundary = new OutboundBoundary(_rig.Journal, _rig.Services, () => true, _rig.Library.Log.For<OutboundBoundary>());
        using var http = new OutboundHttpClientFactory(boundary).CreateClient(new HostRequestSpacing(web, MetadataTuning.Default.LyricsRequestInterval,
            _rig.Library.Time, LrclibClient.Host, () => _rig.Services.IsEnabled(OutboundProvider.Lrclib)));
        var client = new LrclibClient(http, _rig.Agent, MetadataTuning.Default, _rig.Library.Time, _rig.Library.Log.For<LrclibClient>());
        await client.FindAsync(Tram, OutboundIntent.AfterImport, default);

        // The second request has passed the boundary and waits half a second for its turn; the owner switches LRCLIB off.
        var second = client.FindAsync(Tram with { Title = "Другая" }, OutboundIntent.AfterImport, default);
        await Task.Delay(100);
        Assert.That(second.IsCompleted, Is.False);
        _rig.Services.SetEnabled(OutboundProvider.Lrclib, false);
        for (var i = 0; i < 50 && !second.IsCompleted; i++)
        {
            _rig.Library.Time.Advance(TimeSpan.FromMilliseconds(100));
            await Task.Delay(10);
        }

        Assert.ThrowsAsync<OutboundServiceDisabledException>(() => second.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Multiple(async () =>
        {
            Assert.That(web.Requests, Has.Count.EqualTo(1), "nothing reaches LRCLIB after the switch");
            Assert.That(await _rig.Journal.ReadAsync(), Has.Count.EqualTo(1), "and the journal lists only what was sent");
        });
    }

    [Test]
    public async Task AnInstrumentalRecord_IsNotATrackWithoutLyrics()
    {
        _rig.Network.Json(FakeWeb.Path("/api/get"), Answer("get-instrumental.json"));

        var answer = await _rig.Lrclib.FindAsync(Tram with { Title = "Интерлюдия" }, OutboundIntent.AfterImport, default);

        Assert.Multiple(() =>
        {
            Assert.That(answer.Kind, Is.EqualTo(LyricsAnswerKind.Instrumental));
            Assert.That(_rig.Network.LrclibCalls, Is.EqualTo(1), "the answer is final: no search follows");
        });
    }

    [Test]
    public void AnInstrumentalOnAnotherMaster_IsStillAnInstrumental()
    {
        // Chariots of Fire: every record of the search is 7 s longer than the file, and every one says «instrumental».
        var query = new LyricsQuery("Chariots of Fire", "Vangelis", null, 207_000);
        var records = new[]
        {
            new LrclibRecord("Chariots of Fire", "Vangelis", "Chariots of Fire", 214, true, null, null),
            new LrclibRecord("Chariots of Fire", "Vangelis", "Themes", 200, true, null, null),
        };

        Assert.That(LrclibParser.Choose(records, query, TimeSpan.FromSeconds(2)).Kind, Is.EqualTo(LyricsAnswerKind.Instrumental));
    }

    [Test]
    public void AnInstrumentalOnAnotherMaster_GivesWayToWords()
    {
        // A karaoke edition marked instrumental does not hide the words of the song.
        var query = new LyricsQuery("Песня", "Группа", null, 180_000);
        var records = new[]
        {
            new LrclibRecord("Песня", "Группа", "Караоке", 190, true, null, null),
            new LrclibRecord("Песня", "Группа", "Сборник", 172, false, "Первая строка", null),
        };

        Assert.That(LrclibParser.Choose(records, query, TimeSpan.FromSeconds(2)).Kind, Is.EqualTo(LyricsAnswerKind.Plain));
    }

    [Test]
    public async Task PlainLyricsOnly_AreTaken()
    {
        _rig.Network.Json(FakeWeb.Path("/api/get"), Answer("get-plain-only.json"));

        var answer = await _rig.Lrclib.FindAsync(Tram, OutboundIntent.AfterImport, default);

        Assert.Multiple(() =>
        {
            Assert.That(answer.Kind, Is.EqualTo(LyricsAnswerKind.Plain));
            Assert.That(answer.Plain, Is.EqualTo("Утренний трамвай идёт на кольцо\nВ окнах дрожит золотое лицо"));
        });
    }

    [Test]
    public async Task NothingFound_IsAnAnswer_AndTheJournalCountsItAsSuccess()
    {
        _rig.Network.Status(FakeWeb.Path("/api/get"), HttpStatusCode.NotFound);
        _rig.Network.Json(FakeWeb.Path("/api/search"), "[]");

        var answer = await _rig.Lrclib.FindAsync(Tram, OutboundIntent.AfterImport, default);

        var entry = (await _rig.Journal.ReadAsync()).Single();
        Assert.Multiple(() =>
        {
            Assert.That(answer.Kind, Is.EqualTo(LyricsAnswerKind.None));
            Assert.That(entry.Ok, Is.True, "«не найдено» is an answer of the service, not a failure");
        });
    }

    [TestCase(HttpStatusCode.ServiceUnavailable)]
    [TestCase(HttpStatusCode.InternalServerError)]
    [TestCase(HttpStatusCode.BadGateway)]
    [TestCase(HttpStatusCode.TooManyRequests)]
    public void AServerError_IsUnavailable_NotAnAbsenceOfLyrics(HttpStatusCode status)
    {
        _rig.Network.Status(FakeWeb.Path("/api/get"), status);

        Assert.ThrowsAsync<MetadataUnavailableException>(() => _rig.Lrclib.FindAsync(Tram, OutboundIntent.AfterImport, default));
        Assert.That(_rig.Network.LrclibCalls, Is.EqualTo(1), "no search after a failure");
    }

    [Test]
    public async Task ANetworkError_IsUnavailable_AndTheJournalRecordsAFailure()
    {
        _rig.Network.Offline = true;

        Assert.ThrowsAsync<MetadataUnavailableException>(() => _rig.Lrclib.FindAsync(Tram, OutboundIntent.AfterImport, default));

        var entry = (await _rig.Journal.ReadAsync()).Single();
        Assert.That(entry.Ok, Is.False);
    }

    [Test]
    public async Task ARequestThatHangs_IsGivenUpAfterTenSeconds()
    {
        using var hanging = new HangingTransport();
        var boundary = new OutboundBoundary(_rig.Journal, _rig.Services, () => true, _rig.Library.Log.For<OutboundBoundary>());
        using var http = new OutboundHttpClientFactory(boundary).CreateClient(hanging);
        var client = new LrclibClient(http, _rig.Agent, MetadataTuning.Default, _rig.Library.Time, _rig.Library.Log.For<LrclibClient>());

        var find = client.FindAsync(Tram, OutboundIntent.AfterImport, default);
        await hanging.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        _rig.Library.Time.Advance(TimeSpan.FromSeconds(9));
        Assert.That(find.IsCompleted, Is.False);
        _rig.Library.Time.Advance(TimeSpan.FromSeconds(1));

        Assert.ThrowsAsync<MetadataUnavailableException>(() => find.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Test]
    public async Task SwitchedOff_NothingIsSent()
    {
        _rig.Services.SetEnabled(OutboundProvider.Lrclib, false);
        _rig.Network.Json(FakeWeb.Path("/api/get"), Answer("get-synced.json"));

        Assert.ThrowsAsync<OutboundServiceDisabledException>(() => _rig.Lrclib.FindAsync(Tram, OutboundIntent.AfterImport, default));

        Assert.That(_rig.Network.Requests, Is.Empty);
        Assert.That(await _rig.Journal.ReadAsync(), Is.Empty);
    }

    [Test]
    public async Task ATrackWithoutAnArtist_IsNotAskedAbout()
    {
        var answer = await _rig.Lrclib.FindAsync(Tram with { Artist = " " }, OutboundIntent.AfterImport, default);

        Assert.That(answer.Kind, Is.EqualTo(LyricsAnswerKind.None));
        Assert.That(_rig.Network.Requests, Is.Empty);
    }

    [Test]
    public async Task TwoRequests_AreHalfASecondApart()
    {
        var web = new FakeWeb(_rig.Library.Time);
        web.Json(FakeWeb.Path("/api/get"), Answer("get-synced.json"));
        var boundary = new OutboundBoundary(_rig.Journal, _rig.Services, () => true, _rig.Library.Log.For<OutboundBoundary>());
        using var http = new OutboundHttpClientFactory(boundary).CreateClient(new HostRequestSpacing(web, MetadataTuning.Default.LyricsRequestInterval, _rig.Library.Time, LrclibClient.Host));
        var client = new LrclibClient(http, _rig.Agent, MetadataTuning.Default, _rig.Library.Time, _rig.Library.Log.For<LrclibClient>());

        await client.FindAsync(Tram, OutboundIntent.AfterImport, default);
        var second = client.FindAsync(Tram with { Title = "Другая" }, OutboundIntent.AfterImport, default);
        await Task.Delay(100);
        Assert.That(web.Requests, Has.Count.EqualTo(1), "the second request waits for its turn");

        for (var i = 0; i < 50 && !second.IsCompleted; i++)
        {
            _rig.Library.Time.Advance(TimeSpan.FromMilliseconds(100));
            await Task.Delay(10);
        }

        await second.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(web.Requests, Has.Count.EqualTo(2));
        Assert.That(web.Requests[1].At - web.Requests[0].At, Is.GreaterThanOrEqualTo(TimeSpan.FromMilliseconds(500)));
    }

    [Test]
    public async Task ARequestHeldUpOnItsWayToTheTransport_KeepsTheNextOneAway()
    {
        using var transport = new HeldTransport(_rig.Library.Time);
        using var http = new HttpClient(new HostRequestSpacing(transport, TimeSpan.FromMilliseconds(500), _rig.Library.Time, LrclibClient.Host));

        // The first request is on its way for longer than the interval before the transport has it.
        var first = Task.Run(() => http.GetAsync("https://lrclib.net/api/get?first"));
        Assert.That(transport.Entered.Wait(TimeSpan.FromSeconds(10)), Is.True);
        _rig.Library.Time.Advance(TimeSpan.FromSeconds(1));
        var second = Task.Run(() => http.GetAsync("https://lrclib.net/api/get?second"));
        await Task.Delay(100);
        transport.Release.Set();
        for (var i = 0; i < 50 && !second.IsCompleted; i++)
        {
            await Task.Delay(10);
            _rig.Library.Time.Advance(TimeSpan.FromMilliseconds(100));
        }

        using var one = await first.WaitAsync(TimeSpan.FromSeconds(10));
        using var two = await second.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(transport.Handed[1] - transport.Handed[0], Is.GreaterThanOrEqualTo(TimeSpan.FromMilliseconds(500)));
    }

    // Holds the first request up before it takes it.
    private sealed class HeldTransport(TimeProvider time) : HttpMessageHandler
    {
        private int _calls;

        public ManualResetEventSlim Entered { get; } = new();

        public ManualResetEventSlim Release { get; } = new();

        public List<DateTimeOffset> Handed { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _calls) == 1)
            {
                Entered.Set();
                Release.Wait(TimeSpan.FromSeconds(10), cancellationToken);
            }

            lock (Handed)
                Handed.Add(time.GetUtcNow());
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }

    [TestCase(HttpStatusCode.TooManyRequests)]
    [TestCase(HttpStatusCode.ServiceUnavailable)]
    public async Task AShortPauseLrclibAsksFor_IsWaitedOut_AndTheTrackIsAskedAboutOnceMore(HttpStatusCode status)
    {
        var limited = 1;
        _rig.Network.Route(FakeWeb.Path("/api/get"), _ => limited-- > 0 ? Limited(status, 3) : FakeWeb.JsonAnswer(Answer("get-synced.json")));

        var asked = _rig.Lrclib.FindAsync(Tram, OutboundIntent.AfterImport, default);
        await Task.Delay(100);
        _rig.Library.Time.Advance(TimeSpan.FromSeconds(2.9));
        await Task.Delay(50);
        Assert.That((asked.IsCompleted, _rig.Network.LrclibCalls), Is.EqualTo((false, 1)), "not before the pause is over");
        _rig.Library.Time.Advance(TimeSpan.FromSeconds(1.1));

        Assert.That((await asked.WaitAsync(TimeSpan.FromSeconds(10))).Kind, Is.EqualTo(LyricsAnswerKind.Synced));
        Assert.That(_rig.Network.LrclibCalls, Is.EqualTo(2));
    }

    [TestCase(0, 2)]
    [TestCase(60, 1)]
    public void ALimitThatStays_OrALongPause_IsUnavailable(int seconds, int calls)
    {
        _rig.Network.Route(FakeWeb.Path("/api/get"), _ => Limited(HttpStatusCode.TooManyRequests, seconds));

        var refused = Assert.ThrowsAsync<MetadataUnavailableException>(() => _rig.Lrclib.FindAsync(Tram, OutboundIntent.AfterImport, default).WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.That(_rig.Network.LrclibCalls, Is.EqualTo(calls));
        Assert.That(refused!.RetryAfter, Is.EqualTo(TimeSpan.FromSeconds(seconds)), "the next track is not asked about before that");
    }

    [Test]
    public async Task AShortPause_HoldsTheLookupsOfTheOtherTracksToo()
    {
        var limited = false;
        _rig.Network.Route(FakeWeb.Path("/api/get"), _ =>
        {
            var answer = limited ? FakeWeb.JsonAnswer(Answer("get-synced.json")) : Limited(HttpStatusCode.TooManyRequests, 8);
            limited = true;
            return answer;
        });

        var first = _rig.Lrclib.FindAsync(Tram, OutboundIntent.AfterImport, default);
        for (var i = 0; i < 200 && _rig.Network.LrclibCalls == 0; i++)
        {
            await Task.Delay(10);
        }

        await Task.Delay(50);
        var second = _rig.Lrclib.FindAsync(Tram, OutboundIntent.TrackDetails, default);
        await Task.Delay(100);
        Assert.That(_rig.Network.LrclibCalls, Is.EqualTo(1));

        _rig.Library.Time.Advance(TimeSpan.FromSeconds(11));
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(_rig.Network.LrclibCalls, Is.EqualTo(3));
    }

    private static HttpResponseMessage Limited(HttpStatusCode status, int seconds)
    {
        var answer = new HttpResponseMessage(status);
        answer.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(seconds));
        return answer;
    }

    [Test]
    public void TheRegistry_AdmitsOnlyTheTwoLyricsPaths_ForFileEnrichment()
    {
        Assert.Multiple(() =>
        {
            Assert.That(OutboundRegistry.HttpProvider(OutboundOperation.FileEnrichment, new Uri("https://lrclib.net/api/get?track_name=a"), HttpMethod.Get, false), Is.EqualTo(OutboundProvider.Lrclib));
            Assert.That(OutboundRegistry.HttpProvider(OutboundOperation.FileEnrichment, new Uri("https://lrclib.net/api/search?track_name=a"), HttpMethod.Get, false), Is.EqualTo(OutboundProvider.Lrclib));
            Assert.That(OutboundRegistry.HttpProvider(OutboundOperation.FileEnrichment, new Uri("https://lrclib.net/api/publish"), HttpMethod.Get, false), Is.Null);
            Assert.That(OutboundRegistry.HttpProvider(OutboundOperation.FileEnrichment, new Uri("https://lrclib.net/api/get"), HttpMethod.Post, false), Is.Null);
            Assert.That(OutboundRegistry.HttpProvider(OutboundOperation.FileEnrichment, new Uri("http://lrclib.net/api/get"), HttpMethod.Get, false), Is.Null);
            Assert.That(OutboundRegistry.HttpProvider(OutboundOperation.FileEnrichment, new Uri("https://lrclib.net/api/get"), HttpMethod.Get, true), Is.Null, "no redirect is followed");
            Assert.That(OutboundRegistry.HttpProvider(OutboundOperation.SourceSearch, new Uri("https://lrclib.net/api/search?q=a"), HttpMethod.Get, false), Is.Null, "typing a query never reaches LRCLIB");
            Assert.That(OutboundRegistry.HttpProvider(OutboundOperation.FileEnrichment, new Uri("https://evil.lrclib.net/api/get"), HttpMethod.Get, false), Is.Null);
        });
    }

    private sealed class HangingTransport : HttpMessageHandler
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException();
        }
    }

    [TestCase(HttpStatusCode.Forbidden)]
    [TestCase(HttpStatusCode.RequestTimeout)]
    public void ARefusalThatSaysNothingAboutTheTrack_IsNotNoLyrics(HttpStatusCode status)
    {
        _rig.Network.Status(FakeWeb.Path("/api/get"), status);
        Assert.ThrowsAsync<MetadataUnavailableException>(() => _rig.Lrclib.FindAsync(Tram, OutboundIntent.AfterImport, default));
    }
}
