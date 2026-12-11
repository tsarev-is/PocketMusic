using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using PocketMusic.Core.Extractor;
using PocketMusic.Core.Metadata;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Networking;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Sources.SoundCloud;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Metadata;

namespace PocketMusic.Tests.Sources;

/// <summary>
/// The recorded, anonymised answers of SoundCloud (<c>Fixtures/SoundCloud</c>).
/// </summary>
internal static class SoundCloudFixtures
{
    public const string Key = "FixtureKey0000000000000000000000";

    public static string Read(string name) => File.ReadAllText(Path.Combine(TestContext.CurrentContext.TestDirectory, "Fixtures", "SoundCloud", name));
}

/// <summary>
/// SoundCloud through the real outbound boundary, over a transport that answers with the recorded pages: the page of the site with its
/// scripts (the key is in the last one), and the api-v2 routes each test adds.
/// </summary>
internal sealed class SoundCloudRig : IAsyncDisposable
{
    private SoundCloudRig(TempLibrary library, SoundCloudTuning? tuning, TimeProvider? clock)
    {
        Library = library;
        Clock = clock ?? TimeProvider.System;
        Settings = new MemorySettings();
        Services = new ExternalServices(Settings);
        Journal = new OutboundJournal(library.Writer, library.Time);
        var boundary = new OutboundBoundary(Journal, Services, () => HasWifi, NullLogger<OutboundBoundary>.Instance);
        Web = new FakeWeb(clock ?? library.Time);
        Web.Route(u => u.Host == "soundcloud.com", _ => Html(SoundCloudFixtures.Read("home.html")));
        Web.Route(u => u.Host == "a-v2.sndcdn.com", _ => Html(SoundCloudFixtures.Read("app-nokey.js")));
        Web.Route(u => u.Host == "a-v2.sndcdn.com" && u.AbsolutePath.EndsWith("/55-fea20d8c.js", StringComparison.Ordinal), _ => Html(SoundCloudFixtures.Read("app-key.js")));
        Cache = new MetadataCache(library.Writer, library.Time, NullLogger<MetadataCache>.Instance);
        Health = new SoundCloudHealth(library.Writer, Clock);
        Http = new OutboundHttpClientFactory(boundary);
        Client = new SoundCloudClient(Http, Cache, Health, Clock, NullLogger<SoundCloudClient>.Instance, tuning ?? Fast, _ => Web);
    }

    /// <summary>
    /// The constants for tests: no pacing, short waits.
    /// </summary>
    public static SoundCloudTuning Fast { get; } = new(TimeSpan.Zero, [TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(40)],
        TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3));

    public TempLibrary Library { get; }

    /// <summary>
    /// The clock of the client, its health and the times of its requests: the real one, or the one the test gave.
    /// </summary>
    public TimeProvider Clock { get; }

    /// <summary>
    /// Whether the phone is on Wi-Fi, as the outbound boundary sees it.
    /// </summary>
    public bool HasWifi { get; set; } = true;

    public MemorySettings Settings { get; }

    public ExternalServices Services { get; }

    public OutboundJournal Journal { get; }

    public FakeWeb Web { get; }

    public MetadataCache Cache { get; }

    public SoundCloudHealth Health { get; }

    public OutboundHttpClientFactory Http { get; }

    public SoundCloudClient Client { get; }

    /// <summary>
    /// The requests to the web API.
    /// </summary>
    public IReadOnlyList<Uri> Api => Web.Requests.Where(r => r.Uri.Host == SoundCloudClient.ApiHost).Select(r => r.Uri).ToList();

    /// <summary>
    /// How many times the page of the site was loaded for the key.
    /// </summary>
    public int KeyPages => Web.Requests.Count(r => r.Uri.Host == "soundcloud.com");

    public static async Task<SoundCloudRig> CreateAsync(SoundCloudTuning? tuning = null, TimeProvider? clock = null) =>
        new(await TempLibrary.CreateAsync(), tuning, clock);

    /// <summary>
    /// Answers an api-v2 path with a recorded file.
    /// </summary>
    public SoundCloudRig Answer(string path, string fixture)
    {
        Web.Route(u => u.Host == SoundCloudClient.ApiHost && u.AbsolutePath == path, _ => FakeWeb.JsonAnswer(SoundCloudFixtures.Read(fixture)));
        return this;
    }

    /// <summary>
    /// Answers the search of one kind; the query decides between two files when given.
    /// </summary>
    public SoundCloudRig Search(string kind, string fixture, Func<string, bool>? query = null)
    {
        Web.Route(u => u.Host == SoundCloudClient.ApiHost && u.AbsolutePath == "/search/" + kind && (query is null || query(Query(u))),
            _ => FakeWeb.JsonAnswer(SoundCloudFixtures.Read(fixture)));
        return this;
    }

    /// <summary>
    /// Answers every search with an empty page.
    /// </summary>
    public SoundCloudRig EmptySearch()
    {
        foreach (var kind in new[] { "tracks", "users", "albums", "playlists" })
            Search(kind, "search-tracks-empty.json");
        return this;
    }

    /// <summary>
    /// Answers a recorded track by its ID and by its shared address (<c>resolve</c>), and its streams with addresses of the media servers.
    /// </summary>
    public SoundCloudRig Track(string fixture, string? json = null)
    {
        var text = json ?? SoundCloudFixtures.Read(fixture);
        using var doc = System.Text.Json.JsonDocument.Parse(text);
        var id = doc.RootElement.GetProperty("id").GetInt64().ToString(System.Globalization.CultureInfo.InvariantCulture);
        var page = new Uri(doc.RootElement.GetProperty("permalink_url").GetString()!).AbsolutePath;
        Web.Route(u => u.Host == SoundCloudClient.ApiHost && u.AbsolutePath == "/tracks/" + id, _ => FakeWeb.JsonAnswer(text));
        Web.Route(u => u.Host == SoundCloudClient.ApiHost && u.AbsolutePath == "/resolve" && Uri.TryCreate(Value(u, "url"), UriKind.Absolute, out var shared)
            && shared.AbsolutePath == page, _ => FakeWeb.JsonAnswer(text));
        Web.Route(u => u.Host == SoundCloudClient.ApiHost && u.AbsolutePath.StartsWith("/media/soundcloud:tracks:" + id + "/", StringComparison.Ordinal),
            r => FakeWeb.JsonAnswer("{\"url\":\"" + Media(id, r.RequestUri!.AbsolutePath.EndsWith("/hls", StringComparison.Ordinal)) + "\"}"));
        return this;
    }

    /// <summary>
    /// The address of the media of a recorded track: an HLS playlist or a progressive file.
    /// </summary>
    public static string Media(string id, bool hls) => hls
        ? "https://playback.media-streaming.soundcloud.cloud/" + id + "/stream/playlist.m3u8?expires=1796925704&Policy=redacted"
        : "https://cf-media.sndcdn.com/" + id + ".128.mp3?Policy=redacted";

    public static string? Value(Uri uri, string name) => uri.Query.TrimStart('?').Split('&').FirstOrDefault(p => p.StartsWith(name + "=", StringComparison.Ordinal))
        is { } pair ? Uri.UnescapeDataString(pair[(name.Length + 1)..]) : null;

    public static string Query(Uri uri) => Uri.UnescapeDataString(uri.Query.TrimStart('?').Split('&').FirstOrDefault(p => p.StartsWith("q=", StringComparison.Ordinal))?[2..] ?? "")
        .Replace('+', ' ');

    public static string? KeyOf(Uri uri) => uri.Query.TrimStart('?').Split('&').FirstOrDefault(p => p.StartsWith("client_id=", StringComparison.Ordinal))?[10..];

    public SoundCloudSearch NewSearch() => new(Client, Services, NullLogger<SoundCloudSearch>.Instance);

    /// <summary>
    /// A search whose requests go through another transport and another tuning.
    /// </summary>
    public SoundCloudSearch NewSearch(HttpMessageHandler web, SoundCloudTuning tuning) =>
        new(new SoundCloudClient(Http, Cache, Health, TimeProvider.System, NullLogger<SoundCloudClient>.Instance, tuning, _ => web), Services,
            NullLogger<SoundCloudSearch>.Instance);

    public SoundCloudCatalog NewCatalog() => new(Client, Services);

    /// <summary>
    /// A catalog whose requests go through another transport (one that holds some answers back).
    /// </summary>
    public SoundCloudCatalog NewCatalog(HttpMessageHandler web) =>
        new(new SoundCloudClient(Http, Cache, Health, TimeProvider.System, NullLogger<SoundCloudClient>.Instance, Fast, _ => web), Services);

    private static HttpResponseMessage Html(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, "text/html") };

    public async ValueTask DisposeAsync()
    {
        Web.Dispose();
        await Library.DisposeAsync();
    }
}

/// <summary>
/// A yt-dlp that plays a script of output lines per run and writes the files its lines name.
/// </summary>
internal sealed class SoundCloudRuntime : IExtractorRuntime
{
    public delegate IEnumerable<ExtractorLine> Script(IReadOnlyList<string> args, string staging);

    public Queue<Script> Scripts { get; } = new();

    public List<(OutboundOperation? Operation, OutboundProvider Provider, IReadOnlyList<string> Args)> Calls { get; } = [];

    public ExtractorVersion ActiveVersion { get; } = new("1", "2026.12.01", true);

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
        await Task.Yield();
        var script = Scripts.TryDequeue(out var next) ? next : (_, _) => [];
        foreach (var line in script(args, stagingDir))
        {
            if (line.Text == Hold)
                await Task.Delay(Timeout.Infinite, cancellationToken);
            yield return line;
        }
    }

    public Task EnsureReadyAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public async Task<ExtractorVersion> PinActiveVersionAsync(Func<ExtractorVersion, CancellationToken, Task> persist, CancellationToken cancellationToken = default)
    {
        await persist(ActiveVersion, cancellationToken);
        return ActiveVersion;
    }

    public Task<ExtractorUpdateResult> CheckForUpdateAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public Task<bool> RollbackAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public Task RecordExtractionAsync(string version, string linkIdentity, ExtractionOutcome outcome, CancellationToken cancellationToken = default) => Task.CompletedTask;

    public void SetChannel(ExtractorChannel channel) => throw new NotSupportedException();

    public void SetAutomaticUpdates(bool enabled) => throw new NotSupportedException();

    /// <summary>
    /// The lines yt-dlp prints for the media of one SoundCloud track the app resolved: the progress and the file, which is written where the
    /// command told. The file is an MP3 whatever the stream (the remux of yt-dlp names it so); the decoder check is played by the test.
    /// </summary>
    public static Script Stream(string title = "Archangel", string uploader = "Burial Uk") => (args, _) => StreamLines(args, title, uploader);

    /// <summary>
    /// The lines of a failure.
    /// </summary>
    public static Script Fails(string message) => (_, _) => [Err(message)];

    /// <summary>
    /// A transfer that has started and goes on until the process is stopped; <paramref name="started"/> runs once its first bytes came.
    /// </summary>
    public static Script Endless(Action started) => (args, _) => EndlessLines(args, started);

    private const string Hold = "HOLD";

    private static IEnumerable<ExtractorLine> EndlessLines(IReadOnlyList<string> args, Action started)
    {
        var list = args.ToList();
        var transfer = list[list.IndexOf("--progress-template") + 1]["download:".Length..];
        yield return Out(transfer[..transfer.IndexOf("%(", StringComparison.Ordinal)] + "{\"downloaded_bytes\":1000,\"total_bytes\":4000}");
        started();
        yield return Out(Hold);
    }

    /// <summary>
    /// The lines of an HLS stream of AAC as yt-dlp without ffmpeg writes it: a fragmented MP4 under the name the command told.
    /// </summary>
    public static Script FragmentedStream() => (args, _) => FragmentedLines(args);

    private static IEnumerable<ExtractorLine> FragmentedLines(IReadOnlyList<string> args)
    {
        var list = args.ToList();
        var path = list[list.IndexOf("-o") + 1];
        var done = list[list.IndexOf("--print") + 1]["after_move:".Length..].Replace("%(filepath)s", path, StringComparison.Ordinal);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.Copy(AudioFiles.Fixture("hls-fmp4.m4a"), path, overwrite: true);
        yield return Out(done);
    }

    private static IEnumerable<ExtractorLine> StreamLines(IReadOnlyList<string> args, string title, string uploader)
    {
        var list = args.ToList();
        var path = Path.ChangeExtension(list[list.IndexOf("-o") + 1], "mp3");
        var done = list[list.IndexOf("--print") + 1]["after_move:".Length..].Replace("%(filepath)s", path, StringComparison.Ordinal);
        var transfer = list[list.IndexOf("--progress-template") + 1]["download:".Length..];
        yield return Out(transfer[..transfer.IndexOf("%(", StringComparison.Ordinal)] + "{\"downloaded_bytes\":2000,\"total_bytes\":4000}");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        AudioFiles.Tagged(path, title, uploader);
        yield return Out(done);
    }

    private static ExtractorLine Out(string text) => new(ExtractorStream.Stdout, text);

    private static ExtractorLine Err(string text) => new(ExtractorStream.Stderr, text);
}

/// <summary>
/// The recorded answers, with the requests that match held back until the test opens the gate; a cancelled request ends at once.
/// </summary>
internal sealed class GatedWeb(FakeWeb web, Func<Uri, bool> held) : HttpMessageHandler
{
    private int _waiting;

    public TaskCompletionSource Gate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public int Waiting => Volatile.Read(ref _waiting);

    /// <summary>
    /// The gate opens by itself when this many requests wait at it; zero leaves it to the test.
    /// </summary>
    public int OpensWhenWaiting { get; init; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (held(request.RequestUri!) && !Gate.Task.IsCompleted)
        {
            if (Interlocked.Increment(ref _waiting) == OpensWhenWaiting)
                Gate.TrySetResult();
            await Gate.Task.WaitAsync(cancellationToken);
        }

        using var invoker = new HttpMessageInvoker(web, disposeHandler: false);
        return await invoker.SendAsync(request, cancellationToken);
    }
}

/// <summary>
/// The recorded answers, the ones that match coming after a delay (a slow page of the site).
/// </summary>
internal sealed class SlowWeb(FakeWeb web, Func<Uri, bool> slow, TimeSpan delay) : HttpMessageHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (slow(request.RequestUri!))
            await Task.Delay(delay, cancellationToken);
        using var invoker = new HttpMessageInvoker(web, disposeHandler: false);
        return await invoker.SendAsync(request, cancellationToken);
    }
}

/// <summary>
/// A fake clock that tells the test which timers were armed on it; the time moves only when the test moves it.
/// </summary>
internal sealed class WatchedClock : FakeTimeProvider
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);
    private readonly Channel<TimeSpan> _armed = Channel.CreateUnbounded<TimeSpan>();

    /// <summary>
    /// Creates a timer and reports how long it was armed for.
    /// </summary>
    /// <param name="callback">
    /// What runs when the timer fires.
    /// </param>
    /// <param name="state">
    /// The state of the callback.
    /// </param>
    /// <param name="dueTime">
    /// When the timer fires.
    /// </param>
    /// <param name="period">
    /// The period, or none.
    /// </param>
    /// <returns>
    /// The timer.
    /// </returns>
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = base.CreateTimer(callback, state, dueTime, period);
        _armed.Writer.TryWrite(dueTime);
        return timer;
    }

    /// <summary>
    /// Waits until a timer of the given length is armed, then lets that much time pass; the timers of other lengths are passed over.
    /// </summary>
    /// <param name="wait">
    /// The length of the wait.
    /// </param>
    /// <param name="operation">
    /// The operation that is to wait: when it ends first, the test fails.
    /// </param>
    /// <returns>
    /// A task that completes when the time has passed.
    /// </returns>
    public async Task PassAsync(TimeSpan wait, Task operation)
    {
        while (true)
        {
            var armed = _armed.Reader.ReadAsync().AsTask();
            // The real time only bounds a broken test; no outcome depends on it.
            if (await Task.WhenAny(armed, operation).WaitAsync(Guard) != armed)
                Assert.Fail($"The operation ended before it waited {wait.TotalMilliseconds} ms.");
            if (await armed == wait)
            {
                Advance(wait);
                return;
            }
        }
    }
}
