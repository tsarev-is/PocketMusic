using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Analysis;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Upgrades;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Analysis;
using PocketMusic.Tests.DataSafety;
using PocketMusic.Tests.Health;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Search;

namespace PocketMusic.Tests.Upgrades;

/// <summary>
/// The bytes the phone counted, moved by the test.
/// </summary>
internal sealed class FakeTrafficMeter : ITrafficMeter
{
    private long _bytes = 1_000_000_000;

    /// <summary>
    /// Whether the system counts the traffic at all.
    /// </summary>
    public bool Supported { get; set; } = true;

    public long? TotalBytes => Supported ? Interlocked.Read(ref _bytes) : null;

    public void Add(long bytes) => Interlocked.Add(ref _bytes, bytes);
}

internal sealed class FakeUpgradeConditions : IUpgradeConditions
{
    public bool Metered { get; set; }

    public UpgradeBlocker Blocker { get; set; }
}

internal sealed class FakeUpgradeScheduler : IUpgradeScheduler
{
    public List<TimeSpan> Scheduled { get; } = [];

    public int Cancels { get; private set; }

    public void Schedule(TimeSpan delay) => Scheduled.Add(delay);

    public void Cancel() => Cancels++;
}

/// <summary>
/// YouTube Music without a network: what it is asked is written down, and each answer costs traffic.
/// </summary>
internal sealed class FakeUpgradeSource(FakeTrafficMeter meter) : IUpgradeSearch, IUpgradeProbe
{
    public List<string> Queries { get; } = [];

    public List<string> Looks { get; } = [];

    public Func<string, IReadOnlyList<RawResult>> Found { get; set; } = _ => [];

    public Func<string, ProbedStream?> Stream { get; set; } = _ => null;

    /// <summary>
    /// Runs before an answer, under the permission of the request.
    /// </summary>
    public Func<Task>? BeforeAnswer { get; set; }

    public int Requests => Queries.Count + Looks.Count;

    public async Task<IReadOnlyList<RawResult>> FindAsync(string query, OutboundIntent intent, CancellationToken token)
    {
        Queries.Add(query);
        return await AnswerAsync(() => Found(query), intent, token);
    }

    public async Task<ProbedStream?> LookAsync(string videoId, OutboundIntent intent, CancellationToken token)
    {
        Looks.Add(videoId);
        return await AnswerAsync(() => Stream(videoId), intent, token);
    }

    private async Task<T> AnswerAsync<T>(Func<T> answer, OutboundIntent intent, CancellationToken token)
    {
        meter.Add(100_000);
        if (BeforeAnswer is { } before)
            await before();
        token.ThrowIfCancellationRequested();
        intent.OwnerCancellation.ThrowIfCancellationRequested();
        return answer();
    }
}

/// <summary>
/// The pilot over a library, the download pipeline and the replacement journal, with a source, a phone and a traffic counter of the test.
/// </summary>
internal sealed class UpgradeRig : IAsyncDisposable
{
    private UpgradeRig(DownloadHarness h, ICrashPoint? crash, IDownloadEngine? engine, CopyCalibration? calibration)
    {
        H = h;
        Source = new FakeUpgradeSource(Meter);
        h.Verifier.Probe = _ => new MediaProbe(true, 2_008);
        Build(crash, engine, calibration);
    }

    public DownloadHarness H { get; }

    public TempLibrary Library => H.Library;

    public FakeTrafficMeter Meter { get; } = new();

    public FakeUpgradeConditions Conditions { get; } = new();

    public FakeUpgradeScheduler Scheduler { get; } = new();

    public FakeUpgradeSource Source { get; }

    public CopyVerificationStorageTests.Decoder Decoder { get; } = new();

    /// <summary>
    /// What the decoder measures in a downloaded copy.
    /// </summary>
    public int MeasuredKbps { get; set; } = 160;

    /// <summary>
    /// The run of the labelled hard negatives the next <see cref="Build"/> knows of.
    /// </summary>
    public HardNegatives? Negatives { get; set; }

    /// <summary>
    /// The look at the streams the next <see cref="Build"/> uses in place of <see cref="Source"/>.
    /// </summary>
    public IUpgradeProbe? Probe { get; set; }

    public ExternalServices Services { get; private set; } = null!;

    public FileSwapService Swaps { get; private set; } = null!;

    public ReplacementRejections Rejections { get; private set; } = null!;

    public BetterCopyOutcomes Outcomes { get; private set; } = null!;

    public BetterCopySearch Copies { get; private set; } = null!;

    public UpgradeBudget Budget { get; private set; } = null!;

    public BackgroundNetwork Network { get; private set; } = null!;

    public UpgradeSteps Steps { get; private set; } = null!;

    public UpgradePilot Pilot { get; private set; } = null!;

    public UpgradePilotWork Work { get; private set; } = null!;

    public static async Task<UpgradeRig> CreateAsync(ICrashPoint? crash = null, IDownloadEngine? engine = null, CopyCalibration? calibration = null) =>
        new(await DownloadHarness.CreateAsync(), crash, engine, calibration);

    /// <summary>
    /// Builds every service anew over the same database and disk, as after the process was killed. The copy check confirms
    /// «та же версия» for a pair the decoder of the test finds alike and refuses another recording; with a calibration given it is the check
    /// of the app under that calibration.
    /// </summary>
    public void Build(ICrashPoint? crash = null, IDownloadEngine? engine = null, CopyCalibration? calibration = null)
    {
        Services = new ExternalServices(new MemorySettings(), Library.Writer);
        calibration ??= CopyVerdictTests.AllProofs;
        var evidence = new CopyCheckEvidence(calibration.Passed, Negatives);
        var verifier = new CopyVerifier(Decoder, new ReplacementReviewStateTests.Conditions(), Library.Time, NullLogger<CopyVerifier>.Instance)
        {
            Calibration = calibration,
            Judge = (pair, current, candidate, clip) => CopyVerdict.Verdict(pair, current, candidate, clip, calibration) is var verdict
                && calibration == CopyVerdictTests.AllProofs && verdict.Decision == CopyDecision.NeedsReview
                    ? new CopyVerification(CopyDecision.SameVersion, CopyReason.None, CopyEvidence.SameEdition) : verdict,
        };
        Swaps = H.Safety.Swaps(crash, grants: Services, verifier: verifier, audio: Decoder);
        H.SharedSwaps = Swaps;
        Rejections = new ReplacementRejections(Library.Writer, Library.Time);
        var albums = new AlbumReplacement(Library.Writer, Swaps, H.Store, H.Safety.Directories, Rejections, Library.Time, Library.Log.For<AlbumReplacement>());
        Outcomes = new BetterCopyOutcomes(Library.Writer, Swaps, Rejections, Library.Tags, albums, Library.Log.For<BetterCopyOutcomes>(),
            new Measure(() => MeasuredKbps));
        H.Candidates = Outcomes;
        H.BuildRunner(engine: engine);
        Copies = new BetterCopySearch(Library.Writer, OnlineRig.Create(Library, new FakeSource(), H.Network), Rejections, Swaps, H.Coordinator, Library.Time,
            Library.Log.For<BetterCopySearch>());
        Budget = new UpgradeBudget(Library.Writer, Library.Time);
        Network = new BackgroundNetwork();
        Steps = new UpgradeSteps(Budget, Meter, Conditions, Network, Library.Time, Library.Log.For<UpgradeSteps>());
        Pilot = new UpgradePilot(Library.Writer, Budget, Services, H.Coordinator, Scheduler, Library.Time, evidence, Library.Log.For<UpgradePilot>());
        Work = new UpgradePilotWork(Library.Writer, Pilot, Budget, Steps, Conditions, Services, Source, Probe ?? Source, Copies, Rejections, H.Store, H.Runner,
            H.Coordinator, H.Files, H.Safety.Directories, Library.Time, evidence, Library.Log.For<UpgradePilotWork>());
    }

    /// <summary>
    /// A downloaded track whose file is measured: AAC 64 of the video <paramref name="video"/> unless told otherwise.
    /// </summary>
    public async Task<long> PublishAsync(string title, string video, bool clip = false, string codec = "aac", int kbps = 64)
    {
        var track = await ReplacementTargetTests.PublishAsync(H, title);
        var file = PrimaryFile(track);
        await Library.AnalysedAsync(file, codec, kbps);
        await Library.Writer.ExecuteAsync(c => c.Execute(
            "UPDATE provenance SET source_id = 'YouTubeMusic:' || @v, officiality = @o WHERE file_id = @f AND source = 'download'",
            ("@v", video), ("@o", clip ? "video" : "music_track"), ("@f", file)));
        return track;
    }

    /// <summary>
    /// The album track of a clip was learnt before.
    /// </summary>
    public Task KnownClipAsync(long track) => Library.Writer.ExecuteAsync(c => c.Execute(
        "INSERT INTO clip_counterpart (file_id, file_sha256, album_video_id, found_at) SELECT id, sha256, 'album000000', 1 FROM file WHERE id = @f",
        ("@f", PrimaryFile(track))));

    public long PrimaryFile(long track) => Library.Read(c => c.Scalar<long>(
        "SELECT file_id FROM track_file WHERE track_id = @t AND is_primary = 1", ("@t", track)));

    /// <summary>
    /// The owner's downloads the base time is measured on.
    /// </summary>
    public Task MeasuredAsync(int count = UpgradePilot.LeastSamples, long millis = 10_000) => Library.Writer.ExecuteAsync(c =>
    {
        for (var i = 0; i < count; i++)
            c.Execute("INSERT INTO download_latency (job_id, millis, finished_at) VALUES (@id, @ms, 1)", ("@id", 1_000_000 + i), ("@ms", millis));
    });

    /// <summary>
    /// Confirms a list and gives the consent, with the base time measured.
    /// </summary>
    public async Task StartAsync(params long[] tracks)
    {
        await MeasuredAsync();
        Assert.That(await Pilot.ConfirmAsync(tracks), Is.EqualTo(tracks.Length), "every track of the list suits a route");
        await Pilot.AllowAsync();
    }

    public async Task SpendAsync(int tracks, long bytes) => await Library.Writer.ExecuteAsync(c => c.Execute(
        "INSERT OR REPLACE INTO upgrade_budget (day_local, tracks, bytes_total) VALUES (@d, @t, @b)",
        ("@d", Library.Time.GetLocalNow().ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)), ("@t", tracks), ("@b", bytes)));

    public (string State, string? Outcome) Item(long track, string route = "format") => Library.Read(c => c.Query(
        "SELECT state, outcome FROM upgrade_pilot_track WHERE track_id = @t AND route = @r", r => (r.GetString(0), r.GetStringOrNull(1)),
        ("@t", track), ("@r", route)).Single());

    public async Task<DownloadJob> UpgradeAsync() => (await H.Store.GetUpgradesAsync()).Single();

    /// <summary>
    /// The stream of Opus a look finds, with the size it declares.
    /// </summary>
    public static ProbedStream Opus(long? size = 3_000_000, int kbps = 160) =>
        new("251", new QualityFacts("opus", kbps) { Evidence = QualityEvidence.Declared }, size, 2_008);

    /// <summary>
    /// A download of the fixture that costs traffic.
    /// </summary>
    public FakeEngine.Script Download(long bytes = 3_000_000) => (unit, root, token) => DownloadAsync(unit, root, bytes, token);

    private async IAsyncEnumerable<EngineEvent> DownloadAsync(DownloadUnit unit, string root, long bytes, [EnumeratorCancellation] CancellationToken token)
    {
        Meter.Add(bytes);
        await foreach (var item in DownloadContainerTests.Fixture(DownloadContainerTests.CuedWebm)(unit, root, token).WithCancellation(token))
            yield return item;
    }

    public ValueTask DisposeAsync() => H.DisposeAsync();

    private sealed class Measure(Func<int> kbps) : IAudioAnalyzer
    {
        public AudioMeasurements Analyze(string path, CancellationToken token) => CopyVerdictTests.Audio() with
        {
            Profile = new AudioFileProfile(kbps(), new NominalAudioProfile("opus", kbps())),
        };
    }
}
