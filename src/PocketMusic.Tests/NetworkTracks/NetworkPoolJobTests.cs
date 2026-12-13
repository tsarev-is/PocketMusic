using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Recommendations.Graph;
using PocketMusic.Core.Recommendations.Signals;
using PocketMusic.Core.Sources;
using PocketMusic.Tests.Recommendations;

namespace PocketMusic.Tests.NetworkTracks;

/// <summary>
/// The night search for the radio and the mixes: what goes out, how much, and what stays in the pool.
/// </summary>
public sealed class NetworkPoolJobTests
{
    [Test]
    public async Task OnlyTheNamesOfArtistsOutsideTheCollectionGoOut()
    {
        await using var rig = await DiscoveryShelfTests.ShelfRig.CreateAsync(neighbours: 3);
        var source = new PoolSource();
        await rig.Taste.Taste.PlaylistAsync("Мой плейлист", []);

        Assert.That(await Job(rig, source).RunAsync(default), Is.EqualTo(GraphRefreshOutcome.Done));

        Assert.That(source.Asked, Is.EquivalentTo(new[] { "Чужой 1", "Чужой 2", "Чужой 3" }), "no artist, title or playlist of the collection");
        Assert.That(source.Intents, Is.All.Matches<OutboundIntent>(i => i.Operation == OutboundOperation.DiscoveryCandidates));

        // «Что приложение отправляло» names each of them.
        var journal = new OutboundJournal(rig.Taste.Writer, rig.Taste.Taste.Library.Time);
        foreach (var intent in source.Intents)
        {
            await journal.SucceedAsync(await journal.BeginAsync(intent, OutboundProvider.YouTubeMusic, false, default));
        }

        var entries = await journal.ReadAsync();
        Assert.That(entries.Select(e => (e.Operation, e.Provider, e.Detail)), Is.EquivalentTo(source.Asked.Select(name =>
            ((OutboundOperation?)OutboundOperation.DiscoveryCandidates, (OutboundProvider?)OutboundProvider.YouTubeMusic, name))));
        var row = ViewModels.OutboundLogViewModel.Format(entries.Single(e => e.Detail == "Чужой 1"), default);
        Assert.That((row.Text, row.Detail), Is.EqualTo(("Кандидаты „Открытий“", "YouTube Music · Чужой 1 · 00:00 · успешно")));
        Assert.That(Pool(rig), Has.Count.EqualTo(9));
        Assert.That(rig.Taste.Taste.Library.Read(c => c.Query("SELECT styles_json FROM network_track", r => NetworkTrackTable.ReadStyles(r.GetString(0)))),
            Is.All.EqualTo(new[] { "рок" }), "the styles of the neighbours in the collection");
    }

    [Test]
    public async Task WithoutWifiOutsideTheNightAndWhileMusicPlaysNothingIsAsked()
    {
        await using var rig = await DiscoveryShelfTests.ShelfRig.CreateAsync(neighbours: 2);
        var source = new PoolSource();
        var job = Job(rig, source);

        rig.Network.IsUnmetered = false;
        Assert.That(await job.RunAsync(default), Is.EqualTo(GraphRefreshOutcome.Deferred));
        rig.Network.IsUnmetered = true;
        rig.Playing.Play(1);
        Assert.That(await job.RunAsync(default), Is.EqualTo(GraphRefreshOutcome.Deferred));
        rig.Playing.Pause();
        rig.Taste.At(3, 2, 12);
        Assert.That(await job.RunAsync(default), Is.EqualTo(GraphRefreshOutcome.Deferred));

        Assert.That(source.Asked, Is.Empty);
    }

    [Test]
    public async Task TheSwitchOfTheCandidatesStopsThePoolAndItsTracksGrowOld()
    {
        await using var rig = await DiscoveryShelfTests.ShelfRig.CreateAsync(neighbours: 2);
        var source = new PoolSource();
        var job = Job(rig, source);
        await job.RunAsync(default);
        Assert.That(Pool(rig), Has.Count.EqualTo(6));
        var asked = source.Asked.Count;

        rig.Taste.Taste.Services.SetDiscoveryCandidatesEnabled(false);
        rig.Taste.At(3, 20, 3);
        Assert.That(await job.RunAsync(default), Is.EqualTo(GraphRefreshOutcome.Disabled));
        Assert.That(Pool(rig), Has.Count.EqualTo(6), "not yet 28 days");
        rig.Taste.At(3, 31, 3);
        await job.RunAsync(default);

        Assert.That(Pool(rig), Is.Empty);
        Assert.That(source.Asked, Has.Count.EqualTo(asked));
    }

    [Test]
    public async Task ATrackThatWasOfferedStaysAndOneThatWasHeardKeepsItsRow()
    {
        await using var rig = await DiscoveryShelfTests.ShelfRig.CreateAsync(neighbours: 1);
        var job = Job(rig, new PoolSource());
        await job.RunAsync(default);
        var tracks = rig.Taste.Taste.Library.Read(c => c.Query("SELECT -num FROM network_track ORDER BY num", r => r.GetInt64(0)));
        await rig.Taste.Taste.ListenAsync(tracks[1]);
        rig.Taste.At(3, 20, 3);
        await rig.Taste.Writer.ExecuteAsync(c => NetworkTrackTable.Offered(c, [tracks[0]], rig.Taste.Taste.Now.ToUnixTimeMilliseconds()));

        rig.Taste.Taste.Services.SetDiscoveryCandidatesEnabled(false);
        rig.Taste.At(3, 31, 3);
        await job.RunAsync(default);

        Assert.That(rig.Taste.Taste.Library.Read(c => c.Query("SELECT -num, pooled FROM network_track ORDER BY num", r => (r.GetInt64(0), r.GetBoolean(1)))),
            Is.EqualTo(new[] { (tracks[0], true), (tracks[1], false) }), "28 days after the last offer; the journal still names the second");
    }

    [Test]
    public async Task ANightHasAHundredSearchesAndTheNextOneGoesOnWithTheOthers()
    {
        await using var rig = await DiscoveryShelfTests.ShelfRig.CreateAsync(neighbours: 90);
        await rig.Taste.Writer.ExecuteAsync(c =>
        {
            for (var i = 200; i < 240; i++)
            {
                var mbid = ArtistGraphTests.Mbid(i);
                c.Execute("INSERT INTO graph_artist (key, mbid, name) VALUES ('mbid:' || @mbid, @mbid, @name)", ("@mbid", mbid), ("@name", "Чужой " + i));
                ArtistGraphStore.Write(c, [new ArtistEdge(ArtistGraph.Node(ArtistGraphTests.Mbid(1)), ArtistGraph.Node(mbid), ArtistEdgeKind.Similar, 0.5)], 1);
            }
        });
        var source = new PoolSource { Answer = _ => [] };
        var job = Job(rig, source);

        await job.RunAsync(default);
        await job.RunAsync(default);
        Assert.That(source.Asked, Has.Count.EqualTo(NetworkPoolJob.Budget), "also when the job runs twice in a night");

        rig.Taste.At(3, 3, 3, 10);
        await job.RunAsync(default);
        Assert.That(source.Asked, Has.Count.EqualTo(130));
        Assert.That(source.Asked, Is.Unique, "nobody is asked about again while the answer is fresh");
    }

    [Test]
    public async Task TheOldestAnswersAreRenewedFirstAndNotTheMostLoved()
    {
        await using var rig = await DiscoveryShelfTests.ShelfRig.CreateAsync(neighbours: 3);
        var source = new PoolSource();
        var job = Job(rig, source);
        await job.RunAsync(default);
        Assert.That(source.Asked, Is.Ordered, "without answers yet: by the name, so that the order tells nothing of the taste");

        await rig.Taste.Writer.ExecuteAsync(c =>
        {
            foreach (var (name, age) in new[] { ("чужой 2", 3), ("чужой 1", 2), ("чужой 3", 1) })
            {
                c.Execute("UPDATE network_search SET asked_at = @at WHERE artist_num = (SELECT num FROM network_artist WHERE key = @key)",
                    ("@at", rig.Taste.Taste.Now.ToUnixTimeMilliseconds() - age * 86_400_000L), ("@key", name));
            }
        });
        source.Asked.Clear();
        rig.Taste.At(3, 20, 3);
        await job.RunAsync(default);

        Assert.That(source.Asked, Is.EqualTo(new[] { "Чужой 2", "Чужой 1", "Чужой 3" }));
    }

    [Test]
    public async Task OtherArtistsChangedVersionsAndWhatTheOwnerRefusedStayOut()
    {
        await using var rig = await DiscoveryShelfTests.ShelfRig.CreateAsync(neighbours: 2);
        await rig.Taste.Writer.ExecuteAsync(c => NetworkTrackTable.ArtistNum(c, "Чужой 2", null));
        await rig.Taste.Taste.Reactions.NeverAsync(new(FeedbackTargetType.Artist, -1, "Чужой 2"), "my_radio");
        var source = new PoolSource
        {
            Answer = name =>
            [
                Track("live", "Песня (Live)", name), Track("remix", "Песня (Club Remix)", name), Track("fast", "Песня (Sped Up)", name), Track("cover", "Песня (Cover)", name),
                Track("other", "Чужая песня", "Кто-то ещё"), Track("good", "Песня", name), Track("again", "Песня", name),
                new RawResult(RawKind.Album, "YouTubeMusic", "album", "Альбом", [name], null, null, 1),
            ],
        };

        await Job(rig, source).RunAsync(default);

        Assert.That(source.Asked, Is.EqualTo(new[] { "Чужой 1" }), "«Никогда» is not even asked about");
        Assert.That(Pool(rig), Is.EqualTo(new[] { "YouTubeMusic:good" }));
    }

    [Test]
    public async Task FindingATrackAgainDoesNotLengthenItsStayAndNoPermissionIsNeededToLetItGo()
    {
        await using var rig = await DiscoveryShelfTests.ShelfRig.CreateAsync(neighbours: 0);
        var taste = rig.Taste.Taste;
        var job = Job(rig, new PoolSource());
        Task<int> CandidatesAsync() => taste.Library.Database.ReadAsync(c => Core.Recommendations.Ranking.RankingData.Read(c, taste.Now.ToUnixTimeMilliseconds(), TimeSpan.Zero).Network.Count);

        rig.Taste.At(3, 3, 3);
        await taste.NetworkTrackAsync("Песня", "Чужой", id: "abc");
        rig.Taste.At(3, 17, 3);
        await taste.NetworkTrackAsync("Песня", "Чужой", id: "abc");
        Assert.That(await CandidatesAsync(), Is.EqualTo(1));

        taste.Services.SetDiscoveryCandidatesEnabled(false);
        rig.Taste.At(4, 1, 3);
        Assert.That(await CandidatesAsync(), Is.Zero, "no radio takes it, although no job has run");
        await job.ExpireAsync();
        Assert.That(Pool(rig), Is.Empty);

        await taste.NetworkTrackAsync("Песня", "Чужой", id: "abc");
        Assert.That(await CandidatesAsync(), Is.EqualTo(1), "a later search may find it anew");
    }

    private static List<string> Pool(DiscoveryShelfTests.ShelfRig rig) =>
        rig.Taste.Taste.Library.Read(c => c.Query("SELECT id FROM network_track WHERE pooled = 1 ORDER BY num", r => r.GetString(0)));

    [Test]
    public async Task ByDayThePoolIsFilledWhileTheAppIsNotOnTheScreen()
    {
        await using var rig = await DiscoveryShelfTests.ShelfRig.CreateAsync(neighbours: 2);
        var source = new PoolSource();
        var presence = new AppPresence { IsVisible = true };
        var job = Job(rig, source, presence);
        rig.Taste.At(3, 2, 12);

        Assert.That(await job.RunAsync(default), Is.EqualTo(GraphRefreshOutcome.Deferred));
        Assert.That(source.Asked, Is.Empty);

        presence.IsVisible = false;
        Assert.That(await job.RunAsync(default), Is.EqualTo(GraphRefreshOutcome.Done));
        Assert.That(source.Asked, Has.Count.EqualTo(2));
    }

    private static NetworkPoolJob Job(DiscoveryShelfTests.ShelfRig rig, ICandidateSource source, AppPresence? presence = null) => new(rig.Taste.Writer, rig.Taste.Taste.Affinities, rig.Taste.Taste.Graph,
        rig.Taste.Taste.Services, [rig.Bandcamp, source], rig.Network, rig.Taste.Taste.Library.Time, NullLogger<NetworkPoolJob>.Instance, rig.Playing, presence: presence);

    private static RawResult Track(string id, string title, string artist) => new(RawKind.Track, "YouTubeMusic", id, title, [artist], null, 200_000, 1);

    private sealed class PoolSource : ICandidateSource
    {
        internal List<string> Asked { get; } = [];

        internal List<OutboundIntent> Intents { get; } = [];

        internal Func<string, IReadOnlyList<RawResult>> Answer { get; init; } = name => [.. Enumerable.Range(1, 3).Select(i => Track(name + i, "Песня " + i, name))];

        public string Id => "YouTubeMusic";

        public bool IsEnabled => true;

        public async Task<IReadOnlyList<RawResult>> FindTracksAsync(string query, OutboundIntent intent, CancellationToken token)
        {
            await intent.BeforeRequest!(new Uri("https://music.youtube.com/"), token);
            Asked.Add(query);
            Intents.Add(intent);
            return Answer(query);
        }
    }
}
