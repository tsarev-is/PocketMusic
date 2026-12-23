using System.Collections.Concurrent;
using System.Net;
using System.Text;
using PocketMusic.Core.Metadata;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Networking;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Podcasts;
using PocketMusic.Core.Sources.YouTube;
using PocketMusic.Podcasts;
using PocketMusic.Shell;
using PocketMusic.Tests.Discography;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Metadata;

namespace PocketMusic.Tests.Podcasts;

internal sealed class PodcastRig : IAsyncDisposable
{
    internal const string Link = "https://show.example/feed";
    internal static readonly byte[] Picture = CoverFixtures.Image(16, format: SkiaSharp.SKEncodedImageFormat.Png);
    internal TempLibrary Library { get; }
    internal MemorySettings Settings { get; } = new();
    internal Acquisition.FakeBackgroundWork Work { get; } = new();
    internal ExternalServices Services { get; }
    internal OutboundJournal Journal { get; }
    internal PodcastStore Store { get; }
    internal PodcastRefresh Refresh { get; private set; }
    internal PodcastDownloads Downloads { get; }
    internal PodcastSearchClient Search { get; }
    internal PodcastViewModel Model { get; private set; }
    internal FullPhone Files { get; } = new();
    internal EpisodeStream Stream { get; }
    internal Transport Http { get; } = new();
    internal Pages Navigation { get; } = new();
    internal DiscographyRig.CatalogRuntime Runtime { get; } = new();
    internal VideoPodcasts Videos { get; private set; }
    private readonly HttpClient _client;
    private readonly Func<VideoPodcasts> _videos;

    internal static byte[] Fixture(string name) =>
        File.ReadAllBytes(RepositoryPaths.File("src", "PocketMusic.Tests", "Podcasts", "Fixtures", name));

    private PodcastRig(TempLibrary library)
    {
        Library = library;
        var settings = Settings;
        Services = new ExternalServices(settings, library.Writer);
        Journal = new OutboundJournal(library.Writer, library.Time);
        var boundary = new OutboundBoundary(Journal, Services, () => true, library.Log.For<OutboundBoundary>());
        var outbound = new OutboundHttpClientFactory(boundary);
        _client = outbound.CreateClient(Http);
        Store = new PodcastStore(library.Writer, library.Time, Path.Combine(library.Root, "files", "podcasts"));
        var directories = new AppDirectories(Path.Combine(library.Root, "app-files"), Path.Combine(library.Root, "app-nobackup"));
        var audio = new VideoAudio(new YouTubeStreamResolver(Runtime, directories, outbound, _ => Http), library.Time);
        var channels = new YouTubeVideoChannels(new YouTubeMusicClient(outbound, new YouTubeHealth(library.Writer, library.Time), _ => Http),
            new MetadataCache(library.Writer, library.Time, library.Log.For<MetadataCache>()), library.Log.For<YouTubeVideoChannels>());
        _videos = () => new VideoPodcasts(Store, _client, outbound, Services, Runtime, directories, channels, library.Time, library.Log.For<VideoPodcasts>());
        Videos = _videos();
        Stream = new EpisodeStream(boundary, Services, Journal, library.Log.For<EpisodeStream>(), audio);
        Search = new PodcastSearchClient(_client, Services, library.Time);
        Downloads = new PodcastDownloads(Store, _client, Services, settings, library.Log.For<PodcastDownloads>(), Work, videos: audio);
        Refresh = NewRefresh();
        Model = NewModel();
    }

    /// <summary>
    /// Starts the app again: nothing but the library and the files is left of what was before.
    /// </summary>
    internal void Restart()
    {
        Videos = _videos();
        Refresh = NewRefresh();
        Model = NewModel();
    }

    private PodcastRefresh NewRefresh() => new(Store, _client, Services, Library.Time, Downloads, Library.Log.For<PodcastRefresh>(), Videos);

    private PodcastViewModel NewModel() => new(Store, Refresh, Downloads, Search, new PodcastConsent(Services, Library.Log.For<PodcastConsent>()),
        Library.Time, Library.Log.For<PodcastViewModel>(), Navigation, access: Library.Storage, files: Files, videos: Videos);

    internal static async Task<PodcastRig> CreateAsync(bool enabled = true, bool search = false)
    {
        var rig = new PodcastRig(await TempLibrary.CreateAsync());
        await Task.WhenAll(rig.Services.Podcasts.Ready, rig.Services.PodcastSearch.Ready, rig.Services.PodcastNightRefresh.Ready);
        if (enabled)
            await rig.Services.Podcasts.SetAsync(true);
        if (search)
            await rig.Services.PodcastSearch.SetAsync(true);
        return rig;
    }

    internal static byte[] Feed(int count = 1, bool cover = false)
    {
        var xml = new StringBuilder("<rss version='2.0' xmlns:itunes='http://www.itunes.com/dtds/podcast-1.0.dtd'><channel><title>Космос</title><itunes:author>Звёзды</itunes:author>");
        if (cover)
            xml.Append("<itunes:image href='https://cover.example/art'/>");
        for (var i = 0; i < count; i++)
            xml.Append($"<item><title>Эпизод {i}</title><guid>{i}</guid><pubDate>{DateTimeOffset.UnixEpoch.AddDays(i + 1):R}</pubDate>" +
                $"<itunes:season>2</itunes:season><itunes:episode>{i}</itunes:episode><itunes:explicit>yes</itunes:explicit>" +
                $"<itunes:duration>00:20:00</itunes:duration><enclosure type='audio/mpeg' length='6' url='http://audio.example/{i}'/></item>");
        return Encoding.UTF8.GetBytes(xml.Append("</channel></rss>").ToString());
    }

    internal static HttpResponseMessage Reply(byte[] data, string type = "application/xml", HttpStatusCode status = HttpStatusCode.OK)
    {
        var response = new HttpResponseMessage(status) { Content = new ByteArrayContent(data) };
        response.Content.Headers.ContentType = new(type);
        return response;
    }

    /// <summary>
    /// A file whose first byte still fits on the phone.
    /// </summary>
    internal sealed class FullFile(string path, FileMode mode, bool atTheEnd = false) : FileStream(path, mode, FileAccess.Write, FileShare.None, 1, true)
    {
        private bool _failed;

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            base.Write(buffer[..1]);
            throw Full();
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await base.WriteAsync(atTheEnd ? buffer : buffer[..1], cancellationToken);
            if (!atTheEnd)
                throw Full();
        }

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            if (atTheEnd && !_failed)
                throw Full();
        }

        private IOException Full()
        {
            _failed = true;
            return new IOException("No space left on device", 28);
        }
    }

    internal sealed class FullPhone : LocalFileSystem
    {
        internal bool IsFull { get; set; }

        public override FileStream OpenWrite(string path, bool truncate = true) =>
            IsFull ? new FullFile(path, FileMode.Create) : base.OpenWrite(path, truncate);

        public override FileStream OpenNew(string path) => IsFull ? new FullFile(path, FileMode.CreateNew) : base.OpenNew(path);
    }

    internal sealed class Transport : HttpMessageHandler
    {
        internal ConcurrentQueue<Uri> Calls { get; } = new();
        internal Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? Handler;
        internal string Results = "normal";
        internal int Items = 1;
        internal bool Cover;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var uri = request.RequestUri!;
            Calls.Enqueue(uri);
            return Handler?.Invoke(request, token) ?? Task.FromResult(uri.Host switch
            {
                "itunes.apple.com" => Reply(Fixture("ITunesSearch/" + Results + ".json"), "application/json"),
                "cover.example" => Reply(Picture, "image/png"),
                "audio.example" => Reply("abcdef"u8.ToArray(), "audio/mpeg"),
                _ => Reply(Feed(Items, Cover)),
            });
        }
    }

    /// <summary>
    /// The pages a press has opened.
    /// </summary>
    internal sealed class Pages : INavigator
    {
        internal List<NavRef> Opened { get; } = [];
        public bool CanOpen(NavRef target) => true;
        public bool Open(NavRef target)
        {
            Opened.Add(target);
            return true;
        }
    }

    internal sealed class Music : IPlayingTracks
    {
        public event EventHandler? Changed;
        public bool IsInUse(long trackId) => false;
        public long? PlayingTrackId { get; private set; }
        public void Play()
        {
            PlayingTrackId = 1;
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await Library.DisposeAsync();
    }
}
