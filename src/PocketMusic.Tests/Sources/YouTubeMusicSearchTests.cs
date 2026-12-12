using System.Net;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Extractor;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Networking;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.YouTube;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Metadata;

namespace PocketMusic.Tests.Sources;

/// <summary>
/// A yt-dlp that prints what the test says and remembers how it was asked.
/// </summary>
internal sealed class ScriptedRuntime : IExtractorRuntime
{
    public List<string> Lines { get; } = [];

    public Action? Starting { get; set; }

    public List<(OutboundOperation? Operation, OutboundProvider Provider, IReadOnlyList<string> Args)> Calls { get; } = [];

    public ExtractorVersion ActiveVersion { get; } = new("1", "2026.1.1", true);

    public ExtractorStatus Status => throw new NotSupportedException();

    public event EventHandler? StatusChanged
    {
        add { }
        remove { }
    }

    public async IAsyncEnumerable<ExtractorLine> RunAsync(OutboundIntent? operation, OutboundProvider provider, IReadOnlyList<string> args, string stagingDir, string version,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        Calls.Add((operation?.Operation, provider, args));
        Starting?.Invoke();
        cancellationToken.ThrowIfCancellationRequested();
        await Task.Yield();
        foreach (var line in Lines)
            yield return new ExtractorLine(ExtractorStream.Stdout, line);
    }

    public Task EnsureReadyAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public Task<ExtractorVersion> PinActiveVersionAsync(Func<ExtractorVersion, CancellationToken, Task> persist, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<ExtractorUpdateResult> CheckForUpdateAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public Task<bool> RollbackAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public Task RecordExtractionAsync(string version, string linkIdentity, ExtractionOutcome outcome, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public void SetChannel(ExtractorChannel channel) => throw new NotSupportedException();

    public void SetAutomaticUpdates(bool enabled) => throw new NotSupportedException();
}

/// <summary>
/// The adapter of YouTube Music through the real outbound boundary, over a transport that answers with the captured pages.
/// </summary>
public sealed class YouTubeMusicSearchTests
{
    private TempLibrary _library = null!;
    private FakeWeb _web = null!;
    private ExternalServices _services = null!;
    private OutboundJournal _journal = null!;
    private ScriptedRuntime _runtime = null!;
    private YouTubeMusicSearch _search = null!;

    private static string Page(string name) => File.ReadAllText(Path.Combine(TestContext.CurrentContext.TestDirectory, "Resources", "YouTubeMusic", name));

    [SetUp]
    public async Task SetUp()
    {
        _library = await TempLibrary.CreateAsync();
        _services = new ExternalServices(new MemorySettings());
        _journal = new OutboundJournal(_library.Writer, _library.Time);
        var boundary = new OutboundBoundary(_journal, _services, () => true, NullLogger<OutboundBoundary>.Instance);
        _web = new FakeWeb(_library.Time);
        // The filter string of each request tells which captured page the transport answers with.
        _web.Route(u => u.AbsolutePath == "/youtubei/v1/search", request =>
        {
            var body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return FakeWeb.JsonAnswer(body.Contains("EgWKAQIIAWoM", StringComparison.Ordinal) ? Page("radiohead-songs.json")
                : body.Contains("EgWKAQIQAWoM", StringComparison.Ordinal) ? Page("radiohead-videos.json")
                : body.Contains("EgWKAQIYAWoM", StringComparison.Ordinal) ? Page("radiohead-albums.json")
                : Page("radiohead-artists.json"));
        });
        var client = new YouTubeMusicClient(new OutboundHttpClientFactory(boundary), new YouTubeHealth(_library.Writer, _library.Time), _ => _web);
        _runtime = new ScriptedRuntime();
        var directories = new AppDirectories(Path.Combine(_library.Root, "app-files"), Path.Combine(_library.Root, "app-nobackup"));
        var fallback = new YtDlpSearchFallback(_runtime, directories, NullLogger<YtDlpSearchFallback>.Instance);
        _search = new YouTubeMusicSearch(client, fallback, _services, NullLogger<YouTubeMusicSearch>.Instance);
    }

    [TearDown]
    public async Task TearDown()
    {
        _web.Dispose();
        await _library.DisposeAsync();
    }

    private static OutboundIntent Find(string text = "radiohead") => OutboundIntent.Search(true, SearchTrigger.Find, text)!;

    private async Task<List<RawResult>> Collect(OutboundIntent? intent = null)
    {
        var results = new List<RawResult>();
        await foreach (var result in _search.SearchAsync("radiohead", intent ?? Find(), CancellationToken.None))
            results.Add(result);
        return results;
    }

    [Test]
    public async Task Search_AsksForSongsVideosAlbumsAndArtistsAndGivesEveryKind()
    {
        var results = await Collect();

        Assert.That(_web.Requests, Has.Count.EqualTo(4));
        Assert.That(_web.Requests.Select(r => r.Uri.Host).Distinct(), Is.EqualTo(new[] { "music.youtube.com" }));
        Assert.That(results.Count(r => r.Kind == RawKind.Track), Is.EqualTo(11));
        Assert.That(results.Count(r => r.Kind == RawKind.Album), Is.EqualTo(4));
        Assert.That(results.Count(r => r.Kind == RawKind.Artist), Is.EqualTo(2));
    }

    [Test]
    public async Task Search_IsOneRowOfTheOutboundJournal()
    {
        await Collect();

        var rows = await _journal.ReadAsync();
        Assert.That(rows, Has.Count.EqualTo(1), "four filtered requests are one trigger");
        Assert.That(rows[0].Operation, Is.EqualTo(OutboundOperation.SourceSearch));
        Assert.That(rows[0].Provider, Is.EqualTo(OutboundProvider.YouTubeMusic));
        Assert.That(rows[0].Ok, Is.True);
    }

    [Test]
    public void Search_WithTheSwitchOff_SendsNothing()
    {
        _services.SetEnabled(OutboundProvider.YouTubeMusic, false);

        var failure = Assert.ThrowsAsync<SourceSearchException>(() => Collect());

        Assert.That(failure!.Failure, Is.EqualTo(SourceFailure.Disabled));
        Assert.That(_web.Requests, Is.Empty);
    }

    [Test]
    public void Search_WhenTheNetworkIsDown_IsUnreachableAndDoesNotAskYtDlp()
    {
        _web.Offline = true;

        var failure = Assert.ThrowsAsync<SourceSearchException>(() => Collect());

        Assert.That(failure!.Failure, Is.EqualTo(SourceFailure.Unreachable));
        Assert.That(_runtime.Calls, Is.Empty, "the reserve is for a changed format, not for a missing network");
    }

    [Test]
    public async Task Search_WhenOneFilterFailsAndTheOthersAnswer_GivesWhatArrivedAndThenSaysItDidNotAnswerInFull()
    {
        _web.Route(u => u.AbsolutePath == "/youtubei/v1/search", request =>
        {
            var body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return body.Contains("EgWKAQIYAWoM", StringComparison.Ordinal) ? new HttpResponseMessage(HttpStatusCode.InternalServerError)
                : FakeWeb.JsonAnswer(body.Contains("EgWKAQIIAWoM", StringComparison.Ordinal) ? Page("radiohead-songs.json")
                    : body.Contains("EgWKAQIQAWoM", StringComparison.Ordinal) ? Page("radiohead-videos.json") : Page("radiohead-artists.json"));
        });
        var results = new List<RawResult>();

        var failure = Assert.ThrowsAsync<SourceSearchException>(async () =>
        {
            await foreach (var result in _search.SearchAsync("radiohead", Find(), CancellationToken.None))
                results.Add(result);
        });

        Assert.That(results.Count(r => r.Kind == RawKind.Track), Is.EqualTo(11), "the songs and the videos that arrived are given");
        Assert.That(results.Any(r => r.Kind == RawKind.Album), Is.False);
        Assert.That(failure!.Failure, Is.EqualTo(SourceFailure.Unreachable), "the missing albums are told, not hidden");
    }

    [Test]
    public async Task Search_WhenTheFormatChanged_FallsBackToTheYtDlpListingWithTitlesOnly()
    {
        _web.Json(u => u.AbsolutePath == "/youtubei/v1/search", "{\"contents\":{}}");
        _runtime.Lines.Add("{\"entries\":[{\"id\":\"9RfVp-GhKfs\",\"title\":\"Creep\"},{\"id\":\"short\",\"title\":\"Not an id\"},{\"id\":\"ZVgHPSyEIqk\",\"title\":\"Let Down\"}]}");

        var results = await Collect();

        Assert.That(results.Select(r => r.Title), Is.EqualTo(new[] { "Creep", "Let Down" }));
        Assert.That(results.Select(r => r.DurationMs), Has.All.Null, "the duration is not checked");
        var call = _runtime.Calls.Single();
        Assert.That(call.Operation, Is.EqualTo(OutboundOperation.SourceSearch));
        Assert.That(call.Provider, Is.EqualTo(OutboundProvider.YouTubeMusic));
        Assert.That(call.Args, Does.Contain("--flat-playlist"));
        Assert.That(call.Args[^1], Does.StartWith("https://music.youtube.com/search?q=radiohead"));
    }

    [Test]
    public void Search_WhenTheFormatChangedAndYtDlpFails_IsBroken()
    {
        _web.Json(u => u.AbsolutePath == "/youtubei/v1/search", "{\"contents\":{}}");
        _runtime.Lines.Add("not json at all {");

        var failure = Assert.ThrowsAsync<SourceSearchException>(() => Collect());

        Assert.That(failure!.Failure, Is.EqualTo(SourceFailure.Broken));
    }

    [Test]
    public async Task FindCopies_UsesTheCopyLookupIntentAndKeepsTracksOnly()
    {
        var copies = await _search.FindCopiesAsync("radiohead creep", OutboundIntent.FindSelectedCopies, CancellationToken.None);

        Assert.That(_web.Requests, Has.Count.EqualTo(2), "songs and videos");
        Assert.That(copies.Select(r => r.Kind), Has.All.EqualTo(RawKind.Track));
        Assert.That((await _journal.ReadAsync()).Single().Operation, Is.EqualTo(OutboundOperation.CopyLookup));
    }

    [Test]
    public async Task Search_SendsTheOwnersTextOnlyToTheMusicHost()
    {
        await Collect(OutboundIntent.Search(true, SearchTrigger.Find, "private text")!);

        Assert.That(_web.Requests.All(r => r.Uri.AbsoluteUri == "https://music.youtube.com/youtubei/v1/search"), Is.True);
    }

    [Test]
    public void FallbackArguments_ListOnlyAndTakeTheQueryAfterTheSeparator()
    {
        var args = YtDlpSearchFallback.Arguments("kino группа крови");

        Assert.That(args, Does.Contain("--dump-single-json"));
        Assert.That(args, Does.Not.Contain("--download"));
        var separator = args.ToList().IndexOf("--");
        Assert.That(separator, Is.GreaterThan(0));
        Assert.That(args[separator + 1], Does.Contain("%D0%B3%D1%80%D1%83%D0%BF%D0%BF%D0%B0"));
    }
}
