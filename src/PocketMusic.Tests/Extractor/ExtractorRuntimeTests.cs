using PocketMusic.Core.Sources.YouTube;
using PocketMusic.Core.Acquisition;
using System.Net;
using System.Text.Json;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using PocketMusic.Core.Extractor;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Metadata;
using PocketMusic.Core.Networking;
using PocketMusic.Core.Platform;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.Extractor;

public sealed class ExtractorRuntimeTests
{
    private const string Bundled = "2026.11.23";
    private const string December = "2026.12.06";
    private const string Nightly = "2026.12.07.123456";
    private const string SelfTestUrl = "https://music.youtube.com/watch?v=lYBUbBu4W08";
    private const string BundledId = "bundled-" + Bundled;
    private static readonly string Fixtures = Path.Combine(TestContext.CurrentContext.TestDirectory, "Fixtures", "extractor");
    private static readonly byte[] Key = File.ReadAllBytes(Path.Combine(Fixtures, "pinned.asc"));
    private static readonly string Fingerprint = File.ReadAllText(Path.Combine(Fixtures, "fingerprint.txt")).Trim();

    private string _root = null!;
    private string _versions = null!;
    private TempLibrary _library = null!;
    private OutboundBoundary _boundary = null!;
    private ExternalServices _services = null!;
    private OutboundJournal _journal = null!;
    private HttpClient _http = null!;
    private FakeRelease _release = null!;
    private FakeHost _host = null!;
    private FakeReferences _references = null!;
    private FakeTimeProvider _clock = null!;
    private IAppSettings _settings = null!;
    private bool _network;
    private bool _wifi;

    [SetUp]
    public async Task SetUp()
    {
        _root = Directory.CreateTempSubdirectory("pm-extractor-test-").FullName;
        _versions = Path.Combine(_root, "versions");
        _release = new FakeRelease();
        _host = new FakeHost();
        _references = new FakeReferences();
        _clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 9, 0, 0, 0, TimeSpan.Zero));
        _settings = new MemorySettings();
        _library = await TempLibrary.CreateAsync();
        _journal = new OutboundJournal(_library.Writer, _clock);
        _services = new ExternalServices(_settings, _library.Writer);
        _boundary = new OutboundBoundary(_journal, _services, () => _wifi, _library.Log.For<OutboundBoundary>());
        _http = new OutboundHttpClientFactory(_boundary).CreateClient(_release);
        _wifi = true;
        _network = true;
    }

    [TearDown]
    public async Task TearDown()
    {
        await _library.DisposeAsync();
        _http.Dispose();
        _release.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    [TestCase(OutboundOperation.SourceSearch, OutboundProvider.SoundCloud)]
    [TestCase(OutboundOperation.ExtractorUpdate, OutboundProvider.YouTubeMusic)]
    [TestCase(OutboundOperation.FileEnrichment, OutboundProvider.MusicBrainz)]
    [TestCase(OutboundOperation.CoverFromSources, OutboundProvider.YouTubeMusic)]
    [TestCase((OutboundOperation)97, OutboundProvider.ExtractorSite)]
    public async Task InvalidProcessLabelIsBlockedBeforePreparation(OutboundOperation operation, OutboundProvider provider)
    {
        IExtractorRuntime runtime = CreateRuntime();
        Assert.ThrowsAsync<OutboundBlockedException>(async () =>
        {
            await foreach (var _ in runtime.RunAsync(new OutboundIntent(operation), provider, ["--simulate"], _root, BundledId)) { }
        });
        Assert.That(_host.PythonPreparations, Is.Zero);
        Assert.That(_host.Runs, Is.Empty);
        Assert.That((await _journal.ReadAsync()).Single().Blocked, Is.True);
    }

    [Test]
    public async Task MissingProcessIntentIsAuditedAndBlocked()
    {
        var runtime = CreateRuntime();
        Assert.ThrowsAsync<OutboundBlockedException>(async () =>
        {
            await foreach (var _ in runtime.RunAsync(null, OutboundProvider.YouTube, [], _root, BundledId)) { }
        });
        var entry = (await _journal.ReadAsync()).Single();
        Assert.That(entry.Operation, Is.Null);
        Assert.That(entry.Blocked, Is.True);
        Assert.That(_host.Runs, Is.Empty);
    }

    [TestCase(OutboundOperation.ArtistCatalog, OutboundProvider.YouTube, true)]
    [TestCase(OutboundOperation.ArtistCatalog, OutboundProvider.YouTubeMusic, true)]
    [TestCase(OutboundOperation.ArtistCatalog, OutboundProvider.MusicBrainz, false)]
    [TestCase(OutboundOperation.CopyLookup, OutboundProvider.YouTubeMusic, true)]
    [TestCase(OutboundOperation.CopyLookup, OutboundProvider.YouTube, false)]
    public async Task SelectedCatalogAndCopyProcessesCheckTheProvider(OutboundOperation operation, OutboundProvider provider, bool allowed)
    {
        var intent = operation == OutboundOperation.ArtistCatalog ? OutboundIntent.ArtistDiscography : OutboundIntent.FindSelectedCopies;
        var runtime = CreateRuntime();
        _host.Output = new(ExtractorStream.Stdout,
            """{"webpage_url":"https://www.youtube.com/playlist?list=PL_valid","entries":[{"url":"lYBUbBu4W08"}]}""");
        async Task Run()
        {
            await foreach (var _ in runtime.RunAsync(intent, provider, ["--simulate"], _root, BundledId)) { }
        }
        if (allowed)
            await Run();
        else
            Assert.ThrowsAsync<OutboundBlockedException>(Run);
        var entry = (await _journal.ReadAsync()).Single();
        Assert.That(entry.Operation, Is.EqualTo(operation));
        Assert.That(entry.Blocked, Is.EqualTo(!allowed));
        Assert.That(_host.Runs.Count, Is.EqualTo(allowed ? 1 : 0));
    }

    [Test]
    public async Task AProcessOfPacedWorkWaitsForTheTurnOfItsSourceBeforeItStarts()
    {
        var turn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked = new List<OutboundProvider>();
        var intent = new OutboundIntent(OutboundOperation.CopyLookup)
        {
            Pace = (provider, _) =>
            {
                asked.Add(provider);
                return turn.Task;
            },
        };
        var runtime = CreateRuntime();
        async Task Run()
        {
            await foreach (var _ in runtime.RunAsync(intent, OutboundProvider.YouTubeMusic, ["--simulate"], _root, BundledId)) { }
        }

        var run = Run();
        // Wait for the pacing call itself, not a fixed time: under a loaded machine 100 ms was not always enough.
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (asked.Count == 0 && DateTime.UtcNow < until)
            await Task.Delay(10);
        await Task.Delay(100);
        Assert.That((asked.Count, _host.Runs.Count), Is.EqualTo((1, 0)));
        turn.SetResult();
        await run.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.That((asked.Count, _host.Runs.Count), Is.EqualTo((1, 1)));
    }

    [Test]
    public async Task AutomaticWorkWhoseTimeIsOverStartsNoProcessAndStopsTheOneThatRuns()
    {
        var allowed = false;
        var intent = OutboundIntent.DiscoveryCandidates(() => allowed);
        using var scope = OutboundIntent.BeginAutomatic(new AutomaticWork(() => true, intent.MayDispatch) { Intent = intent });
        var runtime = CreateRuntime();
        Assert.ThrowsAsync<PlaybackDeferredException>(() => RunAsync(default));
        Assert.That(_host.Runs, Is.Empty);

        // The night ends while the extractor looks for the address.
        allowed = true;
        using var night = new CancellationTokenSource();
        _host.RunHook = async (_, token) =>
        {
            await night.CancelAsync();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        };
        Assert.ThrowsAsync(Is.InstanceOf<OperationCanceledException>(), () => RunAsync(night.Token).WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.That((await _journal.ReadAsync()).Single(), Is.Not.Null.And.Matches<OutboundEntry>(e => e.Operation == OutboundOperation.DiscoveryCandidates && e.Cancelled));

        async Task RunAsync(CancellationToken token)
        {
            await foreach (var _ in runtime.RunAsync(OutboundIntent.SelectedPreview, OutboundProvider.YouTubeMusic, ["--simulate"], _root, BundledId, token)) { }
        }
    }

    [Test]
    public async Task AStreamRequestHearsThatTheExtractorHasItOnlyWhenItsProcessStarts()
    {
        var launch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _host.BeforeLaunch = () => launch.Task;
        var launched = 0;
        var intent = OutboundIntent.NetworkTrack("YouTubeMusic:x", wifiOnly: false, Guid.NewGuid(), launched: () => Interlocked.Increment(ref launched));
        var runtime = CreateRuntime();

        var run = Task.Run(async () =>
        {
            await foreach (var _ in runtime.RunAsync(intent, OutboundProvider.YouTubeMusic, ["--simulate"], _root, BundledId)) { }
        });
        await Task.Delay(100);
        Assert.That(launched, Is.Zero, "a request that waits has done nothing yet");

        launch.SetResult();
        await run;
        Assert.That(launched, Is.EqualTo(1));

        // A process that does not start has done nothing either.
        _host.BeforeLaunch = null;
        _host.Failure = "cannot-spawn";
        Assert.That(async () =>
        {
            await foreach (var _ in runtime.RunAsync(intent, OutboundProvider.YouTubeMusic, ["--simulate"], _root, BundledId)) { }
        }, Throws.Exception);
        Assert.That(launched, Is.EqualTo(1));
    }

    [Test]
    public async Task TheReadyStockUsesTheResidentExtractorAndTheNextTrackOfThePlayerDoesNot()
    {
        var runtime = CreateRuntime();
        foreach (var stock in new[] { true, false })
        {
            var intent = OutboundIntent.NetworkTrack("YouTubeMusic:x", wifiOnly: false, Guid.NewGuid(), forStock: stock);
            await foreach (var _ in runtime.RunAsync(intent, OutboundProvider.YouTubeMusic, ["--simulate"], _root, BundledId)) { }
        }

        Assert.That(_host.Resident, Is.EqualTo(new[] { true, false }), "a press of the owner finds the resident extractor free while music plays");
        Assert.That(_host.Quiet, Is.EqualTo(new[] { true, false }), "the next track may be needed soon");
    }

    [Test]
    public async Task AnInteractiveExtractionTakesTheNextTurnWhileBackgroundOnesWaitAndNoneIsLost()
    {
        // The night fills the pool: one extraction runs, the next ones wait for their pace.
        var gates = Enumerable.Range(0, 4).Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        var started = 0;
        _host.RunHook = (_, token) => gates[Interlocked.Increment(ref started) - 1].Task.WaitAsync(token);
        var pace = new SemaphoreSlim(1);
        OutboundIntent Background() => new(OutboundOperation.CopyLookup) { Pace = (_, token) => pace.WaitAsync(token) };
        var stages = new List<PocketMusic.Core.NetworkTracks.NetworkStartStage>();
        var runtime = CreateRuntime();
        async Task Run(OutboundIntent intent)
        {
            await foreach (var _ in runtime.RunAsync(intent, OutboundProvider.YouTubeMusic, ["--simulate"], _root, BundledId)) { }
        }

        var first = Run(Background());
        await WaitUntil(() => _host.Runs.Count == 1);
        var queued = new[] { Run(Background()), Run(Background()) };

        // The owner presses a track: its extraction does not wait for the pace nor for the one that runs.
        var owner = Run(OutboundIntent.StartedPreview(stages.Add));
        await WaitUntil(() => _host.Runs.Count == 2);
        Assert.That(_host.Resident, Is.EqualTo(new[] { false, true }), "the owner's extraction goes to the resident extractor");
        Assert.That(stages, Is.EqualTo(new[] { PocketMusic.Core.NetworkTracks.NetworkStartStage.Turn, PocketMusic.Core.NetworkTracks.NetworkStartStage.Extract }));

        // A background extraction whose pace came waits until the owner's one ends.
        pace.Release();
        await Task.Delay(200);
        Assert.That(_host.Runs, Has.Count.EqualTo(2));
        Assert.That(first.IsCompleted, Is.False, "the background extraction that ran is not interrupted");

        gates[1].SetResult();
        await owner.WaitAsync(TimeSpan.FromSeconds(20));
        await WaitUntil(() => _host.Runs.Count == 3);
        gates[0].SetResult();
        gates[2].SetResult();
        pace.Release();
        await WaitUntil(() => _host.Runs.Count == 4);
        gates[3].SetResult();
        await Task.WhenAll([first, .. queued]).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.That(_host.Resident, Is.EqualTo(new[] { false, true, false, false }));
        Assert.That(_host.Quiet, Is.EqualTo(new[] { true, false, true, true }), "what the owner waits for keeps the ordinary priority");
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (!condition() && DateTime.UtcNow < until)
            await Task.Delay(10);
        Assert.That(condition(), Is.True);
    }

    [Test]
    public async Task DisabledSourcePreventsDownloadProcess()
    {
        new ExternalServices(_settings).SetEnabled(OutboundProvider.YouTubeMusic, false);
        var runtime = CreateRuntime();
        Assert.ThrowsAsync<OutboundServiceDisabledException>(async () =>
        {
            await foreach (var _ in runtime.RunAsync(OutboundIntent.SelectedDownload(false), OutboundProvider.YouTubeMusic, [], _root, BundledId)) { }
        });
        Assert.That(await _journal.ReadAsync(), Is.Empty);
        Assert.That(_host.Runs, Is.Empty);
    }

    [TestCase(OutboundOperation.SourceSearch, "https://example.invalid/list", "lYBUbBu4W08")]
    [TestCase(OutboundOperation.ArtistCatalog, SelfTestUrl, "https://example.invalid/item")]
    [TestCase(OutboundOperation.Preview, SelfTestUrl, "https://example.invalid/stream")]
    [TestCase(OutboundOperation.DiscoveryCandidates, SelfTestUrl, "https://example.invalid/stream")]
    [TestCase(OutboundOperation.DiscoveryCandidates, SelfTestUrl, "https://www.youtube.com/watch?v=lYBUbBu4W08")]
    [TestCase(OutboundOperation.Download, "https://example.invalid/page", "https://r1.googlevideo.com/stream")]
    public async Task SelectedOperationsRejectOffHostResults(OutboundOperation operation, string page, string stream)
    {
        var runtime = CreateRuntime();
        _host.Output = new(ExtractorStream.Stdout, JsonSerializer.Serialize(new { webpage_url = page, url = stream }));
        var intent = new OutboundIntent(operation);
        var results = new List<ExtractorLine>();

        Assert.ThrowsAsync<OutboundBlockedException>(async () =>
        {
            await foreach (var line in runtime.RunAsync(intent, OutboundProvider.YouTubeMusic, ["--simulate"], _root, BundledId))
                results.Add(line);
        });

        Assert.That(results, Is.Empty);
        Assert.That((await _journal.ReadAsync()).Single().Blocked, Is.True);
        Assert.That(_library.Count("SELECT attempts FROM outbound_log"), Is.EqualTo(1));
    }

    [Test]
    public async Task AForeignTransferRedirectBlocksPublicationEvenWithAnAllowedReportedStream()
    {
        var runtime = CreateRuntime();
        _host.OutputLines =
        [
            new(ExtractorStream.Stdout, ExtractorResultHosts.Redirect + "\"https://example.invalid/redirected-stream\""),
            new(ExtractorStream.Stdout, ExtractorResultHosts.Route +
                """{"webpage_url":"https://youtube.com/watch?v=lYBUbBu4W08","url":"https://r1.googlevideo.com/stream"}"""),
            new(ExtractorStream.Stdout, "PMDONE\t0\tlYBUbBu4W08\t251\t/staging/file.webm"),
        ];
        var results = new List<ExtractorLine>();
        Assert.ThrowsAsync<OutboundBlockedException>(async () =>
        {
            await foreach (var line in runtime.RunAsync(OutboundIntent.SelectedDownload(false), OutboundProvider.YouTubeMusic,
                ["--no-simulate", "--", SelfTestUrl], _root, BundledId))
                results.Add(line);
        });

        Assert.That(results, Is.Empty);
        Assert.That((await _journal.ReadAsync()).Single().Blocked, Is.True);
    }

    [Test]
    public async Task VerifiedSelectedDownloadRelaysCompletionWithoutItsPrivateRouteMarker()
    {
        var runtime = CreateRuntime();
        const string done = "PMDONE\t0\tlYBUbBu4W08\t251\t/staging/file.webm";
        _host.OutputLines =
        [
            new(ExtractorStream.Stdout, ExtractorResultHosts.Route +
                """{"webpage_url":"https://youtube.com/watch?v=lYBUbBu4W08","url":"https://r1.googlevideo.com/stream"}"""),
            new(ExtractorStream.Stdout, done),
        ];
        var result = new List<string>();
        await foreach (var line in runtime.RunAsync(OutboundIntent.SelectedDownload(false), OutboundProvider.YouTubeMusic,
            ["--no-simulate", "--", SelfTestUrl], _root, BundledId))
            result.Add(line.Text);

        Assert.That(result, Is.EqualTo(new[] { done }));
        Assert.That(_host.Quiet, Is.EqualTo(new[] { true }), "a download gives way to the interface");
        Assert.That(_host.Runs.Single().Args, Does.Contain("after_move:" + ExtractorResultHosts.Route + ExtractorResultHosts.AddressFields));
        Assert.That((await _journal.ReadAsync()).Single().Ok, Is.True);
    }

    [Test]
    public async Task AReportOfAConnectionIsCountedAndDoesNotReachTheCaller()
    {
        var runtime = CreateRuntime();
        var ordinary = RouteCounters.Extractor.Read(RouteFamily.SoundCloud)[(int)RouteOutcome.Ordinary];
        _host.OutputLines =
        [
            new(ExtractorStream.Stdout, "PMCONN\tSoundCloud\tOrdinary"),
            new(ExtractorStream.Stdout, "PMRETRY\t5"),
        ];
        var result = new List<string>();
        await foreach (var line in runtime.RunAsync(new OutboundIntent(OutboundOperation.SourceSearch), OutboundProvider.YouTubeMusic,
            ["--simulate"], _root, BundledId))
            result.Add(line.Text);

        Assert.That(result, Is.EqualTo(new[] { "PMRETRY\t5" }));
        Assert.That(RouteCounters.Extractor.Read(RouteFamily.SoundCloud)[(int)RouteOutcome.Ordinary], Is.EqualTo(ordinary + 1));
    }

    [Test]
    public async Task TurningOffTheSharedYouTubeSwitchStopsAnAlreadyRunningSelectedProcess()
    {
        var runtime = CreateRuntime();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _host.RunHook = async (_, token) =>
        {
            started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var running = RunAsync();
        await started.Task.WaitAsync(timeout.Token);

        _services.SetEnabled(OutboundProvider.YouTubeMusic, false);

        Assert.ThrowsAsync<OutboundServiceDisabledException>(() => running.WaitAsync(TimeSpan.FromSeconds(1)));
        Assert.That((await _journal.ReadAsync()).Single().Cancelled, Is.True);
        Assert.That(_host.Runs.Single().StopMode, Is.EqualTo(ExtractorStopMode.Graceful));

        async Task RunAsync()
        {
            await foreach (var _ in runtime.RunAsync(OutboundIntent.SelectedDownload(false), OutboundProvider.YouTube,
                ["--no-simulate", "--", SelfTestUrl], _root, BundledId, timeout.Token)) { }
        }
    }

    private const string CoverPage = "https://music.youtube.com/browse/MPREb_fixture";
    private const string CoverStream = "https://lh3.googleusercontent.com/cover=w1200-h1200";

    private static ExtractorLine GrantedOutput(string page = CoverPage, string stream = CoverStream) =>
        new(ExtractorStream.Stdout, "PMGRANTED\t" + JsonSerializer.Serialize(new { webpage_url = page, url = stream }));

    [Test]
    public async Task GrantedDownloadRunsAsASeparateStepUsingTheResolvedStream()
    {
        var runtime = CreateRuntime();
        var intent = (await _services.StartCoverRequestAsync(false, default))!;
        _host.Output = GrantedOutput();
        var resolved = await runtime.ResolveGrantedAsync(intent, OutboundProvider.YouTubeMusic, new(CoverPage), _root, BundledId, default);
        _host.RunHook = (run, _) =>
        {
            File.WriteAllText(run.Args[run.Args.ToList().IndexOf("-o") + 1], "complete");
            return Task.CompletedTask;
        };

        var path = await runtime.DownloadGrantedAsync(resolved, _root, default);

        Assert.That(File.ReadAllText(path), Is.EqualTo("complete"));
        Assert.That(_host.Runs.Select(run => run.Args[^1]), Is.EqualTo(new[] { CoverPage, CoverStream }));
        Assert.That(_host.Runs[0].Args, Does.Contain("--simulate"));
        Assert.That(_host.Runs[1].Args, Does.Contain("--no-simulate"));
        Assert.That((await _journal.ReadAsync()).Single().Ok, Is.True);
    }

    [Test]
    public async Task RevocationBetweenStepsPreventsDownloadEvenAfterReenable()
    {
        var runtime = CreateRuntime();
        var intent = (await _services.StartCoverRequestAsync(false, default))!;
        _host.Output = GrantedOutput();
        var resolved = await runtime.ResolveGrantedAsync(intent, OutboundProvider.YouTubeMusic, new(CoverPage), _root, BundledId, default);

        await _services.SetCoverFromSourcesAsync(false);
        await _services.SetCoverFromSourcesAsync(true);

        Assert.ThrowsAsync<OutboundServiceDisabledException>(() => runtime.DownloadGrantedAsync(resolved, _root, default));
        Assert.That(_host.Runs, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task RevocationWhileTheHostPreparesPreventsLaunch()
    {
        var runtime = CreateRuntime();
        var intent = (await _services.StartCoverRequestAsync(false, default))!;
        _host.BeforeLaunch = () => _services.SetCoverFromSourcesAsync(false);

        Assert.ThrowsAsync<OutboundServiceDisabledException>(() =>
            runtime.ResolveGrantedAsync(intent, OutboundProvider.YouTubeMusic, new(CoverPage), _root, BundledId, default));

        Assert.That(_host.Runs, Is.Empty);
        Assert.That(await _journal.ReadAsync(), Is.Empty);
    }

    [Test]
    public async Task RevocationWhileDownloadingCancelsTheProcessAndDeletesItsPartialFile()
    {
        var runtime = CreateRuntime();
        var intent = (await _services.StartCoverRequestAsync(false, default))!;
        _host.Output = GrantedOutput();
        var resolved = await runtime.ResolveGrantedAsync(intent, OutboundProvider.YouTubeMusic, new(CoverPage), _root, BundledId, default);
        var started = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _host.RunHook = async (run, token) =>
        {
            var partial = run.Args[run.Args.ToList().IndexOf("-o") + 1] + ".part";
            File.WriteAllText(partial, "incomplete");
            started.SetResult(partial);
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            finally { stopped.SetResult(); }
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var download = runtime.DownloadGrantedAsync(resolved, _root, timeout.Token);
        var path = await started.Task.WaitAsync(timeout.Token);
        Assert.That(File.Exists(path), Is.True);

        await _services.SetCoverFromSourcesAsync(false);
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(1));

        Assert.CatchAsync<OperationCanceledException>(() => download);
        Assert.That(Directory.Exists(Path.GetDirectoryName(path)), Is.False);
        Assert.That((await _journal.ReadAsync()).Single().Cancelled, Is.True);
        Assert.That(_host.Runs.Last().StopMode, Is.EqualTo(ExtractorStopMode.Immediate));
    }

    [Test]
    public async Task SystemCancellationOfGrantedProcessIsNotAnOwnerRevocation()
    {
        var runtime = CreateRuntime();
        var intent = (await _services.StartCoverRequestAsync(false, default))!;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _host.RunHook = async (_, token) =>
        {
            started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        };
        using var caller = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var running = runtime.ResolveGrantedAsync(intent, OutboundProvider.YouTubeMusic, new(CoverPage), _root, BundledId, caller.Token);
        await started.Task.WaitAsync(caller.Token);

        await caller.CancelAsync();

        Assert.CatchAsync<OperationCanceledException>(() => running);
        Assert.That((await _journal.ReadAsync()).Single().Cancelled, Is.False);
    }

    [TestCase("https://example.invalid/page", CoverStream)]
    [TestCase(CoverPage, "https://lh3.googleusercontent.com.example.invalid/stream")]
    public async Task ResolvedAddressesOutsideTheOperationAreBlocked(string reportedPage, string reportedStream)
    {
        var runtime = CreateRuntime();
        var intent = (await _services.StartCoverRequestAsync(false, default))!;
        _host.Output = GrantedOutput(reportedPage, reportedStream);

        Assert.ThrowsAsync<OutboundBlockedException>(() =>
            runtime.ResolveGrantedAsync(intent, OutboundProvider.YouTubeMusic, new(CoverPage), _root, BundledId, default));

        Assert.That(_host.Runs, Has.Count.EqualTo(1));
        Assert.That((await _journal.ReadAsync()).Single().Blocked, Is.True);
    }

    [Test]
    public async Task DownloadFromAnUnregisteredResultHostIsDiscarded()
    {
        var runtime = CreateRuntime();
        var intent = (await _services.StartCoverRequestAsync(false, default))!;
        _host.Output = GrantedOutput();
        var resolved = await runtime.ResolveGrantedAsync(intent, OutboundProvider.YouTubeMusic, new(CoverPage), _root, BundledId, default);
        string? path = null;
        _host.RunHook = (run, _) =>
        {
            path = run.Args[run.Args.ToList().IndexOf("-o") + 1];
            File.WriteAllText(path, "downloaded after redirect");
            _host.Output = GrantedOutput(stream: "https://example.invalid/stream");
            return Task.CompletedTask;
        };

        Assert.ThrowsAsync<OutboundBlockedException>(() => runtime.DownloadGrantedAsync(resolved, _root, default));

        Assert.That(path, Is.Not.Null);
        Assert.That(File.Exists(path), Is.False);
        Assert.That((await _journal.ReadAsync()).Single().Blocked, Is.True);
    }

    [Test]
    public async Task DisabledAutomaticUpdateIsRefusedEvenIfAlreadyScheduled()
    {
        CreateRuntime().SetAutomaticUpdates(false);
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/repos/yt-dlp/yt-dlp/releases/latest");
        request.Options.Set(OutboundHttpClientFactory.Operation, OutboundIntent.Update(true));
        Assert.ThrowsAsync<OutboundServiceDisabledException>(() => _http.SendAsync(request));
        Assert.That(_release.Requests, Is.Empty);
        Assert.That(await _journal.ReadAsync(), Is.Empty);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task OfflineAutomaticCheckRecordsFailureButManualCheckHasNoAttempt(bool automatic)
    {
        var runtime = CreateRuntime();
        _network = false;
        var result = automatic ? await runtime.CheckAutomaticallyAsync(default) : await runtime.CheckForUpdateAsync();
        Assert.That(result, Is.EqualTo(ExtractorUpdateResult.NoNetwork));
        Assert.That(await _journal.ReadAsync(), Has.Count.EqualTo(automatic ? 1 : 0));
        Assert.That(_release.Requests, Is.Empty);
    }

    [Test]
    public async Task SelectedDownloadWaitsForWifiAndLogsOneProcessOnResume()
    {
        IExtractorRuntime runtime = CreateRuntime();
        var operation = OutboundIntent.SelectedDownload(wifiOnly: true);
        async Task Run()
        {
            await foreach (var _ in runtime.RunAsync(operation, OutboundProvider.YouTube, ["--simulate"], _root, BundledId)) { }
        }

        _wifi = false;
        Assert.ThrowsAsync<OutboundWifiRequiredException>(Run);
        Assert.That(await _journal.ReadAsync(), Is.Empty);
        Assert.That(_host.Runs, Is.Empty);
        _wifi = true;
        await Run();
        var entry = (await _journal.ReadAsync()).Single();
        Assert.That(entry.Operation, Is.EqualTo(OutboundOperation.Download));
        Assert.That(entry.Provider, Is.EqualTo(OutboundProvider.YouTube));
        Assert.That(entry.Ok, Is.True);
    }

    [Test]
    public async Task TruncatedReleaseAssetReportsFailedTransfer()
    {
        _release.Failure = "interrupted";
        await CreateRuntime().CheckForUpdateAsync();
        Assert.That((await _journal.ReadAsync())[0].Ok, Is.False);
    }

    [Test]
    public async Task UpdateAuditsGitHubAndNetworkSelfTestUnderUpdateOperation()
    {
        var runtime = CreateRuntime();
        Assert.That(await runtime.CheckForUpdateAsync(), Is.EqualTo(ExtractorUpdateResult.Activated));
        Assert.That(_release.Requests.Count, Is.GreaterThan(1));
        var entries = await _journal.ReadAsync();
        Assert.That(entries.Select(e => e.Operation), Is.All.EqualTo(OutboundOperation.ExtractorUpdate));
        Assert.That(entries.Count(e => e.Provider == OutboundProvider.GitHub), Is.EqualTo(1));
        Assert.That(entries.Count(e => e.Provider == OutboundProvider.YouTubeMusic), Is.EqualTo(1));
        Assert.That(entries.All(e => e.Ok), Is.True);
    }

    [Test]
    public async Task AutomaticCheckFailureIsAuditedAndWaitsForNextDay()
    {
        _release.Failure = "forbidden";
        var runtime = CreateRuntime();
        Assert.That(await runtime.CheckAutomaticallyAsync(default), Is.EqualTo(ExtractorUpdateResult.TryLater));
        Assert.That(await runtime.CheckAutomaticallyAsync(default), Is.Null);
        Assert.That((await _journal.ReadAsync()).Single().Ok, Is.False);
        _clock.Advance(TimeSpan.FromDays(1));
        await runtime.CheckAutomaticallyAsync(default);
        Assert.That(await _journal.ReadAsync(), Has.Count.EqualTo(2));
    }

    [Test]
    public async Task FirstRunUsesBundledBytecodeAndRequiresNoNetwork()
    {
        _network = false;
        var runtime = CreateRuntime();
        Assert.That(_host.PythonPreparations, Is.Zero);

        var lines = await ReadAsync(runtime, BundledId);
        Assert.Multiple(() =>
        {
            Assert.That(lines.Select(line => line.Text), Is.EqualTo(new[] { Bundled }));
            Assert.That(_release.Requests, Is.Empty);
            Assert.That(_host.Runs.Single().Compiled, Is.True);
            Assert.That(_host.PythonPreparations, Is.EqualTo(1));
            Assert.That(runtime.ActiveVersion.Id, Is.EqualTo(BundledId));
        });
    }

    [TestCase("pinned.sig", false, "Ok")]
    [TestCase("foreign.sig", false, "BadSignature")]
    [TestCase("corrupt", false, "BadSignature")]
    [TestCase(null, false, "NoSignature")]
    [TestCase("pinned.sig", true, "HashMismatch")]
    public void ReleaseVerifierAcceptsOnlyMatchingPinnedSignatureAndHash(string? signatureFile, bool wrongHash, string expected)
    {
        var signature = signatureFile switch
        {
            null => null,
            "corrupt" => File.ReadAllBytes(Path.Combine(Fixtures, "pinned.sig"))[..100],
            _ => File.ReadAllBytes(Path.Combine(Fixtures, signatureFile)),
        };
        var filename = Path.Combine(Fixtures, wrongHash ? "fingerprint.txt" : "payload.txt");
        var sums = File.ReadAllBytes(Path.Combine(Fixtures, GitHubExtractorReleases.Hashes));

        Assert.Multiple(() =>
        {
            Assert.That(ReleaseVerifier.Verify(Key, Fingerprint, sums, signature, filename).ToString(), Is.EqualTo(expected));
            Assert.That(ReleaseVerifier.Verify(Key, new string('0', 40), sums, signature, filename),
                Is.EqualTo(signature is null ? ReleaseCheck.NoSignature : ReleaseCheck.BadSignature));
        });
    }

    [TestCase("foreign.sig", ExtractorUpdateResult.BadSignature)]
    [TestCase("missing-signature", ExtractorUpdateResult.BadSignature)]
    [TestCase("wrong-hash", ExtractorUpdateResult.HashMismatch)]
    [TestCase("missing-asset", ExtractorUpdateResult.MissingAsset)]
    [TestCase("wrong-url", ExtractorUpdateResult.MissingAsset)]
    [TestCase("forbidden", ExtractorUpdateResult.TryLater)]
    [TestCase("interrupted", ExtractorUpdateResult.Failed)]
    [TestCase("wrong-metadata", ExtractorUpdateResult.Failed)]
    public async Task FailedUpdatesLeaveActiveUntouchedAndDeletePartialFiles(string failure, ExtractorUpdateResult expected)
    {
        _release.Failure = failure;
        var runtime = CreateRuntime();

        Assert.That(await runtime.CheckForUpdateAsync(), Is.EqualTo(expected));

        Assert.Multiple(() =>
        {
            Assert.That(runtime.ActiveVersion.Id, Is.EqualTo(BundledId));
            Assert.That(runtime.Status.LastCheck?.Result, Is.EqualTo(expected));
            Assert.That(Directory.GetDirectories(_versions).Select(Path.GetFileName), Is.EqualTo(new[] { BundledId }));
            Assert.That(_host.Runs, Is.Empty, "Unverified bytes must not reach Python.");
        });
    }

    [Test]
    public async Task PartialFilesLeftByAStoppedProcessAreRemovedBeforeRetry()
    {
        var runtime = CreateRuntime();
        var incoming = Directory.CreateDirectory(Path.Combine(_versions, ".incoming"));
        await File.WriteAllTextAsync(Path.Combine(incoming.FullName, "yt-dlp"), "partial");

        Assert.That(await runtime.CheckForUpdateAsync(), Is.EqualTo(ExtractorUpdateResult.Activated));

        Assert.That(Directory.Exists(incoming.FullName), Is.False);
    }

    [Test]
    public async Task SignedUpdateRunsVersionThenResolutionThenCompilesAndActivates()
    {
        var runtime = CreateRuntime();
        _host.RunHook = (run, _) =>
        {
            Assert.That(runtime.ActiveVersion.Id, Is.EqualTo(BundledId));
            Assert.That(_host.Compiled, Has.Count.EqualTo(1), "Only the bundled version is compiled during the candidate self-test.");
            return Task.CompletedTask;
        };

        Assert.That(await runtime.CheckForUpdateAsync(), Is.EqualTo(ExtractorUpdateResult.Activated));
        Assert.Multiple(() =>
        {
            Assert.That(runtime.ActiveVersion.Id, Is.EqualTo(December));
            Assert.That(runtime.Status.Previous?.Id, Is.EqualTo(BundledId));
            Assert.That(_host.Runs[0].Args, Is.EqualTo(new[] { "--version" }));
            Assert.That(_host.Runs[1].Args, Does.Contain("--simulate").And.Contain("--dump-single-json")
                .And.Contain("bestaudio/best").And.Contain(SelfTestUrl));
            Assert.That(_host.Runs.All(run => !run.Compiled), Is.True);
            Assert.That(_release.Requests.Select(uri => uri.Segments[^1]), Is.EqualTo(new[]
            {
                "latest", GitHubExtractorReleases.Hashes, GitHubExtractorReleases.Signature, ExtractorVersionStore.Zipapp,
            }));
        });

        _host.RunHook = null;
        _release.Requests.Clear();
        Assert.That(await runtime.CheckForUpdateAsync(), Is.EqualTo(ExtractorUpdateResult.Current));
        Assert.That(_release.Requests, Has.Count.EqualTo(1));
    }

    [TestCase("version")]
    [TestCase("cannot-spawn")]
    [TestCase("wrong-version")]
    [TestCase("invalid-json")]
    [TestCase("resolve")]
    [TestCase("compile")]
    public async Task FailedSelfTestOrCompilationDoesNotActivateCandidate(string failure)
    {
        _host.Failure = failure;
        var runtime = CreateRuntime();

        Assert.That(await runtime.CheckForUpdateAsync(), Is.EqualTo(ExtractorUpdateResult.SelfTestFailed));

        Assert.Multiple(() =>
        {
            Assert.That(runtime.ActiveVersion.Id, Is.EqualTo(BundledId));
            Assert.That(Directory.GetDirectories(_versions), Has.Length.EqualTo(1));
        });
    }

    [Test]
    public async Task SelfTestTimesOutWithoutActivatingCandidate()
    {
        _host.RunHook = (run, token) =>
        {
            _clock.Advance(TimeSpan.FromSeconds(61));
            return Task.Delay(Timeout.InfiniteTimeSpan, token);
        };
        var runtime = CreateRuntime();

        Assert.That(await runtime.CheckForUpdateAsync(), Is.EqualTo(ExtractorUpdateResult.SelfTestFailed));
        Assert.That(runtime.ActiveVersion.Id, Is.EqualTo(BundledId));
    }

    [TestCase("ERROR: [youtube] lYBUbBu4W08: Sign in to confirm you’re not a bot. Use --cookies-from-browser", ExtractorUpdateResult.WaitingForNetwork)]
    [TestCase("ERROR: [youtube] lYBUbBu4W08: Unable to download API page: HTTP Error 429: Too Many Requests", ExtractorUpdateResult.WaitingForNetwork)]
    [TestCase("WARNING: [youtube] HTTP Error 429: Too Many Requests. Retrying", ExtractorUpdateResult.SelfTestFailed)]
    [TestCase("ERROR: [youtube] lYBUbBu4W08: Signature extraction failed", ExtractorUpdateResult.SelfTestFailed)]
    public async Task ARefusalOfYouTubeSaysNothingAboutTheNewVersion(string line, ExtractorUpdateResult expected)
    {
        var runtime = CreateRuntime();
        _host.Failure = line;

        Assert.That(await runtime.CheckForUpdateAsync(), Is.EqualTo(expected));
        Assert.That(File.Exists(Path.Combine(_versions, ".verified", "tag")), Is.EqualTo(expected == ExtractorUpdateResult.WaitingForNetwork));
    }

    [Test]
    public async Task OnlyVerifiedFilesSurviveNetworkLossDuringSelfTestAcrossRestart()
    {
        var runtime = CreateRuntime();
        _host.Failure = "network";
        Assert.That(await runtime.CheckForUpdateAsync(), Is.EqualTo(ExtractorUpdateResult.WaitingForNetwork));
        Assert.Multiple(() =>
        {
            Assert.That(Directory.Exists(Path.Combine(_versions, ".verified")), Is.True);
            Assert.That(Directory.Exists(Path.Combine(_versions, ".incoming")), Is.False);
            Assert.That(runtime.ActiveVersion.Id, Is.EqualTo(BundledId));
        });

        _host.Failure = null;
        _release.Requests.Clear();
        runtime = CreateRuntime();
        Assert.That(await runtime.CheckForUpdateAsync(), Is.EqualTo(ExtractorUpdateResult.Activated));
        Assert.That(_release.Requests, Has.Count.EqualTo(1), "Only release metadata should be requested again.");
    }

    [Test]
    public async Task ManualChecksWorkWhenAutomaticChecksAreDisabledAndOfflineIsVisible()
    {
        var runtime = CreateRuntime();
        runtime.SetAutomaticUpdates(false);
        runtime.SetChannel(ExtractorChannel.Nightly);
        _release.Tag = Nightly;
        _network = false;

        Assert.That(await runtime.CheckAutomaticallyAsync(default), Is.Null);
        Assert.That(await runtime.CheckForUpdateAsync(), Is.EqualTo(ExtractorUpdateResult.NoNetwork));
        Assert.That(_release.Requests, Is.Empty);
        Assert.That(runtime.ActiveVersion.Id, Is.EqualTo(BundledId));

        _network = true;
        Assert.That(await runtime.CheckForUpdateAsync(), Is.EqualTo(ExtractorUpdateResult.Activated));
        Assert.That(_release.Requests[0].AbsolutePath, Is.EqualTo("/repos/yt-dlp/yt-dlp-nightly-builds/releases/latest"));
        var restored = CreateRuntime().Status;
        Assert.Multiple(() =>
        {
            Assert.That(restored.Channel, Is.EqualTo(ExtractorChannel.Nightly));
            Assert.That(restored.AutomaticUpdates, Is.False);
            Assert.That(restored.LastCheck?.Time, Is.EqualTo(_clock.GetUtcNow()));
        });
    }

    [Test]
    public async Task AutomaticChecksRespectTheFlexWindowAcrossRestart()
    {
        var started = _clock.GetUtcNow();
        var runtime = CreateRuntime();
        _host.RunHook = (_, _) =>
        {
            _clock.Advance(TimeSpan.FromSeconds(15));
            return Task.CompletedTask;
        };
        Assert.That(await runtime.CheckAutomaticallyAsync(default), Is.EqualTo(ExtractorUpdateResult.Activated));
        Assert.That(runtime.Status.LastCheck?.Time, Is.EqualTo(started + TimeSpan.FromSeconds(30)));

        _clock.SetUtcNow(started + TimeSpan.FromHours(22));
        runtime = CreateRuntime();
        _release.Requests.Clear();
        Assert.That(await runtime.CheckAutomaticallyAsync(default), Is.Null);
        Assert.That(_release.Requests, Is.Empty);

        var early = started + ExtractorRuntime.CheckInterval - ExtractorRuntime.CheckFlex;
        _clock.SetUtcNow(early);
        Assert.That(await runtime.CheckAutomaticallyAsync(default), Is.EqualTo(ExtractorUpdateResult.Current));
        Assert.That(_release.Requests, Has.Count.EqualTo(1));

        _clock.Advance(TimeSpan.FromHours(23.5));
        Assert.That(await runtime.CheckAutomaticallyAsync(default), Is.EqualTo(ExtractorUpdateResult.Current));
        Assert.That(_release.Requests, Has.Count.EqualTo(2));
    }

    [Test]
    public async Task InterruptedPointerWriteKeepsTheOldCompleteVersionThenCleansOrphan()
    {
        var normal = CreateRuntime();
        await normal.EnsureReadyAsync();
        var interrupted = CreateRuntime(replace: (_, _) => throw new IOException("stopped before rename"));

        Assert.That(await interrupted.CheckForUpdateAsync(), Is.EqualTo(ExtractorUpdateResult.Failed));
        Assert.Multiple(() =>
        {
            Assert.That(interrupted.ActiveVersion.Id, Is.EqualTo(BundledId));
            Assert.That(File.Exists(Path.Combine(_versions, "active.json.tmp")), Is.True);
            Assert.That(Directory.Exists(Path.Combine(_versions, December)), Is.True);
        });

        var restarted = CreateRuntime();
        Assert.That(await ReadAsync(restarted, restarted.ActiveVersion.Id), Is.EqualTo(new[] { new ExtractorLine(ExtractorStream.Stdout, Bundled) }));
        Assert.That(Directory.Exists(Path.Combine(_versions, December)), Is.False);
        Assert.That(File.Exists(Path.Combine(_versions, "active.json.tmp")), Is.False);
        Assert.That(await restarted.CheckForUpdateAsync(), Is.EqualTo(ExtractorUpdateResult.Activated));
    }

    [Test]
    public async Task HoldsFollowPersistedJobsAcrossRestartAndRetriesPinTheCurrentVersion()
    {
        var runtime = CreateRuntime();
        Assert.That(await runtime.CheckForUpdateAsync(), Is.EqualTo(ExtractorUpdateResult.Activated));
        var jobVersion = await runtime.PinActiveVersionAsync((version, _) =>
        {
            _references.Held.Add(version.Id);
            return Task.CompletedTask;
        });

        _release.Tag = Nightly;
        Assert.That(await runtime.CheckForUpdateAsync(), Is.EqualTo(ExtractorUpdateResult.Activated));
        Assert.That(await runtime.RollbackAsync(), Is.True);
        Assert.That(await runtime.RollbackAsync(), Is.True);
        Assert.That(await runtime.RollbackAsync(), Is.False);
        Assert.That(Directory.Exists(Path.Combine(_versions, Nightly)), Is.False);
        Assert.That(Directory.Exists(Path.Combine(_versions, jobVersion.Id)), Is.True);

        runtime = CreateRuntime();
        Assert.That(await ReadAsync(runtime, jobVersion.Id), Is.EqualTo(new[] { new ExtractorLine(ExtractorStream.Stdout, December) }));
        var retry = await runtime.PinActiveVersionAsync((version, _) =>
        {
            _references.Held.Clear();
            _references.Held.Add(version.Id);
            return Task.CompletedTask;
        });
        Assert.That(retry.Id, Is.EqualTo(BundledId));
        await ReadAsync(runtime, retry.Id);
        Assert.That(Directory.Exists(Path.Combine(_versions, jobVersion.Id)), Is.False);
    }

    [Test]
    public async Task InterruptedReaderCancelsProcessAndKeepsItsVersionUntilExit()
    {
        var runtime = CreateRuntime();
        await runtime.CheckForUpdateAsync();
        var processStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var processStopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _host.RunHook = async (run, token) =>
        {
            if (!run.Compiled)
                return;

            processStarted.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            finally
            {
                processStopped.TrySetResult();
            }
        };
        using var cancel = new CancellationTokenSource();
        var run = ReadAsync(runtime, December, cancel.Token);
        await processStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(await runtime.RollbackAsync(), Is.True);
        Assert.That(Directory.Exists(Path.Combine(_versions, December)), Is.True);

        await cancel.CancelAsync();
        Assert.That(async () => await run, Throws.InstanceOf<OperationCanceledException>());
        Assert.Multiple(() =>
        {
            Assert.That(processStopped.Task.IsCompletedSuccessfully, Is.True);
            Assert.That(Directory.Exists(Path.Combine(_versions, December)), Is.False);
        });
    }

    [Test]
    public async Task CancelledRunIsJournaledAsCancelled()
    {
        var runtime = CreateRuntime();
        await runtime.EnsureReadyAsync();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _host.RunHook = async (run, token) =>
        {
            if (!run.Args.Contains("--version"))
                return;

            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        };
        using var cancel = new CancellationTokenSource();
        var run = ReadAsync(runtime, BundledId, cancel.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await cancel.CancelAsync();
        Assert.That(async () => await run, Throws.InstanceOf<OperationCanceledException>());
        var entry = (await _journal.ReadAsync()).Single(e => e.Operation == OutboundOperation.Download);
        Assert.Multiple(() =>
        {
            Assert.That(entry.Cancelled, Is.True);
            Assert.That(entry.Ok, Is.False);
        });
    }

    [Test]
    public async Task CopyLookupCanRunWhileTwoDownloadsAreInProgress()
    {
        var runtime = CreateRuntime();
        var timeout = TimeSpan.FromSeconds(5);
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishDownloads = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _host.RunHook = async (run, token) =>
        {
            if (run.Args.Contains("first-album"))
                firstStarted.TrySetResult();
            else if (run.Args.Contains("second-album"))
                secondStarted.TrySetResult();
            else
                return;
            await finishDownloads.Task.WaitAsync(token);
        };

        async Task Run(OutboundIntent intent, string input, CancellationToken token = default)
        {
            await foreach (var _ in runtime.RunAsync(intent, OutboundProvider.YouTubeMusic, [input], _root, BundledId, token)) { }
        }

        var first = Run(OutboundIntent.SelectedDownload(false), "first-album");
        var second = Task.CompletedTask;
        try
        {
            await firstStarted.Task.WaitAsync(timeout);
            second = Run(OutboundIntent.SelectedDownload(false), "second-album");
            await secondStarted.Task.WaitAsync(timeout);
            using var lookupTimeout = new CancellationTokenSource(timeout);
            await Run(OutboundIntent.FindSelectedCopies, "--flat-playlist", lookupTimeout.Token);
            Assert.That(first.IsCompleted || second.IsCompleted, Is.False);
        }
        finally
        {
            finishDownloads.TrySetResult();
            await Task.WhenAll(first, second).WaitAsync(timeout);
        }
    }

    [Test]
    public async Task ProcessOutputIncludesBothStreamsBeforeReportingNonzeroExit()
    {
        var runtime = CreateRuntime();
        _host.Failure = "nonzero";
        var lines = new List<ExtractorLine>();

        Assert.That(async () =>
        {
            await foreach (var line in runtime.RunAsync(OutboundIntent.SelectedDownload(false), OutboundProvider.YouTube, ["--version"], _root, BundledId))
                lines.Add(line);
        }, Throws.TypeOf<ExtractorProcessException>().With.Property("ExitCode").EqualTo(2));
        Assert.That(lines.Select(line => line.Stream), Is.EqualTo(new[] { ExtractorStream.Stdout, ExtractorStream.Stderr }));
    }

    [TestCase("2026.12.08", null, "bundled-2026.12.08", false)]
    [TestCase("2026.11.23", null, December, true)]
    [TestCase(December, null, December, true)]
    [TestCase("2026.10.26", "wrong-version", "bundled-2026.10.26", true)]
    public async Task ChangedApkUsesNewerBundleOrRetestsDownloadedVersion(string bundle, string? failure,
        string expected, bool retested)
    {
        await CreateRuntime().CheckForUpdateAsync();
        _host.Runs.Clear();
        _host.Failure = failure;
        var runtime = CreateRuntime("second", bundle);
        await runtime.EnsureReadyAsync();

        Assert.Multiple(() =>
        {
            Assert.That(runtime.ActiveVersion.Id, Is.EqualTo(expected));
            Assert.That(_host.Runs.Any(run => run.Compiled && run.Args.Contains("--version")), Is.EqualTo(retested));
            if (!retested)
                Assert.That(runtime.Status.Previous?.Id, Is.EqualTo(December));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ChangedApkDefersNetworkValidationUntilAnUpdateCheck(bool restart)
    {
        await CreateRuntime().CheckForUpdateAsync();
        var runtime = CreateRuntime("second");
        _host.Runs.Clear();
        var before = (await _journal.ReadAsync()).Count;
        await runtime.EnsureReadyAsync();
        Assert.That(_host.Runs.Single().Args, Is.EqualTo(new[] { "--version" }));
        Assert.That((await _journal.ReadAsync()).Count, Is.EqualTo(before));
        Assert.That(ReadApkKey(), Is.EqualTo("first"));

        _host.Failure = "network";
        Assert.That(await runtime.CheckForUpdateAsync(), Is.EqualTo(ExtractorUpdateResult.WaitingForNetwork));
        Assert.That(ReadApkKey(), Is.EqualTo("first"));
        Assert.That(runtime.ActiveVersion.Id, Is.EqualTo(December));

        if (restart)
            runtime = CreateRuntime("second");
        _host.Failure = null;
        Assert.That(await runtime.CheckForUpdateAsync(), Is.EqualTo(ExtractorUpdateResult.Current));
        Assert.That(ReadApkKey(), Is.EqualTo("second"));
    }

    [Test]
    public async Task DisabledYouTubeMusicStopsCandidateSelfTestBeforeItsNetworkProbe()
    {
        new ExternalServices(_settings).SetEnabled(OutboundProvider.YouTubeMusic, false);
        var runtime = CreateRuntime();
        Assert.That(await runtime.CheckForUpdateAsync(), Is.EqualTo(ExtractorUpdateResult.Failed));
        Assert.That(_host.Runs.Any(run => run.Args.Contains("--simulate")), Is.False);
        Assert.That((await _journal.ReadAsync()).Select(e => e.Provider), Is.All.EqualTo(OutboundProvider.GitHub));
        Assert.That(runtime.ActiveVersion.Id, Is.EqualTo(BundledId));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task TurningOffWhatTheSelfTestNeedsDoesNotRejectTheNewVersion(bool automatic)
    {
        var runtime = CreateRuntime();
        _host.RunHook = (run, token) => TurnOffDuringTheProbe(runtime, run, token, automatic);

        var result = automatic ? await runtime.CheckAutomaticallyAsync(CancellationToken.None) : await runtime.CheckForUpdateAsync();

        Assert.That(result, Is.EqualTo(ExtractorUpdateResult.Failed));
        Assert.That(File.Exists(Path.Combine(_versions, ".verified", "tag")), Is.True, "the checked files wait for the next check");
    }

    [Test]
    public async Task TurningOffYouTubeDuringTheTestAfterAnAppUpdateKeepsTheDownloadedVersion()
    {
        await CreateRuntime().CheckForUpdateAsync();
        var runtime = CreateRuntime("second");
        _host.RunHook = (run, token) => TurnOffDuringTheProbe(runtime, run, token, automatic: false);

        Assert.That(await runtime.CheckForUpdateAsync(), Is.EqualTo(ExtractorUpdateResult.Failed));

        Assert.That(runtime.ActiveVersion.Id, Is.EqualTo(December));
        Assert.That(ReadApkKey(), Is.EqualTo("first"), "the version is tested again when YouTube is on");
    }

    private Task TurnOffDuringTheProbe(ExtractorRuntime runtime, Run run, CancellationToken token, bool automatic)
    {
        if (!run.Args.Contains("--simulate"))
            return Task.CompletedTask;
        if (automatic)
            runtime.SetAutomaticUpdates(false);
        else
            _services.SetEnabled(OutboundProvider.YouTubeMusic, false);
        token.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    private string? ReadApkKey()
    {
        using var pointer = JsonDocument.Parse(File.ReadAllText(Path.Combine(_versions, "active.json")));
        return pointer.RootElement.GetProperty("apk").GetString();
    }

    [Test]
    public async Task SameApkRestartDoesNotUndoRollbackToAnOlderThanBundledVersion()
    {
        var runtime = CreateRuntime();
        _release.Tag = "2026.10.26";
        await runtime.CheckForUpdateAsync();
        _release.Tag = December;
        await runtime.CheckForUpdateAsync();
        Assert.That(await runtime.RollbackAsync(), Is.True);

        var restarted = CreateRuntime();
        await restarted.EnsureReadyAsync();
        Assert.That(restarted.ActiveVersion.Id, Is.EqualTo("2026.10.26"));
    }

    [Test]
    public async Task YouTubeSourceRoutesTheDownloadThroughTheBoundaryAndUpdatesItsHealth()
    {
        var runtime = CreateRuntime();
        var health = new YouTubeHealth(_library.Writer, _clock);
        var albums = new YouTubeAlbums(new(new OutboundHttpClientFactory(_boundary), health), _library.Log.For<YouTubeAlbums>());
        var source = new YouTubeSource(runtime, albums, health, _library.Log.For<YouTubeSource>());
        var engine = new YtDlpDownloadEngine(runtime, _library.Log.For<YtDlpDownloadEngine>(), [source]);
        var job = new DownloadJob { Kind = DownloadKind.Link, Link = new(LinkType.Track), Source = "YouTubeMusic", Url = SelfTestUrl, TargetRef = SelfTestUrl };
        _host.Failure = "network";
        Assert.ThrowsAsync<EngineFailedException>(async () =>
        {
            await foreach (var _ in engine.RunAsync(new(job, [job]), _root, BundledId, default)) { }
        });
        var entry = (await _journal.ReadAsync()).Single();
        Assert.That((entry.Operation, entry.Provider), Is.EqualTo((OutboundOperation.Download, OutboundProvider.YouTubeMusic)));
        var state = await health.ReadAsync();
        Assert.That((state.Total, state.Blocked), Is.EqualTo((1, true)));
    }

    [Test]
    public async Task ActiveLiveBroadcastOffersRetryLaterWithoutStartingATransfer()
    {
        await using var h = await Acquisition.DownloadHarness.CreateAsync();
        var engine = new YtDlpDownloadEngine(CreateRuntime(), _library.Log.For<YtDlpDownloadEngine>());
        h.Runner = new DownloadRunner(h.Store, engine, h.Verifier, h.Publishing, h.Library.Storage, h.Network, h.Files,
            h.Safety.Directories, h.Library.Log.For<DownloadRunner>(), Acquisition.DownloadHarness.Fast);
        _host.Output = new(ExtractorStream.Stdout, "PMCHECK\t" + """{"id":"live","live_status":"is_live"}""");
        var id = await h.Coordinator.EnqueueAsync(DownloadLinks.Parse("https://youtu.be/live")!.Request(true));
        await h.RunAsync();
        var job = await h.JobAsync(id);
        Assert.That((job.State, job.Reason, job.ErrorDetail), Is.EqualTo((DownloadState.Failed, DownloadReason.Live, "is_live")));
        Assert.That(DownloadActions.For(job).First(), Is.EqualTo(DownloadAction.RetryLater));
        Assert.That(h.Safety.LibraryFiles(), Is.Empty);
    }

    [Test]
    public async Task RejectedTransferDoesNotLeaveBytesForARetry()
    {
        await using var h = await Acquisition.DownloadHarness.CreateAsync();
        var engine = new YtDlpDownloadEngine(CreateRuntime(), _library.Log.For<YtDlpDownloadEngine>());
        h.Runner = new DownloadRunner(h.Store, engine, h.Verifier, h.Publishing, h.Library.Storage, h.Network, h.Files,
            h.Safety.Directories, h.Library.Log.For<DownloadRunner>(), Acquisition.DownloadHarness.Fast);
        string? partial = null;
        _host.RunHook = (run, _) =>
        {
            var folder = Path.GetDirectoryName(run.Args[run.Args.ToList().IndexOf("-o") + 1])!;
            Directory.CreateDirectory(folder);
            partial = Path.Combine(folder, "rejected.webm.part");
            File.WriteAllText(partial, "unverified transfer");
            return Task.CompletedTask;
        };
        _host.Output = new(ExtractorStream.Stdout, ExtractorResultHosts.Redirect + "\"https://example.invalid/audio\"");
        var id = await h.Coordinator.EnqueueAsync(DownloadLinks.Parse(SelfTestUrl)!.Request(true));

        await h.RunAsync();

        Assert.That((await h.JobAsync(id)).Reason, Is.EqualTo(DownloadReason.Blocked));
        Assert.That(h.Safety.LibraryFiles(), Is.Empty);
        Assert.That(partial, Is.Not.Null);
        Assert.That(File.Exists(partial), Is.False);
    }

    [Test]
    public async Task IndexedStartOnAnUnknownAddressRequestsFlatDiscovery()
    {
        var runtime = CreateRuntime();
        _host.Output = new(ExtractorStream.Stdout, "PMMETA\t" +
            """{"id":"one","playlist_index":1,"webpage_url":"https://example.test/one","url":"https://example.test/media"}""");
        var job = new DownloadJob { Kind = DownloadKind.Link, Link = new(LinkType.Unknown), Url = "https://example.test/list", Source = "example.test" };
        var engine = new YtDlpDownloadEngine(runtime, _library.Log.For<YtDlpDownloadEngine>());
        var events = new List<EngineEvent>();
        await foreach (var item in engine.RunAsync(new(job, [job]), _root, BundledId, default)) events.Add(item);
        Assert.That(events.Single(), Is.TypeOf<PlaylistDiscovered>());
        var args = _host.Runs.Last().Args.ToList();
        Assert.That(args[args.IndexOf("--playlist-end") + 1], Is.EqualTo((LinkOutput.DiscoveryLimit + 1).ToString()));
    }

    [TestCase("example.test", OutboundProvider.ExtractorSite)]
    [TestCase("YouTube", OutboundProvider.YouTube)]
    public async Task UnsupportedSitesDoNotRollBackThePinnedExtractor(string source, OutboundProvider provider)
    {
        var runtime = CreateRuntime();
        await runtime.RecordExtractionAsync(BundledId, "previous success", ExtractionOutcome.Success);
        await runtime.CheckForUpdateAsync();
        _host.Failure = "impersonation";
        var engine = new YtDlpDownloadEngine(runtime, NullLogger<YtDlpDownloadEngine>.Instance);
        for (var i = 0; i < 3; i++)
        {
            var url = source == "YouTube" ? $"https://youtube.com/watch?v={i}" : $"https://example.test/track/{i}";
            var job = new DownloadJob { Source = source, TargetRef = url, Url = url, Kind = DownloadKind.Link, Link = new(LinkType.Unknown) };
            var failure = Assert.ThrowsAsync<EngineFailedException>(async () =>
            {
                await foreach (var _ in engine.RunAsync(new(job, [job]), _root, December, default)) { }
            });
            Assert.That(failure!.Error, Is.EqualTo(EngineError.Unsupported));
        }
        Assert.That(runtime.ActiveVersion.Id, Is.EqualTo(December));
        var downloads = (await _journal.ReadAsync()).Where(e => e.Operation == OutboundOperation.Download).ToList();
        Assert.That(downloads, Has.Count.EqualTo(3));
        Assert.That(downloads.All(e => e.Provider == provider), Is.True);
    }

    [Test]
    public async Task AutomaticRollbackNeedsThreeDifferentBrokenLinksInLastFiveAndPreviousSuccess()
    {
        var runtime = CreateRuntime();
        await runtime.RecordExtractionAsync(BundledId, "old successful", ExtractionOutcome.Success);
        await runtime.CheckForUpdateAsync();

        await runtime.RecordExtractionAsync(December, "A", ExtractionOutcome.ExtractorBroken);
        await runtime.RecordExtractionAsync(December, "A", ExtractionOutcome.ExtractorBroken);
        await runtime.RecordExtractionAsync(December, "A", ExtractionOutcome.Network);
        await runtime.RecordExtractionAsync(December, "B", ExtractionOutcome.ExtractorBroken);
        await runtime.RecordExtractionAsync(December, "C", ExtractionOutcome.Blocked);
        Assert.That(runtime.ActiveVersion.Id, Is.EqualTo(December));

        runtime = CreateRuntime();
        await runtime.RecordExtractionAsync(December, "C", ExtractionOutcome.ExtractorBroken);

        Assert.Multiple(() =>
        {
            Assert.That(runtime.ActiveVersion.Id, Is.EqualTo(BundledId));
            Assert.That(runtime.Status.LastRollback, Is.EqualTo(new ExtractorRollback(December, Bundled, true, _clock.GetUtcNow())));
            Assert.That(Directory.Exists(Path.Combine(_versions, December)), Is.False);
        });

        _clock.Advance(TimeSpan.FromDays(1));
        Assert.That(await runtime.CheckAutomaticallyAsync(default), Is.EqualTo(ExtractorUpdateResult.Rejected));
        Assert.That(await runtime.CheckForUpdateAsync(), Is.EqualTo(ExtractorUpdateResult.Activated));
    }

    [TestCase(false, 0, false)]
    [TestCase(true, 73, false)]
    [TestCase(true, 72, true)]
    public async Task AutomaticRollbackUsesPersistedPreviousSuccessAndActivationTime(bool priorSuccess, int hours, bool rollsBack)
    {
        var runtime = CreateRuntime();
        if (priorSuccess)
            await runtime.RecordExtractionAsync(BundledId, "previous link", ExtractionOutcome.Success);
        await runtime.CheckForUpdateAsync();
        _clock.Advance(TimeSpan.FromHours(hours));
        await runtime.RecordExtractionAsync(December, "A", ExtractionOutcome.ExtractorBroken);
        await runtime.RecordExtractionAsync(December, "B", ExtractionOutcome.ExtractorBroken);
        await runtime.RecordExtractionAsync(December, "C", ExtractionOutcome.ExtractorBroken);

        Assert.That(runtime.Status.LastRollback?.Automatic ?? false, Is.EqualTo(rollsBack));
    }

    [Test]
    public async Task AnOldFailureOutsideLastFiveDoesNotCount()
    {
        var runtime = CreateRuntime();
        await runtime.RecordExtractionAsync(BundledId, "previous link", ExtractionOutcome.Success);
        await runtime.CheckForUpdateAsync();
        await runtime.RecordExtractionAsync(December, "A", ExtractionOutcome.ExtractorBroken);
        for (var index = 0; index < 3; index++)
            await runtime.RecordExtractionAsync(December, "noise", ExtractionOutcome.Success);

        await runtime.RecordExtractionAsync(December, "B", ExtractionOutcome.ExtractorBroken);
        await runtime.RecordExtractionAsync(December, "C", ExtractionOutcome.ExtractorBroken);
        Assert.That(runtime.ActiveVersion.Id, Is.EqualTo(December));
    }

    [Test]
    public async Task TheLookAndTheDownloadOfAnUpgradeGoOutAsTheirOwnOperation()
    {
        var runtime = CreateRuntime();
        await _services.QualityUpgrades.SetAsync(true);
        var intent = (await _services.QualityUpgrades.StartAsync(false, default))!;
        var directories = new AppDirectories(Path.Combine(_root, "files"), Path.Combine(_root, "no-backup"));
        _host.Output = new ExtractorLine(ExtractorStream.Stdout, """
            {"webpage_url":"https://music.youtube.com/watch?v=video000001","format_id":"251","acodec":"opus","abr":160,"filesize":3000000,"duration":180}
            """.Trim());

        var stream = await new PocketMusic.Core.Upgrades.UpgradeProbe(runtime, directories, NullLogger<PocketMusic.Core.Upgrades.UpgradeProbe>.Instance)
            .LookAsync("video000001", intent, CancellationToken.None);
        Assert.That((stream!.FormatId, stream.Size), Is.EqualTo(("251", (long?)3_000_000)));

        var store = new DownloadJobStore(_library.Writer, _clock, _library.Log.For<DownloadJobStore>());
        var (id, _) = await store.EnqueueAsync(new DownloadRequest(DownloadKind.Track,
            new DownloadItem("YouTubeMusic", "video000001", "https://music.youtube.com/watch?v=video000001", "A", "B")));
        var job = (await store.GetAsync(id))!;
        var unit = new DownloadUnit(job, [job]) { Upgrade = new UpgradeTransfer(intent, new EndlessBudget()) { LargestFile = 1000 } };
        _host.Output = new ExtractorLine(ExtractorStream.Stdout, "PMTRANSFER\t0\tvideo000001\t{\"downloaded_bytes\":10}");
        Assert.ThrowsAsync<EngineFailedException>(async () =>
        {
            await foreach (var _ in new YtDlpDownloadEngine(runtime, NullLogger<YtDlpDownloadEngine>.Instance)
                .RunAsync(unit, _root, runtime.ActiveVersion.Id, CancellationToken.None)) { }
        }, "the process of the test downloads nothing");

        var runs = _host.Runs.Where(run => run.Args.Any(arg => arg.Contains("video000001", StringComparison.Ordinal))).ToList();
        Assert.That(runs.Select(run => run.Args.Contains("--simulate")), Is.EqualTo(new[] { true, false }), "two separate processes");
        Assert.That(runs[1].Args, Does.Contain("--max-filesize"));
        Assert.That((await _journal.ReadAsync()).Select(e => (e.Operation, e.Provider)), Is.EqualTo(new (OutboundOperation?, OutboundProvider?)[]
            { (OutboundOperation.QualityUpgrade, OutboundProvider.YouTubeMusic) }), "one entry of the run, as for any selected download");
    }

    private sealed class EndlessBudget : ITransferBudget
    {
        public long Remaining => long.MaxValue;

        public Task<bool> ObserveAsync() => Task.FromResult(true);
    }

    private ExtractorRuntime CreateRuntime(string apk = "first", string bundle = Bundled, Action<string, string>? replace = null)
    {
        var logger = NullLogger<ExtractorRuntime>.Instance;
        var store = new ExtractorVersionStore(_versions, bundle, () => new MemoryStream(Encoding.UTF8.GetBytes(bundle)), logger, replace);
        return new ExtractorRuntime(store, _host, _references, _http, _boundary, Key, Fingerprint, SelfTestUrl, _root, apk,
            () => _network, _settings, _clock, logger);
    }

    private async Task<List<ExtractorLine>> ReadAsync(IExtractorRuntime runtime, string version, CancellationToken cancellationToken = default)
    {
        var lines = new List<ExtractorLine>();
        await foreach (var line in runtime.RunAsync(OutboundIntent.SelectedDownload(false), OutboundProvider.YouTube, ["--version"], _root, version, cancellationToken))
            lines.Add(line);
        return lines;
    }

    private sealed class FakeReferences : IExtractorVersionReferences
    {
        public HashSet<string> Held { get; } = [];

        public Task<IReadOnlyCollection<string>> GetUnfinishedVersionsAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyCollection<string>>(Held);
    }

    private sealed class FakeHost : IExtractorHost
    {
        public List<Run> Runs { get; } = [];
        public List<bool> Resident { get; } = [];
        public List<bool> Quiet { get; } = [];
        public List<string> Compiled { get; } = [];
        public Func<Run, CancellationToken, Task>? RunHook { get; set; }
        public Func<Task>? BeforeLaunch { get; set; }
        public string? Failure { get; set; }
        public ExtractorLine? Output { get; set; }
        public IReadOnlyList<ExtractorLine>? OutputLines { get; set; }
        public int PythonPreparations { get; private set; }

        public Task PreparePythonAsync(CancellationToken cancellationToken)
        {
            PythonPreparations++;
            return Task.CompletedTask;
        }

        public Task CompileAsync(string directory, CancellationToken cancellationToken)
        {
            if (Failure == "compile" && Path.GetFileName(directory) == ".verified")
                throw new IOException("Compilation failed.");

            Compiled.Add(directory);
            var module = Directory.CreateDirectory(Path.Combine(directory, "modules", "yt_dlp"));
            File.WriteAllText(Path.Combine(module.FullName, "__init__.py"), "");
            return Task.CompletedTask;
        }

        public async Task<int> RunAsync(string directory, bool compiled, IReadOnlyList<string> args, string stagingDir,
            Action<ExtractorLine> onLine, CancellationToken cancellationToken,
            Action? checkBeforeStart = null, ExtractorStopMode stopMode = ExtractorStopMode.Graceful, bool resident = false, Action? started = null, bool quiet = false)
        {
            Resident.Add(resident);
            Quiet.Add(quiet);
            if (BeforeLaunch is not null)
                await BeforeLaunch();
            checkBeforeStart?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            var run = new Run(compiled, args, stopMode);
            Runs.Add(run);
            if (Failure == "cannot-spawn")
                throw new IOException("Python could not start.");

            started?.Invoke();
            if (RunHook is not null)
                await RunHook(run, cancellationToken);

            var id = Path.GetFileName(directory);
            if (args.Contains("--version"))
            {
                var tag = id == ".verified"
                    ? File.ReadAllText(Path.Combine(directory, "tag"))
                    : ExtractorVersionStore.Describe(id).Number;
                onLine(new ExtractorLine(ExtractorStream.Stdout, Failure == "wrong-version" ? "2000.01.01" : tag));
                if (Failure == "nonzero")
                    onLine(new ExtractorLine(ExtractorStream.Stderr, "test error"));
                return Failure is "version" or "nonzero" ? 2 : 0;
            }

            if (Output is { } output)
            {
                onLine(output);
                return 0;
            }
            if (OutputLines is { } lines)
            {
                foreach (var line in lines)
                    onLine(line);
                return 0;
            }

            if (Failure == "impersonation")
            {
                onLine(new(ExtractorStream.Stderr, "ERROR: The extractor is attempting impersonation, but no impersonate target is available"));
                return 1;
            }

            if (Failure?.Contains(": ", StringComparison.Ordinal) == true)
            {
                onLine(new(ExtractorStream.Stderr, Failure));
                return 1;
            }

            if (Failure is "resolve" or "network")
            {
                if (Failure == "network")
                    onLine(new ExtractorLine(ExtractorStream.Stderr, "ERROR: Network is unreachable"));
                return 1;
            }

            onLine(new ExtractorLine(ExtractorStream.Stdout, Failure == "invalid-json" ? "{}" :
                """{"id":"lYBUbBu4W08","webpage_url":"https://www.youtube.com/watch?v=lYBUbBu4W08","url":"https://r1.googlevideo.com/stream"}"""));
            return 0;
        }
    }

    private sealed record Run(bool Compiled, IReadOnlyList<string> Args, ExtractorStopMode StopMode);

    private sealed class FakeRelease : HttpMessageHandler
    {
        public string? Failure { get; set; }
        public string Tag { get; set; } = December;
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            Requests.Add(uri);
            var name = uri.Segments[^1];
            if (name == "latest")
            {
                if (Failure == "forbidden")
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));

                var repository = uri.AbsolutePath.Split('/')[3];
                var names = new[] { "yt-dlp", GitHubExtractorReleases.Hashes, GitHubExtractorReleases.Signature, "yt-dlp.exe" };
                var assets = names
                    .Where(asset => !(Failure == "missing-signature" && asset == GitHubExtractorReleases.Signature)
                        && !(Failure == "missing-asset" && asset == "yt-dlp"))
                    .Select(asset => new
                    {
                        name = asset,
                        browser_download_url = Failure == "wrong-url" && asset == "yt-dlp"
                            ? $"https://other.invalid/{asset}"
                            : $"https://github.com/yt-dlp/{repository}/releases/download/{Tag}/{asset}",
                    });
                var json = Failure == "wrong-metadata" ? """{"tag_name":"../../escape","assets":[]}"""
                    : JsonSerializer.Serialize(new { tag_name = Tag, assets });
                return Respond(new StringContent(json));
            }

            if (Failure == "interrupted" && name == "yt-dlp")
                return Respond(new StreamContent(new BrokenStream()));

            var file = name switch
            {
                "yt-dlp" => Failure == "wrong-hash" ? "fingerprint.txt" : "payload.txt",
                GitHubExtractorReleases.Signature => Failure == "foreign.sig" ? "foreign.sig" : "pinned.sig",
                GitHubExtractorReleases.Hashes => GitHubExtractorReleases.Hashes,
                _ => throw new InvalidOperationException("Unexpected HTTP request."),
            };
            return Respond(new ByteArrayContent(File.ReadAllBytes(Path.Combine(Fixtures, file))));
        }

        private static Task<HttpResponseMessage> Respond(HttpContent content) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
    }

    private sealed class BrokenStream : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position > 0)
                throw new IOException("Download interrupted.");

            buffer.Span[0] = 0x42;
            Position++;
            return ValueTask.FromResult(1);
        }
    }
}
