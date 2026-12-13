using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Extractor;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Import;
using PocketMusic.Core.Metadata.CoverArt;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Networking;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources.YouTube;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Metadata;

namespace PocketMusic.Tests.Discography;

internal sealed class DiscographyRig : IAsyncDisposable
{
    internal DiscographyRig(DownloadHarness work, PocketMusic.Core.Sources.Bandcamp.BandcampDiscography? bandcamp = null, bool withCoverSources = false)
    {
        Work = work;
        Metadata = MetadataRig.Over(work.Library, withSources: withCoverSources);
        var boundary = new OutboundBoundary(Metadata.Journal, Metadata.Services, () => true, work.Library.Log.For<OutboundBoundary>());
        var client = new YouTubeMusicClient(new OutboundHttpClientFactory(boundary),
            new YouTubeHealth(work.Library.Writer, work.Library.Time), _ => Metadata.Network);
        var youTubeAlbums = new YouTubeAlbums(client, work.Library.Log.For<YouTubeAlbums>());
        var fallback = new YtDlpSearchFallback(Runtime, work.Safety.Directories, work.Library.Log.For<YtDlpSearchFallback>());
        Search = new(client, fallback, Metadata.Services, work.Library.Log.For<YouTubeMusicSearch>());
        YouTube = new(Runtime, work.Safety.Directories, Search, youTubeAlbums, Metadata.Cache, work.Library.Time, work.Library.Log.For<YouTubeDiscography>());
        Store = new(work.Library.Writer, work.Library.Events, Metadata.Rewriter);
        VideoChannels = new(client, Metadata.Cache, work.Library.Log.For<YouTubeVideoChannels>());
        _albums = youTubeAlbums;
        _artistPage = new YouTubeArtistPage(client, work.Library.Log.For<YouTubeArtistPage>());
        _bandcamp = bandcamp;
        Catalog = new(Store, Metadata.Client, Metadata.Covers, YouTube, youTubeAlbums, Metadata.Cache, work.Library.Log.For<DiscographyCatalog>(), _artistPage, bandcamp,
            services: Metadata.Services);
        CoverPolicy = Metadata.CoverPolicy;
        if (withCoverSources)
        {
            var lib = work.Library;
            var publisher = new AlbumCoverPublisher(lib.Writer, work.Safety.Files, lib.Thumbnails, lib.Events,
                lib.Log.For<AlbumCoverPublisher>(), work.Safety.Directories, lib.Tags);
            DownloadCovers = new(Metadata.Covers, youTubeAlbums, publisher, lib.Log.For<DownloadCoverService>(), Search);
            var repair = new DownloadCoverRepair(lib.Writer, Metadata.Services, DownloadCovers, publisher, lib.Events, work.Store, Metadata.Covers);
            CoverPolicy = new(lib.Writer, Metadata.Covers, publisher, Metadata.Services, work.Safety.Files,
                lib.Log.For<CoverPolicy>(), Metadata.YouTubeCovers, lib.Storage, repair);
        }
        work.BuildRunner(trackSearch: Search, downloadCovers: DownloadCovers);
        Downloads = new(Store, Catalog, YouTube, Search, work.Coordinator, work.Files, work.Library.Storage,
            work.Safety.Directories, work.Library.Log.For<DiscographyDownloads>(), Metadata.YouTubeCovers, bandcamp: bandcamp);
        Wishlist = new(work.Library.Writer, work.Library.Time);
        WishlistDownloads = new(Wishlist, Search, work.Coordinator, Metadata.Cache, Downloads,
            new CollectionMatcher(work.Library.Database, new AlbumTotals()), youTubeAlbums);
    }

    private readonly YouTubeAlbums _albums;
    private readonly YouTubeArtistPage _artistPage;
    private readonly PocketMusic.Core.Sources.Bandcamp.BandcampDiscography? _bandcamp;

    /// <summary>
    /// Gives the catalog and the downloads the releases of SoundCloud.
    /// </summary>
    internal void UseSoundCloud(Core.Sources.SoundCloud.SoundCloudCatalog soundCloud)
    {
        Catalog = new(Store, Metadata.Client, Metadata.Covers, YouTube, _albums, Metadata.Cache, Work.Library.Log.For<DiscographyCatalog>(), _artistPage, _bandcamp, soundCloud,
            Metadata.Services);
        Downloads = new(Store, Catalog, YouTube, Search, Work.Coordinator, Work.Files, Work.Library.Storage,
            Work.Safety.Directories, Work.Library.Log.For<DiscographyDownloads>(), Metadata.YouTubeCovers, bandcamp: _bandcamp);
    }

    /// <summary>
    /// Gives the downloads the settings where «Приоритет источников для альбомов» is read.
    /// </summary>
    internal void UseSettings(IAppSettings settings)
    {
        Downloads = new(Store, Catalog, YouTube, Search, Work.Coordinator, Work.Files, Work.Library.Storage,
            Work.Safety.Directories, Work.Library.Log.For<DiscographyDownloads>(), Metadata.YouTubeCovers, settings, _bandcamp);
    }

    internal DownloadHarness Work { get; }
    internal MetadataRig Metadata { get; }
    internal DownloadCoverService? DownloadCovers { get; }
    internal CoverPolicy CoverPolicy { get; }
    internal CatalogRuntime Runtime { get; } = new();
    internal YouTubeMusicSearch Search { get; }
    internal YouTubeDiscography YouTube { get; }
    internal YouTubeVideoChannels VideoChannels { get; }
    internal DiscographyStore Store { get; }
    internal DiscographyCatalog Catalog { get; private set; }
    internal DiscographyDownloads Downloads { get; private set; }
    internal WishlistStore Wishlist { get; }
    internal WishlistDownloads WishlistDownloads { get; }

    /// <summary>
    /// Makes the search for the other songs of an artist over the sources of a test.
    /// </summary>
    internal ArtistSongSearch SongSearch(params IEnumerable<Core.Sources.ISearchSource> sources) => new(Work.Library.Database, sources, YouTube, VideoChannels,
        new CollectionMatcher(Work.Library.Database, new AlbumTotals()), Metadata.Cache, Work.Library.Time, Work.Library.Log.For<ArtistSongSearch>());

    internal static async Task<DiscographyRig> CreateAsync() => new(await DownloadHarness.CreateAsync());

    internal static string Read(string name) =>
        File.ReadAllText(Path.Combine(TestContext.CurrentContext.TestDirectory, "Fixtures", "discography", name));

    internal static string SearchPage(string name) =>
        File.ReadAllText(Path.Combine(TestContext.CurrentContext.TestDirectory, "Resources", "YouTubeMusic", name));

    internal void RecordingSearch(string videos = "radiohead-videos.json") =>
        Metadata.Network.Route(u => u.AbsolutePath == "/youtubei/v1/search", request =>
        {
            var body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return FakeWeb.JsonAnswer(SearchPage(body.Contains("EgWKAQIIAWoM", StringComparison.Ordinal) ? "radiohead-songs.json" : videos));
        });

    internal void ChannelPlaylists(params AlbumCopy[] copies)
    {
        Runtime.Reply = args => args[^1].Contains("/results?", StringComparison.Ordinal)
            ? [Read("yt-channel.json")]
            : args[^1].EndsWith("/releases", StringComparison.Ordinal)
                ? [Read("yt-releases.json")]
                : copies.Where(c => args.Contains(c.Url, StringComparer.Ordinal)).Select(c =>
                    System.Text.Json.JsonSerializer.Serialize(new
                    {
                        id = c.Id,
                        entries = c.Tracks.Select(t => new { id = t.Id, title = t.Title, duration = t.DurationMs / 1000 }),
                    }));
    }

    internal IServiceCollection Services() => new ServiceCollection()
        .AddSingleton(typeof(ILogger<>), typeof(NullLogger<>))
        .AddSingleton(Store)
        .AddSingleton(Catalog)
        .AddSingleton(Downloads)
        .AddSingleton(Work.Store)
        .AddSingleton(Work.Coordinator)
        .AddSingleton(Wishlist)
        .AddSingleton(WishlistDownloads)
        .AddSingleton<PocketMusic.Discography.DiscographyPages>();

    internal async Task<long> SeedAlbumAsync(DiscographyEdition edition, int count, bool tagged = true, string? title = null, bool recordings = true)
    {
        var ids = await Work.Library.Writer.ExecuteAsync(c =>
        {
            var key = PocketMusic.Core.Text.NameNormalizer.Normalize(edition.Artist);
            var artist = c.Scalar<long?>("SELECT id FROM artist WHERE name_norm=@key", ("@key", key)) ??
                c.Insert("INSERT INTO artist (mbid,name,name_norm,sort_name) VALUES(@mbid,@name,@key,@key)",
                    ("@mbid", edition.ArtistMbid), ("@name", edition.Artist), ("@key", key));
            long? group = null;
            if (tagged && edition.IsMusicBrainz)
                group = c.Scalar<long?>("SELECT id FROM release_group WHERE mbid=@g", ("@g", edition.GroupId)) ??
                    c.Insert("INSERT INTO release_group (mbid,title,artist_id) VALUES(@g,@title,@artist)",
                        ("@g", edition.GroupId), ("@title", edition.Title), ("@artist", artist));
            var name = title ?? edition.Title;
            var release = c.Insert("""
                INSERT INTO release(mbid,release_group_id,title,title_norm,album_artist_id,date,created_at)
                VALUES(@edition,@group,@name,@key,@albumartist,@date,0)
                """, ("@edition", tagged && edition.IsMusicBrainz ? edition.Id : null), ("@group", group), ("@name", name),
                ("@key", PocketMusic.Core.Text.NameNormalizer.Normalize(name)), ("@albumartist", artist), ("@date", edition.Date));
            var tracks = new List<long>();
            foreach (var track in edition.Tracks.Take(count))
            {
                var recording = c.Insert("INSERT INTO recording(mbid,title,duration_ms) VALUES(@m,@title,@duration)",
                    ("@m", tagged && recordings ? track.RecordingMbid : null), ("@title", track.Title), ("@duration", track.DurationMs));
                c.Execute("INSERT INTO recording_artist (recording_id,artist_id) VALUES(@r,@a)", ("@r", recording), ("@a", artist));
                var id = c.Insert("""
                    INSERT INTO track(recording_id,release_id,disc_no,track_no,title_norm,added_at)
                    VALUES(@recording,@release,@disc,@track,@title,0)
                    """, ("@recording", recording), ("@release", release), ("@disc", track.Disc), ("@track", track.Number),
                    ("@title", PocketMusic.Core.Text.NameNormalizer.Normalize(track.Title)));
                var file = c.Insert("""
                    INSERT INTO file(path,size,mtime,container,codec,bitrate,duration_ms,tags_read_at)
                    VALUES(@path,4000,0,'mp3','mp3',320,@duration,0)
                    """, ("@path", $"album-{release}-track-{id}.mp3"), ("@duration", track.DurationMs));
                c.Execute("INSERT INTO track_file(track_id,file_id,is_primary) VALUES(@t,@f,1)", ("@t", id), ("@f", file));
                tracks.Add(id);
            }
            return (release, tracks);
        });
        Work.Library.Events.Raise(new LibraryChange(ids.tracks, LibraryChangeKind.Added));
        return ids.release;
    }

    public async ValueTask DisposeAsync()
    {
        await Metadata.DisposeAsync();
        await Work.DisposeAsync();
    }

    internal sealed class CatalogRuntime : IExtractorRuntime
    {
        internal List<(OutboundOperation? Operation, OutboundProvider Provider, IReadOnlyList<string> Arguments)> Calls { get; } = [];
        internal Func<IReadOnlyList<string>, IEnumerable<string>> Reply { get; set; } = _ => [];
        public ExtractorVersion ActiveVersion { get; } = new("test", "2026.1", true);
        public ExtractorStatus Status => throw new NotSupportedException();
        public event EventHandler? StatusChanged { add { } remove { } }
        public Task EnsureReadyAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<ExtractorVersion> PinActiveVersionAsync(Func<ExtractorVersion, CancellationToken, Task> persist, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<ExtractorLine> RunAsync(OutboundIntent? operation, OutboundProvider provider,
            IReadOnlyList<string> args, string stagingDir, string version, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Calls.Add((operation?.Operation, provider, args));
            foreach (var line in Reply(args))
            {
                await Task.Yield();
                cancellationToken.ThrowIfCancellationRequested();
                yield return new ExtractorLine(ExtractorStream.Stdout, line);
            }
        }

        public Task<ExtractorUpdateResult> CheckForUpdateAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> RollbackAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task RecordExtractionAsync(string version, string linkIdentity, ExtractionOutcome outcome, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public void SetChannel(ExtractorChannel channel) => throw new NotSupportedException();
        public void SetAutomaticUpdates(bool enabled) => throw new NotSupportedException();
    }
}
