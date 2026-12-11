using System.Collections.Concurrent;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Import;
using PocketMusic.Core.Metadata.CoverArt;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Networking;
using PocketMusic.Core.Sources.Telegram;
using PocketMusic.Core.Sources.YouTube;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Metadata;
using PocketMusic.Tests.Sources.Soulseek;

namespace PocketMusic.Tests.Sources.Telegram;

/// <summary>
/// A Telegram that answers from scripts: the tests never sign in to a real account.
/// </summary>
internal sealed class FakeTelegramWire : ITelegramWire
{
    internal static readonly TelegramAccount Owner = new(42, "Владелец", false);

    internal Func<string, TelegramLoginReply> SendCode { get; set; } = _ => new(TelegramLoginNext.Code);
    internal Func<string, TelegramLoginReply> SignIn { get; set; } = _ => new(TelegramLoginNext.Done, Account: Owner);
    internal Func<string, TelegramLoginReply> Password { get; set; } = _ => new(TelegramLoginNext.Done, Account: Owner);
    internal Func<TelegramAccount> Resume { get; set; } = () => Owner;
    internal Func<CancellationToken, Task<TelegramAccount>>? ResumeLater { get; set; }
    internal Action LogOut { get; set; } = () => { };
    internal Func<IReadOnlyList<TelegramChannel>> Channels { get; set; } = () => [];
    internal Func<Task<IReadOnlyList<TelegramChannel>>>? ChannelsLater { get; set; }
    internal Func<TelegramChannel, string, TelegramFilter, int, CancellationToken, Task<IReadOnlyList<TelegramAudio>>> Search { get; set; } =
        (_, _, _, _, _) => Task.FromResult<IReadOnlyList<TelegramAudio>>([]);
    internal Func<string, TelegramGlobalOffset?, CancellationToken, Task<TelegramGlobalPage>> Global { get; set; } =
        (_, _, _) => Task.FromResult(new TelegramGlobalPage([], null));
    internal Func<TelegramPeer, int, TelegramAudio?> Message { get; set; } = (_, _) => null;
    internal Func<TelegramFile, long, int, CancellationToken, Task<byte[]>> Chunk { get; set; } = (_, _, _, _) => Task.FromResult(Array.Empty<byte>());

    /// <summary>
    /// The requests in the order they came, without their content: <c>send_code</c>, <c>search:Music</c>, <c>chunk:524288</c>…
    /// </summary>
    internal ConcurrentQueue<string> Calls { get; } = new();

    /// <summary>
    /// What the sign-in sent, to check that the cloud password never goes as text.
    /// </summary>
    internal ConcurrentQueue<string> Sent { get; } = new();

    internal int Disposals { get; private set; }

    public event EventHandler<byte[]>? SessionChanged;

    public event EventHandler<TelegramException>? LateFailure;

    public Func<CancellationToken, Task>? Gate { get; set; }

    internal void EmitSession(string session) => SessionChanged?.Invoke(this, System.Text.Encoding.UTF8.GetBytes(session));

    /// <summary>
    /// The error of a request whose caller already stopped waiting, as the real wire reports it.
    /// </summary>
    internal void EmitLate(TelegramException error) => LateFailure?.Invoke(this, error);

    // Like the real wire: every request passes the gate of its owner first.
    private Task PassAsync(CancellationToken token) => Gate?.Invoke(token) ?? Task.CompletedTask;

    public async Task<TelegramLoginReply> SendCodeAsync(string phone, CancellationToken token)
    {
        await PassAsync(token);
        Calls.Enqueue("send_code");
        Sent.Enqueue(phone);
        return SendCode(phone);
    }

    public async Task<TelegramLoginReply> SignInAsync(string code, CancellationToken token)
    {
        await PassAsync(token);
        Calls.Enqueue("sign_in");
        Sent.Enqueue(code);
        var reply = SignIn(code);
        if (reply.Next == TelegramLoginNext.Done)
            EmitSession("session-after-code");
        return reply;
    }

    public async Task<TelegramLoginReply> CheckPasswordAsync(string password, CancellationToken token)
    {
        // The real wire turns the password into the SRP check value (its own test covers that); the fake records only that a check
        // was sent.
        await PassAsync(token);
        Calls.Enqueue("password");
        Sent.Enqueue("srp-check");
        var reply = Password(password);
        if (reply.Next == TelegramLoginNext.Done)
            EmitSession("session-after-password");
        return reply;
    }

    public async Task<TelegramAccount> ResumeAsync(CancellationToken token)
    {
        await PassAsync(token);
        Calls.Enqueue("resume");
        return ResumeLater is { } later ? await later(token) : Resume();
    }

    public async Task LogOutAsync(CancellationToken token)
    {
        await PassAsync(token);
        Calls.Enqueue("logout");
        LogOut();
    }

    public async Task<IReadOnlyList<TelegramChannel>> ChannelsAsync(CancellationToken token)
    {
        await PassAsync(token);
        Calls.Enqueue("channels");
        return ChannelsLater is { } later ? await later() : Channels();
    }

    public async Task<IReadOnlyList<TelegramAudio>> SearchAsync(TelegramChannel channel, string query, TelegramFilter filter, int minId,
        int offsetId, int limit, CancellationToken token)
    {
        await PassAsync(token);
        Calls.Enqueue($"search:{channel.Id}:{filter}:{minId}" + (offsetId == 0 ? "" : ":" + offsetId));
        // Like Telegram: newest first, only messages above minId and below offsetId, not more than a page.
        var found = await Search(channel, query, filter, minId, token);
        return found.Where(item => item.MessageId > minId && (offsetId == 0 || item.MessageId < offsetId))
            .OrderByDescending(item => item.MessageId).Take(limit).ToList();
    }

    public async Task<TelegramGlobalPage> SearchGlobalAsync(string query, TelegramGlobalOffset? offset, int limit, CancellationToken token)
    {
        await PassAsync(token);
        Calls.Enqueue("global:" + limit);
        return await Global(query, offset, token);
    }

    public async Task<TelegramAudio?> MessageAsync(TelegramPeer peer, int messageId, CancellationToken token)
    {
        await PassAsync(token);
        Calls.Enqueue("message:" + messageId);
        return Message(peer, messageId);
    }

    public async Task<byte[]> ChunkAsync(TelegramFile file, long offset, int limit, CancellationToken token)
    {
        await PassAsync(token);
        Calls.Enqueue("chunk:" + offset);
        return await Chunk(file, offset, limit, token);
    }

    public void Dispose() => Disposals++;
}

internal sealed class TelegramFixture : IAsyncDisposable
{
    internal const string ApiHash = "0123456789abcdef0123456789abcdef";

    private TelegramFixture(DownloadHarness downloads)
    {
        Downloads = downloads;
        Journal = new(Library.Writer, Library.Time);
        Services = new ExternalServices(Downloads.Settings);
        Session = NewSession();
    }

    internal static async Task<TelegramFixture> CreateAsync() => new(await DownloadHarness.CreateAsync());

    internal DownloadHarness Downloads { get; }
    internal TempLibrary Library => Downloads.Library;
    internal FakeNetwork Network => Downloads.Network;
    internal FakeTelegramWire Wire { get; } = new();
    internal FakeSoulseekSecrets Secrets { get; } = new();
    internal OutboundJournal Journal { get; }
    internal ExternalServices Services { get; }
    internal TelegramSession Session { get; private set; }
    internal List<(TelegramAppData App, byte[]? Session)> Created { get; } = [];
    internal TelegramFeed Feed => new(Session, Library.Writer, Library.Log.For<TelegramFeed>());
    internal TelegramSearch Search => new(Session, Library.Log.For<TelegramSearch>());
    internal DownloadRunner Runner { get; private set; } = null!;
    internal MetadataRig Metadata => _metadata ??= MetadataRig.Over(Library);
    private MetadataRig? _metadata;
    internal DownloadCoordinator Coordinator { get; private set; } = null!;

    /// <summary>
    /// A session over the same database and secrets, as after a restart of the process. The rate limit is wide: the limiter has its own test.
    /// </summary>
    internal TelegramSession NewSession(TelegramRateLimiter? limiter = null) => new(Library.Writer, Secrets,
        new OutboundBoundary(Journal, Services, () => Network.IsUnmetered, Library.Log.For<OutboundBoundary>()), Services, Library.Time,
        Library.Log.For<TelegramSession>(), (app, session) =>
        {
            lock (Created)
                Created.Add((app, session));
            return Wire;
        }, limiter ?? new TelegramRateLimiter(Library.Time, 1000, 1000));

    internal TelegramSession Restart()
    {
        Session.Dispose();
        Session = NewSession();
        return Session;
    }

    internal async Task SignInAsync()
    {
        await Session.Ready;
        Assert.That(await Session.SubmitAppDataAsync("12345", ApiHash), Is.EqualTo(TelegramLoginResult.Next));
        Assert.That(await Session.SubmitPhoneAsync("+7 900 000-00-00"), Is.EqualTo(TelegramLoginResult.Next));
        Assert.That(await Session.SubmitCodeAsync("11111"), Is.EqualTo(TelegramLoginResult.Done));
    }

    internal async Task SelectAsync(params TelegramChannel[] channels)
    {
        foreach (var channel in channels)
            await Session.SelectAsync(channel, true);
    }

    internal void BuildRunner()
    {
        var engine = new Engine(new TelegramDownload(Session, Network, Library.Log.For<TelegramDownload>(), Downloads.Files, Library.Storage));
        var covers = new AlbumCoverPublisher(Library.Writer, Downloads.Safety.Files, Library.Thumbnails, Library.Events,
            Library.Log.For<AlbumCoverPublisher>(), Downloads.Safety.Directories, Library.Tags);
        var zip = new ZipExtractor(new ImportTypeDetector(Library.Tags, Library.Log.For<ImportTypeDetector>()), Downloads.Safety.Files,
            Library.Log.For<ZipExtractor>());
        var archives = new TelegramArchive(zip, Downloads.Publishing, covers, Library.Log.For<TelegramArchive>(), Library.Tags);
        // The covers of downloads (add-download-covers) as the app wires them; the fake network answers nothing.
        var boundary = new OutboundBoundary(Metadata.Journal, Metadata.Services, () => Network.IsUnmetered, Library.Log.For<OutboundBoundary>());
        var youtube = new YouTubeMusicClient(new OutboundHttpClientFactory(boundary), new YouTubeHealth(Library.Writer, Library.Time), _ => Metadata.Network);
        var downloadCovers = new DownloadCoverService(Metadata.Covers, new YouTubeAlbums(youtube, Library.Log.For<YouTubeAlbums>()), covers,
            Library.Log.For<DownloadCoverService>(), new YouTubeMusicSearch(youtube, null!, Metadata.Services, Library.Log.For<YouTubeMusicSearch>()));
        Runner = new DownloadRunner(Downloads.Store, engine, Downloads.Verifier, Downloads.Publishing, Library.Storage, Network, Downloads.Files,
            Downloads.Safety.Directories, Library.Log.For<DownloadRunner>(), DownloadHarness.Fast, replacement: Downloads.RepairPublisher(),
            downloadCovers: downloadCovers, archives: archives);
        Coordinator = new DownloadCoordinator(Downloads.Store, Runner, Downloads.Work, Network, Library.Storage, Downloads.Files,
            Downloads.Safety.Directories, Downloads.Settings, Library.Log.For<DownloadCoordinator>(), telegram: Session);
        // The harness runs this executor in DownloadHarness.RunAsync.
        Downloads.Runner = Runner;
    }

    internal static TelegramChannel Channel(long id = 100, string title = "Музыка канала", string? username = "music_channel") =>
        new(id, 7000 + id, title, username);

    internal static TelegramAudio Audio(TelegramChannel channel, int id, string? performer = "Кино", string? title = "Кукушка",
        int? seconds = 240, long size = 9_600_000, string? mime = "audio/mpeg", string? fileName = "kino.mp3", bool audioAttribute = true,
        bool voice = false, bool isProtected = false, DateTimeOffset? date = null) =>
        new(channel.Peer, channel.Title, channel.Username, id, date ?? DateTimeOffset.FromUnixTimeSeconds(1_800_000_000 + id),
            new TelegramFile(9000 + id, 1, [1, 2, 3], 2, size, mime, fileName), performer, title, seconds)
        {
            HasAudioAttribute = audioAttribute,
            Voice = voice,
            Protected = isProtected,
        };

    public async ValueTask DisposeAsync()
    {
        if (Runner?.IsRunning == true)
        {
            var run = Runner.RunAsync();
            Runner.RequestStop(StopCause.System);
            await run.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Session.Dispose();
        await Downloads.DisposeAsync();
    }

    private sealed class Engine(TelegramDownload adapter) : IDownloadEngine
    {
        public Task<string> PinVersionAsync(Func<string, CancellationToken, Task> persist, CancellationToken token) =>
            throw new InvalidOperationException("Telegram does not use yt-dlp.");

        public IAsyncEnumerable<EngineEvent> RunAsync(DownloadUnit unit, string folder, string version, CancellationToken token) =>
            adapter.RunAsync(unit, folder, version, token);
    }
}
