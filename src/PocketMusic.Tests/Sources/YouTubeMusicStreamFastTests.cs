using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Networking;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.YouTube;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Metadata;

namespace PocketMusic.Tests.Sources;

/// <summary>
/// The direct address of the audio of YouTube Music: one request of the player with the client
/// of the search, yt-dlp when the answer has no direct audio or an error; the same check of the address and the same line of the journal.
/// </summary>
public sealed class YouTubeMusicStreamFastTests
{
    private const string YtDlpAddress = "https://rr1---sn-a.googlevideo.com/videoplayback?id=ytdlp";
    private const string Player = "/youtubei/v1/player";

    private TempLibrary _library = null!;
    private OutboundJournal _journal = null!;
    private FakeWeb _web = null!;
    private ScriptedRuntime _runtime = null!;
    private YouTubeStreamResolver _resolver = null!;
    private YouTubeMusicClient _music = null!;
    private List<string> _bodies = null!;

    private static NormalizedCopy Copy() =>
        ResultNormalizer.Normalize(new RawResult(RawKind.Track, "YouTubeMusic", "9RfVp-GhKfs", "Creep", ["Radiohead"], null, 239_000, 1.0));

    private static OutboundIntent Pressed() => OutboundIntent.NetworkTrack("yt:9RfVp-GhKfs", false, Guid.NewGuid(), interactive: true);

    [SetUp]
    public async Task SetUp()
    {
        _library = await TempLibrary.CreateAsync();
        _journal = new OutboundJournal(_library.Writer, _library.Time);
        var boundary = new OutboundBoundary(_journal, new ExternalServices(new MemorySettings()), () => true, NullLogger<OutboundBoundary>.Instance);
        _web = new FakeWeb(_library.Time);
        _web.Route(u => u.Host.EndsWith(".googlevideo.com", StringComparison.Ordinal), _ => Audio());
        _bodies = [];
        _runtime = new ScriptedRuntime();
        _runtime.Lines.Add("{\"url\":\"" + YtDlpAddress + "\",\"http_headers\":{\"User-Agent\":\"Mozilla\"}}");
        var directories = new AppDirectories(Path.Combine(_library.Root, "app-files"), Path.Combine(_library.Root, "app-nobackup"));
        var factory = new OutboundHttpClientFactory(boundary);
        _music = new YouTubeMusicClient(factory, new YouTubeHealth(_library.Writer, _library.Time), _ => _web);
        _resolver = new YouTubeStreamResolver(_runtime, directories, factory, _ => _web, _music);
    }

    [TearDown]
    public async Task TearDown()
    {
        _web.Dispose();
        await _library.DisposeAsync();
    }

    [Test]
    public async Task ADirectAudioAddressStartsTheTrackWithoutYtDlpUnderItsOwnLineOfTheJournal()
    {
        Answer("direct.json");

        var item = await _resolver.ResolveAsync(Copy(), Pressed(), YouTubeStreamResolver.FormatSelector, CancellationToken.None);

        var entry = (await _journal.ReadAsync()).Single();
        using var body = JsonDocument.Parse(_bodies.Single());
        Assert.Multiple(() =>
        {
            Assert.That(item.StreamUrl, Does.Contain("itag=140&"), "AAC 128 needs the fewest bytes before the first sound");
            Assert.That(item.Origin, Is.EqualTo("fast"));
            Assert.That(item.Headers, Is.Empty);
            Assert.That(_runtime.Calls, Is.Empty, "no yt-dlp");
            Assert.That(_web.Requests.Select(r => r.Uri.Host), Is.EqualTo(new[] { "music.youtube.com", "rr3---sn-4g5e6nzz.googlevideo.com" }),
                "the player, then one byte of the address through the boundary");
            Assert.That(body.RootElement.GetProperty("videoId").GetString(), Is.EqualTo("9RfVp-GhKfs"));
            Assert.That(body.RootElement.GetProperty("context").GetProperty("client").GetProperty("clientName").GetString(), Is.EqualTo("WEB_REMIX"));
            Assert.That((entry.Operation, entry.Provider, entry.Ok), Is.EqualTo(((OutboundOperation?)OutboundOperation.NetworkTrackStream,
                (OutboundProvider?)OutboundProvider.YouTubeMusic, true)));
            Assert.That(PocketMusic.ViewModels.OutboundLogViewModel.Format(entry, TempLibrary.Start).Text, Does.StartWith("Поток трека из сети"));
        });
    }

    [Test]
    public async Task TheFormatOfTheBytesReceivedAlreadyIsKept()
    {
        Answer("direct.json");

        var item = await _resolver.ResolveAsync(Copy(), Pressed(), YouTubeStreamResolver.FormatSelector, CancellationToken.None, known: "251");

        Assert.That(item.StreamUrl, Does.Contain("itag=251&").And.Not.Contain("drc"));
    }

    [TestCase("ciphered.json")]
    [TestCase("login-required.json")]
    [TestCase("unplayable.json")]
    public async Task AnAnswerWithoutADirectAudioAddressLeavesTheAddressToYtDlp(string answer)
    {
        Answer(answer);

        var item = await _resolver.ResolveAsync(Copy(), Pressed(), YouTubeStreamResolver.FormatSelector, CancellationToken.None);

        var entry = (await _journal.ReadAsync()).Single();
        Assert.Multiple(() =>
        {
            Assert.That(item.StreamUrl, Is.EqualTo(YtDlpAddress));
            Assert.That(item.Origin, Is.EqualTo("yt-dlp"));
            Assert.That(_runtime.Calls.Single().Operation, Is.EqualTo(OutboundOperation.NetworkTrackStream));
            Assert.That((entry.Operation, entry.Ok), Is.EqualTo(((OutboundOperation?)OutboundOperation.NetworkTrackStream, true)));
        });
    }

    [TestCase(HttpStatusCode.InternalServerError)]
    [TestCase(HttpStatusCode.TooManyRequests)]
    [TestCase(HttpStatusCode.Forbidden)]
    public async Task AnErrorOfThePlayerLeavesTheAddressToYtDlpAndDoesNotFailTheLine(HttpStatusCode status)
    {
        _web.Status(FakeWeb.Path(Player), status);

        var item = await _resolver.ResolveAsync(Copy(), Pressed(), YouTubeStreamResolver.FormatSelector, CancellationToken.None);

        Assert.That(item.Origin, Is.EqualTo("yt-dlp"));
        Assert.That((await _journal.ReadAsync()).Single().Ok, Is.True, "the direct request may fail: yt-dlp is its other way");
    }

    [Test]
    public async Task AnAddressOutsideTheMediaServersIsNeverOpened()
    {
        Answer("outside.json");

        var item = await _resolver.ResolveAsync(Copy(), Pressed(), YouTubeStreamResolver.FormatSelector, CancellationToken.None);

        Assert.That(item.Origin, Is.EqualTo("yt-dlp"));
        Assert.That(_web.Requests.Select(r => r.Uri.Host), Has.None.EndsWith(".example.net"));
    }

    [Test]
    public async Task AFailedCheckOfTheDirectAddressLeavesTheAddressToYtDlp()
    {
        Answer("direct.json");
        _web.Status(u => u.Query.Contains("itag=140&", StringComparison.Ordinal), HttpStatusCode.Forbidden);

        var item = await _resolver.ResolveAsync(Copy(), Pressed(), YouTubeStreamResolver.FormatSelector, CancellationToken.None);

        Assert.That((item.StreamUrl, item.Origin), Is.EqualTo((YtDlpAddress, "yt-dlp")));
        Assert.That((await _journal.ReadAsync()).Single().Ok, Is.True);
    }

    [TestCase("text/html", 200_000L)]
    [TestCase("audio/mp4", 0L)]
    [TestCase("audio/mp4", 1_000L)]
    [TestCase(null, 3_871_234L)]
    public async Task ADirectAddressThatAnswersWithoutAudioOfARealLengthLeavesTheAddressToYtDlp(string? type, long size)
    {
        Answer("direct.json");
        _web.Route(u => u.Query.Contains("itag=140&", StringComparison.Ordinal), _ =>
        {
            var answer = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[size]) };
            answer.Content.Headers.ContentType = type is null ? null : new System.Net.Http.Headers.MediaTypeHeaderValue(type);
            return answer;
        });

        var item = await _resolver.ResolveAsync(Copy(), Pressed(), YouTubeStreamResolver.FormatSelector, CancellationToken.None);

        Assert.That((item.StreamUrl, item.Origin), Is.EqualTo((YtDlpAddress, "yt-dlp")));
        Assert.That((await _journal.ReadAsync()).Single().Ok, Is.True);
    }

    [Test]
    public async Task ACancelBetweenAnAnswerWithoutAudioAndYtDlpLeavesTheLineUnsuccessful()
    {
        Answer("unplayable.json");
        using var stop = new CancellationTokenSource();
        _runtime.Starting = stop.Cancel;

        Assert.That(async () => await _resolver.ResolveAsync(Copy(), Pressed(), YouTubeStreamResolver.FormatSelector, stop.Token),
            Throws.InstanceOf<OperationCanceledException>());

        Assert.That((await _journal.ReadAsync()).Single().Ok, Is.False, "the answer of the player brought no address");
    }

    [Test]
    public async Task BackgroundWorkOfTheSourcePausedBeforeItsRequestWaitsForTheWholeLookupOfTheOwner()
    {
        Answer("direct.json");
        _web.Json(FakeWeb.Path("/youtubei/v1/search"), "{}");
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var background = OutboundIntent.DiscoveryCandidates(() => true, async (_, token) =>
        {
            paused.TrySetResult();
            await resume.Task.WaitAsync(token);
        });
        using var dispatching = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var pressedIntent = OutboundIntent.NetworkTrack("yt:9RfVp-GhKfs", false, Guid.NewGuid(), interactive: true, stage =>
        {
            if (stage == PocketMusic.Core.NetworkTracks.NetworkStartStage.Extract && !dispatching.IsSet)
            {
                dispatching.Set();
                release.Wait(TimeSpan.FromSeconds(5));
            }
        });

        var search = Task.Run(() => _music.PostAsync("search", "query", "creep", background, CancellationToken.None));
        await paused.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var pressed = Task.Run(() => _resolver.ResolveAsync(Copy(), pressedIntent, YouTubeStreamResolver.FormatSelector, CancellationToken.None));
        Assert.That(dispatching.Wait(TimeSpan.FromSeconds(5)), Is.True, "the request of the owner is about to leave");
        resume.SetResult();
        await Task.Delay(100);
        Assert.That(_web.Requests, Is.Empty, "the background request passed its turn before the press, yet waits as it leaves");

        release.Set();
        var item = await pressed;
        (await search.WaitAsync(TimeSpan.FromSeconds(5))).Dispose();

        Assert.That(item.Origin, Is.EqualTo("fast"));
        Assert.That(_web.Requests.Select(r => r.Uri.AbsolutePath), Is.EqualTo(new[] { Player, "/videoplayback", "/youtubei/v1/search" }),
            "no background request between the answer of the player and the check of its address");
    }

    [Test]
    public async Task APreviewTheOwnerStartedTakesTheDirectAddressUnderTheOperationOfThePreview()
    {
        Answer("direct.json");

        var item = await _resolver.ResolveAsync(Copy(), CancellationToken.None);

        Assert.That(item.Origin, Is.EqualTo("fast"));
        Assert.That((await _journal.ReadAsync()).Single().Operation, Is.EqualTo(OutboundOperation.Preview));
    }

    [Test]
    public async Task ATrackReceivedAheadTakesTheDirectAddressOfItsBestSound()
    {
        Answer("direct.json");

        var item = await _resolver.ResolveAsync(Copy(), OutboundIntent.NetworkTrack("yt:9RfVp-GhKfs", false, Guid.NewGuid()),
            YouTubeStreamResolver.FormatSelector, CancellationToken.None);

        Assert.That((item.Origin, _runtime.Calls.Count), Is.EqualTo(("fast", 0)), "yt-dlp would cost the phone half a minute of its processor");
        Assert.That(item.StreamUrl, Does.Contain("itag=251&"), "nobody waits for the first sound");
    }

    [Test]
    public void APreviewOfAutomaticWorkKeepsToYtDlp()
    {
        using var automatic = OutboundIntent.BeginAutomatic(new AutomaticWork(() => true, () => true));
        Assert.That(_resolver.TakesFastPath(Copy(), OutboundIntent.StartedPreview(null)), Is.False);
    }

    [Test]
    public void ThePlayerIsAskedOnlyForTheStreamOfANetworkTrackAndAPreview()
    {
        var player = new Uri("https://music.youtube.com" + Player);
        Assert.Multiple(() =>
        {
            Assert.That(OutboundRegistry.HttpProvider(OutboundOperation.NetworkTrackStream, player, HttpMethod.Post, false), Is.EqualTo(OutboundProvider.YouTubeMusic));
            Assert.That(OutboundRegistry.HttpProvider(OutboundOperation.Preview, player, HttpMethod.Post, false), Is.EqualTo(OutboundProvider.YouTubeMusic));
            Assert.That(OutboundRegistry.HttpProvider(OutboundOperation.SourceSearch, player, HttpMethod.Post, false), Is.Null);
            Assert.That(OutboundRegistry.HttpProvider(OutboundOperation.DiscoveryCandidates, player, HttpMethod.Post, false), Is.Null);
            Assert.That(OutboundRegistry.HttpProvider(OutboundOperation.NetworkTrackStream, player, HttpMethod.Post, true), Is.Null, "a redirect");
            Assert.That(OutboundRegistry.HttpProvider(OutboundOperation.NetworkTrackStream, new Uri(player + "?key=x"), HttpMethod.Post, false), Is.Null);
            Assert.That(OutboundRegistry.HttpProvider(OutboundOperation.NetworkTrackStream, player, HttpMethod.Get, false), Is.Null);
        });
    }

    [Test]
    public void TheAudioFormatsOfAnAnswerAreReadWithoutVideoAndStableVolume()
    {
        using var answer = JsonDocument.Parse(Fixture("direct.json"));

        var formats = YouTubeMusicStreamFast.Formats(answer.RootElement);

        Assert.That(formats.Select(f => (f.Format, f.Codec, f.Bitrate, f.HeaderBytes)), Is.EqualTo(new[]
        {
            ("139", "aac", 50131, 1000L), ("140", "aac", 130458, 1031L), ("249", "opus", 56482, 691L), ("250", "opus", 71840, 691L),
            ("251", "opus", 160742, 1461L),
        }));
        Assert.That(formats.All(f => f.Url is not null && !f.Url.Contains("drc", StringComparison.Ordinal)), Is.True);
    }

    [TestCase("ciphered.json")]
    [TestCase("login-required.json")]
    [TestCase("unplayable.json")]
    public void AnAnswerWithoutADirectAudioAddressHasNone(string name)
    {
        using var answer = JsonDocument.Parse(Fixture(name));

        Assert.That(YouTubeMusicStreamFast.Address(answer.RootElement, null), Is.Null);
    }

    [Test]
    public void TheFirstSoundTakesTheAllowedFormatThatNeedsTheFewestBytes()
    {
        PlayerFormat Opus(int bitrate, long header = 1461, string? url = "u") => new("251", "opus", bitrate, header, url);
        PlayerFormat Aac(int bitrate, long header = 1031, string? url = "u") => new("140", "aac", bitrate, header, url);
        Assert.Multiple(() =>
        {
            Assert.That(StartFormat.Buffer, Is.EqualTo(TimeSpan.FromMilliseconds(750)));
            Assert.That(StartFormat.Cost(Aac(128_000)), Is.EqualTo(1031 + 12_000));
            Assert.That(StartFormat.Choose([Opus(160_000), Aac(128_000)], null)!.Codec, Is.EqualTo("aac"));
            Assert.That(StartFormat.Choose([Opus(128_000, 1031), Aac(128_000)], null)!.Codec, Is.EqualTo("opus"), "Opus on a tie");
            Assert.That(StartFormat.Choose([Opus(160_000, 200), Aac(128_000, 9_000)], null)!.Codec, Is.EqualTo("opus"), "a long index of AAC");
            Assert.That(StartFormat.Choose([Opus(160_000), Aac(128_000, url: null)], null)!.Codec, Is.EqualTo("opus"), "a ciphered address");
            Assert.That(StartFormat.Choose([Opus(64_000), Aac(48_000)], null), Is.Null, "below the allowed quality");
            Assert.That(StartFormat.Choose([Opus(160_000), Aac(128_000)], "251")!.Codec, Is.EqualTo("opus"), "the format of the bytes received");
            Assert.That(StartFormat.Choose([Aac(128_000)], "251"), Is.Null, "no change of the format in the middle of a track");
            Assert.That(StartFormat.Choose([new PlayerFormat("328", "eac3", 384_000, 100, "u")], null), Is.Null, "only Opus and AAC");
        });
    }

    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(TestContext.CurrentContext.TestDirectory, "Fixtures", "youtube-player", name));

    private static HttpResponseMessage Audio()
    {
        var answer = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent([0]) };
        answer.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("audio/mp4");
        answer.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(0, 0, 3_871_234);
        return answer;
    }

    private void Answer(string name)
    {
        var json = Fixture(name);
        _web.Route(FakeWeb.Path(Player), request =>
        {
            _bodies.Add(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            return FakeWeb.JsonAnswer(json);
        });
    }
}
