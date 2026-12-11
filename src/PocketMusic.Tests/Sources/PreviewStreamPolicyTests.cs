using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Networking;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.YouTube;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Metadata;

namespace PocketMusic.Tests.Sources;

/// <summary>
/// The address of a preview stream comes from the extractor: it is fetched through the outbound boundary, and only the media servers of
/// YouTube are followed and played.
/// </summary>
public sealed class PreviewStreamPolicyTests
{
    private const string First = "https://rr1---sn-a.googlevideo.com/videoplayback?id=1";

    private TempLibrary _library = null!;
    private FakeWeb _web = null!;
    private ScriptedRuntime _runtime = null!;
    private YouTubeStreamResolver _resolver = null!;

    private static NormalizedCopy Copy() =>
        ResultNormalizer.Normalize(new RawResult(RawKind.Track, "YouTubeMusic", "9RfVp-GhKfs", "Creep", ["Radiohead"], null, 239_000, 1.0));

    [SetUp]
    public async Task SetUp()
    {
        _library = await TempLibrary.CreateAsync();
        var boundary = new OutboundBoundary(new OutboundJournal(_library.Writer, _library.Time), new ExternalServices(new MemorySettings()), () => true,
            NullLogger<OutboundBoundary>.Instance);
        _web = new FakeWeb(_library.Time);
        _runtime = new ScriptedRuntime();
        _runtime.Lines.Add("{\"url\":\"" + First + "\",\"http_headers\":{\"User-Agent\":\"Mozilla\",\"Cookie\":\"secret=1\"}}");
        var directories = new AppDirectories(Path.Combine(_library.Root, "app-files"), Path.Combine(_library.Root, "app-nobackup"));
        _resolver = new YouTubeStreamResolver(_runtime, directories, new OutboundHttpClientFactory(boundary), _ => _web);
    }

    [TearDown]
    public async Task TearDown()
    {
        _web.Dispose();
        await _library.DisposeAsync();
    }

    [TestCase("https://rr1---sn-a.googlevideo.com/videoplayback?id=1", true)]
    [TestCase("https://googlevideo.com/videoplayback", false)]
    [TestCase("http://rr1.googlevideo.com/videoplayback", false)]
    [TestCase("https://rr1.googlevideo.com:8443/videoplayback", false)]
    [TestCase("https://rr1.googlevideo.com.evil.example/videoplayback", false)]
    [TestCase("https://evil.example/rr1.googlevideo.com", false)]
    [TestCase("not an address", false)]
    public void Policy_AllowsOnlyHttpsOnTheMediaServers(string address, bool allowed) =>
        Assert.That(PreviewStreamPolicy.IsAllowed(address), Is.EqualTo(allowed));

    [Test]
    public async Task Resolve_RunsYtDlpUnderThePreviewIntentAndChecksTheAddressWithOneByte()
    {
        _web.Route(u => u.Host.EndsWith(".googlevideo.com", StringComparison.Ordinal), _ => new HttpResponseMessage(HttpStatusCode.PartialContent));

        var item = await _resolver.ResolveAsync(Copy(), CancellationToken.None);

        Assert.That(item.StreamUrl, Is.EqualTo(First));
        Assert.That(_runtime.Calls.Single().Operation, Is.EqualTo(OutboundOperation.Preview));
        Assert.That(_runtime.Calls.Single().Args, Does.Contain("https://music.youtube.com/watch?v=9RfVp-GhKfs"));
        Assert.That(_web.Requests.Select(r => r.Uri.AbsoluteUri), Is.EqualTo(new[] { First }));
    }

    [Test]
    public async Task Resolve_FollowsARedirectBetweenMediaServersAndHandsOverTheFinalAddress()
    {
        const string Final = "https://rr2---sn-b.googlevideo.com/videoplayback?id=1&r=1";
        _web.Route(u => u.Host == "rr1---sn-a.googlevideo.com", _ =>
        {
            var redirect = new HttpResponseMessage(HttpStatusCode.Found);
            redirect.Headers.Location = new Uri(Final);
            return redirect;
        });
        _web.Route(u => u.Host == "rr2---sn-b.googlevideo.com", _ => new HttpResponseMessage(HttpStatusCode.PartialContent));

        var item = await _resolver.ResolveAsync(Copy(), CancellationToken.None);

        Assert.That(item.StreamUrl, Is.EqualTo(Final));
    }

    [Test]
    public void Resolve_BlocksARedirectToAnotherHost()
    {
        _web.Route(u => u.Host == "rr1---sn-a.googlevideo.com", _ =>
        {
            var redirect = new HttpResponseMessage(HttpStatusCode.Found);
            redirect.Headers.Location = new Uri("https://evil.example/steal");
            return redirect;
        });
        _web.Route(u => u.Host == "evil.example", _ => new HttpResponseMessage(HttpStatusCode.PartialContent));

        Assert.ThrowsAsync<OutboundBlockedException>(async () => await _resolver.ResolveAsync(Copy(), CancellationToken.None));
        Assert.That(_web.Requests.Select(r => r.Uri.Host), Does.Not.Contain("evil.example"), "nothing was sent to the other host");
    }

    [Test]
    public void Resolve_RefusesAnAddressThatYtDlpGaveOutsideTheMediaServers()
    {
        _runtime.Lines.Clear();
        _runtime.Lines.Add("{\"url\":\"https://evil.example/videoplayback\"}");

        Assert.ThrowsAsync<InvalidOperationException>(async () => await _resolver.ResolveAsync(Copy(), CancellationToken.None));
        Assert.That(_web.Requests, Is.Empty);
    }

    [Test]
    public void Resolve_AnAddressThatAnswersWithAnErrorIsNotHandedToThePlayer()
    {
        _web.Route(u => u.Host.EndsWith(".googlevideo.com", StringComparison.Ordinal), _ => new HttpResponseMessage(HttpStatusCode.Forbidden));

        Assert.ThrowsAsync<HttpRequestException>(async () => await _resolver.ResolveAsync(Copy(), CancellationToken.None));
    }
    [Test]
    public void OnlyACopyInStagingPlaysAsALocalPreview()
    {
        var staging = Path.Combine(Path.GetTempPath(), "pm-staging");
        Assert.Multiple(() =>
        {
            Assert.That(PreviewStreamPolicy.IsStagedCopy(new Uri(Path.Combine(staging, "download", "7", "a.webm")).AbsoluteUri, staging), Is.True);
            Assert.That(PreviewStreamPolicy.IsStagedCopy(new Uri(Path.Combine(staging, "..", "library.db")).AbsoluteUri, staging), Is.False,
                "a path that leaves staging");
            Assert.That(PreviewStreamPolicy.IsStagedCopy(new Uri(staging + "-other/a.webm").AbsoluteUri, staging), Is.False, "a sibling folder");
            Assert.That(PreviewStreamPolicy.IsStagedCopy("https://evil.example/a.webm", staging), Is.False);
            Assert.That(PreviewStreamPolicy.IsAllowed(new Uri(Path.Combine(staging, "a.webm")).AbsoluteUri), Is.False, "the network rule is unchanged");
        });
    }
}
