using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Networking;
using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.Core.Recommendations.Graph;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources.Bandcamp;
using PocketMusic.Core.Sources.SoundCloud;
using PocketMusic.Core.Sources.YouTube;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Metadata;
using PocketMusic.Tests.Sources;
using PocketMusic.Tests.Sources.Bandcamp;

namespace PocketMusic.Tests.Recommendations;

/// <summary>
/// The night search for «Можно скачать»: what it asks, how much, and when it does not ask at all.
/// </summary>
public sealed class DiscoveryShelfTests
{
    [Test]
    public async Task ADiscoveryOfferSkipsShortAndInstrumentalPreviews()
    {
        await using var rig = await ShelfRig.CreateAsync(neighbours: 0);
        var shortTrack = Release("1", "Short", "Band A");
        var outro = Release("2", "Second", "Band B");
        var instrumental = Release("3", "Third", "Band C");
        rig.Styles.Releases = [
            shortTrack with { Track = shortTrack.Track with { DurationMs = 15_000 } },
            outro with { Track = outro.Track with { Title = "Outro" } },
            instrumental with { Track = instrumental.Track with { Title = "Home [Instrumental]" } },
            Release("4", "Full", "Band D"),
        ];

        await rig.Shelf.RunAsync(default);

        Assert.That((await rig.ShownAsync()).Offers.Select(o => o.Title), Is.EqualTo(new[] { "Full" }));
    }

    [Test]
    public async Task TheSearchSendsOnlyTheNamesOfArtistsOutsideTheCollectionAndStyles()
    {
        await using var rig = await ShelfRig.CreateAsync(neighbours: 3);
        rig.YouTube.Has = name => name == "Чужой 1";
        rig.Bandcamp.Has = name => name == "Чужой 2";

        Assert.That(await rig.Shelf.RunAsync(default), Is.EqualTo(GraphRefreshOutcome.Done));

        Assert.That(rig.Styles.Asked, Is.EqualTo(new[] { "рок" }));
        Assert.That(rig.Asked.Distinct(), Is.EquivalentTo(new[] { "Чужой 1", "Чужой 2", "Чужой 3" }));
        Assert.That(rig.Intents, Is.All.Matches<OutboundIntent>(i => i.Operation == OutboundOperation.DiscoveryCandidates));
        var view = await rig.ShownAsync();
        Assert.That((view.State, view.Week), Is.EqualTo((ShelfState.Ready, new DateOnly(2026, 3, 2))));
        Assert.That(view.Offers.Select(o => (o.Artist, o.Copy?.Source)), Is.EquivalentTo(new[] { ("Чужой 1", "YouTubeMusic"), ("Чужой 2", "Bandcamp") }), "nobody has the third");
        Assert.That(view.Offers, Is.All.Matches<ReleaseOffer>(o => o.Reason is not null));
        Assert.That(rig.YouTube.Asked.Count(n => n == "Чужой 3") + rig.Bandcamp.Asked.Count(n => n == "Чужой 3") + rig.SoundCloud.Asked.Count(n => n == "Чужой 3"), Is.EqualTo(3),
            "one question to each of the three sources");

        var asked = rig.Asked.Count;
        rig.At(3, 3, 3, 10);
        Assert.That(await rig.Shelf.RunAsync(default), Is.EqualTo(GraphRefreshOutcome.Done));
        Assert.That(rig.Asked, Has.Count.EqualTo(asked), "once a week");
    }

    [Test]
    public async Task TheSearchStopsAfterThirtyRequests()
    {
        await using var rig = await ShelfRig.CreateAsync(neighbours: 30);
        rig.SoundCloud.Has = _ => true;

        await rig.Shelf.RunAsync(default);

        Assert.That(rig.Asked.Count + rig.Styles.Asked.Count, Is.EqualTo(DiscoveryShelf.Budget));
        Assert.That((await rig.ShownAsync()).Offers, Has.Count.EqualTo(9), "three requests for each, and one went to the style");
    }

    [Test]
    public async Task TheShelfHoldsTen()
    {
        await using var rig = await ShelfRig.CreateAsync(neighbours: 20);
        rig.YouTube.Has = _ => true;

        await rig.Shelf.RunAsync(default);

        Assert.That((await rig.ShownAsync()).Offers, Has.Count.EqualTo(DiscoveryShelf.Size));
        Assert.That(rig.Asked, Has.Count.EqualTo(DiscoveryShelf.Size));
    }

    [Test]
    public async Task AReleaseOfAStyleNeedsNoSearchForACopy()
    {
        await using var rig = await ShelfRig.CreateAsync(neighbours: 0);
        await rig.Taste.Taste.TrackAsync("Песня", "Любимый", release: await rig.Taste.Taste.ReleaseAsync("Старый альбом", "Любимый"));
        rig.Styles.Releases = [Release("1", "Свежий", "Новичок"), Release("2", "Старый альбом", "Любимый"), Release("3", "Ещё", "Новичок"), Release("4", "Новый альбом", "Любимый")];

        await rig.Shelf.RunAsync(default);

        var offers = (await rig.ShownAsync()).Offers;
        Assert.That(offers.Select(o => (o.Artist, o.Title)), Is.EqualTo(new[] { ("Новичок", "Свежий"), ("Любимый", "Новый альбом") }),
            "one release of an artist, and of one who is in the collection only what is not there");
        var offer = offers[0];
        Assert.That((offer.Title, offer.Artist, offer.Url), Is.EqualTo(("Свежий", "Новичок", "https://a.bandcamp.com/album/1")), "with its page");
        Assert.That(offer.Copy!.Title, Is.EqualTo("Трек"));
        Assert.That(rig.Asked, Is.Empty);
    }

    [Test]
    public async Task WithoutWifiTheNextNightGoesOn()
    {
        await using var rig = await ShelfRig.CreateAsync(neighbours: 2);
        rig.YouTube.Has = _ => true;
        rig.Network.IsUnmetered = false;

        Assert.That(await rig.Shelf.RunAsync(default), Is.EqualTo(GraphRefreshOutcome.Deferred));
        Assert.That((rig.Asked.Count, rig.Styles.Asked.Count), Is.EqualTo((0, 0)));
        rig.At(3, 2, 12);
        Assert.That((await rig.ShownAsync()).State, Is.EqualTo(ShelfState.Waiting));

        rig.Network.IsUnmetered = true;
        Assert.That(await rig.Shelf.RunAsync(default), Is.EqualTo(GraphRefreshOutcome.Deferred), "only at night");
        rig.At(3, 3, 3, 30);
        Assert.That(await rig.Shelf.RunAsync(default), Is.EqualTo(GraphRefreshOutcome.Done));
        Assert.That((await rig.ShownAsync()).Offers, Has.Count.EqualTo(2));
    }

    [Test]
    public async Task MusicAndTheSwitchStopTheSearch()
    {
        await using var rig = await ShelfRig.CreateAsync(neighbours: 2);
        rig.Playing.Play(1);
        Assert.That(await rig.Shelf.RunAsync(default), Is.EqualTo(GraphRefreshOutcome.Deferred));

        rig.Playing.Pause();
        rig.Taste.Taste.Services.SetDiscoveryCandidatesEnabled(false);
        Assert.That(await rig.Shelf.RunAsync(default), Is.EqualTo(GraphRefreshOutcome.Disabled));
        Assert.That((await rig.ShownAsync()).State, Is.EqualTo(ShelfState.Off));
        Assert.That(rig.Asked, Is.Empty);
    }

    [Test]
    public async Task ARunThatWasCutShortKeepsWhatItSpent()
    {
        await using var rig = await ShelfRig.CreateAsync(neighbours: 30);
        rig.SoundCloud.Answered = count =>
        {
            if (count == 4)
            {
                rig.Playing.Play(1);
            }
        };

        Assert.That(await rig.Shelf.RunAsync(default), Is.EqualTo(GraphRefreshOutcome.Deferred));
        var spent = rig.Asked.Count;
        rig.Playing.Pause();
        await rig.Shelf.RunAsync(default);
        Assert.That(rig.Asked.Count + rig.Styles.Asked.Count, Is.EqualTo(DiscoveryShelf.Budget), "both runs share one budget");
        Assert.That(spent, Is.EqualTo(12));
    }

    [Test]
    public async Task AnArtistExcludedFromThePageOfTheNetworkIsNotAskedFor()
    {
        await using var rig = await ShelfRig.CreateAsync(neighbours: 3);
        await rig.Taste.Taste.Reactions.NeverArtistAsync("Чужой 1", null, null, "artist_page");

        Assert.That(await rig.Shelf.RunAsync(default), Is.EqualTo(GraphRefreshOutcome.Done));

        Assert.That(rig.Asked.Distinct(), Is.EquivalentTo(new[] { "Чужой 2", "Чужой 3" }));
    }

    [Test]
    public async Task AnArtistExcludedAfterTheShelfWasMadeLeavesIt()
    {
        await using var rig = await ShelfRig.CreateAsync(neighbours: 2);
        rig.YouTube.Has = _ => true;
        await rig.Shelf.RunAsync(default);
        var offers = (await rig.ShownAsync()).Offers;

        var receipt = await rig.Taste.Taste.Reactions.NeverArtistAsync(offers[0].Artist, offers[0].ArtistMbid, null, "artist_page");
        Assert.That((await rig.ShownAsync()).Offers.Select(o => o.Id), Is.EqualTo(new[] { offers[1].Id }));

        await rig.Taste.Taste.Reactions.UndoAsync(receipt);
        Assert.That((await rig.ShownAsync()).Offers, Has.Count.EqualTo(2));
    }

    [Test]
    public async Task ARefusedCandidateNeverReturnsAndAnUnansweredOneRestsForFourWeeks()
    {
        await using var rig = await ShelfRig.CreateAsync(neighbours: 2);
        rig.YouTube.Has = _ => true;
        await rig.Shelf.RunAsync(default);
        var offers = (await rig.ShownAsync()).Offers;
        await rig.Taste.Store.MarkOfferAsync(offers[0].Id, OfferStatus.Dismissed);
        Assert.That((await rig.ShownAsync()).Offers.Select(o => o.Id), Is.EqualTo(new[] { offers[1].Id }));
        await rig.Taste.Store.MarkOfferAsync(offers[0].Id, offers[0].Status);
        Assert.That((await rig.ShownAsync()).Offers, Has.Count.EqualTo(2), "taken back");
        await rig.Taste.Store.MarkOfferAsync(offers[0].Id, OfferStatus.Dismissed);

        rig.At(3, 9, 3, 30);
        await rig.Shelf.RunAsync(default);
        rig.At(3, 9, 12);
        Assert.That((await rig.ShownAsync()).Offers, Is.Empty);

        rig.At(4, 6, 3, 30);
        await rig.Shelf.RunAsync(default);
        rig.At(4, 6, 12);
        Assert.That((await rig.ShownAsync()).Offers.Select(o => o.Artist), Is.EqualTo(new[] { offers[1].Artist }));
    }

    [Test]
    public async Task BandcampIsAskedForAStyleByItsTagUnderTheOperationOfTheShelf()
    {
        await using var work = await DownloadHarness.CreateAsync();
        var fixture = new BandcampFixture(work);
        string? body = null;
        fixture.Web.Route(FakeWeb.Path(BandcampAddresses.Discover), request =>
        {
            body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return FakeWeb.JsonAnswer(
                """
                {"results":[
                    {"resultType":"a","itemId":11,"bandId":22,"title":"Глубина","albumArtist":"Новичок","itemUrl":"https://novice.bandcamp.com/album/depth","releaseDate":"2026-02-27 00:00:00 UTC",
                        "playerData":{"id":33,"title":"Волна","duration":201.5,"artId":44,"url":"https://novice.bandcamp.com/track/wave"}},
                    {"resultType":"a","itemId":12,"bandId":22,"title":"Предзаказ","albumArtist":"Новичок","itemUrl":"https://novice.bandcamp.com/album/pre","isAlbumPreorder":true,"playerData":{"id":34,"title":"Т"}},
                    {"resultType":"a","itemId":13,"bandId":22,"title":"Немой","albumArtist":"Новичок","itemUrl":"https://novice.bandcamp.com/album/mute","playerData":null},
                    {"resultType":"a","itemId":14,"bandId":22,"title":"Без шифрования","albumArtist":"Новичок","itemUrl":"http://novice.bandcamp.com/album/x","playerData":{"id":35,"title":"Т"}}]}
                """);
        });

        var releases = await fixture.Client().NewReleasesAsync("Dream Pop", OutboundIntent.DiscoveryCandidates(() => true), default);

        Assert.That(body, Does.Contain("\"tag_norm_names\":[\"dream-pop\"]"));
        var release = releases.Single();
        Assert.That((release.Id, release.Title, release.Artist, release.Date), Is.EqualTo(("11", "Глубина", "Новичок", "2026-02-27")));
        Assert.That((release.Track.Id, release.Track.Title, release.Track.DurationMs), Is.EqualTo(("33", "Волна", (long?)201_500)));
        Assert.That((await fixture.Journal.ReadAsync()).Single().Operation, Is.EqualTo(OutboundOperation.DiscoveryCandidates));
    }

    [Test]
    public async Task EveryRepeatOfASourceIsTakenFromTheBudgetOfTheCandidateAndOfTheWeek()
    {
        await using var rig = await ShelfRig.CreateAsync(neighbours: 30);
        var web = new FakeWeb(TimeProvider.System);
        SoundCloudKey(web).Route(IsSoundCloud, _ => new HttpResponseMessage(HttpStatusCode.TooManyRequests));
        var shelf = rig.Over(rig.SoundCloudOver(web));

        await shelf.RunAsync(default);

        var searches = web.Requests.Where(r => IsSoundCloud(r.Uri)).GroupBy(r => SoundCloudRig.Query(r.Uri)).ToArray();
        Assert.That(searches.Select(g => g.Count()), Is.All.EqualTo(DiscoveryShelf.PerCandidate), "the source would repeat it for three seconds");
        Assert.That(searches.Sum(g => g.Count()), Is.EqualTo(DiscoveryShelf.Budget));
        Assert.That(rig.Spent, Is.EqualTo(DiscoveryShelf.Budget), "the pages with the key of SoundCloud are no searches");
    }

    [Test]
    public async Task ANewKeyAndASecondSourceShareTheThreeRequestsOfACandidate()
    {
        await using var rig = await ShelfRig.CreateAsync(neighbours: 1);
        var web = new FakeWeb(TimeProvider.System);
        var refused = 0;
        SoundCloudKey(web).Route(IsSoundCloud, _ => refused++ == 0 ? new HttpResponseMessage(HttpStatusCode.Unauthorized) : FakeWeb.JsonAnswer(SoundCloudFixtures.Read("search-tracks-empty.json")));
        web.Status(FakeWeb.Path(BandcampAddresses.Search), HttpStatusCode.ServiceUnavailable);
        var shelf = rig.Over(rig.SoundCloudOver(web), rig.BandcampOver(web));

        Assert.That(await shelf.RunAsync(default), Is.EqualTo(GraphRefreshOutcome.Deferred), "one source did not answer");

        Assert.That(web.Requests.Count(r => IsSoundCloud(r.Uri)), Is.EqualTo(2), "refused, and again with a new key");
        Assert.That(web.Requests.Count(r => r.Uri.AbsolutePath == BandcampAddresses.Search), Is.EqualTo(1), "one was left");
        rig.At(3, 3, 3, 10);
        var before = web.Requests.Count;
        await shelf.RunAsync(default);
        Assert.That(web.Requests, Has.Count.EqualTo(before), "nor the next night of the same week");
        Assert.That(rig.Spent, Is.EqualTo(3));
    }

    [Test]
    public async Task AnInterruptedCandidateGoesOnWithWhatItHasLeft()
    {
        await using var rig = await ShelfRig.CreateAsync(neighbours: 1);
        var web = new FakeWeb(TimeProvider.System);
        web.Status(u => u.AbsolutePath == "/youtubei/v1/search", HttpStatusCode.InternalServerError);
        web.Route(FakeWeb.Path(BandcampAddresses.Search), _ =>
        {
            rig.Playing.Play(1);
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        });
        var shelf = rig.Over(rig.YouTubeOver(web), rig.BandcampOver(web));
        Assert.That(await shelf.RunAsync(default), Is.EqualTo(GraphRefreshOutcome.Deferred));
        Assert.That(rig.Spent, Is.EqualTo(2), "the repeat after the music began was not sent");

        rig.Playing.Pause();
        await shelf.RunAsync(default);

        Assert.That(web.Requests.Count(r => r.Uri.AbsolutePath is "/youtubei/v1/search" or BandcampAddresses.Search), Is.EqualTo(3));
        Assert.That((await rig.Journal!.ReadAsync()).Select(e => e.Operation), Is.All.EqualTo(OutboundOperation.DiscoveryCandidates));
    }

    [Test]
    public async Task TheEndOfTheNightStopsARepeatThatIsDue()
    {
        await using var rig = await ShelfRig.CreateAsync(neighbours: 3);
        rig.At(3, 2, 5, 59);
        var web = new FakeWeb(TimeProvider.System);
        web.Route(FakeWeb.Path(BandcampAddresses.Search), _ =>
        {
            rig.At(3, 2, 6);
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        });

        Assert.That(await rig.Over(rig.BandcampOver(web)).RunAsync(default), Is.EqualTo(GraphRefreshOutcome.Deferred));

        Assert.That(web.Requests, Has.Count.EqualTo(1));
    }

    private static bool IsSoundCloud(Uri uri) => uri.Host == SoundCloudClient.ApiHost;

    private static FakeWeb SoundCloudKey(FakeWeb web)
    {
        static HttpResponseMessage Page(string name) => new(HttpStatusCode.OK) { Content = new StringContent(SoundCloudFixtures.Read(name)) };
        return web.Route(u => u.Host == "soundcloud.com", _ => Page("home.html")).Route(u => u.Host == "a-v2.sndcdn.com", _ => Page("app-nokey.js"))
            .Route(u => u.Host == "a-v2.sndcdn.com" && u.AbsolutePath.EndsWith("/55-fea20d8c.js", StringComparison.Ordinal), _ => Page("app-key.js"));
    }

    private static StyleRelease Release(string id, string title, string artist) =>
        new(id, title, artist, "https://a.bandcamp.com/album/" + id, "2026-02-27", new RawResult(RawKind.Track, SourceIds.Bandcamp, "t" + id, "Трек", [artist], title, 200_000, 1));

    internal sealed class ShelfRig : IAsyncDisposable
    {
        private ShelfRig(EditionRig taste)
        {
            Taste = taste;
            Shelf = new DiscoveryShelf(taste.Writer, taste.Store, taste.Taste.Affinities, taste.Taste.Graph, taste.Taste.Services, [YouTube, Bandcamp, SoundCloud], Network,
                taste.Taste.Library.Time, NullLogger<DiscoveryShelf>.Instance, Styles, Playing);
        }

        internal EditionRig Taste { get; }

        internal OutboundJournal? Journal { get; private set; }

        internal int Spent => (int)Taste.Count("SELECT coalesce(sum(searches), 0) FROM discovery_shelf");

        private OutboundHttpClientFactory Http => field ??= new OutboundHttpClientFactory(new OutboundBoundary(
            Journal = new OutboundJournal(Taste.Writer, Taste.Taste.Library.Time), Taste.Taste.Services, () => Network.IsUnmetered, NullLogger<OutboundBoundary>.Instance));

        /// <summary>
        /// A shelf over the adapters of the app and answers of a fake web.
        /// </summary>
        internal DiscoveryShelf Over(params ICandidateSource[] sources) => new(Taste.Writer, Taste.Store, Taste.Taste.Affinities, Taste.Taste.Graph, Taste.Taste.Services, sources, Network,
            Taste.Taste.Library.Time, NullLogger<DiscoveryShelf>.Instance, playing: Playing);

        internal ICandidateSource SoundCloudOver(FakeWeb web) => new SoundCloudSearch(new SoundCloudClient(Http, new MetadataCache(Taste.Writer, Taste.Taste.Library.Time, NullLogger<MetadataCache>.Instance),
            new SoundCloudHealth(Taste.Writer, TimeProvider.System), TimeProvider.System, NullLogger<SoundCloudClient>.Instance, SoundCloudRig.Fast, _ => web), Taste.Taste.Services,
            NullLogger<SoundCloudSearch>.Instance);

        internal ICandidateSource BandcampOver(FakeWeb web) => new BandcampClient(web, Http, Taste.Taste.Services, Network, TimeProvider.System, NullLogger<BandcampClient>.Instance);

        internal ICandidateSource YouTubeOver(FakeWeb web) => new YouTubeMusicSearch(new YouTubeMusicClient(Http, new YouTubeHealth(Taste.Writer, Taste.Taste.Library.Time), _ => web), null!,
            Taste.Taste.Services, NullLogger<YouTubeMusicSearch>.Instance);

        internal DiscoveryShelf Shelf { get; }

        internal FakeSource YouTube { get; } = new("YouTubeMusic");

        internal FakeSource Bandcamp { get; } = new("Bandcamp");

        internal FakeSource SoundCloud { get; } = new("SoundCloud");

        internal FakeStyles Styles { get; } = new();

        internal FakeNetwork Network { get; } = new();

        internal FakePlaying Playing { get; } = new();

        internal List<string> Asked => [.. YouTube.Asked, .. Bandcamp.Asked, .. SoundCloud.Asked];

        internal IEnumerable<OutboundIntent> Intents => YouTube.Intents.Concat(Bandcamp.Intents).Concat(SoundCloud.Intents).Concat(Styles.Intents);

        /// <summary>
        /// A loved artist with neighbours outside the collection, in the night before Monday, 2 March 2026.
        /// </summary>
        internal static async Task<ShelfRig> CreateAsync(int neighbours, int hour = 3)
        {
            var rig = await EditionRig.CreateAsync();
            await rig.Taste.ArtistAsync("Любимый", ArtistGraphTests.Mbid(1));
            await rig.ArtistAsync("Любимый", 3, listens: 4, style: "рок");
            await rig.Writer.ExecuteAsync(c =>
            {
                for (var i = 1; i <= neighbours; i++)
                {
                    var mbid = ArtistGraphTests.Mbid(100 + i);
                    c.Execute("INSERT INTO graph_artist (key, mbid, name) VALUES ('mbid:' || @mbid, @mbid, @name)", ("@mbid", mbid), ("@name", "Чужой " + i));
                    ArtistGraphStore.Write(c, [new ArtistEdge(ArtistGraph.Node(ArtistGraphTests.Mbid(1)), ArtistGraph.Node(mbid), ArtistEdgeKind.Similar, 1 - i / 100.0)], 1);
                }
            });
            rig.At(3, 2, hour, 10);
            return new ShelfRig(rig);
        }

        /// <summary>
        /// The shelf as the owner sees it after the night: before four o'clock the page still belongs to the last week.
        /// </summary>
        internal async Task<ShelfView> ShownAsync()
        {
            var now = Taste.Taste.Library.Time.GetLocalNow();
            if (now.Hour < 12)
            {
                At(now.Month, now.Day, 12);
            }

            return await Shelf.LoadAsync();
        }

        internal void At(int month, int day, int hour, int minute = 0) => Taste.At(month, day, hour, minute);

        public ValueTask DisposeAsync() => Taste.DisposeAsync();
    }

    internal sealed class FakeSource(string id) : ICandidateSource
    {
        internal List<string> Asked { get; } = [];

        internal List<OutboundIntent> Intents { get; } = [];

        internal Func<string, bool> Has { get; set; } = _ => false;

        internal Func<string, string?> Album { get; set; } = _ => null;

        internal Action<int>? Answered { get; set; }

        public string Id => id;

        public bool IsEnabled => true;

        public async Task<IReadOnlyList<RawResult>> FindTracksAsync(string query, OutboundIntent intent, CancellationToken token)
        {
            await intent.BeforeRequest!(new Uri("https://search.example/"), token);
            Asked.Add(query);
            Intents.Add(intent);
            Answered?.Invoke(Asked.Count);
            return Has(query)
                ? [new RawResult(RawKind.Track, id, "other", "Не он", ["Кто-то ещё"], null, 200_000, 1), new RawResult(RawKind.Track, id, query, "Песня", [query], Album(query), 200_000, 1)] : [];
        }
    }

    internal sealed class FakeStyles : IStyleReleases
    {
        internal List<string> Asked { get; } = [];

        internal List<OutboundIntent> Intents { get; } = [];

        internal IReadOnlyList<StyleRelease> Releases { get; set; } = [];

        public bool IsEnabled => true;

        public async Task<IReadOnlyList<StyleRelease>> NewReleasesAsync(string style, OutboundIntent intent, CancellationToken token)
        {
            await intent.BeforeRequest!(new Uri("https://search.example/"), token);
            Asked.Add(style);
            Intents.Add(intent);
            return Releases;
        }
    }
}
