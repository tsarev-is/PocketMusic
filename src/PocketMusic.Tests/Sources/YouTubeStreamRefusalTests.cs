using System.Collections.Concurrent;
using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Extractor;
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
/// An address yt-dlp has just given out: YouTube refuses an address of its TV client for a few seconds, up to when its format becomes
/// available, so a refusal is asked again until then, and for a few seconds when the format does not tell. The checks are tentative in the
/// journal. An address from an extraction V8 solved that stays refused is extracted once more with QuickJS and charged to V8; one that
/// answers counts for V8.
/// </summary>
public sealed class YouTubeStreamRefusalTests
{
    private const string First = "https://rr1---sn-a.googlevideo.com/videoplayback?id=1";
    private const string Second = "https://rr1---sn-a.googlevideo.com/videoplayback?id=2";

    private TempLibrary _library = null!;
    private OutboundBoundary _boundary = null!;
    private OutboundJournal _journal = null!;
    private FakeWeb _web = null!;
    private ScriptedRuntime _runtime = null!;
    private SteppingTime _time = null!;
    private YouTubeStreamResolver _resolver = null!;

    private static NormalizedCopy Copy() =>
        ResultNormalizer.Normalize(new RawResult(RawKind.Track, "YouTubeMusic", "5qZQEq_C3vc", "Numb", ["Linkin Park"], null, 187_000, 1.0));

    private static Func<Uri, bool> MediaServers => u => u.Host.EndsWith(".googlevideo.com", StringComparison.Ordinal);

    [SetUp]
    public async Task SetUp()
    {
        _library = await TempLibrary.CreateAsync();
        _journal = new OutboundJournal(_library.Writer, _library.Time);
        _boundary = new OutboundBoundary(_journal, new ExternalServices(new MemorySettings()), () => true, NullLogger<OutboundBoundary>.Instance);
        _web = new FakeWeb(_library.Time);
        _runtime = new ScriptedRuntime();
        _runtime.Lines.Add(Line(First));
        _time = new SteppingTime();
        var directories = new AppDirectories(Path.Combine(_library.Root, "app-files"), Path.Combine(_library.Root, "app-nobackup"));
        _resolver = new YouTubeStreamResolver(_runtime, directories, new OutboundHttpClientFactory(_boundary), _ => _web, clock: _time);
    }

    [TearDown]
    public async Task TearDown()
    {
        _web.Dispose();
        await _library.DisposeAsync();
    }

    [Test]
    public async Task AFreshAddressRefusedForAMomentIsAskedAgainUntilItAnswers()
    {
        var asked = 0;
        _web.Route(MediaServers, _ => new HttpResponseMessage(++asked <= 2 ? HttpStatusCode.Forbidden : HttpStatusCode.PartialContent));

        var item = await _resolver.ResolveAsync(Copy(), CancellationToken.None);

        Assert.That(item.StreamUrl, Is.EqualTo(First));
        Assert.That(_runtime.Calls, Has.Count.EqualTo(1), "the same address, no new extraction");
        Assert.That(_web.Requests.Select(r => r.Uri.AbsoluteUri), Is.EqualTo(Enumerable.Repeat(First, 3)));
        Assert.That(_time.Delays, Is.EqualTo(new[] { YouTubeStreamResolver.RefusalStep, YouTubeStreamResolver.RefusalStep }));
    }

    // The checks before the answer are tentative: a preview that plays is not left failed in the journal.
    [Test]
    public async Task ARefusalThatEndsInAnAnswerLeavesTheLineOfTheJournalASuccess()
    {
        var asked = 0;
        _web.Route(MediaServers, _ => new HttpResponseMessage(++asked == 1 ? HttpStatusCode.Forbidden : HttpStatusCode.PartialContent));

        await _resolver.ResolveAsync(Copy(), CancellationToken.None);

        Assert.That(await MediaLine(), Is.EqualTo(new[] { true }));
    }

    [Test]
    public async Task AnAddressRefusedLongerThanAFreshOneCountsAsRefused()
    {
        _web.Route(MediaServers, _ => new HttpResponseMessage(HttpStatusCode.Forbidden));

        var refused = Assert.ThrowsAsync<HttpRequestException>(() => _resolver.ResolveAsync(Copy(), CancellationToken.None));

        Assert.That(refused!.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That(_time.Elapsed, Is.LessThanOrEqualTo(YouTubeStreamResolver.FreshRefusal));
        Assert.That(_web.Requests, Has.Count.GreaterThan(2));
        Assert.That(_runtime.Calls, Has.Count.EqualTo(1), "QuickJS solved this extraction already: nothing to try again");
        Assert.That(await MediaLine(), Is.EqualTo(new[] { false }));
    }

    // The extraction itself succeeded on the line of the media servers; an address given up still fails the line.
    [Test]
    public async Task AnAddressGivenUpFailsTheLineOfTheJournalThoughTheExtractionSucceededOnIt()
    {
        var intent = OutboundIntent.StartedPreview();
        _web.Route(MediaServers, r => new HttpResponseMessage(r.RequestUri!.Query == "?id=0" ? HttpStatusCode.OK : HttpStatusCode.Forbidden));
        using (var client = new OutboundHttpClientFactory(_boundary).CreateClient(_ => _web))
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://rr1---sn-a.googlevideo.com/videoplayback?id=0");
            request.Options.Set(OutboundHttpClientFactory.Operation, intent);
            using var answer = await client.SendAsync(request);
        }

        Assert.That(await MediaLine(), Is.EqualTo(new[] { true }));

        Assert.ThrowsAsync<HttpRequestException>(() => _resolver.ResolveAsync(Copy(), intent, YouTubeStreamResolver.FormatSelector, CancellationToken.None));

        Assert.That(await MediaLine(), Is.EqualTo(new[] { false }));
    }

    // Each refusal took three seconds to come: the wait counts them, and the last check gets no more than the time left of it.
    [Test]
    public void SlowRefusalsCountInTheWaitAndALaterCheckIsGivenOnlyTheTimeLeft()
    {
        _web.Route(MediaServers, _ =>
        {
            _time.Advance(TimeSpan.FromSeconds(3));
            return new HttpResponseMessage(HttpStatusCode.Forbidden);
        });

        var refused = Assert.ThrowsAsync<HttpRequestException>(() => _resolver.ResolveAsync(Copy(), CancellationToken.None));

        Assert.That(refused!.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That(_web.Requests, Has.Count.EqualTo(2), "at 0 s and, after one step, at 4 s with the last second of the wait");
        Assert.That(_time.Patience, Is.EqualTo(new[] { YouTubeStreamResolver.CheckPatience, TimeSpan.FromSeconds(1) }));
        Assert.That(_time.Elapsed, Is.EqualTo(TimeSpan.FromSeconds(7)), "not the 23 s of five steps and six slow refusals");
    }

    // An advertisement of eight seconds: yt-dlp tells when the format becomes available, and the refusals are expected until then.
    [Test]
    public async Task AnAddressIsAskedAgainUntilItsFormatBecomesAvailable()
    {
        _runtime.Lines[0] = Line(First, SteppingTime.Start.AddSeconds(8));
        _web.Route(MediaServers, _ => new HttpResponseMessage(_time.Elapsed < TimeSpan.FromSeconds(7) ? HttpStatusCode.Forbidden : HttpStatusCode.PartialContent));

        var item = await _resolver.ResolveAsync(Copy(), CancellationToken.None);

        Assert.That(item.StreamUrl, Is.EqualTo(First));
        Assert.That(_time.Elapsed, Is.EqualTo(TimeSpan.FromSeconds(7)), "past the five seconds of an address whose format does not tell");
        Assert.That(_runtime.Calls, Has.Count.EqualTo(1));
    }

    [Test]
    public void AFormatAvailableTooLateCountsAsRefusedAfterTheLongestWait()
    {
        _runtime.Lines[0] = Line(First, SteppingTime.Start.AddMinutes(5));
        _web.Route(MediaServers, _ => new HttpResponseMessage(HttpStatusCode.Forbidden));

        Assert.ThrowsAsync<HttpRequestException>(() => _resolver.ResolveAsync(Copy(), CancellationToken.None));

        Assert.That(_time.Elapsed, Is.GreaterThanOrEqualTo(YouTubeStreamResolver.LongestAvailability - YouTubeStreamResolver.RefusalStep));
        Assert.That(_time.Elapsed, Is.LessThanOrEqualTo(YouTubeStreamResolver.LongestAvailability));
    }

    [Test]
    public void TheWaitForAFreshAddressEndsWithTheCaller()
    {
        using var stop = new CancellationTokenSource();
        _runtime.Lines[0] = Line(First, SteppingTime.Start.AddSeconds(20));
        _web.Route(MediaServers, _ =>
        {
            if (_web.Requests.Count == 2)
                stop.Cancel();
            return new HttpResponseMessage(HttpStatusCode.Forbidden);
        });

        Assert.That(() => _resolver.ResolveAsync(Copy(), stop.Token), Throws.InstanceOf<OperationCanceledException>());
        Assert.That(_web.Requests, Has.Count.EqualTo(2));
    }

    [Test]
    public async Task AnAddressFromAV8AnswerThatStaysRefusedIsExtractedOnceMoreWithQuickJSWithoutTheCacheAndChargedToV8()
    {
        var (accepted, rejected) = (0, 0);
        var withoutV8 = new List<bool>();
        _runtime.Starting = () =>
        {
            // As the resident extractor does: it honours the choice of the resolution and tells it that V8 solved the challenges.
            var solving = ChallengeSolving.Current!;
            withoutV8.Add(solving.WithoutV8);
            if (!solving.WithoutV8)
                solving.TookFromV8(() => accepted++, () => rejected++);
            _runtime.Lines[0] = Line(solving.WithoutV8 ? Second : First);
        };
        _web.Route(u => u.Query == "?id=1", _ => new HttpResponseMessage(HttpStatusCode.Forbidden));
        _web.Route(u => u.Query == "?id=2", _ => new HttpResponseMessage(HttpStatusCode.PartialContent));

        var item = await _resolver.ResolveAsync(Copy(), CancellationToken.None);

        Assert.That(item.StreamUrl, Is.EqualTo(Second));
        Assert.That(withoutV8, Is.EqualTo(new[] { false, true }));
        Assert.That((accepted, rejected), Is.EqualTo((0, 1)));
        Assert.That(_web.Requests.Count(r => r.Uri.AbsoluteUri == First), Is.GreaterThan(1), "the fresh address was asked again first");
        Assert.That(_runtime.Calls.Select(c => c.Args.Contains("--no-cache-dir")), Is.EqualTo(new[] { false, true }),
            "the second extraction uses nothing V8 left in the cache of yt-dlp");
        Assert.That(await MediaLine(), Is.EqualTo(new[] { true }));
    }

    // Nobody waits for the ready stock, and its V8 works with the little processor of an app in the background.
    [Test]
    public async Task OnlyARequestWithMinutesGivesV8MoreTime()
    {
        var given = new List<bool>();
        _runtime.Starting = () => given.Add(ChallengeSolving.Current!.Patient);
        _web.Route(MediaServers, _ => new HttpResponseMessage(HttpStatusCode.PartialContent));

        foreach (var patient in new[] { true, false })
        {
            var intent = OutboundIntent.NetworkTrack("YouTubeMusic:x", wifiOnly: false, Guid.NewGuid(), patient: patient);
            await _resolver.ResolveAsync(Copy(), intent, YouTubeStreamResolver.FormatSelector, CancellationToken.None);
        }

        Assert.That(given, Is.EqualTo(new[] { true, false }));
    }

    // The engine learns that V8 was right only from the address: an extraction it solved counts once the address answered.
    [Test]
    public async Task AnAddressFromAV8AnswerThatAnswersCountsForV8()
    {
        var (accepted, rejected) = (0, 0);
        _runtime.Starting = () => ChallengeSolving.Current!.TookFromV8(() => accepted++, () => rejected++);
        var asked = 0;
        _web.Route(MediaServers, _ => new HttpResponseMessage(++asked == 1 ? HttpStatusCode.Forbidden : HttpStatusCode.PartialContent));

        await _resolver.ResolveAsync(Copy(), CancellationToken.None);

        Assert.That((accepted, rejected), Is.EqualTo((1, 0)));
        Assert.That(_runtime.Calls, Has.Count.EqualTo(1));
    }

    [Test]
    public void AnAddressFromQuickJSThatStaysRefusedIsNotExtractedAgain()
    {
        _runtime.Starting = () => _runtime.Lines[0] = Line(First);
        _web.Route(MediaServers, _ => new HttpResponseMessage(HttpStatusCode.Forbidden));

        Assert.ThrowsAsync<HttpRequestException>(() => _resolver.ResolveAsync(Copy(), CancellationToken.None));

        Assert.That(_runtime.Calls, Has.Count.EqualTo(1));
    }

    [Test]
    public void TheResolutionAsksYtDlpWhenTheFormatBecomesAvailable()
    {
        Assert.That(YouTubeStreamResolver.Arguments("https://music.youtube.com/watch?v=5qZQEq_C3vc"), Does.Contain("%(.{webpage_url,url,http_headers,available_at})j"));
        Assert.That(YouTubeStreamResolver.AvailableAt("""{"url": "u", "available_at": 1797451208}"""),
            Is.EqualTo(DateTimeOffset.FromUnixTimeSeconds(1797451208)));
        Assert.That(YouTubeStreamResolver.AvailableAt("""{"url": "u"}"""), Is.Null);
        Assert.That(YouTubeStreamResolver.AvailableAt("""{"url": "u", "available_at": null}"""), Is.Null);
    }

    // Whether the lines of the media servers in the journal are successes.
    private async Task<bool[]> MediaLine() =>
        (await _journal.ReadAsync()).Where(e => e.Provider == OutboundProvider.YouTubeMusic).Select(e => e.Ok).ToArray();

    private static string Line(string address, DateTimeOffset? availableAt = null) =>
        "{\"url\":\"" + address + "\",\"http_headers\":{\"User-Agent\":\"Mozilla\"}"
        + (availableAt is { } at ? ",\"available_at\":" + at.ToUnixTimeSeconds() : "") + "}";

    // Time that moves only when the resolver waits, which passes at once, or when an answer of the test takes it; the patience of a check
    // runs out when the time passes it.
    private sealed class SteppingTime : TimeProvider
    {
        private readonly Lock _gate = new();
        private readonly List<Deadline> _deadlines = [];
        private TimeSpan _now;

        public static DateTimeOffset Start { get; } = new(2026, 12, 16, 20, 0, 0, TimeSpan.Zero);

        public ConcurrentQueue<TimeSpan> Delays { get; } = new();

        // The time each check was given.
        public ConcurrentQueue<TimeSpan> Patience { get; } = new();

        public TimeSpan Elapsed
        {
            get
            {
                lock (_gate)
                    return _now;
            }
        }

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Elapsed.Ticks;

        public override DateTimeOffset GetUtcNow() => Start + Elapsed;

        public void Advance(TimeSpan by)
        {
            List<Deadline> due;
            lock (_gate)
            {
                _now += by;
                due = _deadlines.Where(d => d.At <= _now).ToList();
                _deadlines.RemoveAll(due.Contains);
            }

            foreach (var deadline in due)
                deadline.Fire();
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            // A token source that cancels itself after a while: the patience of a check.
            if (state is CancellationTokenSource)
            {
                Patience.Enqueue(dueTime);
                var deadline = new Deadline(this, callback, state);
                deadline.Change(dueTime, period);
                return deadline;
            }

            Delays.Enqueue(dueTime);
            Advance(dueTime);
            return TimeProvider.System.CreateTimer(callback, state, TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        }

        private sealed class Deadline(SteppingTime time, TimerCallback callback, object? state) : ITimer
        {
            public TimeSpan At { get; private set; }

            public void Fire() => callback(state);

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (time._gate)
                {
                    time._deadlines.Remove(this);
                    if (dueTime == Timeout.InfiniteTimeSpan)
                        return true;
                    At = time._now + dueTime;
                    time._deadlines.Add(this);
                }

                return true;
            }

            public void Dispose()
            {
                lock (time._gate)
                    time._deadlines.Remove(this);
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
