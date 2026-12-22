using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Networking;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources.YouTube;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Metadata;
using PocketMusic.Tests.Recommendations;
using PocketMusic.Tests.Settings;
using PocketMusic.Tests.Sources;

namespace PocketMusic.Tests.NetworkTracks;

/// <summary>
/// The addresses of the streams: when they are asked for, how long they hold and what the journal of sent requests tells.
/// </summary>
public sealed class NetworkStreamTests
{
    private const string First = "YouTubeMusic:first";
    private const string Second = "YouTubeMusic:second";
    private TasteRig _rig = null!;
    private FakeStreamCache _cache = null!;
    private Source _source = null!;
    private NetworkStreamResolver _streams = null!;
    private NetworkPlayback _playback = null!;

    [SetUp]
    public async Task SetUp()
    {
        _rig = await TasteRig.CreateAsync();
        await _rig.NetworkTrackAsync("Первая", "Чужой", id: "first");
        await _rig.NetworkTrackAsync("Вторая", "Другой", id: "second");
        _cache = new FakeStreamCache();
        _source = new Source(_rig);
        var tracks = new NetworkTrackStore(_rig.Library.Writer, _rig.Library.Time);
        _streams = new NetworkStreamResolver(_source, tracks, _rig.Network, _cache, () => false, _rig.Library.Time, NullLogger<NetworkStreamResolver>.Instance);
        _playback = new NetworkPlayback(_rig.Network, _streams, _cache, _cache, tracks, _rig.Library.Time, NullLogger<NetworkPlayback>.Instance);
    }

    [TearDown]
    public async Task TearDown()
    {
        _playback.Dispose();
        _streams.Dispose();
        await _rig.DisposeAsync();
    }

    [Test]
    public async Task TheAddressOfTheNextTrackIsAskedWhenTheCurrentOneStartsAndNotEarlier()
    {
        // The queue holds First two places ahead: nobody asks about it.
        _playback.Follow(null, null);
        await _playback.Pending;
        Assert.That(_source.Asked, Is.Empty);

        _playback.Follow(null, First);
        _playback.Follow(null, First);
        await _playback.Pending;
        Assert.That(_source.Asked, Is.EqualTo(new[] { First }));

        // Its turn has come: the address is known, and now the one after it is asked about.
        _playback.Follow(First, Second);
        await _playback.Pending;
        Assert.That((await _streams.GetAsync(First)).Url, Does.Contain("id=first"));
        Assert.That(_source.Asked, Is.EqualTo(new[] { First, Second }));
        Assert.That(_cache.Held, Is.EqualTo(new[] { First, Second }));
    }

    [Test]
    public async Task ATouchAsksForTheAddressAheadAsTheOwnerAndThePressFindsIt()
    {
        _source.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        _playback.Intend(First);
        var pressed = _streams.GetAsync(First);
        _source.Gate.SetResult();
        await _playback.Intended;
        var stream = await pressed;

        Assert.That(_source.Asked, Is.EqualTo(new[] { First }), "the touch and the press ask once");
        Assert.That(_source.Interactive, Is.EqualTo(new[] { true }), "the owner waits for it");
        Assert.That(stream.Url, Does.Contain("id=first"));
    }

    [Test]
    public async Task TheNextTrackOfTheQueueIsAskedForInTheBackground()
    {
        _playback.Follow(null, First);
        await _playback.Pending;
        await _streams.GetAsync(Second);

        Assert.That(_source.Interactive, Is.EqualTo(new[] { false, true }), "the next track waits; the one the player asks for does not");
        Assert.That(_source.ForStock, Is.EqualTo(new[] { false, false }));
    }

    [Test]
    public async Task APressOnATrackTheStockAsksForAsksAgainAsTheOwner()
    {
        _source.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ahead = _streams.FindAheadAsync(First, TimeSpan.FromMinutes(2), CancellationToken.None);
        for (var i = 0; i < 200 && _source.Asked.Count == 0; i++)
            await Task.Delay(5);

        var pressed = _streams.GetAsync(First);

        Assert.That(_source.Stopped.Task.Wait(1000), Is.True, "the background request gave way");
        _source.Gate.SetResult();
        var stream = await pressed;
        Assert.That(await ahead, Is.True, "the stock gets the address of the press");
        Assert.That(_source.Interactive, Is.EqualTo(new[] { false, true }), "the press does not wait behind the background request");
        Assert.That(_source.ForStock, Is.EqualTo(new[] { true, false }));
        Assert.That(stream.Url, Does.Contain("n=2"));
    }

    [Test]
    public async Task OnlyTheStockOfTheScheduleTakesTheExtractorOfTheOwnerAndOnlyWithMinutesItWaitsForASlowV8()
    {
        await _streams.FindAheadAsync(First, TimeSpan.FromMinutes(2), CancellationToken.None);
        await _streams.AheadAsync(Second, refused: null, TimeSpan.FromSeconds(30), CancellationToken.None);
        using (PocketMusic.Core.Background.OwnerRun.Begin())
            await _streams.AheadAsync(First, (await _streams.GetAsync(First)).Url, TimeSpan.FromMinutes(2), CancellationToken.None);

        Assert.That(_source.ForStock, Is.EqualTo(new[] { true, true, false }), "a run the owner started goes on beside the open app");
        Assert.That(_source.Patient, Is.EqualTo(new[] { true, false, true }), "an address renewed while the bytes come has the time of the player");
    }

    [Test]
    public async Task APressOnTheNextTrackGoesOnWithTheRequestForItsAddressInsteadOfBeginningAnew()
    {
        _source.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _playback.Follow(null, First);
        Assert.That(() => _source.Asked.Count, Is.EqualTo(1).After(2000, 10));
        _rig.Library.Time.Advance(TimeSpan.FromSeconds(30));

        var pressed = _streams.GetAsync(First);
        // Past the time of the request of the player: it has the time of a request of the owner from the press on.
        _rig.Library.Time.Advance(TimeSpan.FromSeconds(20));
        _source.Gate.SetResult();
        var stream = await pressed;
        await _playback.Pending;

        Assert.That(_source.Stopped.Task.IsCompleted, Is.False, "what yt-dlp has done is not thrown away");
        Assert.That((_source.Asked.Count, _source.Interactive), Is.EqualTo((1, new[] { false })));
        Assert.That(stream.Url, Does.Contain("n=1"));
    }

    [TestCase("probe")]
    [TestCase("queue")]
    public async Task APressOnTheNextTrackThatTheExtractorHasNotTakenYetAsksAgainAsTheOwner(string where)
    {
        // The direct request hangs, or the request waits for the extractor.
        if (where == "probe")
            _source.Probe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        else
            _source.Queue = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _playback.Follow(null, First);
        Assert.That(() => _source.Asked.Count, Is.EqualTo(1).After(2000, 10));

        var pressed = _streams.GetAsync(First);

        Assert.That(_source.Stopped.Task.Wait(1000), Is.True, "the request gave way");
        Assert.That(() => _source.Asked.Count, Is.EqualTo(2).After(2000, 10));
        // The direct request of the owner gives up after three seconds, and yt-dlp finds the address.
        if (where == "probe")
            _rig.Library.Time.Advance(YouTubeStreamResolver.FastPatience);
        var stream = await pressed.WaitAsync(TimeSpan.FromSeconds(5));
        await _playback.Pending;

        Assert.That(_source.Interactive, Is.EqualTo(new[] { false, true }));
        Assert.That(stream.Url, Does.Contain("n=2"));
    }

    [Test]
    public async Task APressLongAfterAMenuAskedForTheAddressHasTheWholeTimeOfThePlayer()
    {
        _source.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _playback.Intend(First);
        Assert.That(() => _source.Asked.Count, Is.EqualTo(1).After(2000, 10));
        _rig.Library.Time.Advance(TimeSpan.FromSeconds(35));

        var pressed = _streams.GetAsync(First);
        // Past the forty seconds of the request of the menu, within the thirty of the player.
        _rig.Library.Time.Advance(TimeSpan.FromSeconds(25));
        await Task.Delay(50);
        Assert.That(pressed.IsCompleted, Is.False, "the request goes on");
        _source.Gate.SetResult();
        var stream = await pressed;

        Assert.That((_source.Asked.Count, _source.Stopped.Task.IsCompleted), Is.EqualTo((1, false)));
        Assert.That(stream.Url, Does.Contain("n=1"));
    }

    [Test]
    public async Task TheStockStopsWaitingAtItsEndAndLeavesTheRequestOfThePlayerAlone()
    {
        _source.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pressed = _streams.GetAsync(First);
        Assert.That(() => _source.Asked.Count, Is.EqualTo(1).After(2000, 10));
        using var end = new CancellationTokenSource();

        var stock = _streams.FindAheadAsync(First, TimeSpan.FromMinutes(2), end.Token);
        await end.CancelAsync();

        Assert.That(async () => await stock.WaitAsync(TimeSpan.FromSeconds(1)), Throws.InstanceOf<OperationCanceledException>(), "at once");
        await Task.Delay(50);
        Assert.That(_source.Stopped.Task.IsCompleted, Is.False, "the player's request goes on");
        _source.Gate.SetResult();
        Assert.That((await pressed).Url, Does.Contain("n=1"));

        // A request the stock began itself ends with it.
        _source.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var again = new CancellationTokenSource();
        var own = _streams.FindAheadAsync(Second, TimeSpan.FromMinutes(2), again.Token);
        Assert.That(() => _source.Asked.Count, Is.EqualTo(2).After(2000, 10));
        await again.CancelAsync();
        Assert.That(async () => await own.WaitAsync(TimeSpan.FromSeconds(1)), Throws.InstanceOf<OperationCanceledException>());
        Assert.That(_source.Stopped.Task.Wait(1000), Is.True);
    }

    [Test]
    public async Task AnAddressOfTheNextTrackThatOnlyTakesTooLongLeavesItInTheQueue()
    {
        _source.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lost = new List<string>();
        _playback.Unavailable += lost.Add;
        _playback.Follow(null, First);
        Assert.That(() => _source.Asked.Count, Is.EqualTo(1).After(2000, 10));

        _rig.Library.Time.Advance(NetworkStreamResolver.Ahead + TimeSpan.FromMilliseconds(1));
        await _playback.Pending;

        Assert.That(_source.Stopped.Task.IsCompleted, Is.True, "the request ended");
        Assert.That((lost.Count, _playback.CanPlay(First)), Is.EqualTo((0, true)), "the player asks again in its turn");
    }

    [Test]
    public async Task NoTouchAsksWithoutTheNetworkTheSettingAllows()
    {
        _rig.Network.Set(NetworkTrackRefusal.NoNetwork);

        _playback.Intend(First);
        await _playback.Intended;

        Assert.That(_source.Asked, Is.Empty);
    }

    [Test]
    public async Task TheStartOfATrackIsMeasuredByStagesWithTheWayItsAddressWasFound()
    {
        using var log = new PocketMusic.Tests.Library.TestLog();
        var timeline = new NetworkStartTimeline(_rig.Library.Time, log.For<NetworkStartTimeline>());
        var tracks = new NetworkTrackStore(_rig.Library.Writer, _rig.Library.Time);
        using var streams = new NetworkStreamResolver(_source, tracks, _rig.Network, _cache, () => false, _rig.Library.Time,
            NullLogger<NetworkStreamResolver>.Instance, timeline);
        using var playback = new NetworkPlayback(_rig.Network, streams, _cache, _cache, tracks, _rig.Library.Time, NullLogger<NetworkPlayback>.Instance, timeline);
        _source.Origin = "fast";

        playback.Starting(First, TimeSpan.Zero);
        _rig.Library.Time.Advance(TimeSpan.FromMilliseconds(300));
        await streams.GetAsync(First);
        _rig.Library.Time.Advance(TimeSpan.FromMilliseconds(700));
        playback.Sounding(First);
        // Again: the address is known now.
        playback.Starting(Second, TimeSpan.Zero);
        playback.Starting(First, TimeSpan.Zero);
        await streams.GetAsync(First);
        playback.Failed(First);

        Assert.That(log.WithCode(NetworkStartTimeline.Code).Select(e => e.Message), Is.EqualTo(new[]
        {
            "PLAY-NET-START source=fast outcome=sound ask=300 queue=- launch=- extract=0 bytes=- sound=700 total=1000",
            "PLAY-NET-START source=cache outcome=left ask=- queue=- launch=- extract=- bytes=- sound=- total=0",
            "PLAY-NET-START source=known outcome=failed ask=0 queue=- launch=- extract=0 bytes=- sound=- total=0",
        }));
    }

    [Test]
    public async Task AnExpiredAddressIsFoundAgain()
    {
        var first = await _streams.GetAsync(First);
        _rig.Library.Time.Advance(TimeSpan.FromHours(5));
        Assert.That(await _streams.GetAsync(First), Is.SameAs(first));

        _rig.Library.Time.Advance(TimeSpan.FromHours(3));
        var again = await _streams.GetAsync(First);

        Assert.That(again.Url, Is.Not.EqualTo(first.Url));
        Assert.That(again.ExpiresAt, Is.GreaterThan(_rig.Now));
        Assert.That(_source.Asked, Has.Count.EqualTo(2));
    }

    [Test]
    public async Task AnAddressTheSourceRefusesIsFoundAgainOnce()
    {
        var first = await _streams.GetAsync(First);
        var renewed = await _streams.RenewAsync(First, first.Url);

        Assert.That(renewed.Url, Is.Not.EqualTo(first.Url));
        Assert.That(await _streams.RenewAsync(First, first.Url), Is.SameAs(renewed), "the second player that was refused takes the new one");
        Assert.That(_source.Asked, Has.Count.EqualTo(2));
    }

    [Test]
    public async Task TwoThatWaitForATrackAskOnceAndNoOneWaitsLongerThanThirtySeconds()
    {
        _source.Gate = new TaskCompletionSource();
        var (one, two) = (_streams.GetAsync(First), _streams.GetAsync(First));
        await Task.Delay(50);

        // yt-dlp takes ten to twenty seconds on a phone for an address.
        _rig.Library.Time.Advance(TimeSpan.FromSeconds(20));
        await Task.Delay(50);
        Assert.That((one.IsCompleted, two.IsCompleted), Is.EqualTo((false, false)));
        _rig.Library.Time.Advance(NetworkStreamResolver.FirstPatience - TimeSpan.FromSeconds(20) + TimeSpan.FromMilliseconds(1));

        Assert.That(async () => await one, Throws.TypeOf<NetworkStreamException>());
        Assert.That(async () => await two, Throws.TypeOf<NetworkStreamException>());
        _source.Gate.SetResult();
        Assert.That(_source.Asked, Has.Count.EqualTo(1));
    }

    [TestCase(NetworkTrackRefusal.Off)]
    [TestCase(NetworkTrackRefusal.NoNetwork)]
    public async Task AForbiddenStreamEndsTheRequestUnderWayAndWhatIsBeingReceived(NetworkTrackRefusal refusal)
    {
        _source.Gate = new TaskCompletionSource();
        var lost = new List<string>();
        _playback.Unavailable += lost.Add;
        _playback.Follow(null, First);
        Assert.That(() => _source.Asked.Count, Is.EqualTo(1).After(2000, 10));
        // The request of the next track becomes the owner's one.
        var waiting = _streams.GetAsync(First);

        _rig.Network.Set(refusal);

        Assert.That(async () => await waiting.WaitAsync(TimeSpan.FromSeconds(1)), Throws.TypeOf<NetworkStreamException>(), "within a second");
        Assert.That(_source.Stopped.Task.Wait(1000), Is.True, "the extractor was told to stop");
        await _playback.Pending;
        Assert.That((_streams.Known, _cache.Stopped, lost.Count), Is.EqualTo((0, 1, 0)), "nobody is to blame");

        _source.Gate = null;
        _rig.Network.Set(NetworkTrackRefusal.None);
        Assert.That(_playback.CanPlay(First), Is.True);
        _playback.Follow(null, First);
        await _playback.Pending;
        Assert.That(_streams.Known, Is.EqualTo(1), "it is asked for again");
    }

    [Test]
    public async Task AFailureFromBeforeTheNetworkCameBackBlocksNothing()
    {
        // The source notices neither the loss nor the stop; its failure comes when there is a network again.
        _source.Gate = new TaskCompletionSource();
        _source.Deaf = true;
        _source.Fails = true;
        var lost = new List<string>();
        _playback.Unavailable += lost.Add;
        _playback.Follow(null, First);
        var old = _playback.Pending;
        Assert.That(() => _source.Asked.Count, Is.EqualTo(1).After(2000, 10));

        _rig.Network.Set(NetworkTrackRefusal.NoNetwork);
        _rig.Network.Set(NetworkTrackRefusal.None);
        _source.Gate.SetResult();
        await old;

        Assert.That((lost.Count, _playback.CanPlay(First)), Is.EqualTo((0, true)));
    }

    [Test]
    public async Task AnAddressLeavesTheMemoryWhenItEndsAndAnEndedOneIsNotTaken()
    {
        await _streams.GetAsync(First);
        await _streams.GetAsync(Second);
        Assert.That(_streams.Known, Is.EqualTo(2));
        _rig.Library.Time.Advance(TimeSpan.FromHours(6) + TimeSpan.FromSeconds(1));
        Assert.That(_streams.Known, Is.Zero, "nobody asked for it again");

        _source.Life = TimeSpan.FromSeconds(-1);
        Assert.That(async () => await _streams.GetAsync(First), Throws.TypeOf<NetworkStreamException>());
        Assert.That(_streams.Known, Is.Zero);
    }

    [Test]
    public void ASilentStreamHasThirtySecondsBeforeItsFirstBytesAndTenAfterThemForEverythingAndOneOtherAddress()
    {
        var time = _rig.Library.Time;
        var stall = new NetworkStreamStall(time);
        Assert.That(stall.Stalled(), Is.EqualTo(TimeSpan.FromSeconds(30)), "its first address may have to be found");
        time.Advance(TimeSpan.FromSeconds(28));
        Assert.That((stall.Stalled(), stall.Renew(), stall.Renew()), Is.EqualTo((TimeSpan.FromSeconds(2), true, false)), "a second request has what the first one left");
        time.Advance(TimeSpan.FromSeconds(2));
        Assert.That(stall.Stalled(), Is.EqualTo(TimeSpan.Zero));

        stall.GoesOn();
        Assert.That((stall.Stalled(TimeSpan.FromSeconds(5)), stall.Renew()), Is.EqualTo((TimeSpan.FromSeconds(5), true)), "once bytes came: ten seconds, and a read that hung for five counts with them");
        time.Advance(TimeSpan.FromSeconds(5));
        Assert.That(stall.Stalled(), Is.EqualTo(TimeSpan.Zero));

        // A beginning that sounds from the cache, then a part that is not here: the stream has begun.
        var cached = new NetworkStreamStall(time);
        cached.Began();
        Assert.That((cached.Stalled(), cached.Renew(), cached.Renew()), Is.EqualTo((TimeSpan.FromSeconds(10), true, false)), "its address was not asked for yet: once");
    }

    [Test]
    public async Task ASourceWithoutAStreamMakesTheNextTrackUnavailableBeforeItsTurn()
    {
        _source.Fails = true;
        var lost = new List<string>();
        _playback.Unavailable += lost.Add;

        _playback.Follow(null, First);
        await _playback.Pending;

        Assert.That(lost, Is.EqualTo(new[] { First }));
        Assert.That((_playback.CanPlay(First), _playback.CanPlay(Second)), Is.EqualTo((false, true)));
    }

    [Test]
    public async Task ATrackThatBrokeTwiceInADayLeavesTheRadioUntilTheNextOne()
    {
        var store = new NetworkTrackStore(_rig.Library.Writer, _rig.Library.Time);
        async Task<int> OfferedAsync()
        {
            await _rig.Settings.SetAsync(Core.Recommendations.Control.RecommendationSettings.Novelty, 100);
            return (await _rig.AskAsync(10)).Tracks.Count(t => t.Track.Network);
        }

        await store.FailedAsync(First);
        Assert.That(await OfferedAsync(), Is.EqualTo(2));
        await store.FailedAsync(First);
        Assert.That(await OfferedAsync(), Is.EqualTo(1));

        _rig.Library.Time.Advance(TimeSpan.FromDays(1));
        Assert.That(await OfferedAsync(), Is.EqualTo(2));
    }

    [Test]
    public async Task ATrackInTheCacheNeedsNoAddressAndPlaysWithoutANetwork()
    {
        _cache.Tracks[First] = (new byte[100], 100);

        _playback.Follow(null, First);
        _playback.Prefetch(First, 200_000, 15_000);
        await _playback.Pending;
        Assert.That((_source.Asked.Count, _cache.Started.Count, _playback.CanPlay(First)), Is.EqualTo((0, 0, true)));

        _rig.Network.Set(NetworkTrackRefusal.NoNetwork);
        Assert.That((_playback.CanPlay(First), _playback.CanPlay(Second)), Is.EqualTo((true, false)), "the row of the other one is grey: «Нужна сеть»");
        _rig.Network.Set(NetworkTrackRefusal.Off);
        Assert.That(_playback.CanPlay(First), Is.False, "«Выключено» means also what is here");
    }

    [Test]
    public void TheBeginningOfTheNextTrackIsReceivedOnceAndASmallGapAtTheEnd()
    {
        _cache.Tracks[First] = (new byte[95], 100);
        _cache.Tracks[Second] = (new byte[10], 4_000_000);

        _playback.Prefetch(Second, 200_000, 15_000);
        _playback.Prefetch(Second, 200_000, 15_000);
        _playback.Complete(First);
        _playback.Complete(Second);

        Assert.That(_cache.Started, Is.EqualTo(new[] { (Second, 300_001L), (First, 100L) }), "a track of which most is missing is not received whole");
        Assert.That(_playback.BufferedMs(First, 100_000), Is.EqualTo(95_000));
    }

    [Test]
    public async Task BytesOfAnotherFormatDoNotFollowTheReceivedOnes()
    {
        await _streams.GetAsync(First);
        _cache.Tracks[First] = (new byte[10], 100);
        _source.Format = "140";
        _rig.Library.Time.Advance(TimeSpan.FromHours(8));
        _streams.Current = First;

        Assert.That(async () => await _streams.GetAsync(First), Throws.TypeOf<NetworkStreamException>(), "the track that plays cannot change its format");
        Assert.That(_source.Selectors[^1], Does.StartWith("251/"), "the format of the received bytes is asked for first");

        _streams.Current = null;
        await _streams.GetAsync(First);
        Assert.That(_cache.Removed, Is.EqualTo(new[] { First }));
    }

    [Test]
    public async Task TheJournalHasOneLineForATrackWithItsIdAndNothingElse()
    {
        var web = new FakeWeb(_rig.Library.Time);
        web.Route(u => u.Host.EndsWith(".googlevideo.com", StringComparison.Ordinal), _ => new HttpResponseMessage(HttpStatusCode.PartialContent));
        var journal = new OutboundJournal(_rig.Library.Writer, _rig.Library.Time);
        var http = new OutboundHttpClientFactory(new OutboundBoundary(journal, _rig.Services, () => true, NullLogger<OutboundBoundary>.Instance));
        var runtime = new ScriptedRuntime();
        runtime.Lines.Add("{\"url\":\"https://rr1---sn-a.googlevideo.com/videoplayback?id=1&itag=251&expire=" + _rig.Now.AddHours(6).ToUnixTimeSeconds() + "\",\"http_headers\":{\"User-Agent\":\"Mozilla\"}}");
        var directories = new AppDirectories(Path.Combine(_rig.Library.Root, "app-files"), Path.Combine(_rig.Library.Root, "app-nobackup"));
        var streams = new NetworkStreamResolver(new YouTubeStreamResolver(runtime, directories, http, _ => web), new NetworkTrackStore(_rig.Library.Writer, _rig.Library.Time), _rig.Network, _cache,
            () => false, _rig.Library.Time, NullLogger<NetworkStreamResolver>.Instance);

        var stream = await streams.GetAsync(First);
        await streams.RenewAsync(First, stream.Url);

        var line = (await journal.ReadAsync()).Single();
        Assert.That((line.Operation, line.Provider, line.Detail), Is.EqualTo(((OutboundOperation?)OutboundOperation.NetworkTrackStream, (OutboundProvider?)OutboundProvider.YouTubeMusic, "first")));
        Assert.That(ViewModels.OutboundLogViewModel.Format(line, default).Detail, Is.EqualTo("YouTube Music · first · 00:00 · успешно"));
        Assert.That(runtime.Calls, Is.All.Matches<(OutboundOperation? Operation, OutboundProvider Provider, IReadOnlyList<string> Args)>(c =>
            c.Operation == OutboundOperation.NetworkTrackStream && c.Args[^1] == "https://music.youtube.com/watch?v=first" && c.Args.Contains(Core.Acquisition.AudioProfile.Selector)));
        var sent = string.Join(' ', runtime.Calls.SelectMany(c => c.Args).Concat(web.Requests.Select(r => r.Uri.AbsoluteUri)));
        Assert.That(sent, Does.Not.Contain("Первая").And.Not.Contain("Чужой"));
    }

    [Test]
    public void OnlyTheMediaServersOfTheSourceMayAnswerAndOnlyWhileStreamsAreAllowed()
    {
        var guard = new NetworkStreamGuard(_rig.Network);
        Assert.That(guard.Allows("https://rr1---sn-a.googlevideo.com/videoplayback"), Is.True);
        Assert.That(new[] { "http://rr1.googlevideo.com/a", "https://evil.example/a", "https://t4.bcbits.com/stream/a", null }.Select(guard.Allows), Is.All.False);

        _rig.Network.Set(NetworkTrackRefusal.NoNetwork);
        Assert.That(guard.Allows("https://rr1---sn-a.googlevideo.com/videoplayback"), Is.False, "«Только Wi-Fi» in a mobile network: the rest of the track is not received");
    }

    [Test]
    public async Task TheSettingTheSwitchOfTheSourceAndTheTransportDecide()
    {
        var settings = new TestSettingsStore();
        var network = new FakeNetwork { IsUnmetered = false };
        var services = new ExternalServices(new MemorySettings());
        using var access = new NetworkTrackAccess(settings, services, network);
        var changes = 0;
        access.Changed += () => changes++;
        Assert.That(access.Refusal, Is.EqualTo(NetworkTrackRefusal.None), "«Wi-Fi и мобильные» is the beginning");

        await settings.SetAsync(NetworkTrackSettings.Mode, NetworkTrackMode.WifiOnly);
        Assert.That(access.Refusal, Is.EqualTo(NetworkTrackRefusal.NoNetwork));
        network.IsUnmetered = true;
        network.Raise();
        Assert.That(access.Refusal, Is.EqualTo(NetworkTrackRefusal.None));
        await settings.SetAsync(NetworkTrackSettings.Mode, NetworkTrackMode.Off);
        Assert.That((access.Refusal, services.IsOperationEnabled(OutboundOperation.NetworkTrackStream)), Is.EqualTo((NetworkTrackRefusal.Off, false)));
        await settings.SetAsync(NetworkTrackSettings.Mode, NetworkTrackMode.WifiAndMobile);
        services.SetEnabled(OutboundProvider.YouTubeMusic, false);
        Assert.That(access.Refusal, Is.EqualTo(NetworkTrackRefusal.Off));
        services.SetEnabled(OutboundProvider.YouTubeMusic, true);
        network.IsConnected = false;
        network.Raise();
        Assert.That(access.Refusal, Is.EqualTo(NetworkTrackRefusal.NoNetwork));
        Assert.That(changes, Is.EqualTo(7));
    }

    private sealed class Source(TasteRig rig) : INetworkStreamSource
    {
        internal List<string> Asked { get; } = [];

        internal List<string> Selectors { get; } = [];

        internal List<bool> Interactive { get; } = [];

        internal List<bool> ForStock { get; } = [];

        internal List<bool> Patient { get; } = [];

        internal string? Origin { get; set; }

        internal TaskCompletionSource? Gate { get; set; }

        /// <summary>
        /// The direct request before yt-dlp: it ends by its own time when nothing completes it.
        /// </summary>
        internal TaskCompletionSource? Probe { get; set; }

        /// <summary>
        /// The turn of the extractor a request without a press waits for.
        /// </summary>
        internal TaskCompletionSource? Queue { get; set; }

        internal bool Fails { get; set; }

        internal string Format { get; set; } = "251";

        internal TimeSpan Life { get; set; } = TimeSpan.FromHours(6);

        /// <summary>
        /// Whether the source goes on although it was told to stop.
        /// </summary>
        internal bool Deaf { get; set; }

        internal TaskCompletionSource Stopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<PreviewItem> ResolveAsync(NormalizedCopy copy, OutboundIntent intent, string selector, CancellationToken token, string? known = null)
        {
            if (Probe is null && Queue is null)
            {
                intent.Launched?.Invoke();
            }

            Asked.Add(copy.Ref);
            Selectors.Add(selector);
            Interactive.Add(intent.Interactive);
            ForStock.Add(intent.ForStock);
            Patient.Add(intent.Patient);
            // Kept for the whole test: an ending that runs on before this callback would take it away with the registration.
            token.Register(() => Stopped.TrySetResult());
            if (Probe is { } probe)
            {
                // The direct request has a few seconds when the owner waits, and long without a press.
                try
                {
                    await probe.Task.WaitAsync(intent.Interactive ? YouTubeStreamResolver.FastPatience : TimeSpan.FromSeconds(20), rig.Library.Time, token);
                }
                catch (TimeoutException)
                {
                }
            }

            // A request without a press waits for the extractor behind those of the owner.
            if (Queue is { } queue && !intent.Interactive)
            {
                await queue.Task.WaitAsync(token);
            }

            if (Probe is not null || Queue is not null)
            {
                intent.Launched?.Invoke();
            }

            if (Gate is { } gate)
            {
                await gate.Task.WaitAsync(Deaf ? CancellationToken.None : token);
            }

            return Fails ? throw new InvalidOperationException("gone") : new PreviewItem(copy.Ref,
                $"https://rr1.googlevideo.com/videoplayback?id={copy.Raw.Id}&n={Asked.Count}&itag={Format}&expire={(rig.Now + Life).ToUnixTimeSeconds()}",
                new Dictionary<string, string>(), copy.Title, null, null) { Origin = Origin };
        }
    }
}
