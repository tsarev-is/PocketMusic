using System.Collections.Concurrent;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Library.Import;
using PocketMusic.Core.Metadata.CoverArt;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Networking;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Sources.Soulseek;
using PocketMusic.Core.Sources.YouTube;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Metadata;

namespace PocketMusic.Tests.Sources.Soulseek;

internal sealed class FakeSoulseekWire : ISoulseekWire
{
    internal IReadOnlyCollection<string>? Excluded { get; set; } = [];
    internal SoulseekLoginResult LoginResult { get; set; } = SoulseekLoginResult.Connected;
    internal Func<string, Action<SoulseekHit>, CancellationToken, Task> Search { get; set; } = (_, _, _) => Task.CompletedTask;
    internal Func<string, string, CancellationToken, Task<IReadOnlyList<SoulseekFile>>> Folder { get; set; } =
        (_, _, _) => Task.FromResult<IReadOnlyList<SoulseekFile>>([]);
    internal Func<SoulseekHit, string, long, Action<SoulseekTransferProgress>, CancellationToken, Task> Download { get; set; } =
        (_, _, _, _, _) => Task.CompletedTask;
    internal Func<string, SoulseekShareFile, Func<CancellationToken, Task>, CancellationToken, Task> Upload { get; set; } =
        async (_, _, slot, token) => await slot(token);
    internal ConcurrentQueue<(bool Listen, int Dirs, int Files, int Speed)> Shares { get; } = new();
    internal ConcurrentQueue<(string Name, bool Listen)> Logins { get; } = new();
    internal ConcurrentQueue<string> Searches { get; } = new();
    internal ConcurrentQueue<string> Wishes { get; } = new();
    internal ConcurrentQueue<(string Peer, string Path, long Offset)> Transfers { get; } = new();

    public bool Connected { get; private set; }
    public event EventHandler? Disconnected;
    public event EventHandler<IReadOnlyCollection<string>>? Phrases;

    public Task<SoulseekLoginResult> LoginAsync(string name, string password, bool listen, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Logins.Enqueue((name, listen));
        if (LoginResult is SoulseekLoginResult.Connected or SoulseekLoginResult.Created or SoulseekLoginResult.ConnectedWithoutListener)
        {
            Connected = true;
            Shares.Enqueue((listen && LoginResult != SoulseekLoginResult.ConnectedWithoutListener, 0, 0, int.MaxValue));
            if (Excluded is { } phrases)
                UpdatePhrases(phrases);
        }
        return Task.FromResult(LoginResult);
    }

    internal void UpdatePhrases(params string[] phrases) => UpdatePhrases((IReadOnlyCollection<string>)phrases);

    private void UpdatePhrases(IReadOnlyCollection<string> phrases) => Phrases?.Invoke(this, phrases);

    public void Disconnect()
    {
        if (!Connected)
            return;
        Connected = false;
        Disconnected?.Invoke(this, EventArgs.Empty);
    }

    public Task SearchAsync(string query, TimeSpan window, Action<SoulseekHit> found, CancellationToken token)
    {
        Assert.That(window, Is.EqualTo(TimeSpan.FromSeconds(18)));
        Searches.Enqueue(query);
        return Search(query, found, token);
    }

    public TimeSpan? WishlistInterval { get; set; } = TimeSpan.FromMinutes(20);

    public Task WishlistSearchAsync(string query, TimeSpan window, Action<SoulseekHit> found, CancellationToken token)
    {
        Wishes.Enqueue(query);
        return Search(query, found, token);
    }

    public Task<IReadOnlyList<SoulseekFile>> FolderAsync(string peer, string path, CancellationToken token) => Folder(peer, path, token);

    public Task DownloadAsync(SoulseekHit hit, string path, long offset, Action<SoulseekTransferProgress> report, CancellationToken token)
    {
        Transfers.Enqueue((hit.Peer.Name, hit.File.Path, offset));
        return Download(hit, path, offset, report, token);
    }

    public Task UploadAsync(string peer, SoulseekShareFile file, Func<CancellationToken, Task> slot, CancellationToken token) =>
        Upload(peer, file, slot, token);

    public Task SetSharingAsync(bool listen, int directories, int files, int speed, CancellationToken token)
    {
        Shares.Enqueue((listen, directories, files, speed));
        return Task.CompletedTask;
    }

    public void Dispose() => Disconnect();
}

internal sealed class FakeSoulseekSecrets : ISecretStore
{
    internal Dictionary<string, string> Values { get; } = new();

    public Exception? SaveFailure { get; set; }

    public string Save(string value)
    {
        if (SaveFailure is not null)
            throw SaveFailure;
        var reference = Guid.NewGuid().ToString();
        Values[reference] = value;
        return reference;
    }

    public string? Read(string reference) => IsUnavailable ? null : Values.GetValueOrDefault(reference);

    public bool IsUnavailable { get; set; }

    public void Remove(string reference) => Values.Remove(reference);

    public void ForgetAll()
    {
        Values.Clear();
        IsUnavailable = false;
    }
}

internal sealed class SoulseekFixture : IAsyncDisposable
{
    private MetadataRig? _metadata;

    private SoulseekFixture(DownloadHarness downloads)
    {
        Downloads = downloads;
        Journal = new(Library.Writer, Library.Time);
        Services = new(new MemorySettings(), Library.Writer);
        Shares = new(Library.Writer, Library.Storage, new LocalFileSystem(), Network, Library.Log.For<SoulseekShares>());
        Session = NewSession(Wire);
    }

    internal static async Task<SoulseekFixture> CreateAsync() => new(await DownloadHarness.CreateAsync());

    internal DownloadHarness Downloads { get; }
    internal TempLibrary Library => Downloads.Library;
    internal MetadataRig Metadata => _metadata ??= MetadataRig.Over(Library);
    internal FakeNetwork Network => Downloads.Network;
    internal FakeSoulseekWire Wire { get; } = new();
    internal FakeSoulseekSecrets Secrets { get; } = new();
    internal OutboundJournal Journal { get; }
    internal ExternalServices Services { get; }
    internal SoulseekSession Session { get; }
    internal SoulseekShares Shares { get; }
    internal SoulseekSearch Search => new(Session, Library.Time);
    internal DownloadRunner Runner { get; private set; } = null!;
    internal DownloadCoordinator Coordinator { get; private set; } = null!;

    internal SoulseekSession NewSession(FakeSoulseekWire wire, TimeProvider? clock = null) => new(Library.Writer, Secrets,
        new OutboundBoundary(Journal, Services, () => Network.IsUnmetered, Library.Log.For<OutboundBoundary>()),
        Network, Library.Storage, Library.Events, Shares, clock ?? Library.Time, Library.Log.For<SoulseekSession>(), () => wire);

    /// <summary>
    /// A client over the library of another rig, for the screens.
    /// </summary>
    internal static SoulseekSession Over(TempLibrary library, FakeSoulseekWire wire)
    {
        var network = new FakeNetwork();
        return new(library.Writer, new FakeSoulseekSecrets(), new OutboundBoundary(new OutboundJournal(library.Writer, library.Time),
            new ExternalServices(new MemorySettings(), library.Writer), () => network.IsUnmetered, library.Log.For<OutboundBoundary>()), network,
            library.Storage, library.Events, new SoulseekShares(library.Writer, library.Storage, new LocalFileSystem(), network, library.Log.For<SoulseekShares>()),
            library.Time, library.Log.For<SoulseekSession>(), () => wire);
    }

    internal async Task SignInAsync()
    {
        Session.SetForeground(true);
        Assert.That(await Session.SignInAsync("fake-owner", "secret-password"), Is.EqualTo(SoulseekSignIn.Connected));
    }

    internal void BuildRunner()
    {
        var engine = new Engine(new SoulseekDownload(Session, Network, Library.Time, Library.Log.For<SoulseekDownload>(), Downloads.Store));
        var covers = new AlbumCoverPublisher(Library.Writer, Downloads.Safety.Files, Library.Thumbnails, Library.Events,
            Library.Log.For<AlbumCoverPublisher>(), Downloads.Safety.Directories, Library.Tags);
        var boundary = new OutboundBoundary(Metadata.Journal, Metadata.Services, () => Network.IsUnmetered, Library.Log.For<OutboundBoundary>());
        var youtube = new YouTubeMusicClient(new OutboundHttpClientFactory(boundary),
            new YouTubeHealth(Library.Writer, Library.Time), _ => Metadata.Network);
        var artwork = new DownloadCoverService(Metadata.Covers, new YouTubeAlbums(youtube, Library.Log.For<YouTubeAlbums>()),
            covers, Library.Log.For<DownloadCoverService>(),
            new YouTubeMusicSearch(youtube, null!, Metadata.Services, Library.Log.For<YouTubeMusicSearch>()));
        Runner = new DownloadRunner(Downloads.Store, engine, Downloads.Verifier, Downloads.Publishing, Library.Storage, Network, Downloads.Files,
            Downloads.Safety.Directories, Library.Log.For<DownloadRunner>(), DownloadHarness.Fast,
            replacement: Downloads.RepairPublisher(), downloadCovers: artwork);
        Coordinator = new DownloadCoordinator(Downloads.Store, Runner, Downloads.Work, Network, Library.Storage, Downloads.Files,
            Downloads.Safety.Directories, Downloads.Settings, Library.Log.For<DownloadCoordinator>(), soulseek: Session);
    }

    internal static SoulseekHit Hit(string peer = "peer", string path = @"Music\Artist\2003 - Album [MP3 320]\01. Artist - Title.mp3",
        long size = 2400000, bool freeSlot = true, int queue = 0, int speed = 200000) =>
        new(new(peer, freeSlot, queue, speed), new(path, size, Seconds: 60, Bitrate: 320));

    public async ValueTask DisposeAsync()
    {
        if (Runner?.IsRunning == true)
        {
            var run = Runner.RunAsync();
            Runner.RequestStop(StopCause.System);
            await run.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Session.Dispose();
        if (_metadata is not null)
            await _metadata.DisposeAsync();
        await Downloads.DisposeAsync();
    }

    private sealed class Engine(SoulseekDownload adapter) : IDownloadEngine
    {
        public Task<string> PinVersionAsync(Func<string, CancellationToken, Task> persist, CancellationToken token) =>
            throw new InvalidOperationException("Soulseek does not use yt-dlp.");
        public IAsyncEnumerable<EngineEvent> RunAsync(DownloadUnit unit, string folder, string version, CancellationToken token) =>
            adapter.RunAsync(unit, folder, version, token);
    }
}
