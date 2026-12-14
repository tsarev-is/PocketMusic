using PocketMusic.Core.Networking;
using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using PocketMusic.Core.Metadata;
using PocketMusic.Core.Metadata.MusicBrainz;

namespace PocketMusic.Tests.Metadata;

/// <summary>
/// Scenarios «Общая очередь запросов MusicBrainz»: one request per second for every feature, 503 repeated with growing pauses.
/// </summary>
public sealed class MusicBrainzQueueTests
{
    private FakeTimeProvider _time = null!;
    private MusicBrainzQueue _queue = null!;
    private Transport _transport = null!;
    private HttpClient _client = null!;

    /// <summary>
    /// The end of the line: records the moment every request reaches it and answers from a list of statuses per path.
    /// </summary>
    private sealed class Transport(FakeTimeProvider time) : HttpMessageHandler
    {
        private readonly DateTimeOffset _origin = time.GetUtcNow();
        private readonly Dictionary<string, int> _next = [];

        public Dictionary<string, HttpStatusCode[]> Statuses { get; } = [];

        public List<TimeSpan> Starts { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (Starts)
            {
                Starts.Add(time.GetUtcNow() - _origin);
            }

            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/offline", StringComparison.Ordinal))
            {
                throw new HttpRequestException("Offline");
            }

            var statuses = Statuses.GetValueOrDefault(path) ?? [HttpStatusCode.OK];
            var next = _next.GetValueOrDefault(path);
            _next[path] = next + 1;
            return Task.FromResult(new HttpResponseMessage(statuses[Math.Min(next, statuses.Length - 1)]));
        }
    }

    /// <summary>
    /// Stands for the audit of the outbound boundary: it takes its own, different time before a request goes on.
    /// </summary>
    private sealed class SlowAudit(HttpMessageHandler inner, FakeTimeProvider time) : DelegatingHandler(inner)
    {
        private int _count;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(_count++ % 2 == 0 ? 700 : 0), time, cancellationToken);
            return await base.SendAsync(request, cancellationToken);
        }
    }

    [SetUp]
    public void SetUp()
    {
        _time = new FakeTimeProvider();
        _queue = new MusicBrainzQueue(MetadataTuning.Default, _time, NullLogger<MusicBrainzQueue>.Instance);
        _transport = new Transport(_time);
        _client = new HttpClient(new SlowAudit(new HostRequestSpacing(_transport, MetadataTuning.Default.RequestInterval, _time, "musicbrainz.org"), _time)) { Timeout = Timeout.InfiniteTimeSpan };
    }

    [TearDown]
    public async Task TearDown()
    {
        _client.Dispose();
        _transport.Dispose();
        await _queue.DisposeAsync();
    }

    private IReadOnlyList<TimeSpan> Starts
    {
        get
        {
            lock (_transport.Starts)
            {
                return _transport.Starts.ToList();
            }
        }
    }

    /// <summary>
    /// Moves the fake clock until the task is done, like time passing while the queue waits.
    /// </summary>
    private async Task<T> RunAsync<T>(Task<T> task)
    {
        for (var step = 0; step < 4000 && !task.IsCompleted; step++)
        {
            _time.Advance(TimeSpan.FromMilliseconds(50));
            await Task.Delay(1);
        }

        return await task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    /// <summary>
    /// A request through the audit and the spacing to the transport, which answers with the statuses in turn.
    /// </summary>
    private Func<CancellationToken, Task<HttpResponseMessage>> Answer(string name, params HttpStatusCode[] statuses)
    {
        var path = "/ws/2/" + name;
        _transport.Statuses[path] = statuses;
        return token => _client.GetAsync("https://musicbrainz.org" + path, token);
    }

    [Test]
    public async Task Requests_FromSeveralFeaturesAtOnce_AreAtLeastASecondApart_WhereTheyReachTheNetwork()
    {
        // Enrichment and the discography download both ask at the same moment; the audit above takes a different time for each request.
        var enrichment = Enumerable.Range(0, 3).Select(i => _queue.SendAsync(Answer("e" + i, HttpStatusCode.OK))).ToList();
        var discography = Enumerable.Range(0, 3).Select(i => _queue.SendAsync(Answer("d" + i, HttpStatusCode.OK))).ToList();

        await RunAsync(Task.WhenAll(enrichment.Concat(discography)));

        Assert.That(Starts, Has.Count.EqualTo(6));
        var ordered = Starts.Order().ToList();
        for (var i = 1; i < ordered.Count; i++)
        {
            Assert.That(ordered[i] - ordered[i - 1], Is.GreaterThanOrEqualTo(TimeSpan.FromSeconds(1)), $"requests {i - 1} and {i}");
        }
    }

    [Test]
    public async Task Answer503_IsRepeatedWithGrowingPauses_AndOthersWait()
    {
        var failing = _queue.SendAsync(Answer("failing", HttpStatusCode.ServiceUnavailable, HttpStatusCode.ServiceUnavailable, HttpStatusCode.ServiceUnavailable, HttpStatusCode.OK));
        var waiting = _queue.SendAsync(Answer("waiting", HttpStatusCode.OK));

        using var first = await RunAsync(failing);
        using var second = await RunAsync(waiting);

        Assert.That(first.StatusCode, Is.EqualTo(HttpStatusCode.OK), "the owner sees no error from the first 503");
        Assert.That(second.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var starts = Starts;
        Assert.That(starts, Has.Count.EqualTo(5));
        var gaps = starts.Zip(starts.Skip(1), (a, b) => b - a).ToList();
        Assert.That(gaps[0], Is.InRange(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2.8)), "first pause is 2 s");
        Assert.That(gaps[1], Is.InRange(TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(4.8)), "then 4 s");
        Assert.That(gaps[2], Is.InRange(TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(8.8)), "then 8 s");
        Assert.That(gaps[3], Is.GreaterThanOrEqualTo(TimeSpan.FromSeconds(1)), "the request that waited follows the repeated one");
    }

    [Test]
    public async Task CancellationWhileWaitingDoesNotDependOnTheRequestInFront()
    {
        using var cancel = new CancellationTokenSource();
        var gate = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = _queue.SendAsync(_ => gate.Task);
        var waiting = _queue.SendAsync(Answer("waiting"), cancel.Token);
        try
        {
            cancel.Cancel();
            Assert.CatchAsync<OperationCanceledException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(2)));
        }
        finally
        {
            gate.SetResult(new HttpResponseMessage());
            (await first).Dispose();
        }
    }

    [Test]
    public async Task ShutdownInterruptsCooldownAndClosesAdmission()
    {
        var queue = new MusicBrainzQueue(MetadataTuning.Default, _time, NullLogger<MusicBrainzQueue>.Instance);
        var busy = queue.SendAsync(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)), repeat: false);
        Assert.ThrowsAsync<MetadataUnavailableException>(() => busy);
        var waiting = queue.SendAsync(Answer("waiting"));
        var stopping = queue.DisposeAsync().AsTask();
        var late = queue.SendAsync(Answer("late"));
        await stopping.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.CatchAsync<OperationCanceledException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.CatchAsync<OperationCanceledException>(() => late.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.That(Starts, Is.Empty);
    }

    [Test]
    public async Task ResponseArrivingAfterCallerCancellationIsDisposed()
    {
        using var cancel = new CancellationTokenSource();
        var response = new HttpResponseMessage { Content = new StringContent("late") };
        var result = _queue.SendAsync(_ =>
        {
            cancel.Cancel();
            return Task.FromResult(response);
        }, cancel.Token);
        Assert.CatchAsync<OperationCanceledException>(() => result);
        using var next = await _queue.SendAsync(_ => Task.FromResult(new HttpResponseMessage()));
        Assert.Throws<ObjectDisposedException>(() => response.Content.ReadAsStream());
    }

    [Test]
    public async Task Answer429_IsRepeatedLikeA503()
    {
        using var response = await RunAsync(_queue.SendAsync(Answer("limited", HttpStatusCode.TooManyRequests, HttpStatusCode.OK)));

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(Starts, Has.Count.EqualTo(2));
    }

    [Test]
    public void RetriesExhausted_TheOperationGetsTheOutcomeUnavailable()
    {
        var task = _queue.SendAsync(Answer("down", HttpStatusCode.ServiceUnavailable));

        Assert.ThrowsAsync<MetadataUnavailableException>(() => RunAsync(task));
        var starts = Starts;
        Assert.That(starts, Has.Count.EqualTo(5), "one request and four repeats with pauses of 2, 4, 8 and 16 s");
        Assert.That(starts[^1] - starts[0], Is.GreaterThanOrEqualTo(TimeSpan.FromSeconds(30)));
    }

    [Test]
    public async Task OpenScreen_WaitsForAShortPause_AndEndsBeforeThePausesOfTheBackgroundWork()
    {
        var recovered = _queue.SendAsync(Answer("recovered", HttpStatusCode.ServiceUnavailable, HttpStatusCode.OK), repeats: new(TimeSpan.FromSeconds(4)));
        using var response = await RunAsync(recovered);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        var opened = _time.GetUtcNow();
        var sent = Starts.Count;
        var down = _queue.SendAsync(Answer("down", HttpStatusCode.ServiceUnavailable), repeats: new(TimeSpan.FromSeconds(4)));
        Assert.ThrowsAsync<MetadataUnavailableException>(() => RunAsync(down));
        Assert.That(_time.GetUtcNow() - opened, Is.LessThanOrEqualTo(TimeSpan.FromSeconds(5)));
        Assert.That(Starts, Has.Count.EqualTo(sent + 2), "the request and one repeat");
    }

    [Test]
    public async Task OpenScreen_DoesNotWaitBehindTheRepeatsOfTheBackgroundWork()
    {
        var background = _queue.SendAsync(Answer("background", HttpStatusCode.ServiceUnavailable, HttpStatusCode.ServiceUnavailable,
            HttpStatusCode.ServiceUnavailable, HttpStatusCode.OK));
        var opened = _time.GetUtcNow();
        var screen = _queue.SendAsync(Answer("screen", HttpStatusCode.OK), repeats: new(TimeSpan.FromSeconds(4)));
        Assert.ThrowsAsync<MetadataUnavailableException>(() => RunAsync(screen));
        Assert.That(_time.GetUtcNow() - opened, Is.LessThanOrEqualTo(TimeSpan.FromSeconds(5)));

        // The background request keeps all of its repeats; the request of the screen that ended is not sent after it.
        using var response = await RunAsync(background);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(Starts, Has.Count.EqualTo(4));
    }

    [Test]
    public void RequestsOfOneScreen_ShareTheTimeOfTheirPauses()
    {
        var shared = new Core.Metadata.Outbound.RepeatAllowance(TimeSpan.FromSeconds(4));
        var opened = _time.GetUtcNow();
        for (var i = 0; i < 5; i++)
        {
            var request = _queue.SendAsync(Answer("edition" + i, HttpStatusCode.ServiceUnavailable), repeats: shared);
            Assert.ThrowsAsync<MetadataUnavailableException>(() => RunAsync(request));
        }

        Assert.That(_time.GetUtcNow() - opened, Is.LessThanOrEqualTo(TimeSpan.FromSeconds(5)));
        Assert.That(Starts, Has.Count.EqualTo(2), "a service that asked to slow down is not asked for the other releases");
    }

    [Test]
    public void NoNetwork_IsUnavailable()
    {
        var task = _queue.SendAsync(Answer("offline"));

        Assert.ThrowsAsync<MetadataUnavailableException>(() => RunAsync(task));
    }

    [Test]
    public void NoAnswerInTime_IsUnavailable()
    {
        var task = _queue.SendAsync(async token =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, _time, token);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        Assert.ThrowsAsync<MetadataUnavailableException>(() => RunAsync(task));
    }

    [Test]
    public async Task OtherAnswers_ArePassedOnWithoutRepeat()
    {
        using var response = await RunAsync(_queue.SendAsync(Answer("missing", HttpStatusCode.NotFound)));

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That(Starts, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task OtherHosts_AreNotPaced()
    {
        using var client = new HttpClient(new HostRequestSpacing(_transport, TimeSpan.FromSeconds(1), _time, "musicbrainz.org"));

        await Task.WhenAll(client.GetAsync("https://coverartarchive.org/a"), client.GetAsync("https://coverartarchive.org/b"));

        Assert.That(Starts, Has.Count.EqualTo(2));
        Assert.That(Starts[1] - Starts[0], Is.LessThan(TimeSpan.FromSeconds(1)));
    }
}
