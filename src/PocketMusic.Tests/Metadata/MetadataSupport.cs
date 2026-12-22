using System.Net;
using System.Text;
using PocketMusic.Core.DataSafety.Backup;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Library.Import;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Metadata;
using PocketMusic.Core.Lyrics;
using PocketMusic.Core.Metadata.CoverArt;
using PocketMusic.Core.Metadata.Credits;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Core.Metadata.Lrclib;
using PocketMusic.Core.Metadata.MusicBrainz;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Networking;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Sources.YouTube;
using PocketMusic.Tests.DataSafety;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.Metadata;

/// <summary>
/// Saved answers of MusicBrainz (<c>Fixtures/musicbrainz</c>).
/// </summary>
internal static class MusicBrainzAnswers
{
    public const string KarmaPoliceRecording = "0a9ec1b1-3a7e-4cde-9e0c-5d4ad8e17d11";
    public const string OkComputerRelease = "3e5a8f0c-1b6c-4b6e-9b0e-6a2f7c1d9e01";
    public const string OkComputerGroup = "b1392450-e666-3926-a536-22c65f834433";
    public const string Radiohead = "a74b1b7f-71a5-4011-9441-d0b5e4122711";

    public static string Read(string name) => File.ReadAllText(Path.Combine(TestContext.CurrentContext.TestDirectory, "Fixtures", "musicbrainz", name));
}

/// <summary>
/// The network of the tests: a route table of canned answers and the list of what was asked.
/// </summary>
internal sealed class FakeWeb : HttpMessageHandler
{
    private readonly object _gate = new();
    private readonly List<(Func<Uri, bool> Match, Func<HttpRequestMessage, HttpResponseMessage> Answer)> _routes = [];
    private readonly TimeProvider _time;

    public FakeWeb(TimeProvider time)
    {
        _time = time;
    }

    public List<Seen> Requests { get; } = [];

    public bool Offline { get; set; }

    public sealed record Seen(Uri Uri, string? UserAgent, DateTimeOffset At)
    {
        public bool IsMusicBrainz => Uri.Host == "musicbrainz.org";

        public bool IsCoverArt => Uri.Host == "coverartarchive.org";

        public bool IsLrclib => Uri.Host == "lrclib.net";

        // The lookup of the credits of a known recording, not a search for the recording.
        public bool IsCredits => IsMusicBrainz && Uri.Query.Contains("inc=artist-rels", StringComparison.Ordinal);
    }

    public int LrclibCalls => Requests.Count(r => r.IsLrclib);

    public int MusicBrainzCalls => Requests.Count(r => r.IsMusicBrainz);

    public int MusicBrainzIdentificationCalls => Requests.Count(r => r.IsMusicBrainz && !r.IsCredits);

    public int CreditsCalls => Requests.Count(r => r.IsCredits);

    public int CoverArtCalls => Requests.Count(r => r.IsCoverArt);

    public FakeWeb Route(Func<Uri, bool> match, Func<HttpRequestMessage, HttpResponseMessage> answer)
    {
        _routes.Add((match, answer));
        return this;
    }

    public FakeWeb Json(Func<Uri, bool> match, string json) => Route(match, _ => JsonAnswer(json));

    public FakeWeb Status(Func<Uri, bool> match, HttpStatusCode status) => Route(match, _ => new HttpResponseMessage(status));

    public static HttpResponseMessage JsonAnswer(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    /// <summary>
    /// The answers MusicBrainz gives about "Karma Police" by Radiohead.
    /// </summary>
    /// <param name="lengthMs">
    /// The length of the recording, to match the fixture file the test imports.
    /// </param>
    public FakeWeb WithKarmaPolice(long lengthMs = 261000)
    {
        string Read(string name) => MusicBrainzAnswers.Read(name).Replace("261000", lengthMs.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
        Json(u => u.AbsolutePath == "/ws/2/recording" && u.Query.Contains("query=", StringComparison.Ordinal), Read("recording-search-karma-police.json"));
        Json(u => u.AbsolutePath == "/ws/2/recording/" + MusicBrainzAnswers.KarmaPoliceRecording, Read("recording-karma-police.json"));
        Json(u => u.AbsolutePath == "/ws/2/release/" + MusicBrainzAnswers.OkComputerRelease, Read("release-ok-computer.json"));
        return this;
    }

    public static Func<Uri, bool> Path(string path) => u => u.AbsolutePath == path;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Func<HttpRequestMessage, HttpResponseMessage>? found = null;
        lock (_gate)
        {
            Requests.Add(new Seen(request.RequestUri!, request.Headers.UserAgent.ToString(), _time.GetUtcNow()));
            if (Offline)
            {
                throw new HttpRequestException("Offline");
            }

            foreach (var (match, answer) in _routes.AsEnumerable().Reverse())
            {
                if (match(request.RequestUri!))
                {
                    found = answer;
                    break;
                }
            }
        }

        // An answer may be held back by its test. As with a real network, neither the thread of the interface nor another request waits for it.
        return found is null ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))
            : SynchronizationContext.Current is null ? Task.FromResult(found(request))
            : Task.Run(() => found(request), CancellationToken.None);
    }
}

/// <summary>
/// A body without a length that never ends (a stream with no <c>Content-Length</c>).
/// </summary>
internal sealed class EndlessContent(Action<long> served) : HttpContent
{
    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => throw new NotSupportedException();

    protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult<Stream>(new Endless(served));

    protected override bool TryComputeLength(out long length)
    {
        length = 0;
        return false;
    }

    private sealed class Endless(Action<long> served) : Stream
    {
        private long _total;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => Fill(count);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            buffer.Span.Clear();
            return ValueTask.FromResult(Fill(buffer.Length));
        }

        private int Fill(int count)
        {
            _total += count;
            served(_total);
            return count;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

/// <summary>
/// The preferences in memory, with a hook that changes one of them right after it was read a given number of times (the owner flips a
/// switch between two reads of a running operation).
/// </summary>
internal sealed class HookedSettings : IAppSettings
{
    private readonly MemorySettings _inner = new();
    private readonly Dictionary<string, int> _reads = [];

    public (string Key, int AfterReads, string Value)? Flip { get; set; }

    public string? Get(string key)
    {
        var value = _inner.Get(key);
        int count;
        lock (_reads)
        {
            _reads[key] = count = _reads.GetValueOrDefault(key) + 1;
        }

        if (Flip is { } flip && flip.Key == key && flip.AfterReads == count)
        {
            _inner.Set(key, flip.Value);
        }

        return value;
    }

    public void Set(string key, string value) => _inner.Set(key, value);
}

/// <summary>
/// What the player holds, set by the test.
/// </summary>
internal sealed class FakePlaying : IPlayingTracks
{
    public HashSet<long> Tracks { get; } = [];

    public event EventHandler? Changed;

    public long? PlayingTrackId => Tracks.Cast<long?>().FirstOrDefault();
    public bool IsInUse(long trackId) => Tracks.Contains(trackId);

    public bool IsPlaying { get; private set; }

    public void Play(long trackId)
    {
        Tracks.Add(trackId);
        IsPlaying = true;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Pause()
    {
        IsPlaying = false;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Release()
    {
        Tracks.Clear();
        Changed?.Invoke(this, EventArgs.Empty);
    }
}

/// <summary>
/// The files peers receive, set by the test.
/// </summary>
internal sealed class FakeUploads : IUploadingFiles
{
    public HashSet<string> Paths { get; } = [];

    public event Action? TransferEnded;

    public bool IsUploading(string path) => Paths.Contains(path);

    public HashSet<string> Held { get; } = [];

    /// <summary>
    /// The files that changed while they were held.
    /// </summary>
    public HashSet<string> Changed { get; } = [];

    public IUploadHold? TryHold(IReadOnlyCollection<string> paths)
    {
        if (paths.Any(Paths.Contains))
        {
            return null;
        }

        Held.UnionWith(paths);
        return new Hold(this, paths);
    }

    private sealed class Hold(FakeUploads uploads, IReadOnlyCollection<string> paths) : IUploadHold
    {
        public void Changed() => uploads.Changed.UnionWith(paths);

        public void Dispose() => uploads.Held.ExceptWith(paths);
    }

    public void End()
    {
        Paths.Clear();
        TransferEnded?.Invoke();
    }
}

/// <summary>
/// Remembers which automatic work was scheduled.
/// </summary>
internal sealed class RecordingScheduler : IMaintenanceScheduler
{
    private readonly List<string> _scheduled = [];

    public IReadOnlyList<string> Scheduled
    {
        get
        {
            lock (_scheduled)
            {
                return _scheduled.ToList();
            }
        }
    }

    public void Clear()
    {
        lock (_scheduled)
        {
            _scheduled.Clear();
        }
    }

    public void Schedule(IMaintenanceWork work)
    {
        lock (_scheduled)
        {
            _scheduled.Add(work.Name);
        }
    }
}

/// <summary>
/// The enrichment over a temporary library, the real outbound boundary and a fake network.
/// </summary>
internal sealed class MetadataRig : IAsyncDisposable
{
    private readonly HttpClient _http;
    private readonly bool _ownsLibrary;

    private MetadataRig(TempLibrary library, MetadataTuning? tuning, bool ownsLibrary = true, bool withSources = false, bool withYouTubeLyrics = false)
    {
        _ownsLibrary = ownsLibrary;
        Library = library;
        Settings = new HookedSettings();
        Services = new ExternalServices(Settings, library.Writer);
        Journal = new OutboundJournal(library.Writer, library.Time);
        Network = new FakeWeb(library.Time);
        var boundary = new OutboundBoundary(Journal, Services, () => Wifi, library.Log.For<OutboundBoundary>());
        Tuning = tuning ?? new MetadataTuning { RequestInterval = TimeSpan.Zero, RetryPauses = [], UnavailableBackoff = TimeSpan.Zero, LyricsRequestInterval = TimeSpan.Zero };
        _http = new OutboundHttpClientFactory(boundary).CreateClient(new HostRequestSpacing(Network, Tuning.RequestInterval, library.Time, "musicbrainz.org"));
        Agent = new MetadataUserAgent("0.3.0", "https://example.org/pocketmusic");
        Cache = new MetadataCache(library.Writer, library.Time, library.Log.For<MetadataCache>());
        Queue = new MusicBrainzQueue(Tuning, library.Time, library.Log.For<MusicBrainzQueue>());
        Client = new MusicBrainzClient(_http, Queue, Cache, Agent, Tuning, library.Log.For<MusicBrainzClient>(), library.Time);
        Lrclib = new LrclibClient(_http, Agent, Tuning, library.Time, library.Log.For<LrclibClient>());
        LyricsRepository = new LyricsRepository(library.Database);
        Lyrics = new LyricsFinder(library.Writer, Lrclib, new LyricsTagReader(library.Log.For<LyricsTagReader>(), new PocketMusic.Core.Platform.LocalFileSystem()), LyricsRepository, Services, Connectivity, Tuning,
            library.Time, library.Log.For<LyricsFinder>(), withYouTubeLyrics
                ? new YouTubeMusicLyrics(new YouTubeMusicClient(new OutboundHttpClientFactory(boundary), new YouTubeHealth(library.Writer, library.Time), _ => Network), Tuning, library.Time,
                    library.Log.For<YouTubeMusicLyrics>())
                : null);
        Credits = new TrackCredits(library.Writer, Client, Services, library.Log.For<TrackCredits>());
        Files = new FaultyFileSystem();
        CoversFolder = Path.Combine(library.Root, "covers");
        Covers = new CoverArtClient(_http, Cache, Agent, Tuning, Files, CoversFolder, library.Time, library.Log.For<CoverArtClient>());
        if (withSources)
        {
            var clients = new OutboundHttpClientFactory(boundary);
            var yt = new YouTubeMusicClient(clients, new YouTubeHealth(library.Writer, library.Time), _ => Network);
            SearchArt = new YouTubeArtwork(clients, library.Log.For<YouTubeArtwork>(), _ => Network);
            var search = new YouTubeMusicSearch(yt, null!, Services, library.Log.For<YouTubeMusicSearch>());
            YouTubeCovers = new YouTubeCoverSource(library.Writer, Covers, search,
                new YouTubeAlbums(yt, library.Log.For<YouTubeAlbums>()), SearchArt, Files,
                new AppDirectories(Path.Combine(library.Root, "files"), Path.Combine(library.Root, "no-backup")),
                library.Log.For<YouTubeCoverSource>());
        }
        Identifier = new Identifier(Client);
        Playing = new FakePlaying();
        Build(null);
    }

    public TempLibrary Library { get; }

    public HookedSettings Settings { get; }

    public ExternalServices Services { get; }

    public OutboundJournal Journal { get; }

    public FakeWeb Network { get; }

    public bool Wifi { get; set; } = true;

    public HttpClient Http => _http;

    public MetadataTuning Tuning { get; }

    public MetadataUserAgent Agent { get; }

    public MetadataCache Cache { get; }

    public MusicBrainzQueue Queue { get; }

    public MusicBrainzClient Client { get; }

    public FaultyFileSystem Files { get; }

    public string CoversFolder { get; }

    public CoverArtClient Covers { get; }

    public YouTubeArtwork? SearchArt { get; }

    public YouTubeCoverSource? YouTubeCovers { get; }

    public CoverPolicy CoverPolicy { get; private set; } = null!;

    public Identifier Identifier { get; }

    public LrclibClient Lrclib { get; }

    public LyricsRepository LyricsRepository { get; }

    public LyricsFinder Lyrics { get; }

    public TrackCredits Credits { get; }

    public FakePlaying Playing { get; }

    public FakeUploads Uploads { get; } = new();

    public Core.Playback.PlaybackFileLeases Leases { get; } = new();

    public M3u8Exporter Playlists => new(Library.Database, Library.AppState, Files, Library.Log.For<M3u8Exporter>());

    public EnrichmentStore Store { get; private set; } = null!;

    public FileRewriter Rewriter { get; private set; } = null!;

    public EnrichmentEngine Engine { get; private set; } = null!;

    public EnrichmentWork Work { get; private set; } = null!;

    public RecordingScheduler Scheduler { get; } = new();

    public MaintenanceBatches Batches { get; private set; } = null!;

    public Acquisition.FakeNetwork Connectivity { get; } = new();

    public EnrichmentCoordinator Coordinator { get; private set; } = null!;

    /// <summary>
    /// The enrichment over a library another fixture owns (the library of a download test).
    /// </summary>
    public static MetadataRig Over(TempLibrary library, MetadataTuning? tuning = null, bool withSources = false) =>
        new(library, tuning, ownsLibrary: false, withSources: withSources);

    public static async Task<MetadataRig> CreateAsync(MetadataTuning? tuning = null, bool withSources = false, bool withYouTubeLyrics = false) =>
        new(await TempLibrary.CreateAsync(), tuning, withSources: withSources, withYouTubeLyrics: withYouTubeLyrics);

    /// <summary>
    /// Builds the rewriter and what stands on it anew, as after the process was killed.
    /// </summary>
    public void Build(ICrashPoint? crash)
    {
        Store = new EnrichmentStore(Library.Writer, Library.Time, Cache);
        Rewriter = new FileRewriter(Library.Writer, Files, Library.Tags, new TagWriter(Library.Log.For<TagWriter>(), new Core.Platform.LocalFileSystem()), Library.MediaIndex, Library.Events, Library.Storage,
            crash ?? new NoCrashPoint(), Playing, Library.Time, Library.Log.For<FileRewriter>(), Library.ScanGate, Uploads, Playlists,
            Path.Combine(Library.Root, "album-pictures"), leases: Leases);
        var publisher = new AlbumCoverPublisher(Library.Writer, Files, Library.Thumbnails, Library.Events, Library.Log.For<AlbumCoverPublisher>(), tags: Library.Tags);
        CoverPolicy = new CoverPolicy(Library.Writer, Covers, publisher, Services, Files, Library.Log.For<CoverPolicy>(), YouTubeCovers);
        Engine = new EnrichmentEngine(Store, Identifier, Rewriter, CoverPolicy, Library.Writer, Services, Library.Tags, Tuning,
            Library.Time, Library.Log.For<EnrichmentEngine>(), Lyrics, Credits, Playing);
        Work = new EnrichmentWork(Store, Engine, Library.Log.For<EnrichmentWork>());
        Batches = new MaintenanceBatches(Settings, new Acquisition.FakeThermal(), Library.Log.For<MaintenanceBatches>(), Scheduler);
        Coordinator?.Dispose();
        Coordinator = new EnrichmentCoordinator(Store, Work, Engine, Rewriter, Batches, Services, Library.Events, Playing, Connectivity, Library.Storage, Library.Time, Library.Log.For<EnrichmentCoordinator>());
    }

    /// <summary>
    /// The length of the file as the tags reader sees it, in milliseconds.
    /// </summary>
    public long DurationOf(string path) => Library.Tags.Read(path, ContainerSniffer.Sniff(path)).DurationMs ?? 0;

    /// <summary>
    /// The tags of a file as the library would read them now.
    /// </summary>
    public TagSnapshot TagsOf(string path) => Library.Tags.Read(path, ContainerSniffer.Sniff(path));

    /// <summary>
    /// Runs one portion of the automatic work the way the system job does.
    /// </summary>
    public Task<MaintenanceOutcome> RunPortionAsync() => Batches.RunAsync(Work, CancellationToken.None);

    /// <summary>
    /// Puts a tagged MP3 into the library the way a download does (a file the enrichment will look at).
    /// </summary>
    public async Task<(long FileId, long TrackId, string Path)> ImportAsync(string title, string artist, string? album = null, int? year = null, int? trackNo = null, int durationHint = 0,
        ProvenanceSource source = ProvenanceSource.Download, string? subfolder = null, byte[]? picture = null)
    {
        var folder = subfolder ?? "Imported";
        var path = AudioFiles.Tagged(Library.Lib(folder, title + ".mp3"), title, artist, album, trackNo: trackNo, year: year, picture: picture);
        var tags = Library.Tags.Read(path, ContainerSniffer.Sniff(path));
        var facts = new FileFacts(path, new FileInfo(path).Length, new DateTimeOffset(File.GetLastWriteTimeUtc(path)).ToUnixTimeMilliseconds(), ContainerSniffer.Sniff(path), null);
        var request = new IndexRequest(facts, tags, null, new Provenance(source, null, null));
        var (outcome, _) = await Library.Writer.ExecuteAsync(c => (LibraryIndexer.Index(c, request, Library.Time.GetUtcNow().ToUnixTimeMilliseconds()), 0));
        LibraryIndexer.RaiseEvents(Library.Events, [outcome]);
        var ids = Library.Read(c => (File: c.Scalar<long>("SELECT id FROM file WHERE path = @p", ("@p", path)),
            Track: c.Scalar<long>("SELECT track_id FROM track_file WHERE file_id = (SELECT id FROM file WHERE path = @p)", ("@p", path))));
        return (ids.File, ids.Track, path);
    }

    public ValueTask DisposeAsync()
    {
        Coordinator.Dispose();
        _http.Dispose();
        Network.Dispose();
        return _ownsLibrary ? Library.DisposeAsync() : ValueTask.CompletedTask;
    }
}
