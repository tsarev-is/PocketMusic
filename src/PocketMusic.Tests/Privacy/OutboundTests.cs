using Microsoft.Extensions.Logging.Abstractions;
using System.Net;
using PocketMusic.Core.DataSafety;
using PocketMusic.Core.DataSafety.Backup;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Networking;
using PocketMusic.Core.Platform;
using PocketMusic.Tests.DataSafety;
using PocketMusic.Tests.Library;
using PocketMusic.ViewModels;

namespace PocketMusic.Tests.Privacy;

public sealed class OutboundTests
{
    private TempLibrary _library = null!;
    private OutboundJournal _journal = null!;
    private ExternalServices _services = null!;
    private RecordingTransport _transport = null!;
    private HttpClient _client = null!;
    private const string Search = "https://music.youtube.com/youtubei/v1/search";

    [SetUp]
    public async Task SetUp()
    {
        _library = await TempLibrary.CreateAsync();
        _services = new ExternalServices(new MemorySettings(), _library.Writer);
        _journal = new OutboundJournal(_library.Writer, _library.Time);
        var boundary = new OutboundBoundary(_journal, _services, () => true, _library.Log.For<OutboundBoundary>());
        _transport = new RecordingTransport();
        _client = new OutboundHttpClientFactory(boundary).CreateClient(_transport);
    }

    [TearDown]
    public async Task TearDown()
    {
        _client.Dispose();
        _transport.Dispose();
        await _library.DisposeAsync();
    }

    [Test]
    public async Task RetiredOperationsKeepTheirStoredLabelsTimeAndOutcomeUntilExpiry()
    {
        Assert.That(Enum.GetNames<OutboundOperation>(), Has.None.StartsWith("Telegram"));
        Assert.That(Enum.GetNames<OutboundProvider>(), Does.Not.Contain("Telegram"));
        _library.Time.SetLocalTimeZone(TimeZoneInfo.Utc);
        await _library.Writer.ExecuteAsync(c => c.Execute("""
            INSERT INTO outbound_log(id,operation,provider,at,ok,blocked) VALUES
                ('zero','retired.search','YouTubeMusic',@now-120000,1,0),
                ('one','telegram.login','Telegram',@now-60000,0,0),
                ('two','telegram.feed','Telegram',@now,1,0)
            """, ("@now", _library.Time.GetUtcNow().ToUnixTimeMilliseconds())));
        var model = new OutboundLogViewModel(_journal, _library.Time, _library.Log.For<OutboundLogViewModel>());
        await model.RefreshCommand.ExecuteAsync(null);

        Assert.That(model.Rows.Skip(1), Is.EqualTo(new[]
        {
            new OutboundLogRow("telegram.feed", "Telegram · 12:00 · успешно"),
            new OutboundLogRow("telegram.login", "Telegram · 11:59 · ошибка"),
            new OutboundLogRow("retired.search", "YouTubeMusic · 11:58 · успешно"),
        }));
        Assert.That(_transport.Calls, Is.Zero);
        _library.Time.Advance(TimeSpan.FromDays(30));
        await _journal.PurgeAsync();
        Assert.That((await _journal.ReadAsync()).Single().OperationKey, Is.EqualTo("telegram.feed"));
    }

    [Test]
    public async Task SourceSearchPostsOwnerInputOnceAndStoresOnlyRegistryIdentifiers()
    {
        using var request = Request(OutboundOperation.SourceSearch, Search, HttpMethod.Post);
        request.Content = new StringContent("private search text");
        using var response = await _client.SendAsync(request);
        Assert.That(_transport.Calls, Is.EqualTo(1));
        Assert.That(_transport.Body, Is.EqualTo("private search text"));
        Assert.That(await _journal.ReadAsync(), Is.EqualTo(new[]
        {
            new OutboundEntry(OutboundOperation.SourceSearch, OutboundProvider.YouTubeMusic, TempLibrary.Start, true, false),
        }));
        Assert.That(_library.Read(c => c.Query("SELECT name FROM pragma_table_info('outbound_log')", r => r.GetString(0))),
            Is.EquivalentTo(new[] { "id", "operation", "provider", "at", "ok", "blocked", "attempts", "unsuccessful", "run_id", "cancelled" }));
    }

    [Test]
    public async Task CancellingFourSearchRequestsRecordsCancellationInsteadOfFailure()
    {
        using var owner = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _transport.WaitUntilCancelled = entered;
        var intent = OutboundIntent.Search(true, SearchTrigger.Typed, "rick astley", TimeSpan.FromMilliseconds(500))!;
        var requests = Enumerable.Range(0, 4).Select(_ => Request(OutboundOperation.SourceSearch, Search, HttpMethod.Post)).ToArray();
        try
        {
            foreach (var request in requests)
            {
                request.Options.Set(OutboundHttpClientFactory.Operation, intent);
                request.Options.Set(OutboundHttpClientFactory.OwnerCancellation, owner.Token);
            }
            var run = Task.WhenAll(requests.Select(request => _client.SendAsync(request, owner.Token)));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await owner.CancelAsync();
            Assert.ThrowsAsync<TaskCanceledException>(async () => await run);
            var entry = (await _journal.ReadAsync()).Single();
            Assert.That((entry.Cancelled, entry.Ok, entry.Blocked), Is.EqualTo((true, false, false)));
            Assert.That(_library.Count("SELECT cancelled FROM outbound_log"), Is.EqualTo(4));
            Assert.That(_library.Count("SELECT unsuccessful FROM outbound_log"), Is.Zero);
        }
        finally
        {
            foreach (var request in requests)
                request.Dispose();
        }
    }

    [TestCase("https://yt3.googleusercontent.com/abc=w120-h120-l90-rj")]
    [TestCase("https://lh3.googleusercontent.com/abc=w120-h120")]
    [TestCase("https://i.ytimg.com/vi/a4DkPD97AB4/hqdefault.jpg")]
    public async Task ThePictureOfASearchResultIsOneMoreAttemptOfTheSearchRow(string url)
    {
        var search = OutboundIntent.Search(true, SearchTrigger.Find, "rick astley")!;
        using var post = Request(OutboundOperation.SourceSearch, Search, HttpMethod.Post);
        post.Options.Set(OutboundHttpClientFactory.Operation, search);
        (await _client.SendAsync(post)).Dispose();
        using var picture = Request(OutboundOperation.SourceSearch, url, HttpMethod.Get);
        picture.Options.Set(OutboundHttpClientFactory.Operation, search);

        using var response = await _client.SendAsync(picture);

        var entry = (await _journal.ReadAsync()).Single();
        Assert.Multiple(() =>
        {
            Assert.That(_transport.Calls, Is.EqualTo(2));
            Assert.That(entry.Provider, Is.EqualTo(OutboundProvider.YouTubeMusic));
            Assert.That(entry.Operation, Is.EqualTo(OutboundOperation.SourceSearch));
            Assert.That(entry.Ok, Is.True);
        });
    }

    [TestCase(OutboundOperation.CopyLookup, "https://i.ytimg.com/vi/a4DkPD97AB4/hqdefault.jpg")]
    [TestCase(OutboundOperation.ArtistCatalog, "https://yt3.googleusercontent.com/abc=w120-h120?extra=value")]
    [TestCase(OutboundOperation.FileEnrichment, "https://i.ytimg.com/vi/a4DkPD97AB4/hqdefault.jpg")]
    [TestCase(OutboundOperation.SourceSearch, "https://i.ytimg.com.evil.example/vi/a/hq.jpg")]
    [TestCase(OutboundOperation.SourceSearch, "https://evil.googleusercontent.com/abc")]
    [TestCase(OutboundOperation.SourceSearch, "http://i.ytimg.com/vi/a/hq.jpg")]
    [TestCase(OutboundOperation.SourceSearch, "https://i.ytimg.com:8443/vi/a/hq.jpg")]
    public async Task ThePictureIsOnlyForASearchAndOnlyFromTheImageHostsOfTheSource(OutboundOperation operation, string url)
    {
        using var request = Request(operation, url, HttpMethod.Get);

        Assert.ThrowsAsync<OutboundBlockedException>(() => _client.SendAsync(request));
        Assert.That(_transport.Calls, Is.Zero);
    }

    [TestCase("https://open.spotify.com/album/abc", OutboundProvider.Spotify)]
    [TestCase("https://api.deezer.com/track/3135556", OutboundProvider.Deezer)]
    [TestCase("https://itunes.apple.com/lookup?id=42&country=ru", OutboundProvider.AppleMusic)]
    [TestCase("https://music.yandex.com/album/1/track/2", OutboundProvider.YandexMusic)]
    [TestCase("https://www.shazam.com/song/123/blue-monday", OutboundProvider.Shazam)]
    public async Task MusicResolutionOnlyAllowsGetAndJournalsTheProvider(string url, OutboundProvider provider)
    {
        using var request = Request(OutboundOperation.MusicLinkResolve, url);
        using var response = await _client.SendAsync(request);
        var entry = (await _journal.ReadAsync()).Single();
        Assert.That(entry.Operation, Is.EqualTo(OutboundOperation.MusicLinkResolve));
        Assert.That(entry.Provider, Is.EqualTo(provider));
        Assert.That(entry.Ok, Is.True);
        Assert.That(PocketMusic.ViewModels.OutboundLogViewModel.Format(entry, TempLibrary.Start).Text, Is.EqualTo("Разбор музыкальной ссылки"));
        using var post = Request(OutboundOperation.MusicLinkResolve, url, HttpMethod.Post);
        Assert.ThrowsAsync<OutboundBlockedException>(() => _client.SendAsync(post));
        Assert.That(_transport.Calls, Is.EqualTo(1));
    }

    [TestCase("Cookie")]
    [TestCase("Referer")]
    [TestCase("Authorization")]
    public async Task NoPersonalHeadersOnMusicLookups(string header)
    {
        using var request = Request(OutboundOperation.MusicLinkResolve, "https://api.deezer.com/track/1");
        request.Headers.TryAddWithoutValidation(header, "private");
        Assert.ThrowsAsync<OutboundBlockedException>(() => _client.SendAsync(request));
        Assert.That(_transport.Calls, Is.Zero);
        Assert.That((await _journal.ReadAsync()).Single().Blocked, Is.True);
    }

    [TestCase("https://spotify.link/abc", "https://example.com/track/1")]
    [TestCase("https://spotify.link/abc", "https://www.deezer.com/track/1")]
    [TestCase("https://deezer.page.link/abc", "https://api.deezer.com/track/1")]
    [TestCase("https://music.yandex.ru/artist/1", "https://music.yandex.ru/showcaptcha")]
    public async Task MusicRedirectNeverDispatchesToAnUnapprovedDestination(string url, string destination)
    {
        _transport.Redirect = new(destination);
        using var request = Request(OutboundOperation.MusicLinkResolve, url);
        Assert.ThrowsAsync<OutboundBlockedException>(() => _client.SendAsync(request));
        Assert.That(_transport.Calls, Is.EqualTo(1));
        Assert.That((await _journal.ReadAsync()).Single().Blocked, Is.True);
    }

    [TestCase(OutboundOperation.ArtistCatalog, "/youtubei/v1/search", ExpectedResult = true)]
    [TestCase(OutboundOperation.ArtistCatalog, "/youtubei/v1/player", ExpectedResult = true)]
    [TestCase(OutboundOperation.ArtistCatalog, "/youtubei/v1/player?videoId=x", ExpectedResult = false)]
    [TestCase(OutboundOperation.ArtistCatalog, "/youtubei/v1/next", ExpectedResult = false)]
    [TestCase(OutboundOperation.SourceSearch, "/youtubei/v1/player", ExpectedResult = false)]
    [TestCase(OutboundOperation.NewReleases, "/youtubei/v1/search", ExpectedResult = false)]
    public bool ThePageOfAnArtistMayAskForItsSongsAndForTheChannelOfAVideo(OutboundOperation operation, string path)
    {
        var address = new Uri("https://music.youtube.com" + path);
        Assert.That(OutboundRegistry.HttpProvider(operation, address, HttpMethod.Get, redirect: false), Is.Null);
        Assert.That(OutboundRegistry.HttpProvider(operation, address, HttpMethod.Post, redirect: true), Is.Null);
        return OutboundRegistry.HttpProvider(operation, address, HttpMethod.Post, redirect: false) == OutboundProvider.YouTubeMusic;
    }

    [TestCase(OutboundOperation.MusicLinkResolve, "https://api.deezer.com/search?q=secret")]
    [TestCase(OutboundOperation.MusicLinkResolve, "https://api.deezer.com/track/1?history=secret")]
    [TestCase(OutboundOperation.MusicLinkResolve, "https://open.spotify.com/oembed?url=https://example.com")]
    [TestCase(OutboundOperation.MusicLinkResolve, "https://open.spotify.com/playlist/xyz")]
    [TestCase(OutboundOperation.MusicLinkResolve, "https://music.apple.com/ru/album/album/42")]
    [TestCase(OutboundOperation.MusicLinkResolve, "https://www.deezer.com/track/1")]
    [TestCase(OutboundOperation.MusicLinkResolve, "https://music.yandex.ru.evil.org/album/1")]
    [TestCase(null, Search)]
    [TestCase((OutboundOperation)99, Search)]
    [TestCase(OutboundOperation.SourceSearch, "https://music.youtube.com.evil.example/youtubei/v1/search")]
    [TestCase(OutboundOperation.SourceSearch, "https://music.youtube.com/youtubei/v1/next")]
    [TestCase(OutboundOperation.SourceSearch, "http://music.youtube.com/youtubei/v1/search")]
    [TestCase(OutboundOperation.SourceSearch, "https://music.youtube.com:8443/youtubei/v1/search")]
    [TestCase(OutboundOperation.FileEnrichment, "https://api.acoustid.org/v2/lookup")]
    [TestCase(OutboundOperation.FileEnrichment, "https://lrclib.net/api/publish")]
    [TestCase(OutboundOperation.FileEnrichment, "https://lrclib.net.evil.example/api/search")]
    [TestCase(OutboundOperation.SourceSearch, "https://lrclib.net/api/search")]
    [TestCase(OutboundOperation.ArtistCatalog, "https://api.listenbrainz.org/")]
    [TestCase(OutboundOperation.Download, "https://api.telegram.org/")]
    [TestCase(OutboundOperation.SourceSearch, "https://server.slsknet.org/")]
    [TestCase(OutboundOperation.ExtractorUpdate, "https://github.com/models/download")]
    public async Task UnknownOrUnsupportedTrafficIsDiagnosedAndBlockedBeforeTransport(OutboundOperation? operation, string url)
    {
        using var request = Request(operation, url, operation == OutboundOperation.SourceSearch ? HttpMethod.Post : HttpMethod.Get);
        Assert.ThrowsAsync<OutboundBlockedException>(() => _client.SendAsync(request));
        var entry = (await _journal.ReadAsync()).Single();
        Assert.That(entry.Blocked, Is.True);
        Assert.That(entry.Ok, Is.False);
        Assert.That(entry.Provider, Is.Null);
        Assert.That(_transport.Calls, Is.Zero);
        Assert.That(_library.Log.Entries.Any(e => e.Message.Contains("OUT-001")), Is.True);
    }

    [TestCase(OutboundOperation.FileEnrichment, OutboundProvider.MusicBrainz, "https://musicbrainz.org/ws/2/recording")]
    [TestCase(OutboundOperation.ArtistCatalog, OutboundProvider.MusicBrainz, "https://musicbrainz.org/ws/2/artist")]
    [TestCase(OutboundOperation.FileEnrichment, OutboundProvider.CoverArtArchive, "https://coverartarchive.org/release/id/front")]
    [TestCase(OutboundOperation.ArtistCatalog, OutboundProvider.CoverArtArchive, "https://coverartarchive.org/release-group/id/front-250")]
    [TestCase(OutboundOperation.CopyLookup, OutboundProvider.YouTubeMusic, Search)]
    public async Task DisabledProviderSendsNothingAndDoesNotAppearInJournal(OutboundOperation operation, OutboundProvider provider, string url)
    {
        _services.SetEnabled(provider, false);
        var method = provider == OutboundProvider.YouTubeMusic ? HttpMethod.Post : HttpMethod.Get;
        using var first = Request(operation, url, method);
        Assert.ThrowsAsync<OutboundServiceDisabledException>(() => _client.SendAsync(first));
        Assert.That(await _journal.ReadAsync(), Is.Empty);
        Assert.That(_transport.Calls, Is.Zero);
        _services.SetEnabled(provider, true);
        using var second = Request(operation, url, method);
        using var response = await _client.SendAsync(second);
        Assert.That((await _journal.ReadAsync()).Single().Provider, Is.EqualTo(provider));
    }

    [Test]
    public async Task RedirectRechecksDestinationBeforeSendingAnythingToIt()
    {
        _transport.Redirect = new Uri("https://elsewhere.invalid/private");
        using var request = Request(OutboundOperation.ExtractorUpdate, "https://api.github.com/repos/yt-dlp/yt-dlp/releases/latest");
        Assert.ThrowsAsync<OutboundBlockedException>(() => _client.SendAsync(request));
        Assert.That(_transport.Calls, Is.EqualTo(1));
        Assert.That((await _journal.ReadAsync()).Select(e => e.Blocked), Is.EqualTo(new[] { true }));
    }

    [Test]
    public async Task AllowedCoverRedirectRechecksTheServiceAfterWaitingForTransport()
    {
        var intent = (await _services.StartCoverRequestAsync(false, default))!;
        _transport.Redirect = new Uri("https://i.ytimg.com/cover.jpg");
        var boundary = new OutboundBoundary(_journal, _services, () => true, _library.Log.For<OutboundBoundary>());
        using var client = new OutboundHttpClientFactory(boundary).CreateClient(_transport, inner =>
            new BeforeTransport(inner, request =>
            {
                if (request.RequestUri!.Host == "i.ytimg.com")
                    _services.SetEnabled(OutboundProvider.YouTubeMusic, false);
            }));
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://lh3.googleusercontent.com/cover=w1200-h1200");
        request.Options.Set(OutboundHttpClientFactory.Operation, intent);

        Assert.ThrowsAsync<OutboundServiceDisabledException>(() => client.SendAsync(request));

        Assert.That(_transport.Calls, Is.EqualTo(1));
        Assert.That(_library.Count("SELECT attempts FROM outbound_log"), Is.EqualTo(1));
    }

    [Test]
    public async Task LosingWifiBeforeRedirectDispatchDiscardsTheUnsentHop()
    {
        var intent = (await _services.StartCoverRequestAsync(true, default))!;
        _transport.Redirect = new Uri("https://i.ytimg.com/cover.jpg");
        var wifi = true;
        var boundary = new OutboundBoundary(_journal, _services, () => wifi, _library.Log.For<OutboundBoundary>());
        using var client = new OutboundHttpClientFactory(boundary).CreateClient(_transport, inner =>
            new BeforeTransport(inner, request =>
            {
                if (request.RequestUri!.Host == "i.ytimg.com")
                    wifi = false;
            }));
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://lh3.googleusercontent.com/cover=w1200-h1200");
        request.Options.Set(OutboundHttpClientFactory.Operation, intent);

        Assert.ThrowsAsync<OutboundWifiRequiredException>(() => client.SendAsync(request));

        Assert.That(_transport.Calls, Is.EqualTo(1));
        Assert.That(_library.Count("SELECT attempts FROM outbound_log"), Is.EqualTo(1));
        Assert.That((await _journal.ReadAsync()).Single().Ok, Is.True);
    }

    private sealed class BeforeTransport(HttpMessageHandler inner, Action<HttpRequestMessage> before) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            before(request);
            return base.SendAsync(request, cancellationToken);
        }
    }

    [Test]
    public async Task ValidGitHubAssetRedirectKeepsItsProviderAndOperation()
    {
        _transport.Redirect = new Uri("https://release-assets.githubusercontent.com/releases/download?sig=private");
        using var request = Request(OutboundOperation.ExtractorUpdate, "https://github.com/yt-dlp/yt-dlp/releases/download/2026.12.06/yt-dlp");
        using var response = await _client.SendAsync(request);
        Assert.That(response.IsSuccessStatusCode, Is.True);
        Assert.That(_transport.Calls, Is.EqualTo(2));
        var entry = (await _journal.ReadAsync()).Single();
        Assert.That(entry.Provider, Is.EqualTo(OutboundProvider.GitHub));
        Assert.That(entry.Ok, Is.True);
    }

    [Test]
    public async Task InterleavedAttemptsFoldByActionAndServiceAndKeepTheWorstOutcome()
    {
        var action = OutboundIntent.ArtistDiscography;
        var provider = OutboundProvider.MusicBrainz;
        var first = await _journal.BeginAsync(action, provider, false, default);
        await _journal.BeginAsync(action, provider, false, default); // Interrupted before completion.
        await _journal.SucceedAsync(first);
        Assert.That((await _journal.ReadAsync()).Single().Ok, Is.False);

        await _journal.BeginAsync(action, provider, true, default);
        await _journal.SucceedAsync(await _journal.BeginAsync(action, provider, false, default));
        await _journal.SucceedAsync(await _journal.BeginAsync(action, OutboundProvider.YouTube, false, default));
        await _journal.SucceedAsync(await _journal.BeginAsync(OutboundIntent.ArtistDiscography, provider, false, default));
        await _journal.DiscardAsync(await _journal.BeginAsync(action, OutboundProvider.YouTube, false, default));
        var entries = await _journal.ReadAsync();
        Assert.That(entries.Select(e => (e.Provider, e.Blocked, e.Ok)), Is.EquivalentTo(new[]
        {
            ((OutboundProvider?)provider, true, false), (OutboundProvider.YouTube, false, true), (provider, false, true),
        }));
    }

    [Test]
    public async Task CompletionFromBeforeRestoreCannotChangeTheContinuingRun()
    {
        var action = OutboundIntent.AfterImport;
        var provider = OutboundProvider.MusicBrainz;
        var old = await _journal.BeginAsync(action, provider, false, default);
        await _library.Writer.ExecuteAsync(c => c.Execute("DELETE FROM outbound_log"));
        await _journal.BeginAsync(action, provider, false, default);
        await _journal.SucceedAsync(old);
        Assert.That((await _journal.ReadAsync()).Single().Ok, Is.False);
    }

    [TestCase(OutboundProvider.CoverArtArchive, true)]
    [TestCase(OutboundProvider.MusicBrainz, false)]
    public async Task MissingCoverIsACompletedLookupAndOtherMissingResourcesAreFailures(OutboundProvider provider, bool ok)
    {
        _transport.Status = HttpStatusCode.NotFound;
        var url = provider == OutboundProvider.CoverArtArchive
            ? "https://coverartarchive.org/release/id/front" : "https://musicbrainz.org/ws/2/release/id";
        using var request = Request(OutboundOperation.FileEnrichment, url);
        using var response = await _client.SendAsync(request);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That((await _journal.ReadAsync()).Single().Ok, Is.EqualTo(ok));
    }

    [Test]
    public async Task FailedAuditCompletionStillReturnsTheSuccessfulResponse()
    {
        await _library.Writer.ExecuteAsync(c => c.Execute("""
            CREATE TRIGGER reject_update BEFORE UPDATE ON outbound_log BEGIN SELECT RAISE(FAIL,'full'); END
            """));
        using var request = Request(OutboundOperation.SourceSearch, Search, HttpMethod.Post);
        using var response = await _client.SendAsync(request);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(await _journal.ReadAsync(), Has.Count.EqualTo(1));
        Assert.That(_library.Log.Entries.Any(e => e.Message.Contains("Could not update the outbound journal result")), Is.True);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task FailedTransportOrStatusIsRecordedWithoutRetry(bool throws)
    {
        _transport.Throws = throws;
        _transport.Status = HttpStatusCode.ServiceUnavailable;
        using var request = Request(OutboundOperation.SourceSearch, Search, HttpMethod.Post);
        if (throws)
            Assert.ThrowsAsync<HttpRequestException>(() => _client.SendAsync(request));
        else
            (await _client.SendAsync(request)).Dispose();
        Assert.That(_transport.Calls, Is.EqualTo(1));
        var entry = (await _journal.ReadAsync()).Single();
        Assert.That(entry.Ok || entry.Blocked, Is.False);
    }

    [Test]
    public async Task RetainsExactlyThirtyDaysAndDeletesOlderRows()
    {
        await _journal.BeginAsync(new OutboundIntent(OutboundOperation.Download), OutboundProvider.YouTube, false, default);
        _library.Time.Advance(TimeSpan.FromDays(30));
        await _journal.PurgeAsync();
        Assert.That(await _journal.ReadAsync(), Has.Count.EqualTo(1));
        _library.Time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.That(await _journal.ReadAsync(), Is.Empty);
        await _journal.PurgeAsync();
        Assert.That(_library.Count("SELECT count(*) FROM outbound_log"), Is.Zero);
    }

    [TestCase(TableClass.Open)]
    [TestCase(TableClass.Private)]
    public async Task BackupPartsOmitJournalAndCredentials(TableClass part)
    {
        await _journal.BeginAsync(new OutboundIntent(OutboundOperation.SourceSearch), OutboundProvider.YouTubeMusic, false, default);
        var store = new SecretStore(Path.Combine(_library.Root, "secrets.bin"), new FakeDeviceKeyWrapper(), NullLogger<SecretStore>.Instance);
        const string token = "unique-test-token-of-owner";
        var reference = store.Save(token);
        const string settings = """{"enabled":true}""";
        await _library.Writer.ExecuteAsync(c => c.Execute(
            "INSERT INTO source_account(source,settings_json,secret_ref) VALUES ('source',@settings,@r),('guest',@settings,NULL)",
            ("@settings", settings), ("@r", reference)));
        var file = Path.Combine(_library.Root, "part.db");
        PartBuilder.BuildDatabase(_library.Database.Path, part, file);
        Assert.That(BackupFixture.Count(file, "SELECT count(*) FROM outbound_log"), Is.Zero);
        Assert.That(BackupFixture.Text(file, "SELECT secret_ref FROM source_account WHERE source='source'"),
            Is.EqualTo(part == TableClass.Open ? "needs-login" : null));
        foreach (var source in new[] { "guest", "source" })
            Assert.That(BackupFixture.Text(file, $"SELECT settings_json FROM source_account WHERE source='{source}'"),
                Is.EqualTo(part == TableClass.Open ? settings : null));
        Assert.That(BackupFixture.Count(file, "SELECT count(*) FROM source_account WHERE source='guest' AND secret_ref IS NULL"),
            Is.EqualTo(part == TableClass.Open ? 1 : 0));
        var bytes = System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(file));
        Assert.That(bytes, Does.Not.Contain(token).And.Not.Contain(reference));
    }

    [Test]
    public async Task RadioCatalog_ReachesOnlyTheServersOfItsDnsListAndTheLogosOfTheShownStations()
    {
        await _services.InternetRadio.SetAsync(true);
        _services.RadioAddresses.SetServers(["de1.api.radio-browser.info", "evil.example", "at1.api.radio-browser.info.evil.example"]);
        var intent = (await _services.InternetRadio.StartAsync(false, default))!;

        foreach (var foreign in new[] { "https://evil.example/json/stations/search", "https://fr1.api.radio-browser.info/json/stations/search",
            "https://de1.api.radio-browser.info/json/url/96062a7b", "https://de1.api.radio-browser.info/json/vote/96062a7b",
            "https://cdn.example/logo.png" })
        {
            using var request = Radio(intent, foreign);
            Assert.ThrowsAsync<OutboundBlockedException>(() => _client.SendAsync(request), foreign);
        }

        Assert.That(_transport.Calls, Is.Zero, "a foreign host and the click and vote addresses are refused before dispatch");
        _services.RadioAddresses.AllowLogos(["https://cdn.example/logo.png", "http://cdn.example/plain.png"]);
        using (var search = Radio(intent, "https://de1.api.radio-browser.info/json/stations/search?tag=jazz"))
            (await _client.SendAsync(search)).Dispose();
        using (var logo = Radio(intent, "https://cdn.example/logo.png"))
            (await _client.SendAsync(logo)).Dispose();
        using (var plain = Radio(intent, "http://cdn.example/plain.png"))
            Assert.ThrowsAsync<OutboundBlockedException>(() => _client.SendAsync(plain), "a logo goes over HTTPS only");
        Assert.That(_transport.Calls, Is.EqualTo(2));
    }

    [Test]
    public async Task RadioRequestsWithoutTheConsentNeverLeave()
    {
        await _services.InternetRadio.SetAsync(true);
        _services.RadioAddresses.SetServers(["de1.api.radio-browser.info"]);
        var intent = (await _services.InternetRadio.StartAsync(false, default))!;
        await _services.InternetRadio.SetAsync(false);

        using var request = Radio(intent, "https://de1.api.radio-browser.info/json/stations/search?name=jazz");
        Assert.CatchAsync<Exception>(() => _client.SendAsync(request));
        Assert.That(_transport.Calls, Is.Zero);
        Assert.That(await _services.InternetRadio.StartAsync(false, default), Is.Null, "a new request has no consent to start with");
        Assert.That(_services.InternetRadio.Start(OutboundOperation.RadioStream), Is.Null);
    }

    [Test]
    public async Task PlainHttpIsRefusedForASourceSearchBeforeDispatch()
    {
        using var request = Request(OutboundOperation.SourceSearch, "http://music.youtube.com/youtubei/v1/search", HttpMethod.Post);
        request.Content = new StringContent("private search text");
        Assert.ThrowsAsync<OutboundBlockedException>(() => _client.SendAsync(request));
        Assert.That(_transport.Calls, Is.Zero);
        var entry = (await _journal.ReadAsync()).Single();
        Assert.That((entry.Operation, entry.Blocked, entry.Ok), Is.EqualTo((OutboundOperation.SourceSearch, true, false)), "an error without dispatch");
        foreach (var operation in Enum.GetValues<OutboundOperation>().Where(o => o != OutboundOperation.RadioStream))
            Assert.That(OutboundRegistry.HttpProvider(operation, new Uri("http://de1.api.radio-browser.info/json/tags"), HttpMethod.Get, false,
                PocketMusic.Core.Analysis.Sound.DiscogsEffNet.Spec.Files, _services.RadioAddresses), Is.Null, operation.ToString());
    }

    [Test]
    public async Task PlainHttpIsAllowedForTheStreamOfTheChosenStationOnly()
    {
        await _services.InternetRadio.SetAsync(true);
        var intent = _services.InternetRadio.Start(OutboundOperation.RadioStream)!.ForStream("stream.example");
        using (var early = Radio(intent, "http://stream.example:8000/live"))
            Assert.ThrowsAsync<OutboundBlockedException>(() => _client.SendAsync(early), "no station is chosen yet");

        using (_services.RadioAddresses.AllowStream("http://stream.example:8000/live.mp3"))
        {
            using (var stream = Radio(intent, "http://stream.example:8000/live"))
                (await _client.SendAsync(stream)).Dispose();
            using var other = Radio(intent, "http://other.example:8000/live");
            Assert.ThrowsAsync<OutboundBlockedException>(() => _client.SendAsync(other), "another station is not chosen");
        }

        using (var after = Radio(intent, "http://stream.example:8000/live"))
            Assert.ThrowsAsync<OutboundBlockedException>(() => _client.SendAsync(after), "the station stopped");
        Assert.That(_transport.Calls, Is.EqualTo(1));
        var entries = await _journal.ReadAsync();
        Assert.That(entries.Where(e => e.Ok).Select(e => (e.Operation, e.Provider, e.Host)),
            Is.EqualTo(new[] { (OutboundOperation.RadioStream, OutboundProvider.RadioStation, "stream.example") }));
        Assert.That(OutboundLogViewModel.Format(entries.First(e => e.Ok), TempLibrary.Start).Detail,
            Does.StartWith("stream.example · "), "«Поток радиостанции · <хост>»");
    }

    [Test]
    public async Task PodcastAddressesRequireCurrentConsentAndTheExactSelection()
    {
        var address = new Uri("https://feed.example/rss");
        Assert.Throws<OutboundServiceDisabledException>(() => _services.PodcastRequest(OutboundOperation.PodcastFeed, address));
        await _services.Podcasts.SetAsync(true);
        foreach (var op in new[] { OutboundOperation.PodcastFeed, OutboundOperation.PodcastEpisode })
        {
            Assert.Throws<OutboundServiceDisabledException>(() => _services.PodcastRequest(op, address, () => true));
            var intent = _services.PodcastRequest(op, address);
            var search = new Uri("https://itunes.apple.com/search?term=test&media=podcast&entity=podcast&limit=25");
            using var disguised = Radio(_services.PodcastRequest(op, search), search.AbsoluteUri);
            Assert.ThrowsAsync<OutboundBlockedException>(() => _client.SendAsync(disguised));
            Assert.That(OutboundRegistry.HttpProvider(op, search, HttpMethod.Get, true, podcastAddress: address), Is.Null);
            using var foreign = Radio(intent, "https://foreign.example/rss");
            Assert.ThrowsAsync<OutboundBlockedException>(() => _client.SendAsync(foreign));
            using var other = Radio(intent, "https://feed.example/other");
            Assert.ThrowsAsync<OutboundBlockedException>(() => _client.SendAsync(other));
        }
        Assert.That(_transport.Calls, Is.Zero);
        foreach (var name in new[] { "one", "two", "three" })
        {
            var url = $"https://{name}.example/feed";
            using var selected = Radio(_services.PodcastRequest(OutboundOperation.PodcastFeed, new Uri(url)), url);
            (await _client.SendAsync(selected)).Dispose();
        }
        Assert.That((await _journal.ReadAsync()).Where(r => r.Ok).Select(r => r.Host),
            Is.EquivalentTo(new[] { "one.example", "two.example", "three.example" }));
    }

    [Test]
    public async Task PodcastSearchIsOneExactGetAndBothPermissionsAreRequired()
    {
        const string url = "https://itunes.apple.com/search?term=test&media=podcast&entity=podcast&limit=25";
        Assert.ThrowsAsync<OutboundServiceDisabledException>(() => _services.PodcastSearch.SetAsync(true));
        await _services.Podcasts.SetAsync(true);
        Assert.Throws<OutboundServiceDisabledException>(() => _services.PodcastRequest(OutboundOperation.PodcastSearch, new Uri(url)));
        await _services.PodcastSearch.SetAsync(true);
        foreach (var wrong in new[] { url.Replace("https", "http"), url.Replace("itunes", "other"), url + "&country=ru",
            url + "&lang=ru", url + "&term=again", url.Replace("25", "26"), url.Replace("test", ""), url.Replace("podcast", "music") })
        {
            using var request = Radio(_services.PodcastRequest(OutboundOperation.PodcastSearch, new Uri(wrong)), wrong);
            Assert.ThrowsAsync<OutboundBlockedException>(() => _client.SendAsync(request), wrong);
        }
        Assert.That(_transport.Calls, Is.Zero);
        var intent = _services.PodcastRequest(OutboundOperation.PodcastSearch, new Uri(url));
        using var search = Radio(intent, url);
        (await _client.SendAsync(search)).Dispose();
        Assert.That((await _journal.ReadAsync()).Single(r => r.Ok).Host, Is.EqualTo("itunes.apple.com"));
        await _services.PodcastNightRefresh.SetAsync(true);
        await _services.Podcasts.SetAsync(false);
        Assert.That(_services.PodcastSearch.Enabled || _services.PodcastNightRefresh.Enabled, Is.False);
        Assert.That(intent.OwnerCancellation.IsCancellationRequested, Is.True);
        Assert.That(intent.AdditionalGrant!.OwnerCancellation.IsCancellationRequested, Is.True);
    }

    private static HttpRequestMessage Radio(OutboundIntent intent, string url)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Options.Set(OutboundHttpClientFactory.Operation, intent);
        return request;
    }

    private static HttpRequestMessage Request(OutboundOperation? operation, string url, HttpMethod? method = null)
    {
        var request = new HttpRequestMessage(method ?? HttpMethod.Get, url);
        if (operation.HasValue)
            request.Options.Set(OutboundHttpClientFactory.Operation, new OutboundIntent(operation.Value));
        return request;
    }

    private sealed class RecordingTransport : HttpMessageHandler
    {
        private int _calls;
        public int Calls => _calls;
        public string? Body { get; private set; }
        public Uri? Redirect { get; set; }
        public bool Throws { get; set; }
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public TaskCompletionSource? WaitUntilCancelled { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (Interlocked.Increment(ref _calls) == 4)
                WaitUntilCancelled?.TrySetResult();
            if (WaitUntilCancelled is not null)
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            if (Throws)
                throw new HttpRequestException("Offline");
            if (request.Content is not null)
                Body = await request.Content.ReadAsStringAsync(token);
            var redirect = Calls == 1 ? Redirect : null;
            return new HttpResponseMessage(redirect is null ? Status : HttpStatusCode.Found) { Headers = { Location = redirect } };
        }
    }
}
