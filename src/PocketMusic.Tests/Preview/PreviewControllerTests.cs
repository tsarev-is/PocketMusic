using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Preview;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;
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
        _controller = new PreviewController(_playback, _preview, _resolver, NullLogger<PreviewController>.Instance, choices: _playback.Choices);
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
    public async Task FragmentOfAnotherCopyPlaysItButDownloadStaysWithTheShownCopy()
    {
        var shown = ResultNormalizer.Normalize(new RawResult(RawKind.Track, "Soulseek", "peer|Creep.mp3", "", [], null, 239_000, 0.5)
            { FilePath = @"Radiohead\Pablo Honey\02 - Creep.mp3" });
        var fragment = Copy("vid00000003");

        await _controller.StartAsync(fragment, shown);

        Assert.That(_preview.Calls, Is.EqualTo(new[] { "Start:YouTubeMusic:vid00000003" }));
        Assert.That(_controller.Playing?.Ref, Is.EqualTo(fragment.Ref));
        Assert.That(_controller.Current?.Ref, Is.EqualTo(shown.Ref), "«Скачать» of the mini player downloads the copy of the card");
        Assert.That(_controller.OtherCopySource, Is.EqualTo("YouTubeMusic"));
        Assert.That(PocketMusic.Search.OnlineSearchTexts.PreviewLabel(_controller.OtherCopySource), Is.EqualTo("ПРЕВЬЮ · YouTube Music"));
    }

    [Test]
    public async Task AFileOfASoulseekPeerIsNeverGivenToAnotherService()
    {
        var candidate = new Core.Acquisition.DownloadCandidate("Soulseek:cGVlcg|TXVzaWM", "Creep", null, "FLAC", SourceIds.Soulseek, 239_000, "soulseek://peer/file");
        Downloads.ICandidatePreview preview = new Downloads.CandidatePreview(_controller);

        preview.Play(candidate);
        await _controller.StartAsync(ResultNormalizer.Normalize(new RawResult(RawKind.Track, SourceIds.Soulseek, "peer|Creep.flac", "Creep", ["Radiohead"], null, 239_000, 0.5)));

        Assert.Multiple(() =>
        {
            Assert.That(preview.CanPlay(candidate), Is.False, "the sheet offers no fragment");
            Assert.That((_resolver.Resolved, _preview.Calls.Count, _unavailable), Is.EqualTo((0, 0, 1)));
            Assert.That(preview.CanPlay(candidate with { Source = "SoundCloud" }), Is.True);
        });
    }

    [Test]
    public async Task FragmentOfTheShownCopyHasNoOtherSource()
    {
        await _controller.StartAsync(Copy());

        Assert.That(_controller.OtherCopySource, Is.Null);
        Assert.That(_controller.Current?.Ref, Is.EqualTo(Copy().Ref));
        Assert.That(PocketMusic.Search.OnlineSearchTexts.PreviewLabel(null), Is.EqualTo("ПРЕВЬЮ"));
    }

    [Test]
    public async Task LeavingTheAlbumWhileResolvingIgnoresEvenALateSuccessfulReply()
    {
        _playback.StartAlbum();
        using var lifetime = new CancellationTokenSource();
        _resolver.Gate = new();
        _resolver.IgnoreCancellation = true;
        var copy = new Core.Acquisition.Discography.DiscographyTrack(1, 1, 1, "Creep", 239000, VideoId: "album-audio");
        var edition = Discography.EditionAndCandidateTests.Edition(1) with { Tracks = [copy] };
        var task = _controller.StartAsync(Core.Acquisition.Discography.EditionTrackCopies.Direct(edition, copy)!, lifetime.Token);
        lifetime.Cancel();
        _resolver.Gate.SetResult();
        await task;
        Assert.That(_preview.Calls, Is.Empty);
        Assert.That(_playback.Player.WantsPlayback, Is.True);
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

    [TestCase("album")]
    [TestCase("entry")]
    [TestCase("station")]
    [TestCase("episode")]
    public async Task WhatTheOwnerStartsMeanwhileEndsTheWaitForThePreview(string other)
    {
        _playback.StartAlbum();
        // Neither sounds nor loads yet when the stream of the preview is found.
        _playback.Player.SoundsLater = true;
        _resolver.Gate = new();
        _resolver.IgnoreCancellation = true;
        var start = _controller.StartAsync(Copy());
        var shown = new List<string?>();
        _controller.PendingChanged += () => shown.Add(_controller.PendingRef);

        await (other switch
        {
            "album" => _playback.PlayContext(new(new("album", "8"), [3, 2, 1])),
            "entry" => _playback.JumpTo(_playback.State.Queue.Entries[2].EntryId),
            "station" => _playback.StartRadio(new(Core.InternetRadio.RadioSource.RadioBrowser, "uuid", "Station", "http://s.example/live")),
            _ => _playback.StartEpisode("e1", PodcastSegment.New),
        });

        Assert.That((_controller.PendingRef, start.IsCompleted), Is.EqualTo(((string?)null, false)), "the screen does not wait for the answer of the source");
        _resolver.Gate.SetResult();
        await start;

        Assert.That(_preview.Calls, Is.Empty, "what the owner started goes on");
        Assert.That((_controller.PendingRef, _unavailable), Is.EqualTo(((string?)null, 0)));
        Assert.That(shown, Is.EqualTo(new string?[] { null }), "the end of the wait is told once");
    }

    [Test]
    public async Task TheEndOfTheWaitIsToldWhileAnotherThreadMayChooseToo()
    {
        _resolver.Gate = new();
        _resolver.IgnoreCancellation = true;
        var start = _controller.StartAsync(Copy());
        var free = new List<bool>();
        _controller.PendingChanged += () => free.Add(Task.Run(() => _playback.Choices.Take()).Wait(TimeSpan.FromSeconds(10)));

        _playback.Choices.Take();
        _resolver.Gate.SetResult();
        await start;

        Assert.That(free, Is.EqualTo(new[] { true }));
    }

    [Test]
    public async Task ThePlayerGoingOnByItselfKeepsTheWaitForThePreview()
    {
        _playback.StartAlbum();
        _resolver.Gate = new();
        var start = _controller.StartAsync(Copy());

        // The next track, and then an episode that follows another one.
        _playback.Player.Seek(1, 0);
        _playback.Engine.OnMediaTransition(_playback.State.Queue.Entries[1].EntryId);
        Assert.That(_playback.State.Queue.Current!.TrackId, Is.EqualTo(2));
        foreach (var id in new[] { "e1", "e2" })
            _playback.Engine.StartEpisode(new(id, 1, "Подкаст", "Выпуск", 0, 1_800_000, new("https://example.com/e.mp3"), "audio/mpeg", 0, 0, false, 10, null, false));
        _resolver.Gate.SetResult();
        await start;

        Assert.That(_preview.Calls, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task APreviewWhoseCopyWasLookedForIsAsOldAsItsPress()
    {
        var pressed = _controller.Choose();
        await _playback.StartEpisode("e1", PodcastSegment.New);

        await _controller.StartAsync(Copy(), null, choice: pressed);

        Assert.That((_resolver.Resolved, _preview.Calls.Count, _unavailable), Is.EqualTo((0, 0, 0)));

        pressed = _controller.Choose();
        await _controller.StartAsync(Copy(), null, choice: pressed);
        Assert.That(_playback.Choices.IsLast(_preview.Last!.Choice!.Value), Is.True, "the service sees that nothing newer was chosen");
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

    [Test]
    public async Task ASoundCloudCopy_PlaysItsHlsStreamAndAnExpiredAddressIsResolvedAgain()
    {
        await using var rig = await Sources.SoundCloudRig.CreateAsync();
        rig.Answer("/tracks/161335611", "track-downloadable.json");
        rig.Web.Route(u => u.AbsolutePath.StartsWith("/media/soundcloud:tracks:161335611/", StringComparison.Ordinal),
            _ => Metadata.FakeWeb.JsonAnswer(Sources.SoundCloudFixtures.Read("stream-hls.json")));
        rig.Web.Route(u => u.Host == "playback.media-streaming.soundcloud.cloud", _ => new HttpResponseMessage(System.Net.HttpStatusCode.OK));
        var soundCloud = new Core.Sources.SoundCloud.SoundCloudStreamResolver(rig.Client, rig.Services);
        using var controller = new PreviewController(_playback, _preview, _resolver, NullLogger<PreviewController>.Instance, [soundCloud]);
        var copy = ResultNormalizer.Normalize(Core.Sources.SoundCloud.SoundCloudResults.Track(
            Core.Sources.SoundCloud.SoundCloudParser.Track(Sources.SoundCloudFixtures.Read("track-downloadable.json"))));

        await controller.StartAsync(copy);

        Assert.That(_preview.Calls, Is.EqualTo(new[] { "Start:SoundCloud:161335611" }));
        Assert.That(_resolver.Resolved, Is.Zero, "the copy of SoundCloud is resolved by its own source");
        Assert.That(_playback.State.Preview, Is.Not.Null);
        Assert.That(rig.Web.Requests.Select(r => r.Uri.AbsolutePath).Where(p => p.StartsWith("/media/", StringComparison.Ordinal)).Single(),
            Does.Contain("823dd562"), "the stream of AAC 160");

        _playback.Raise(new PlaybackMessage(PlaybackMessageKind.PreviewStreamExpired));
        await _preview.Replaced.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.That(_preview.Calls[1], Does.StartWith("Replace:https://playback.media-streaming.soundcloud.cloud/"));
        Assert.That(rig.Api.Count(u => u.AbsolutePath == "/tracks/161335611"), Is.EqualTo(2), "a new address is resolved without the owner");
        var rows = await rig.Journal.ReadAsync();
        Assert.That(rows.Select(r => (r.Operation, r.Provider)).Distinct(),
            Is.EqualTo(new[] { ((OutboundOperation?)OutboundOperation.Preview, (OutboundProvider?)OutboundProvider.SoundCloud) }));
    }

    [Test]
    public async Task TheResolverOfSoundCloud_GivesAnHlsItemOfTheMediaServers()
    {
        await using var rig = await Sources.SoundCloudRig.CreateAsync();
        rig.Answer("/tracks/161335611", "track-downloadable.json");
        rig.Web.Route(u => u.AbsolutePath.StartsWith("/media/", StringComparison.Ordinal),
            _ => Metadata.FakeWeb.JsonAnswer(Sources.SoundCloudFixtures.Read("stream-hls.json")));
        rig.Web.Route(u => u.Host == "playback.media-streaming.soundcloud.cloud", _ => new HttpResponseMessage(System.Net.HttpStatusCode.OK));
        var resolver = new Core.Sources.SoundCloud.SoundCloudStreamResolver(rig.Client, rig.Services);
        var copy = ResultNormalizer.Normalize(Core.Sources.SoundCloud.SoundCloudResults.Track(
            Core.Sources.SoundCloud.SoundCloudParser.Track(Sources.SoundCloudFixtures.Read("track-downloadable.json"))));

        var item = await resolver.ResolveAsync(copy, CancellationToken.None);

        Assert.That(item.Hls, Is.True);
        Assert.That(PreviewStreamPolicy.IsAllowed(item.StreamUrl), Is.True);
        Assert.That(item.Headers.Keys, Is.EqualTo(new[] { "User-Agent" }), "no cookie and nothing of the owner");
        Assert.That(rig.Api.Single(u => u.AbsolutePath.StartsWith("/media/", StringComparison.Ordinal)).Query, Does.Contain("track_authorization="));
        Assert.That(resolver.Handles(copy), Is.True);
        Assert.That(resolver.Handles(Copy()), Is.False);
    }

    [Test]
    public async Task SwitchingSoundCloudOff_StopsItsPreview()
    {
        await using var rig = await Sources.SoundCloudRig.CreateAsync();
        rig.Answer("/tracks/161335611", "track-downloadable.json");
        rig.Web.Route(u => u.AbsolutePath.StartsWith("/media/", StringComparison.Ordinal),
            _ => Metadata.FakeWeb.JsonAnswer(Sources.SoundCloudFixtures.Read("stream-hls.json")));
        rig.Web.Route(u => u.Host == "playback.media-streaming.soundcloud.cloud", _ => new HttpResponseMessage(System.Net.HttpStatusCode.OK));
        var soundCloud = new Core.Sources.SoundCloud.SoundCloudStreamResolver(rig.Client, rig.Services);
        using var controller = new PreviewController(_playback, _preview, _resolver, NullLogger<PreviewController>.Instance, [soundCloud], rig.Services);
        var copy = ResultNormalizer.Normalize(Core.Sources.SoundCloud.SoundCloudResults.Track(
            Core.Sources.SoundCloud.SoundCloudParser.Track(Sources.SoundCloudFixtures.Read("track-downloadable.json"))));
        await controller.StartAsync(copy);
        var guard = new PreviewStreamGuard(rig.Services);
        var segment = "https://playback.media-streaming.soundcloud.cloud/x/aac_160k/segment-1.m4s";
        Assert.That(guard.Allows(segment, redirect: false), Is.True);

        rig.Services.SetEnabled(OutboundProvider.SoundCloud, false);

        Assert.That(_preview.Calls.Last(), Is.EqualTo("End:True"), "the preview of a switched-off source stops");
        Assert.That(guard.Allows(segment, redirect: false), Is.False, "and the player sends no more request of its stream");
    }

    [Test]
    public void SwitchingAnotherSourceOff_LeavesThePreview()
    {
        var settings = new MemorySettings();
        var services = new ExternalServices(settings);
        using var controller = new PreviewController(_playback, _preview, _resolver, NullLogger<PreviewController>.Instance, null, services);

        services.SetEnabled(OutboundProvider.SoundCloud, false);

        Assert.That(_preview.Calls, Has.None.StartsWith("End"));
    }

    [Test]
    public async Task SwitchingBandcampOff_StopsABandcampPreviewAndNotForAnotherSource()
    {
        var services = new ExternalServices(new MemorySettings());
        using var controller = new PreviewController(_playback, _preview, _resolver, NullLogger<PreviewController>.Instance, null, services);
        var copy = Copy();
        await controller.StartAsync(copy with { Raw = copy.Raw with { Source = PocketMusic.Core.Sources.SourceIds.Bandcamp } });

        services.SetEnabled(OutboundProvider.YouTubeMusic, false);
        Assert.That(_preview.Calls, Has.None.StartsWith("End"), "a Bandcamp preview is not YouTube Music");

        services.SetEnabled(OutboundProvider.Bandcamp, false);
        Assert.That(_preview.Calls.Last(), Is.EqualTo("End:True"));
    }

    [TestCase("https://playback.media-streaming.soundcloud.cloud/x/playlist.m3u8", false, true, TestName = "The media server of SoundCloud: allowed")]
    [TestCase("https://cf-hls-media.sndcdn.com/media/0/1/x.m3u8", true, true, TestName = "A redirect to another media server of SoundCloud: allowed")]
    [TestCase("https://evil.example/segment.ts", true, false, TestName = "A redirect to a foreign host: refused")]
    [TestCase("http://playback.media-streaming.soundcloud.cloud/x/playlist.m3u8", false, false, TestName = "Plain HTTP: refused")]
    [TestCase("https://a-v2.sndcdn.com/assets/app.js", false, false, TestName = "The scripts of the site are not media: refused")]
    [TestCase("https://rr1---sn-x.googlevideo.com/videoplayback?x=1", false, true, TestName = "The media server of YouTube: allowed")]
    public void TheGuardOfThePlayer_ChecksEveryRequest(string address, bool redirect, bool allowed)
    {
        var guard = new PreviewStreamGuard(new ExternalServices(new MemorySettings()));

        Assert.That(guard.Allows(address, redirect), Is.EqualTo(allowed));
    }

    [Test]
    public async Task ACopyOnlyBySubscription_IsNotResolved()
    {
        await using var rig = await Sources.SoundCloudRig.CreateAsync();
        var resolver = new Core.Sources.SoundCloud.SoundCloudStreamResolver(rig.Client, rig.Services);
        var copy = ResultNormalizer.Normalize(Core.Sources.SoundCloud.SoundCloudResults.Track(
            Core.Sources.SoundCloud.SoundCloudParser.Track(Sources.SoundCloudFixtures.Read("track-snip.json"))));

        Assert.ThrowsAsync<Core.Sources.SoundCloud.SoundCloudException>(() => resolver.ResolveAsync(copy, CancellationToken.None));
        Assert.That(rig.Web.Requests, Is.Empty);
    }

    private sealed class FakeResolver : IPreviewStreamResolver
    {
        public TaskCompletionSource? Gate { get; set; }

        public Exception? Failure { get; set; }

        public bool IgnoreCancellation { get; set; }

        public int Resolved { get; private set; }

        public async Task<PreviewItem> ResolveAsync(NormalizedCopy copy, CancellationToken token)
        {
            Resolved++;
            if (Gate is { } gate)
                await gate.Task.WaitAsync(IgnoreCancellation ? CancellationToken.None : token);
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

        public PreviewItem? Last { get; private set; }

        public Task StartPreview(PreviewItem item)
        {
            Last = item;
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
