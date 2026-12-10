using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Preview;
using PocketMusic.Core.Search.Online;
using PocketMusic.Tests.Search;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests.Preview;

/// <summary>
/// The wait, the second try when the address expired, and the notice when a preview cannot play.
/// </summary>
public sealed class PreviewControllerTests
{
    private CoordinatorPlayback _playback = null!;
    private FakePreviewPlayback _preview = null!;
    private FakeResolver _resolver = null!;
    private PreviewController _controller = null!;
    private int _unavailable;

    private static NormalizedCopy Copy(string id = "vid00000001") => ResultNormalizer.Normalize(Raws.Track(id, "Creep", "Radiohead"));

    [SetUp]
    public void SetUp()
    {
        _unavailable = 0;
        _playback = new CoordinatorPlayback(3);
        _preview = new FakePreviewPlayback(_playback.Engine);
        _resolver = new FakeResolver();
        _controller = new PreviewController(_playback, _preview, _resolver, NullLogger<PreviewController>.Instance);
        _controller.Unavailable += () => _unavailable++;
    }

    [TearDown]
    public void TearDown() => _controller.Dispose();

    [Test]
    public async Task Start_ResolvesTheStreamAndPlaysIt()
    {
        await _controller.StartAsync(Copy());

        Assert.That(_preview.Calls, Is.EqualTo(new[] { "Start:YouTubeMusic:vid00000001" }));
        Assert.That(_controller.PendingRef, Is.Null);
        Assert.That(_unavailable, Is.Zero);
    }

    [Test]
    public async Task WhileTheStreamIsBeingResolved_TheCardWaitsAndThePlaybackIsNotTouched()
    {
        _playback.StartAlbum();
        _resolver.Gate = new TaskCompletionSource();

        var start = _controller.StartAsync(Copy());

        Assert.That(_controller.PendingRef, Is.EqualTo("YouTubeMusic:vid00000001"));
        Assert.That(_preview.Calls, Is.Empty, "the playback does not hear of the preview yet");
        Assert.That(_playback.Calls, Does.Not.Contain("Pause"), "the music that plays goes on");
        Assert.That(_playback.Player.WantsPlayback, Is.True);

        _resolver.Gate.SetResult();
        await start;

        Assert.That(_controller.PendingRef, Is.Null);
        Assert.That(_preview.Calls, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task ACopyThatCannotBeResolvedIsUnavailableAndTheQueueStays()
    {
        _resolver.Failure = new InvalidOperationException("no stream");

        await _controller.StartAsync(Copy());

        Assert.That(_unavailable, Is.EqualTo(1));
        Assert.That(_preview.Calls, Is.Empty);
        Assert.That(_controller.PendingRef, Is.Null);
    }

    [Test]
    public async Task ASecondTapReplacesTheFirstResolution()
    {
        _resolver.Gate = new TaskCompletionSource();
        var first = _controller.StartAsync(Copy("vid00000001"));
        var second = _controller.StartAsync(Copy("vid00000002"));

        _resolver.Gate.SetResult();
        await Task.WhenAll(first, second);

        Assert.That(_preview.Calls, Is.EqualTo(new[] { "Start:YouTubeMusic:vid00000002" }));
    }

    [Test]
    public async Task AnExpiredAddress_IsResolvedOnceMoreAndTheStreamReplaced()
    {
        await _controller.StartAsync(Copy());

        _playback.Raise(new PlaybackMessage(PlaybackMessageKind.PreviewStreamExpired));
        await _preview.Replaced.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.That(_resolver.Resolved, Is.EqualTo(2));
        Assert.That(_preview.Calls, Is.EqualTo(new[] { "Start:YouTubeMusic:vid00000001", "Replace:https://stream.example/2" }));
        Assert.That(_unavailable, Is.Zero);
    }

    [Test]
    public async Task AnAddressThatExpiresTwice_EndsThePreviewWithTheNoticeAndRestoresTheQueue()
    {
        await _controller.StartAsync(Copy());
        _playback.Raise(new PlaybackMessage(PlaybackMessageKind.PreviewStreamExpired));
        await _preview.Replaced.Task.WaitAsync(TimeSpan.FromSeconds(5));

        _playback.Raise(new PlaybackMessage(PlaybackMessageKind.PreviewStreamExpired));
        await _preview.Ended.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.That(_preview.Calls.Last(), Is.EqualTo("End:True"));
        Assert.That(_unavailable, Is.EqualTo(1));
    }

    [Test]
    public async Task AnAddressThatCannotBeResolvedAgain_EndsThePreviewWithTheNotice()
    {
        await _controller.StartAsync(Copy());
        _resolver.Failure = new InvalidOperationException("403");

        _playback.Raise(new PlaybackMessage(PlaybackMessageKind.PreviewStreamExpired));
        await _preview.Ended.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.That(_preview.Calls.Last(), Is.EqualTo("End:True"));
        Assert.That(_unavailable, Is.EqualTo(1));
    }

    [Test]
    public async Task AFailedPreviewIsReportedOnceWithTheNotice()
    {
        await _controller.StartAsync(Copy());

        _playback.Raise(new PlaybackMessage(PlaybackMessageKind.PreviewFailed));

        Assert.That(_unavailable, Is.EqualTo(1));
    }

    [Test]
    public async Task BandcampExpiryRenewsTheRealStreamAtTheSamePositionAndReportsASecondRejection()
    {
        await using var work = await PocketMusic.Tests.Acquisition.DownloadHarness.CreateAsync();
        var setup = new PocketMusic.Tests.Sources.Bandcamp.BandcampFixture(work);
        var resolveCalls = 0;
        setup.Web.Route(PocketMusic.Tests.Sources.Bandcamp.BandcampFixture.Release("101"), _ =>
            PocketMusic.Tests.Metadata.FakeWeb.JsonAnswer(
                PocketMusic.Tests.Sources.Bandcamp.BandcampFixture.Read("release-paid")
                    .Replace("ts=100", "ts=" + ++resolveCalls, StringComparison.Ordinal)));
        var runtime = new PocketMusic.Tests.Discography.DiscographyRig.CatalogRuntime();
        var boundary = new PocketMusic.Core.Metadata.Outbound.OutboundBoundary(setup.Journal, setup.Services, () => true,
            work.Library.Log.For<PocketMusic.Core.Metadata.Outbound.OutboundBoundary>());
        var youtube = new PocketMusic.Core.Sources.YouTube.YouTubeStreamResolver(runtime, work.Safety.Directories,
            new PocketMusic.Core.Networking.OutboundHttpClientFactory(boundary));
        using var controller = new PreviewController(_playback, _preview,
            new PocketMusic.Core.Sources.Bandcamp.SourcePreviewResolver(youtube, setup.Client()), NullLogger<PreviewController>.Instance);
        const string page = "https://artist-11.bandcamp.com/track/track-10101";
        var copy = ResultNormalizer.Normalize(Raws.Track("10101", "Track 1", "Atlas Field") with
            { Source = "Bandcamp", ArtistId = "11", AlbumId = "101", Url = page });
        var restricted = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        controller.BandcampRestricted += address => restricted.TrySetResult(address);
        _playback.StartAlbum();
        var entry = _playback.State.Queue.Current;
        await controller.StartAsync(copy);
        var stream = _playback.Player.Preview!.StreamUrl;
        _playback.Player.PositionMs = 10_000;

        _playback.Raise(new PlaybackMessage(PlaybackMessageKind.PreviewStreamExpired));
        await _preview.Replaced.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Multiple(() =>
        {
            Assert.That(_playback.Player.Preview!.StreamUrl, Is.Not.EqualTo(stream));
            Assert.That(_playback.Player.PositionMs, Is.EqualTo(10_000));
            Assert.That(resolveCalls, Is.EqualTo(2));
        });

        _playback.Raise(new PlaybackMessage(PlaybackMessageKind.PreviewStreamExpired));
        var address = await restricted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Multiple(() =>
        {
            Assert.That(address, Is.EqualTo(page));
            Assert.That(_playback.State.Preview, Is.Null);
            Assert.That(_playback.State.Queue.Current, Is.EqualTo(entry));
        });
    }

    [Test]
    public async Task Close_LeavesThePreviewAndRestores()
    {
        await _controller.StartAsync(Copy());

        await _controller.CloseAsync();

        Assert.That(_preview.Calls.Last(), Is.EqualTo("End:True"));
    }

    [Test]
    public async Task Current_IsTheCopyThatPlaysNowNotTheLastOneStarted()
    {
        await _controller.StartAsync(Copy("vid00000001"));
        await _controller.StartAsync(Copy("vid00000002"));

        Assert.That(_controller.Current?.Raw.Id, Is.EqualTo("vid00000002"));
        _playback.Engine.EndPreview();
        Assert.That(_controller.Current, Is.Null);
    }

    [Test]
    public async Task ASlowRenewalOfAnEarlierPreviewDoesNotTouchTheLaterOne()
    {
        await _controller.StartAsync(Copy("vid00000001"));
        var gate = _resolver.Gate = new TaskCompletionSource();
        _playback.Raise(new PlaybackMessage(PlaybackMessageKind.PreviewStreamExpired));

        // The owner starts another preview while the address of the first is being renewed; the renewal then fails.
        _resolver.Gate = null;
        await _controller.StartAsync(Copy("vid00000002"));
        var calls = _preview.Calls.ToList();
        _resolver.Failure = new InvalidOperationException("403");
        gate.SetResult();
        await Task.Delay(100);

        Assert.That(_preview.Calls, Is.EqualTo(calls), "no replace and no end from the stale renewal");
        Assert.That(_unavailable, Is.Zero);
        Assert.That(_controller.Current?.Raw.Id, Is.EqualTo("vid00000002"));
    }

    private sealed class FakeResolver : IPreviewStreamResolver
    {
        public TaskCompletionSource? Gate { get; set; }

        public Exception? Failure { get; set; }

        public int Resolved { get; private set; }

        public async Task<PreviewItem> ResolveAsync(NormalizedCopy copy, CancellationToken token)
        {
            Resolved++;
            if (Gate is { } gate)
                await gate.Task.WaitAsync(token);
            if (Failure is { } failure)
                throw failure;
            return new PreviewItem(copy.Ref, "https://stream.example/" + Resolved, new Dictionary<string, string>(), copy.Title, copy.Artists.FirstOrDefault(), copy.Raw.DurationMs);
        }
    }

    // The playback side of the preview is the real coordinator, so the state of the playback says which preview plays.
    private sealed class FakePreviewPlayback(PlaybackCoordinator engine) : IPreviewPlayback
    {
        public List<string> Calls { get; } = [];

        public TaskCompletionSource Replaced { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Ended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task StartPreview(PreviewItem item)
        {
            Calls.Add("Start:" + item.Ref);
            engine.StartPreview(item);
            return Task.CompletedTask;
        }

        public Task ReplacePreviewStream(PreviewItem item)
        {
            Calls.Add("Replace:" + item.StreamUrl);
            engine.ReplacePreviewStream(item);
            Replaced.TrySetResult();
            return Task.CompletedTask;
        }

        public Task EndPreview(bool restore = true)
        {
            Calls.Add("End:" + restore);
            engine.EndPreview(restore);
            Ended.TrySetResult();
            return Task.CompletedTask;
        }
    }
}
