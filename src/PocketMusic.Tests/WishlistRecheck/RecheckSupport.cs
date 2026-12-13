using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Acquisition.WishlistRecheck;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.Soulseek;
using PocketMusic.Core.Upgrades;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Discography;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Metadata;
using PocketMusic.Tests.Search;
using PocketMusic.Tests.Sources.Soulseek;
using PocketMusic.Tests.Upgrades;

namespace PocketMusic.Tests.WishlistRecheck;

internal sealed class FakeRecheckScheduler : IRecheckScheduler
{
    public bool IsScheduled => Delay is not null;

    public TimeSpan? Delay { get; private set; }

    /// <summary>
    /// Runs inside the call to the system.
    /// </summary>
    public Action? Scheduling { get; set; }

    public void Schedule(TimeSpan delay)
    {
        Scheduling?.Invoke();
        Delay = delay;
    }

    public void Cancel() => Delay = null;
}

/// <summary>
/// The nightly pass over a library, the download pipeline and the sources, the phone and the traffic counter of the test. It is 02:00.
/// </summary>
internal sealed class RecheckRig : IAsyncDisposable
{
    public const string Artist = "Artist";
    public const long Mb = 1_000_000;

    private readonly FakeSoulseekSecrets _secrets = new();
    private SoulseekSession? _session;

    private RecheckRig(DiscographyRig albums)
    {
        Albums = albums;
        Probe = new FakeUpgradeSource(Meter);
        H.Verifier.Probe = _ => new MediaProbe(true, 200_000);
        H.Files.Free = _ => 2_000_000_000;
        Time.SetUtcNow(Night);
        Build();
    }

    public static DateTimeOffset Night { get; } = new(2026, 12, 10, 2, 0, 0, TimeSpan.Zero);

    public DiscographyRig Albums { get; }

    public DownloadHarness H => Albums.Work;

    public TempLibrary Library => H.Library;

    public Microsoft.Extensions.Time.Testing.FakeTimeProvider Time => Library.Time;

    public MemorySettings Settings { get; } = new();

    public FakeTrafficMeter Meter { get; } = new();

    public FakeUpgradeConditions Phone { get; } = new();

    public FakePlaying Playing { get; } = new();

    public FakeRecheckScheduler Scheduler { get; } = new();

    public FakeSoulseekWire Wire { get; } = new() { WishlistInterval = TimeSpan.FromMinutes(20) };

    public FakeSource YouTube { get; } = new();

    public FakeSource SoundCloud { get; } = new() { Id = "SoundCloud", DisplayName = "SoundCloud", Provider = OutboundProvider.SoundCloud };

    public FakeSource Bandcamp { get; } = new() { Id = SourceIds.Bandcamp, DisplayName = "Bandcamp", Provider = OutboundProvider.Bandcamp };

    /// <summary>
    /// The look at the streams of YouTube Music.
    /// </summary>
    public FakeUpgradeSource Probe { get; private set; } = null!;

    public ExternalServices Services => Albums.Metadata.Services;

    public WishlistStore Wishlist => Albums.Wishlist;

    public WishlistDownloads Wishes => Albums.WishlistDownloads;

    public RecheckNight Hours { get; private set; } = null!;

    public RecheckConditions Conditions { get; private set; } = null!;

    public RecheckSources Sources { get; private set; } = null!;

    public RecheckBudget Budget { get; private set; } = null!;

    public RecheckRuns Runs { get; private set; } = null!;

    public RecheckPass Pass { get; private set; } = null!;

    public WishlistRecheckService Service { get; private set; } = null!;

    /// <summary>
    /// The client of Soulseek; its wire is closed until the test signs in.
    /// </summary>
    public SoulseekSession Session => _session ??= new(Library.Writer, _secrets,
        new OutboundBoundary(Albums.Metadata.Journal, Services, () => H.Network.IsUnmetered, Library.Log.For<OutboundBoundary>()), H.Network, Library.Storage,
        Library.Events, new SoulseekShares(Library.Writer, Library.Storage, new LocalFileSystem(), H.Network, Library.Log.For<SoulseekShares>()), Time,
        Library.Log.For<SoulseekSession>(), () => Wire);

    /// <summary>
    /// The searches of every source, in their order.
    /// </summary>
    public IEnumerable<string> Queries => YouTube.Calls.Concat(SoundCloud.Calls).Concat(Bandcamp.Calls).Select(call => call.Query);

    public static async Task<RecheckRig> CreateAsync(bool on = true, Action<DownloadHarness>? prepare = null)
    {
        var work = await DownloadHarness.CreateAsync();
        prepare?.Invoke(work);
        var rig = new RecheckRig(new DiscographyRig(work));
        if (on)
            await rig.Service.AcceptSheetAsync();
        return rig;
    }

    /// <summary>
    /// Builds the recheck anew over the same database and settings, as after the process was killed.
    /// </summary>
    public void Build()
    {
        Hours = new RecheckNight(Time);
        Conditions = new RecheckConditions(Phone, Hours, Time, Playing);
        Sources = new RecheckSources(Settings, Time, Library.Log.For<RecheckSources>());
        Budget = new RecheckBudget(Library.Writer, Settings, Time);
        Runs = new RecheckRuns(Library.Writer, Hours, Time);
        var online = OnlineRig.Create(Library, [YouTube, SoundCloud, Bandcamp], H.Network);
        var search = new RecheckSearch(online, Wishlist, new ReplacementRejections(Library.Writer, Time), Sources, Settings, Time, Library.Log.For<RecheckSearch>(), Session, Probe);
        Pass = new RecheckPass(Wishlist, Wishes, search, Sources, Conditions, Budget, Runs, Hours, H.Store, H.Runner, H.Coordinator, Albums.Downloads, Services, Meter,
            new BackgroundNetwork(), Time, Library.Log.For<RecheckPass>());
        Service = new WishlistRecheckService(Services, Budget, Runs, Hours, Pass, Conditions, Scheduler, H.Coordinator, Settings, Library.Log.For<WishlistRecheckService>(),
            Session);
        _ = Conditions.Blocker;
    }

    /// <summary>
    /// Runs the pass to its stop.
    /// </summary>
    public Task<TimeSpan?> RunAsync(CancellationToken token = default) => Pass.RunAsync(token).WaitAsync(TimeSpan.FromSeconds(40));

    /// <summary>
    /// The pass of another night, a minute after 02:00.
    /// </summary>
    public Task<TimeSpan?> RunNightAsync(int days)
    {
        Time.SetUtcNow(Night.AddDays(days).AddMinutes(1));
        return RunAsync();
    }

    public async Task<WishlistItem> WishAsync(string title, WishlistMode mode = WishlistMode.Any, string artist = Artist, long? durationMs = 200_000)
    {
        // Two wishes never share their moment.
        Time.Advance(TimeSpan.FromMilliseconds(1));
        await Wishlist.AddAsync(new WishlistItem(0, "YouTubeMusic", "wish-" + title, null, title, artist, "Album", durationMs, default));
        var item = await ItemAsync(title);
        if (mode != WishlistMode.Any)
            await Wishlist.SetModeAsync(item.Id, mode);
        return await ItemAsync(title);
    }

    public async Task<WishlistItem> ItemAsync(string title) => (await Wishlist.ListAsync()).Single(item => item.Title == title);

    public async Task<bool> HasAsync(string title) => (await Wishlist.ListAsync()).Any(item => item.Title == title);

    public async Task<RecheckRun> LastAsync() => (await Runs.LastAsync())!;

    /// <summary>
    /// The download of the nightly find with this title.
    /// </summary>
    public async Task<DownloadJob?> JobAsync(string title) => (await H.Store.GetAllAsync()).SingleOrDefault(job => job.Title == title && job.ParentId is null);

    public static RawResult Copy(string source, string id, string title, string codec = "opus", int? kbps = 128, long? size = null, long durationMs = 200_000,
        string artist = Artist) =>
        new(RawKind.Track, source, id, title, [artist], "Album", durationMs, 1.0) { Format = new AudioFormat(codec, kbps), SizeBytes = size };

    /// <summary>
    /// YouTube Music has the album «Hold Me in Your Arms»; the edition of the wish has its tracks, and some the album there lacks.
    /// </summary>
    public DiscographyEdition HoldMe(int more = 0)
    {
        Albums.Metadata.Network.Route(u => u.AbsolutePath == "/youtubei/v1/search", _ => FakeWeb.JsonAnswer(DiscographyRig.SearchPage("rick-albums.json")));
        Albums.Metadata.Network.Route(u => u.AbsolutePath == "/youtubei/v1/browse", _ => FakeWeb.JsonAnswer(DiscographyRig.SearchPage("hold-album-page.json")));
        using var page = System.Text.Json.JsonDocument.Parse(DiscographyRig.SearchPage("hold-album-page.json"));
        var tracks = Core.Sources.YouTube.YouTubeAlbums.Parse(page.RootElement).Tracks
            .Select((track, i) => new DiscographyTrack(i + 1, 1, i + 1, track.Title!, track.DurationMs, "recording-" + (i + 1), VideoId: track.VideoId)).ToList();
        for (var i = 0; i < more; i++)
            tracks.Add(new DiscographyTrack(tracks.Count + 1, 1, tracks.Count + 1, "Missing " + i, 150_000 + i * 10_000, "missing-" + i));
        return new("edition", "group", "Hold Me in Your Arms", "Rick Astley", "1988", "GB", true, tracks, "a74b1b7f-71a5-4011-9441-d0b5e4122711", ReleaseTypes.Album);
    }

    /// <summary>
    /// YouTube Music has one sure copy of each of these titles.
    /// </summary>
    public void Answers(long? size = null, params string[] titles) => YouTube.Results = query => titles.Where(title => query.Contains(title, StringComparison.Ordinal))
        .Select(title => Copy("YouTubeMusic", "yt-" + title, title, size: size)).ToList();

    /// <summary>
    /// A download that costs traffic and publishes its file.
    /// </summary>
    public FakeEngine.Script Costs(long bytes) => (unit, root, token) => DownloadAsync(unit, root, bytes, token);

    private async IAsyncEnumerable<EngineEvent> DownloadAsync(DownloadUnit unit, string root, long bytes, [EnumeratorCancellation] CancellationToken token)
    {
        Meter.Add(bytes);
        await foreach (var item in FakeEngine.DownloadAll(unit, root, "251", token).WithCancellation(token))
            yield return item;
    }

    /// <summary>
    /// Signs in to Soulseek and opens its connection, as the owner does.
    /// </summary>
    public async Task ConnectSoulseekAsync()
    {
        Session.SetForeground(true);
        Assert.That(await Session.SignInAsync("fake-owner", "secret-password"), Is.EqualTo(SoulseekSignIn.Connected));
    }

    public async ValueTask DisposeAsync()
    {
        _session?.Dispose();
        await Albums.DisposeAsync();
    }
}
