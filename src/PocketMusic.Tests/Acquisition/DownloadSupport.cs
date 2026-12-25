using PocketMusic.Core.Analysis;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Platform;
using PocketMusic.Tests.DataSafety;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.Acquisition;

/// <summary>
/// The extractor process, played by a script: each call of <see cref="RunAsync"/> takes the next script, or downloads every track
/// of the unit as a tagged MP3 when no script is left.
/// </summary>
internal sealed class FakeEngine : IDownloadEngine
{
    public delegate IAsyncEnumerable<EngineEvent> Script(DownloadUnit unit, string root, CancellationToken cancellationToken);

    public Queue<Script> Scripts { get; } = new();

    public List<DownloadUnit> Units { get; } = [];

    public string Format { get; set; } = "251";

    public string ActiveVersion { get; set; } = "2026.11.01";

    public TaskCompletionSource? PinGate { get; set; }

    public int Pins { get; private set; }

    public List<string> Versions { get; } = [];

    public async Task<string> PinVersionAsync(Func<string, CancellationToken, Task> persist, CancellationToken cancellationToken)
    {
        Pins++;
        if (PinGate is { } gate)
        {
            await gate.Task.WaitAsync(cancellationToken);
        }

        var version = ActiveVersion;
        await persist(version, cancellationToken);
        return version;
    }

    public IAsyncEnumerable<EngineEvent> RunAsync(DownloadUnit unit, string stagingRoot, string version, CancellationToken cancellationToken)
    {
        Units.Add(unit);
        Versions.Add(version);
        return Scripts.TryDequeue(out var script) ? script(unit, stagingRoot, cancellationToken) : DownloadAll(unit, stagingRoot, Format, cancellationToken);
    }

    /// <summary>
    /// The normal run: every track starts, moves and finishes.
    /// </summary>
    public static async IAsyncEnumerable<EngineEvent> DownloadAll(DownloadUnit unit, string root, string format,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        foreach (var track in unit.Tracks)
        {
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var item in Track(unit, root, track, format))
            {
                yield return item;
            }
        }
    }

    public static IEnumerable<EngineEvent> Track(DownloadUnit unit, string root, DownloadJob track, string format)
    {
        var folder = YtDlpProtocol.TrackFolder(unit, root, track);
        var path = Path.Combine(folder, (track.SourceId ?? "x") + ".f" + format + ".mp3");
        yield return new ItemStarted(format, "mp3", 4000, null, "MP3 128") { Index = track.ItemIndex, SourceId = track.SourceId };
        yield return new ItemProgress(2000, 4000, 1000, null) { Index = track.ItemIndex, SourceId = track.SourceId };
        AudioFiles.Tagged(path, track.Title, track.Artist ?? "Кино", track.Album, trackNo: track.ItemIndex);
        yield return new ItemFinished(path, format) { Index = track.ItemIndex, SourceId = track.SourceId };
    }
}

/// <summary>
/// The decoder check: every file decodes with the given length unless told otherwise.
/// </summary>
internal sealed class FakeVerifier : IMediaVerifier
{
    public Func<string, MediaProbe> Probe { get; set; } = _ => new MediaProbe(true, null);

    public int Calls { get; private set; }

    public TaskCompletionSource? Gate { get; set; }

    public bool Entered { get; private set; }

    public async Task<MediaProbe> ProbeAsync(string path, CancellationToken cancellationToken)
    {
        Calls++;
        Entered = true;
        if (Gate is { } gate)
        {
            await gate.Task.WaitAsync(cancellationToken);
        }

        return Probe(path);
    }
}

internal sealed class FakeNetwork : INetworkStatus
{
    public bool IsConnected { get; set; } = true;

    public bool IsUnmetered { get; set; } = true;

    /// <summary>
    /// A network without a tariff that is not Wi-Fi, or a Wi-Fi with one; the same as <see cref="IsUnmetered"/> until a test tells them apart.
    /// </summary>
    public bool? TariffFree { get; set; }

    public bool IsTariffFree => TariffFree ?? IsUnmetered;

    public event EventHandler? Changed;

    public void Raise() => Changed?.Invoke(this, EventArgs.Empty);
}

internal sealed class FakeBackgroundWork : IBackgroundWork
{
    private bool _pending;

    /// <summary>
    /// Runs when the coordinator asks for the job of the system, the first thing it does at the start of the app.
    /// </summary>
    public Action? Asked { get; set; }

    public bool IsDownloadJobPending
    {
        get
        {
            Asked?.Invoke();
            return _pending;
        }
        set => _pending = value;
    }

    public DownloadProcessExit PreviousDownloadProcessExit { get; set; }

    public ScheduleResult Result { get; set; } = ScheduleResult.Accepted;

    public List<(DownloadNetwork Network, long Bytes)> Scheduled { get; } = [];

    public int Cancels { get; private set; }

    public ScheduleResult ScheduleDownloads(DownloadNetwork network, long estimatedBytes)
    {
        Scheduled.Add((network, estimatedBytes));
        return Result;
    }

    public void CancelDownloads() => Cancels++;

    public int LocalScheduled { get; private set; }

    public ScheduleResult ScheduleLocalDownloads()
    {
        LocalScheduled++;
        return ScheduleResult.Accepted;
    }

    public List<long> AutomaticScheduled { get; } = [];

    public ScheduleResult ScheduleAutomaticDownloads(long estimatedBytes)
    {
        AutomaticScheduled.Add(estimatedBytes);
        return ScheduleResult.Accepted;
    }
}

internal sealed class FakeThermal : IThermalStatus
{
    public float? Value { get; set; }

    public float? Headroom(TimeSpan forecast) => Value;
}

/// <summary>
/// Real staging files with a free space that the test sets.
/// </summary>
internal sealed class FakeDownloadFiles : IDownloadFiles
{
    private readonly LocalDownloadFiles _inner = new(NullLogger<LocalDownloadFiles>.Instance);

    public Func<string, long> Free { get; set; } = _ => 50L * 1024 * 1024 * 1024;

    public List<string> Tagged { get; } = [];

    public long FreeSpace(string path) => Free(path);

    public long SizeOf(string folder) => _inner.SizeOf(folder);

    /// <summary>
    /// Files of the collection a plain path does not reach.
    /// </summary>
    public HashSet<string> ProviderOnly { get; } = new(StringComparer.Ordinal);

    public bool FileExists(string path) => !ProviderOnly.Contains(path) && _inner.FileExists(path);

    public bool CollectionFileExists(string path) => _inner.FileExists(path);

    public void EnsureFolder(string folder) => _inner.EnsureFolder(folder);

    /// <summary>
    /// Folders whose deletion fails with an I/O error, as on a busy disk.
    /// </summary>
    public Func<string, bool>? FailDelete { get; set; }

    public void DeleteTree(string folder)
    {
        if (FailDelete?.Invoke(folder) == true) throw new IOException("The folder is busy.");
        _inner.DeleteTree(folder);
    }

    public int DeleteOthers(string folder, string keepPrefix) => _inner.DeleteOthers(folder, keepPrefix);

    public void Move(string from, string to)
    {
        BeforeMove?.Invoke(from, to);
        _inner.Move(from, to);
    }

    public Func<string, DownloadJob, bool>? TagWriter { get; set; }

    public Action<string, string>? BeforeMove { get; set; }

    public bool WriteSourceTags(string path, DownloadJob job)
    {
        Tagged.Add(path);
        return TagWriter is { } writer ? writer(path, job) : _inner.WriteSourceTags(path, job);
    }

    public Stream OpenRead(string path) => _inner.OpenRead(path);

    public string Sha256(string path) => _inner.Sha256(path);

    public long FileSize(string path) => _inner.FileSize(path);
}

/// <summary>
/// The publisher as the queue of publications.
/// </summary>
internal sealed class DirectPublishing(Func<Publisher> publisher) : IPublishRequests
{
    public Func<PublishRequest, PublishResult?>? Override { get; set; }

    public List<PublishRequest> Requests { get; } = [];

    /// <summary>
    /// Gets whether a simulated crash stopped a publication; the caller then waits forever, like a killed process.
    /// </summary>
    public bool Crashed { get; private set; }

    public TaskCompletionSource? Gate { get; set; }

    public bool Entered { get; private set; }

    public async Task<PublishResult> PublishAsync(PublishRequest request, CancellationToken cancellationToken = default)
    {
        Requests.Add(request);
        Entered = true;
        if (Gate is { } gate)
        {
            await gate.Task;
        }

        if (Override?.Invoke(request) is { } result)
        {
            return result;
        }

        try
        {
            return await publisher().PublishAsync(request, cancellationToken);
        }
        catch (SimulatedCrash)
        {
            Crashed = true;
            return await new TaskCompletionSource<PublishResult>().Task;
        }
    }
}

/// <summary>
/// A library with the publication protocol and the download pipeline over it.
/// </summary>
internal sealed class DownloadHarness : IAsyncDisposable
{
    private DownloadHarness(DataSafetyFixture safety)
    {
        Safety = safety;
        Publishing = new DirectPublishing(() => Safety.Publisher);
        Store = new DownloadJobStore(Library.Writer, Library.Time, Library.Log.For<DownloadJobStore>());
        BuildRunner();
    }

    public DataSafetyFixture Safety { get; }

    public TempLibrary Library => Safety.Library;

    public FakeEngine Engine { get; } = new();

    public FakeVerifier Verifier { get; } = new();

    public FakeNetwork Network { get; } = new();

    public FakeBackgroundWork Work { get; } = new();

    public FakeDownloadFiles Files { get; } = new();

    public MemorySettings Settings { get; } = new();

    public DirectPublishing Publishing { get; }

    public DownloadJobStore Store { get; }

    public DownloadRunner Runner { get; set; } = null!;

    public DownloadCoordinator Coordinator { get; private set; } = null!;

    public static readonly DownloadTuning Fast = new(TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, 3, TimeSpan.FromSeconds(5));

    public static async Task<DownloadHarness> CreateAsync()
    {
        return new DownloadHarness(await DataSafetyFixture.CreateAsync());
    }

    /// <summary>
    /// A new executor and coordinator over the same database and disk, as after the process was killed.
    /// </summary>
    public void BuildRunner(Func<CancellationToken, Task>? startupGate = null, IDownloadEngine? engine = null,
        Core.Sources.YouTube.YouTubeMusicSearch? trackSearch = null, Core.Metadata.CoverArt.DownloadCoverService? downloadCovers = null,
        IMediaVerifier? verifier = null, Core.Analysis.DecodeGuard? decodes = null, Core.NetworkTracks.NetworkTrackFiles? cached = null,
        Core.NetworkTracks.BackgroundCalm? calm = null)
    {
        Runner = new DownloadRunner(Store, engine ?? Engine, verifier ?? Verifier, Publishing, Library.Storage, Network, Files, Safety.Directories,
            Library.Log.For<DownloadRunner>(), Fast, startupGate, replacement: RepairPublisher(), downloadCovers: downloadCovers, trackSearch: trackSearch, cached: cached, calm: calm);
        Coordinator = new DownloadCoordinator(Store, Runner, Work, Network, Library.Storage, Files, Safety.Directories, Settings,
            Library.Log.For<DownloadCoordinator>(), decodes: decodes);
    }

    public IAudioAnalyzer RepairDecoder { get; set; } = new CompleteRepairDecoder();

    /// <summary>
    /// The copy check the journal runs for manual and upgrade candidates; without it candidates switch without a comparison.
    /// </summary>
    public Core.Analysis.CopyVerifier? SwapVerifier { get; set; }

    /// <summary>
    /// The decoder the journal measures staged copies with, together with <see cref="SwapVerifier"/>.
    /// </summary>
    public IAudioAnalyzer? SwapAudio { get; set; }

    public FileSwapService Swaps(ICrashPoint? crash = null) => Safety.Swaps(crash, verifier: SwapVerifier, audio: SwapAudio);

    /// <summary>
    /// The journal the executor replaces through, when a test listens to its events; otherwise each publisher has its own.
    /// </summary>
    public FileSwapService? SharedSwaps { get; set; }

    /// <summary>
    /// The candidates of «Найти копию лучше» the publisher asks before a swap.
    /// </summary>
    public IReplacementCandidates? Candidates { get; set; }

    public DownloadFileReplacement RepairPublisher(ICrashPoint? crash = null, FileSwapService? swaps = null) => new(Library.Writer,
        swaps ?? (crash is null ? SharedSwaps : null) ?? Swaps(crash), Safety.Files, RepairDecoder, Store, Files, Safety.Directories, Library.Storage,
        Library.Tags, Library.Events, Library.MediaIndex, Library.ScanGate, Library.Log.For<DownloadFileReplacement>(), Candidates);

    private sealed class CompleteRepairDecoder : IAudioAnalyzer
    {
        public AudioMeasurements Analyze(string path, CancellationToken token) => new(null, 0, null, null, 2008, []);
    }

    public DownloadedWebmCheck WebmCheck() => new(Library.Writer, Library.AppState, Safety.Files, Coordinator, Library.Events, Library.Log.For<DownloadedWebmCheck>());

    public static DownloadItem Item(string id, string title, int? index = null, string? album = null, long? durationMs = null) =>
        new("YouTubeMusic", id, "https://music.youtube.com/watch?v=" + id, title, "Кино", album, index, durationMs);

    public static DownloadRequest Album(string listId, string title, params string[] tracks) =>
        new(DownloadKind.Album, new DownloadItem("YouTubeMusic", listId, "https://music.youtube.com/playlist?list=" + listId, title, "Кино", title),
            tracks.Select((t, i) => new DownloadRequest(DownloadKind.Track, Item("v" + listId + i, t, i + 1, title))).ToList());

    public async Task<long> EnqueueTrackAsync(string id, string title, long? durationMs = null, bool wifiOnly = false)
    {
        var (job, _) = await Store.EnqueueAsync(new DownloadRequest(DownloadKind.Track, Item(id, title, durationMs: durationMs), WifiOnly: wifiOnly));
        return job;
    }

    public async Task<DownloadJob> JobAsync(long id) => (await Store.GetAsync(id))!;

    public async Task<IReadOnlyList<DownloadJob>> ChildrenAsync(long id) => (await Store.GetAllAsync()).Where(j => j.ParentId == id).OrderBy(j => j.ItemIndex).ToList();

    /// <summary>
    /// Runs the executor until it ends, or until it only waits (for a network) with nothing to download; then it is stopped.
    /// </summary>
    public Task RunAsync() => RunUntilIdleAsync(Runner);

    /// <summary>
    /// Runs an executor until it ends, or until it only waits with nothing to download; then it is stopped.
    /// </summary>
    public static async Task RunUntilIdleAsync(DownloadRunner runner)
    {
        var Runner = runner;
        var run = Runner.RunAsync();
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
        while (!run.IsCompleted)
        {
            if (Runner.IsIdle)
            {
                await Task.Delay(50);
                if (Runner.IsIdle && !run.IsCompleted)
                {
                    Runner.RequestStop(StopCause.System);
                    break;
                }
            }

            if (DateTime.UtcNow > deadline)
            {
                Assert.Fail("The executor did not finish.");
            }

            await Task.Delay(10);
        }

        await run.WaitAsync(TimeSpan.FromSeconds(60));
    }

    public string StagingOf(long id) => DownloadStaging.Of(Safety.Directories.StagingDirectory, id);

    public static async Task WaitUntilAsync(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                Assert.Fail("Timed out waiting for " + what);
            }

            await Task.Delay(10);
        }
    }

    public async Task WaitForStateAsync(long id, DownloadState state)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while ((await JobAsync(id)).State != state)
        {
            if (DateTime.UtcNow > deadline)
            {
                Assert.Fail($"Job {id} never reached {state}; it is {(await JobAsync(id)).State}.");
            }

            await Task.Delay(10);
        }
    }

    /// <summary>
    /// A process that starts a track, writes part of it and keeps going until it is stopped.
    /// </summary>
    public static FakeEngine.Script Endless(string format = "251") => Endless(format, null);

    public static FakeEngine.Script Endless(string format, Action? afterStart) => (unit, root, token) => EndlessRun(unit, root, format, afterStart, token);

    private static async IAsyncEnumerable<EngineEvent> EndlessRun(DownloadUnit unit, string root, string format, Action? afterStart,
        [EnumeratorCancellation] CancellationToken token)
    {
        var track = unit.Tracks[0];
        var folder = YtDlpProtocol.TrackFolder(unit, root, track);
        Directory.CreateDirectory(folder);
        yield return new ItemStarted(format, "webm", 4_000_000, null, "Opus 160") { Index = track.ItemIndex, SourceId = track.SourceId };
        File.WriteAllBytes(Path.Combine(folder, track.SourceId + ".f" + format + ".webm.part"), new byte[1000]);
        afterStart?.Invoke();
        var done = 1000L;
        while (true)
        {
            await Task.Delay(5, token);
            done += 1000;
            yield return new ItemProgress(done, 4_000_000, 1000, null) { Index = track.ItemIndex, SourceId = track.SourceId };
        }
    }

    public string PartOf(long jobId, string sourceId, string format = "251") =>
        Path.Combine(StagingOf(jobId), sourceId + ".f" + format + ".webm.part");

    public ValueTask DisposeAsync() => Safety.DisposeAsync();
}
