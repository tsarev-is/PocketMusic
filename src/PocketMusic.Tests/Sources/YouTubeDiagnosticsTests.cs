using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Diagnostics;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Networking;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.YouTube;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Metadata;

namespace PocketMusic.Tests.Sources;

public sealed class YouTubeDiagnosticsTests
{
    private const string Secret = "земфира хочешь";
    private TempLibrary _lib = null!;
    private FakeWeb _web = null!;
    private YouTubeMusicClient _client = null!;
    private YouTubeMusicSearch _search = null!;
    private ExternalServices _services = null!;

    [SetUp]
    public async Task SetUp()
    {
        _lib = await TempLibrary.CreateAsync();
        _services = new ExternalServices(new MemorySettings());
        var boundary = new OutboundBoundary(new OutboundJournal(_lib.Writer, _lib.Time), _services, () => true, _lib.Log.For<OutboundBoundary>());
        _web = new FakeWeb(_lib.Time);
        _client = new YouTubeMusicClient(new OutboundHttpClientFactory(boundary), new YouTubeHealth(_lib.Writer, _lib.Time), _ => _web);
        var fallback = new YtDlpSearchFallback(new ScriptedRuntime(), new AppDirectories(_lib.Root, _lib.Root), _lib.Log.For<YtDlpSearchFallback>());
        _search = new YouTubeMusicSearch(_client, fallback, _services, _lib.Log.For<YouTubeMusicSearch>());
    }

    [TearDown]
    public async Task Dispose()
    {
        _web.Dispose();
        await _lib.DisposeAsync();
    }

    private void Check(string code, LogLevel level, params string[] fields)
    {
        var line = _lib.Log.WithCode(code).Single();
        Assert.That(line.Level, Is.EqualTo(level));
        foreach (var field in fields.Append("durationMs=")) Assert.That(line.Message, Does.Contain(field));
        foreach (var entry in _lib.Log.Entries)
            foreach (var text in new[] { "земфира", "хочешь", "browseId", "videoId", "UCprivate", "music.youtube.com", "EgWKA" })
                Assert.That(entry.Message, Does.Not.Contain(text).IgnoreCase);
    }

    [Test]
    public void FailedFiltersAreOneLineWithCount()
    {
        _web.Status(_ => true, HttpStatusCode.ServiceUnavailable);
        Assert.ThrowsAsync<SourceSearchException>(async () =>
        {
            await foreach (var _ in _search.SearchAsync(Secret, OutboundIntent.Search(true, SearchTrigger.Find, Secret)!, default)) { }
        });
        Check("SRC-YTM-SEARCH", LogLevel.Warning, "filter=songs", "Unreachable", "status=503", "HttpRequestException", "count=4");
    }

    [Test]
    public void CopiesRecordRetryAfter()
    {
        _web.Route(_ => true, _ => new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            { Headers = { RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(120)) } });
        Assert.ThrowsAsync<SourceSearchException>(() => _search.FindCopiesAsync(Secret, OutboundIntent.FindSelectedCopies, default));
        Check("SRC-YTM-SEARCH", LogLevel.Warning, "copies", "RateLimited", "status=429", "Retry-After=120");
    }

    [TestCase("{")]
    [TestCase("{\"browseId\":\"UCprivate\",\"videoId\":\"земфира\"}")]
    public async Task UnreadableArtistPage(string response)
    {
        _web.Json(_ => true, response);
        var page = await new YouTubeArtistPage(_client, _lib.Log.For<YouTubeArtistPage>()).OpenAsync("UCprivate", default);
        Assert.That(page, Is.Null);
        Check("SRC-YTM-CATALOG", LogLevel.Warning, "artist-page", "Broken", "status=200");
    }

    [Test]
    public async Task TimeoutDoesNotIncludeTheExceptionMessage()
    {
        _web.Route(_ => true, _ => throw new TaskCanceledException("music.youtube.com/browseId/UCprivate " + Secret));
        await new YouTubeAlbums(_client, _lib.Log.For<YouTubeAlbums>()).OpenAsync("UCprivate", default);
        Check("SRC-YTM-CATALOG", LogLevel.Warning, "album-page", "Timeout");
    }

    [Test]
    public void DisallowedOperationNeverReachesTheTransport()
    {
        Assert.ThrowsAsync<SourceSearchException>(() => _search.FindAlbumsAsync(Secret, OutboundIntent.NewReleases(null), default));
        Assert.That(_web.Requests, Is.Empty);
        Check("SRC-YTM-SEARCH", LogLevel.Warning, "albums", "Blocked");
    }

    [Test]
    public void WifiPolicyIsInformational()
    {
        _web.Route(_ => true, _ => throw new OutboundWifiRequiredException());
        Assert.ThrowsAsync<SourceSearchException>(() => _search.FindCopiesAsync(Secret, OutboundIntent.FindSelectedCopies, default));
        Check("SRC-YTM-SEARCH", LogLevel.Information, "WifiRequired");
    }

    [Test]
    public void FailedReserveIsSeparateFromBrokenFilters()
    {
        _web.Json(_ => true, "not json");
        Assert.ThrowsAsync<SourceSearchException>(async () =>
        {
            await foreach (var _ in _search.SearchAsync(Secret, OutboundIntent.Search(true, SearchTrigger.Find, Secret)!, default)) { }
        });
        var lines = _lib.Log.WithCode("SRC-YTM-SEARCH").ToList();
        Assert.That(lines, Has.Count.EqualTo(2));
        Assert.That(lines[0].Message, Does.Contain("count=4"));
        Assert.That(lines[1].Message, Does.Contain("yt-dlp").And.Contain("Broken").And.Not.Contain(Secret));
    }

    [Test]
    public void ServiceSwitchIsInformational()
    {
        _services.SetEnabled(OutboundProvider.YouTubeMusic, false);
        Assert.ThrowsAsync<SourceSearchException>(() => _search.FindCopiesAsync(Secret, OutboundIntent.FindSelectedCopies, default));
        Check("SRC-YTM-SEARCH", LogLevel.Information, "Disabled");
    }

    [Test]
    public async Task FileKeepsAnImmediateRunningCounterAcrossRequestsForOneMinute()
    {
        await using var logs = new FileLoggerProvider(Path.Combine(_lib.Root, "logs"), _lib.Time);
        var logger = logs.CreateLogger("test");
        void Report() => YouTubeDiagnostics.Write(logger, YouTubeDiagnostics.Catalog, "channel", new IOException(Secret), Stopwatch.GetTimestamp());
        Report();
        logger.LogInformation("Adjacent entry");
        _lib.Time.Advance(TimeSpan.FromSeconds(59));
        for (var i = 0; i < 10; i++) Report();
        _lib.Time.Advance(TimeSpan.FromSeconds(1));
        Report();
        var file = (await logs.SnapshotAsync()).Single();
        var lines = Encoding.UTF8.GetString(file.Bytes).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonDocument.Parse(line).RootElement.GetProperty("message").GetString()).ToList();
        Assert.That(lines, Has.Count.EqualTo(3));
        Assert.That(lines[0], Does.Contain("count=11"));
        Assert.That(lines[1], Is.EqualTo("Adjacent entry"));
        Assert.That(lines[2]!.Trim(), Does.EndWith("count=1"));
    }
}
