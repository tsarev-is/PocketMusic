using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Analysis.Sound;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Metadata;
using PocketMusic.Core.Recommendations.Control;
using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.Core.Recommendations.Fragments;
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

    [Test]
    public async Task EveryMixGetsNewMusicOfItsOwnTasteAlsoBesideAMuchLargerOne()
    {
        await using var rig = await DiscoveryShelfTests.ShelfRig.CreateAsync(neighbours: 0);
        await TastesAsync(rig);

        var source = await SearchAsync(rig);

        Assert.That(source.Asked, Has.Count.EqualTo(250).And.Unique);
        var asked = Tastes(source.Asked);
        Assert.That((asked.GetValueOrDefault("рок"), asked.GetValueOrDefault("джаз")), Is.EqualTo((30, 30)), "all the neighbours of the small tastes, and the rest for the large one");
        var mixes = await NetworkOfMixesAsync(rig);
        Assert.That(mixes.Select(m => m.Taste), Is.EquivalentTo(new[] { "рэп", "рок", "джаз" }));
        AssertOwn(mixes);

        // The mixes above came out after a break of two days, with nothing to differ from. The ones of the next day follow an edition.
        var next = await NetworkOfMixesAsync(rig, 5);
        Assert.That(next.Select(m => m.Taste), Is.EquivalentTo(new[] { "рэп", "рок", "джаз" }));
        AssertOwn(next);
        foreach (var mix in next)
        {
            var before = mixes.Single(m => m.Taste == mix.Taste).Network;
            Assert.That(mix.Network.Except(before).Count(), Is.GreaterThanOrEqualTo(NetworkShare(mix.Tracks)), $"{mix.Title} of {mix.Taste}: not the ones of the day before");
        }
    }

    [Test]
    public async Task TheSharesHoldForTheSearchesOfTheNightAndForThePlacesOfThePool()
    {
        // The neighbours of the large taste come first by the name, and every answer has five tracks: a hundred and twenty of them would fill the pool.
        await using var rig = await DiscoveryShelfTests.ShelfRig.CreateAsync(neighbours: 0);
        await TastesAsync(rig, first: "Альфа");

        var source = await SearchAsync(rig, tracks: 5, nights: 1);
        var first = Tastes(source.Asked);
        Assert.That(source.Asked, Has.Count.EqualTo(NetworkPoolJob.Budget));
        Assert.That(first.GetValueOrDefault("рок"), Is.GreaterThanOrEqualTo(15), "the first night already asks about every taste by its share");
        Assert.That(first.GetValueOrDefault("джаз"), Is.GreaterThanOrEqualTo(15));

        foreach (var day in new[] { 3, 4 })
        {
            rig.Taste.At(3, day, 3, 10);
            await Job(rig, source).RunAsync(default);
        }

        var pooled = Tastes(Pool(rig).Select(id => id.Split(':')[1]));
        Assert.That(pooled.Values.Sum(), Is.EqualTo(NetworkPoolJob.PoolSize));
        Assert.That(pooled.GetValueOrDefault("рок"), Is.GreaterThanOrEqualTo(100), "about their shares of the pool, also after the large taste took the free places");
        Assert.That(pooled.GetValueOrDefault("джаз"), Is.GreaterThanOrEqualTo(100));
        AssertOwn(await NetworkOfMixesAsync(rig));
    }

    [Test]
    public async Task AMixLooksForArtistsThatFitItBeforeTheOnesItsWalkReachesThroughAnotherTaste()
    {
        // The rock artists played a lot with an artist outside the collection whose hundred neighbours are weak neighbours of rap: the walk from rock
        // reaches them before the thirty neighbours of rock itself, and their tracks would come into the mix of rap.
        await using var rig = await DiscoveryShelfTests.ShelfRig.CreateAsync(neighbours: 0);
        var own = await TastesAsync(rig, rockNeighbours: 0.02);
        var bridge = ArtistGraphTests.Mbid(9000);
        await NeighboursAsync(rig, own["рок"], [(bridge, "Мост рок")], 10);
        var beyond = Enumerable.Range(0, 100).Select(i => (ArtistGraphTests.Mbid(9001 + i), $"Сосед рэп {300 + i}")).ToArray();
        await NeighboursAsync(rig, [bridge], beyond, 1);
        await NeighboursAsync(rig, own["рэп"], beyond, 0.1);

        var asked = Tastes((await SearchAsync(rig)).Asked);

        Assert.That(asked.GetValueOrDefault("рок"), Is.EqualTo(31), "its own neighbours and the bridge, which fits it");
        AssertOwn(await NetworkOfMixesAsync(rig));
    }

    [Test]
    public async Task AMixLooksOnlyForArtistsOfItsKindOfMusic()
    {
        // Sixty artists outside the collection are strong neighbours of eight rappers and of the four rock artists: closer to rock by the walk than its
        // own weak neighbours, connected with it well enough to be shared, but what they play is rap.
        await using var rig = await DiscoveryShelfTests.ShelfRig.CreateAsync(neighbours: 0);
        var own = await TastesAsync(rig, rockNeighbours: 0.05);
        await NeighboursAsync(rig, [.. own["рэп"].Take(8), .. own["рок"]], Enumerable.Range(0, 60).Select(i => (ArtistGraphTests.Mbid(7000 + i), $"Перекрёсток рэп {i}")), 1);

        var asked = Tastes((await SearchAsync(rig)).Asked);

        Assert.That(asked.GetValueOrDefault("рок"), Is.EqualTo(30), "the search of rock is spent on rock");
        AssertOwn(await NetworkOfMixesAsync(rig));
    }

    [Test]
    public async Task TheRadioKeepsItsPartOfTheSearchBesideTheMixes()
    {
        // A loved artist of a style no mix has, with neighbours of its own.
        await using var rig = await DiscoveryShelfTests.ShelfRig.CreateAsync(neighbours: 0);
        await TastesAsync(rig);
        var lonely = ArtistGraphTests.Mbid(8000);
        await rig.Taste.Taste.ArtistAsync("Одиночка", lonely);
        await rig.Taste.ArtistAsync("Одиночка", 6, 4, "фолк");
        await NeighboursAsync(rig, [lonely], Enumerable.Range(0, 10).Select(i => (ArtistGraphTests.Mbid(8001 + i), $"Сосед фолк {i}")));

        var asked = Tastes((await SearchAsync(rig)).Asked);
        var mixes = await NetworkOfMixesAsync(rig);

        Assert.That(asked.GetValueOrDefault("фолк"), Is.EqualTo(10));
        Assert.That(mixes.Select(m => m.Taste), Has.None.EqualTo("Одиночка"));
        var radio = await rig.Taste.Taste.Recommender.NetworkFavoritesAsync(NetworkPoolJob.PoolSize, 1, default);
        Assert.That(radio.Count(t => t.DisplayTitle.StartsWith("Песня Сосед фолк ", StringComparison.Ordinal)), Is.EqualTo(10), "the radio may choose them");
    }

    [Test]
    public async Task MixesBySoundGetNewMusicOfTheirOwnTasteAlsoWhenTheyShareTheArtists()
    {
        // Loved shoegaze of five artists that also play dream pop, with more neighbours than the search takes, and techno of five artists heard a little.
        await using var rig = await DiscoveryShelfTests.ShelfRig.CreateAsync(neighbours: 0);
        await rig.Taste.WarmUpAsync();
        var taste = rig.Taste.Taste;
        var number = 1000;
        foreach (var (artist, sounds, listens, neighbours) in new[] { ("Туман", new[] { (0, "Rock---Shoegaze"), (6, "Rock---Dream Pop") }, 3, 300), ("Бит", [(3, "Electronic---Techno")], 1, 30) })
        {
            var own = Enumerable.Range(0, 5).Select(_ => ArtistGraphTests.Mbid(++number)).ToArray();
            for (var i = 0; i < 5; i++)
            {
                await taste.ArtistAsync($"{artist} {i}", own[i]);
            }

            foreach (var (direction, style) in sounds)
            {
                for (var i = 0; i < 30; i++)
                {
                    var track = await taste.TrackAsync($"{artist} {direction} {i}", $"{artist} {i % 5}");
                    await taste.SoundAsync(track, TasteRig.Near(direction, i), style);
                    for (var j = 0; j < (i < 20 ? listens : 0); j++)
                    {
                        await taste.ListenAsync(track, ago: TimeSpan.FromDays(10 + j));
                    }
                }
            }

            await NeighboursAsync(rig, own, Enumerable.Range(0, neighbours).Select(i => (ArtistGraphTests.Mbid(++number), $"Сосед {artist} {i}")));
        }

        var source = await SearchAsync(rig);

        Assert.That(source.Asked, Has.Count.EqualTo(250).And.Unique);
        Assert.That(Tastes(source.Asked).GetValueOrDefault("Бит"), Is.EqualTo(30), "all the neighbours of the small taste, and the rest for the large one");
        var mixes = await NetworkOfMixesAsync(rig);
        Assert.That(mixes.Count(m => m.Taste == "Туман"), Is.GreaterThanOrEqualTo(2), "shoegaze and dream pop");
        Assert.That(mixes.Count(m => m.Taste == "Бит"), Is.GreaterThanOrEqualTo(1));
        AssertOwn(mixes, shortest: 40);
        Assert.That(mixes.Select(m => m.Network.Length), Is.All.GreaterThanOrEqualTo(8), "also in the short one: its own thirty tracks do not fill it");
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ANightOfRunsCutShortGoesOnSharingTheSearchesByTheParts(bool beforeTheAnswer)
    {
        // Music starts with every request, after its answer or before it: each run of the night asks about one artist.
        await using var rig = await DiscoveryShelfTests.ShelfRig.CreateAsync(neighbours: 0);
        await TastesAsync(rig);
        await rig.Taste.Service.RunDueAsync(ahead: true);
        var source = new PoolSource
        {
            Answer = name =>
            {
                rig.Playing.Play(1);
                return beforeTheAnswer ? throw new PlaybackDeferredException() : [Track(name, "Песня " + name, name)];
            },
        };

        rig.Taste.At(3, 2, 3, 10);
        for (var run = 0; run < 30; run++)
        {
            rig.Playing.Pause();
            Assert.That(await Job(rig, source).RunAsync(default), Is.EqualTo(GraphRefreshOutcome.Deferred));
        }

        Assert.That(source.Asked, Has.Count.EqualTo(30));
        Assert.That(source.Asked, beforeTheAnswer ? Is.Not.Empty : Is.Unique, "an artist without an answer is asked about again");
        var asked = Tastes(source.Asked);
        Assert.That(asked.GetValueOrDefault("рок"), Is.GreaterThanOrEqualTo(4), "the runs of the night go on with the parts that are behind");
        Assert.That(asked.GetValueOrDefault("джаз"), Is.GreaterThanOrEqualTo(4));
    }

    [Test]
    public async Task OffersDoNotKeepAFullPoolForOneTaste()
    {
        // The pool is full of tracks of thirty neighbours of rap, every one of them offered already; one was liked.
        await using var rig = await DiscoveryShelfTests.ShelfRig.CreateAsync(neighbours: 0);
        await TastesAsync(rig);
        var taste = rig.Taste.Taste;
        var old = new List<long>();
        for (var i = 0; i < NetworkPoolJob.PoolSize; i++)
        {
            old.Add(await taste.NetworkTrackAsync($"Старая {i}", $"Сосед рэп {i % 30}", id: $"Сосед рэп {i % 30}:старая {i}", mbid: ArtistGraphTests.Mbid(1021 + i % 30)));
        }

        await rig.Taste.Writer.ExecuteAsync(c => NetworkTrackTable.Offered(c, old, taste.Now.ToUnixTimeMilliseconds()));
        await taste.LikeAsync(old[0]);

        await SearchAsync(rig, tracks: 5, nights: 1);

        var pooled = Tastes(Pool(rig).Select(id => id.Split(':')[1]));
        Assert.That(pooled.Values.Sum(), Is.EqualTo(NetworkPoolJob.PoolSize));
        Assert.That(pooled.GetValueOrDefault("рок"), Is.GreaterThanOrEqualTo(100), "the offered tracks of rap made room for the share of rock");
        Assert.That(pooled.GetValueOrDefault("джаз"), Is.GreaterThanOrEqualTo(100));
        Assert.That(taste.Library.Read(c => c.Scalar<long>("SELECT pooled FROM network_track WHERE num = -@id", ("@id", old[0]))), Is.EqualTo(1), "a liked one stays");
        var kept = taste.Library.Read(c => c.Query("SELECT -num FROM network_track WHERE last_offered_at IS NOT NULL", r => r.GetInt64(0)));
        Assert.That(old, Is.SubsetOf(kept), "what gave way keeps its row and its offer");
        Assert.That(taste.Library.Read(c => c.Scalar<long>(
            "SELECT count(*) FROM generated_issue_item m WHERE network_track_id IS NOT NULL AND network_track_id NOT IN (SELECT id FROM network_track)")), Is.Zero);
    }

    [Test]
    public async Task AMixMadeBeforeTheFamiliesLooksForNothingOnceTheMixesHaveThem()
    {
        // A mix of yesterday made before the families holds an artist nobody listens to, with ten neighbours of its own.
        await using var rig = await DiscoveryShelfTests.ShelfRig.CreateAsync(neighbours: 0);
        await TastesAsync(rig);
        var lonely = ArtistGraphTests.Mbid(8000);
        var id = await rig.Taste.Taste.ArtistAsync("Одиночка", lonely);
        await rig.Taste.ArtistAsync("Одиночка", 6, 0, "фолк");
        await NeighboursAsync(rig, [lonely], Enumerable.Range(0, 10).Select(i => (ArtistGraphTests.Mbid(8001 + i), $"Сосед фолк {i}")));
        await rig.Taste.Writer.ExecuteAsync(c => c.Execute(
            "INSERT INTO generated_issue (generator, slot, issue_date, visible_from, visible_utc, state, artists_json, created_at) VALUES ('mix', 6, @day, @day, 0, 'ready', @artists, 0)",
            ("@day", EditionSchedule.Format(DateOnly.FromDateTime(rig.Taste.Taste.Now.DateTime).AddDays(-1))), ("@artists", $"[{id}]")));

        var asked = Tastes((await SearchAsync(rig)).Asked);

        Assert.That(asked.GetValueOrDefault("фолк"), Is.Zero);
        AssertOwn(await NetworkOfMixesAsync(rig));
    }

    [Test]
    public async Task AFragmentHeardBeforeItsStylesWereKeptIsHeardOnceMoreAfterTheNewOnes()
    {
        // Two tracks were heard by the model before the styles were kept; the third was never heard.
        await using var rig = await DiscoveryShelfTests.ShelfRig.CreateAsync(neighbours: 0);
        var taste = rig.Taste.Taste;
        var old = await taste.NetworkTrackAsync("Старая", "Сеть 1");
        var lost = await taste.NetworkTrackAsync("Пропавшая", "Сеть 2");
        var fresh = await taste.NetworkTrackAsync("Новая", "Сеть 3");
        float[] before = [1, 0, 0, 0];
        await rig.Taste.Writer.ExecuteAsync(c => c.Execute("UPDATE network_track SET sound_model = @model, sound_vec = @vector WHERE num IN (-@old, -@lost)",
            ("@model", SoundSeeds.Model), ("@vector", SoundMath.Pack(before)), ("@old", old), ("@lost", lost)));
        rig.Taste.At(3, 2, 3, 10);
        await rig.Taste.Writer.ExecuteAsync(c => c.Execute("INSERT INTO discovery_shelf (week, done_at) VALUES (@week, 1)",
            ("@week", EditionSchedule.Format(EditionSchedule.ShelfWeek(taste.Library.Time.GetLocalNow().DateTime)))));
        var ear = new PoolEar { Missing = "Пропавшая" };
        NetworkPoolJob Job() => new(rig.Taste.Writer, taste.Affinities, taste.Graph, taste.Services, [new PoolSource { Answer = _ => [] }], rig.Network, taste.Library.Time,
            NullLogger<NetworkPoolJob>.Instance, rig.Playing, ear);

        await Job().RunAsync(default);

        Assert.That(ear.Heard, Is.EqualTo(new[] { "Новая", "Старая", "Пропавшая" }), "the ones never heard first");
        var stored = taste.Library.Read(c => c.Query("SELECT -num, sound_vec, sound_styles FROM network_track", r => (Id: r.GetInt64(0),
            Vector: r.IsDBNull(1) ? null : SoundMath.Unpack((byte[])r[1]), Styles: r.GetStringOrNull(2)))).ToDictionary(t => t.Id);
        Assert.That(stored[old].Styles, Does.Contain("Jazz---Bop"));
        Assert.That(stored[fresh].Styles, Does.Contain("Jazz---Bop"));
        Assert.That(stored[lost].Vector, Is.EqualTo(before), "a fragment that cannot be had again keeps the vector it had");
        Assert.That(stored[lost].Styles, Is.EqualTo("[]"), "and is not asked for again");
        Assert.That(taste.Library.Read(c => c.Scalar<long>("SELECT fragments FROM discovery_shelf")), Is.EqualTo(3), "of the fragments of the week");

        await Job().RunAsync(default);
        Assert.That(ear.Heard, Has.Count.EqualTo(3), "each is heard once more at most");
    }

    // Rap of twenty loved artists with three hundred neighbours, more than the search takes; rock and jazz of four artists heard a little, with thirty
    // neighbours each. The neighbours of rap are named from the given word. Returns the MBIDs of the artists of each taste.
    private static async Task<Dictionary<string, string[]>> TastesAsync(DiscoveryShelfTests.ShelfRig rig, string first = "Сосед", double rockNeighbours = 0.8)
    {
        await rig.Taste.WarmUpAsync();
        var result = new Dictionary<string, string[]>();
        var number = 1000;
        foreach (var (style, artists, neighbours) in new[] { ("рэп", 20, 300), ("рок", 4, 30), ("джаз", 4, 30) })
        {
            var own = Enumerable.Range(0, artists).Select(_ => ArtistGraphTests.Mbid(++number)).ToArray();
            for (var i = 0; i < artists; i++)
            {
                await rig.Taste.Taste.ArtistAsync($"{style} {i}", own[i]);
                var tracks = await rig.Taste.ArtistAsync($"{style} {i}", 10, style == "рэп" ? 3 : 0, style);
                foreach (var track in tracks.Take(style == "рэп" ? 0 : 2))
                {
                    await rig.Taste.Taste.ListenAsync(track, ago: TimeSpan.FromDays(3));
                }
            }

            await NeighboursAsync(rig, own, Enumerable.Range(0, neighbours).Select(i => (ArtistGraphTests.Mbid(++number), $"{(style == "рэп" ? first : "Сосед")} {style} {i}")),
                style == "рок" ? rockNeighbours : 0.8);
            result[style] = own;
        }

        return result;
    }

    private static Task NeighboursAsync(DiscoveryShelfTests.ShelfRig rig, IReadOnlyList<string> own, IEnumerable<(string Mbid, string Name)> outside, double weight = 0.8) =>
        rig.Taste.Writer.ExecuteAsync(c =>
        {
            foreach (var (mbid, name) in outside)
            {
                c.Execute("INSERT OR IGNORE INTO graph_artist (key, mbid, name) VALUES ('mbid:' || @mbid, @mbid, @name)", ("@mbid", mbid), ("@name", name));
                ArtistGraphStore.Write(c, own.Select(a => new ArtistEdge(ArtistGraph.Node(a), ArtistGraph.Node(mbid), ArtistEdgeKind.Similar, weight)), 1);
            }
        });

    // The mixes of the first day, then nights of searches with so many tracks in every answer.
    private static async Task<PoolSource> SearchAsync(DiscoveryShelfTests.ShelfRig rig, int tracks = 1, int nights = 3)
    {
        await rig.Taste.Service.RunDueAsync(ahead: true);
        var source = new PoolSource { Answer = name => [.. Enumerable.Range(0, tracks).Select(i => Track($"{name}:{i}", $"Песня {name} {i}", name))] };
        var job = Job(rig, source);
        foreach (var day in Enumerable.Range(2, nights))
        {
            rig.Taste.At(3, day, 3, 10);
            await job.RunAsync(default);
        }

        return source;
    }

    // How many of the names belong to each taste, the second word of the name.
    private static Dictionary<string, int> Tastes(IEnumerable<string> names) => names.CountBy(name => name.Split(' ')[1]).ToDictionary();

    // The mixes of a day, by default of the one after the searches: how many tracks each has, the taste of the ones of the collection and the artists of
    // the ones from the network.
    private static async Task<List<(string Title, string Taste, int Tracks, string[] Network)>> NetworkOfMixesAsync(DiscoveryShelfTests.ShelfRig rig, int day = 4)
    {
        rig.Taste.At(3, day, 12);
        await rig.Taste.Service.RunDueAsync(ahead: true);
        var result = new List<(string, string, int, string[])>();
        foreach (var state in (await rig.Taste.Store.StatesAsync()).Where(s => s.List == EditionCatalog.Mix && s.IssueId is not null))
        {
            var mix = (await rig.Taste.Store.OpenAsync(state.IssueId!.Value))!;
            result.Add((state.Title, mix.Rows.Where(r => r.NetworkId is null).Select(r => r.Artist.Split(' ')[0]).Where(a => a != "Любимый").Distinct().Single(), mix.Rows.Count,
                mix.Rows.Where(r => r.NetworkId is not null).Select(r => r.Artist).ToArray()));
        }

        return result;
    }

    // At least half of the share of the new comes from the network. A small taste makes a mix a little shorter than fifty, and the share is counted over the
    // tracks it has: eight of fifty, seven of forty-seven.
    private static int NetworkShare(int tracks) => (int)Math.Ceiling(Math.Round(tracks * RecommendationSettings.DefaultNovelty / 100.0) / 2);

    // Every mix has its share of new music from the network, and all of it is of its own taste. A mix is not short either: the share of it would be small.
    private static void AssertOwn(IEnumerable<(string Title, string Taste, int Tracks, string[] Network)> mixes, int shortest = 45)
    {
        foreach (var (title, taste, tracks, network) in mixes)
        {
            Assert.That(tracks, Is.InRange(shortest, EditionCatalog.Mix.Size), $"{title} of {taste}");
            Assert.That(network, Has.Length.GreaterThanOrEqualTo(NetworkShare(tracks)), $"{title} of {taste}, {tracks} tracks");
            Assert.That(network, Is.All.Matches<string>(a => a.Split(' ')[1] == taste), $"{title} of {taste}");
        }
    }

    [Test]
    public void TheSearchIsSharedByThePartsAndWhatOnePartCannotUseGoesToTheOthers()
    {
        static IEnumerable<string> Of(string part, int count) => Enumerable.Range(0, count).Select(i => $"{part} {i}");

        var chosen = NetworkPoolJob.Share([(Of("a", 100), 0.5), (Of("b", 100), 0.25), (Of("c", 3), 0.25)], a => a, 20);
        Assert.That(chosen.CountBy(a => a.Part).ToDictionary(), Is.EquivalentTo(new Dictionary<int, int> { [0] = 12, [1] = 5, [2] = 3 }));
        Assert.That(chosen.Take(4).Select(a => a.Item), Is.EqualTo(new[] { "a 0", "a 1", "b 0", "c 0" }));
        Assert.That(chosen.Where(a => a.Part == 2).Select(a => a.Item), Is.EqualTo(Of("c", 3)));

        Assert.That(NetworkPoolJob.Share([(["x", "y", "z"], 0.5), (["x", "w"], 0.5)], a => a, 10), Is.EqualTo(new[] { ("x", 0), ("w", 1), ("y", 0), ("z", 0) }),
            "an artist counts once");
    }

    [Test]
    public async Task AFullPoolMakesRoomForTheArtistsTheSearchLooksFor()
    {
        await using var rig = await DiscoveryShelfTests.ShelfRig.CreateAsync(neighbours: 2);
        var taste = rig.Taste.Taste;
        var old = new List<long>();
        for (var i = 0; i < NetworkPoolJob.PoolSize; i++)
        {
            old.Add(await taste.NetworkTrackAsync("Старая " + i, "Прежний"));
        }

        // What was offered, received or liked stays.
        await rig.Taste.Writer.ExecuteAsync(c =>
        {
            NetworkTrackTable.Offered(c, [old[0]], taste.Now.ToUnixTimeMilliseconds());
            c.Execute("UPDATE network_track SET format_id = '251' WHERE num = -@id", ("@id", old[1]));
        });
        await taste.LikeAsync(old[2]);
        var source = new PoolSource();

        await Job(rig, source).RunAsync(default);

        Assert.That(source.Asked, Is.EquivalentTo(new[] { "Чужой 1", "Чужой 2" }));
        var pooled = rig.Taste.Taste.Library.Read(c => c.Query("SELECT -num FROM network_track WHERE pooled = 1", r => r.GetInt64(0))).ToHashSet();
        Assert.That(pooled, Has.Count.EqualTo(NetworkPoolJob.PoolSize));
        Assert.That(old.Take(3), Is.SubsetOf(pooled));
        Assert.That(old.Skip(3).Take(6).Where(pooled.Contains), Is.Empty, "the six oldest of the rest give way");
        Assert.That(old.Skip(9), Is.SubsetOf(pooled));
        Assert.That(Pool(rig).Count(id => id.Contains("Чужой", StringComparison.Ordinal)), Is.EqualTo(6));
    }

    [Test]
    public async Task AnArtistTheGraphKnowsByANewerNameKeepsItsTracksInAFullPool()
    {
        // The pool found the first neighbour yesterday under its old name; the graph knows it by the new one now.
        await using var rig = await DiscoveryShelfTests.ShelfRig.CreateAsync(neighbours: 2);
        var taste = rig.Taste.Taste;
        var renamed = new List<long>();
        for (var i = 0; i < 3; i++)
        {
            renamed.Add(await taste.NetworkTrackAsync("Прежняя песня " + i, "Старое имя", mbid: ArtistGraphTests.Mbid(101)));
        }

        await rig.Taste.Writer.ExecuteAsync(c => c.Execute("INSERT INTO network_search SELECT num, @at FROM network_artist WHERE name = 'Старое имя'",
            ("@at", taste.Now.ToUnixTimeMilliseconds() - 86_400_000L)));

        for (var i = 3; i < NetworkPoolJob.PoolSize; i++)
        {
            await taste.NetworkTrackAsync("Старая " + i, "Прежний");
        }

        var source = new PoolSource();
        await Job(rig, source).RunAsync(default);

        Assert.That(source.Asked, Is.EqualTo(new[] { "Чужой 2" }), "the answer about the first one is fresh");
        var pooled = rig.Taste.Taste.Library.Read(c => c.Query("SELECT -num FROM network_track WHERE pooled = 1", r => r.GetInt64(0))).ToHashSet();
        Assert.That(renamed, Is.SubsetOf(pooled), "the tracks of an artist the search looks for stay, whatever name they were stored under");
        Assert.That(pooled, Has.Count.EqualTo(NetworkPoolJob.PoolSize));
    }

    private static NetworkPoolJob Job(DiscoveryShelfTests.ShelfRig rig, ICandidateSource source, AppPresence? presence = null) => new(rig.Taste.Writer, rig.Taste.Taste.Affinities, rig.Taste.Taste.Graph,
        rig.Taste.Taste.Services, [rig.Bandcamp, source], rig.Network, rig.Taste.Taste.Library.Time, NullLogger<NetworkPoolJob>.Instance, rig.Playing, presence: presence);

    private static RawResult Track(string id, string title, string artist) => new(RawKind.Track, "YouTubeMusic", id, title, [artist], null, 200_000, 1);

    // Hears every fragment as bop, except that of one title, which cannot be had.
    private sealed class PoolEar : ICandidateSound, ICandidateEar
    {
        internal string? Missing { get; init; }

        internal List<string> Heard { get; } = [];

        public string Model => SoundSeeds.Model;

        public bool IsReady => true;

        public bool IsHot => false;

        public void Clear()
        {
        }

        public ICandidateEar Begin() => this;

        public void Dispose()
        {
        }

        public async Task<(HearOutcome Outcome, float[]? Vector, IReadOnlyList<SoundStyle>? Styles)> HearAsync(RawResult copy, OutboundIntent intent,
            Func<CancellationToken, Task<bool>> reserve, CancellationToken token)
        {
            if (!await reserve(token))
            {
                return (HearOutcome.Refused, null, null);
            }

            Heard.Add(copy.Title);
            return copy.Title == Missing ? (HearOutcome.NoFragment, null, null) : (HearOutcome.Heard, [0, 1, 0, 0], [new("Jazz---Bop", 0.8)]);
        }
    }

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
