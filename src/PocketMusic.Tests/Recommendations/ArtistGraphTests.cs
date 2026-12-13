using System.Net;
using System.Net.Http.Headers;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.ListenBrainz;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Recommendations;
using PocketMusic.Core.Recommendations.Explanations;
using PocketMusic.Core.Recommendations.Graph;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Metadata;

namespace PocketMusic.Tests.Recommendations;

/// <summary>
/// The graph of artists: its edges, its walk and what the page of an artist shows.
/// </summary>
public sealed class ArtistGraphTests
{
    [Test]
    public void TheWalkRanksNeighboursOfSeedsAndKeepsItsMass()
    {
        var graph = new ArtistGraph([
            new("a", "b", ArtistEdgeKind.Member, 1), new("b", "c", ArtistEdgeKind.Similar, 1), new("d", "e", ArtistEdgeKind.Similar, 1),
        ]);

        var rank = graph.Rank(new Dictionary<string, double> { ["a"] = 2 });

        Assert.That(rank["b"], Is.GreaterThan(rank["c"]));
        Assert.That(rank.ContainsKey("d"), Is.False, "no path leads there");
        Assert.That(rank.Values.Sum(), Is.EqualTo(1).Within(1e-9));
        Assert.That(graph.Rank(new Dictionary<string, double>()), Is.Empty);
    }

    [Test]
    public async Task TheSoloAlbumOfAMemberOfALovedGroupRises()
    {
        await using var rig = await TasteRig.CreateAsync();
        await rig.ArtistAsync("Группа", Mbid(1));
        await rig.ArtistAsync("Солист", Mbid(2));
        await rig.ArtistAsync("Посторонний", Mbid(3));
        var hit = await rig.TrackAsync("Хит", "Группа");
        var solo = await rig.TrackAsync("Сольная", "Солист");
        var other = await rig.TrackAsync("Чужая", "Посторонний");
        for (var i = 1; i < 5; i++)
        {
            await rig.ListenAsync(hit, ago: TimeSpan.FromDays(i));
        }

        await EdgeAsync(rig, new ArtistEdge(ArtistGraph.Node(Mbid(2)), ArtistGraph.Node(Mbid(1)), ArtistEdgeKind.Member, 1));
        var tracks = (await rig.AskAsync()).Tracks.ToDictionary(t => t.Track.TrackId);

        Assert.That(tracks[solo].Parts.Graph, Is.GreaterThan(tracks[other].Parts.Graph));
        Assert.That(tracks[solo].Score, Is.GreaterThan(tracks[other].Score));
        Assert.That(tracks[solo].Reason, Is.EqualTo(new Explanation(ExplanationKind.MemberOf, "Группа", "Солист")));
    }

    [Test]
    public async Task ArtistsThatOftenStandSideBySideGetAnEdgeWithoutTheNetwork()
    {
        await using var rig = await TasteRig.CreateAsync();
        var first = new[] { await rig.TrackAsync("А1", "А"), await rig.TrackAsync("А2", "А") };
        var second = new[] { await rig.TrackAsync("Б1", "Б"), await rig.TrackAsync("Б2", "Б") };
        var others = new List<long>();
        for (var i = 0; i < 8; i++)
        {
            others.Add(await rig.TrackAsync("Д" + i, "Другой " + i));
        }

        await rig.PlaylistAsync("Один", [first[0], second[0], .. others[..4]]);
        await rig.PlaylistAsync("Два", [first[1], second[1], .. others[4..]]);
        await rig.Graph.RebuildLocalAsync();

        var near = await rig.Graph.SimilarAsync(await rig.ArtistAsync("А"));
        Assert.That(near.Select(a => (a.Name, a.Kind)), Is.EqualTo(new[] { ("Б", ArtistEdgeKind.OwnNeighbours) }));
        Assert.That(near[0].ArtistId, Is.EqualTo(await rig.ArtistAsync("Б")));
    }

    [Test]
    public async Task ACommonLabelGivesAWeakEdgeAndTheStrongestNeighbourStandsFirst()
    {
        await using var rig = await TasteRig.CreateAsync();
        await rig.ArtistAsync("А", Mbid(1));
        await rig.ArtistAsync("Б", Mbid(2));
        foreach (var name in new[] { "А", "Б", "В" })
        {
            await rig.TrackAsync("Песня " + name, name, release: await rig.ReleaseAsync("Альбом " + name, name, label: name == "Б" ? null : "Мелодия"));
        }

        await rig.Graph.RebuildLocalAsync();
        await EdgeAsync(rig, new ArtistEdge(ArtistGraph.Node(Mbid(1)), ArtistGraph.Node(Mbid(2)), ArtistEdgeKind.Similar, 0.8));

        var near = await rig.Graph.SimilarAsync(await rig.ArtistAsync("А"));
        Assert.That(near.Select(a => (a.Name, a.Kind)), Is.EqualTo(new[] { ("Б", ArtistEdgeKind.Similar), ("В", ArtistEdgeKind.Label) }));

        rig.Services.SetNewReleasesEnabled(false);
        Assert.That((await rig.Graph.SimilarAsync(await rig.ArtistAsync("А"))).Select(a => a.Name), Is.EqualTo(new[] { "В" }),
            "with the operation off only the data of the phone is used");
    }

    [Test]
    public async Task AnArtistWithoutEdgesHasNoNeighbours()
    {
        await using var rig = await TasteRig.CreateAsync();

        Assert.That(await rig.Graph.SimilarAsync(await rig.ArtistAsync("Одиночка")), Is.Empty);
    }

    internal static string Mbid(int number) => $"00000000-0000-4000-8000-{number:D12}";

    internal static Task EdgeAsync(TasteRig rig, params ArtistEdge[] edges) => rig.Library.Writer.ExecuteAsync(c => ArtistGraphStore.Write(c, edges, 1));
}

/// <summary>
/// The daily update of the graph: what it asks, when it waits and what it writes into the journal of sent requests.
/// </summary>
public sealed class ArtistGraphRefreshTests
{
    private const string NoRelations = """{"relations":[]}""";
    private static readonly string Mine = ArtistGraphTests.Mbid(1);
    private static readonly string Second = ArtistGraphTests.Mbid(2);
    private static readonly string Outside = ArtistGraphTests.Mbid(9);

    [Test]
    public async Task ThePacketAsksOnlyByMbidAndFillsTheGraph()
    {
        await using var rig = await RigAsync();
        rig.Network.Json(IsSimilar, $$"""
            [{"artist_mbid":"{{Second}}","name":"Второй","score":200,"reference_mbid":"{{Mine}}"},{"artist_mbid":"{{Outside}}","name":"Чужой","score":100,"reference_mbid":"{{Mine}}"}]
            """);
        rig.Network.Json(IsRelations, $$$"""
            {"relations":[{"type":"member of band","direction":"backward","artist":{"id":"{{{Outside}}}","name":"Чужой"}},
                {"type":"member of band","direction":"backward","artist":{"id":"{{{Outside}}}","name":"Чужой"}},{"type":"married","direction":"forward","artist":{"id":"{{{Second}}}","name":"Второй"}}]}
            """);

        Assert.That(await RunAsync(rig), Is.EqualTo(GraphRefreshOutcome.Done));

        Assert.That(rig.Network.Requests.Select(r => r.Uri.Host).Distinct(), Is.EquivalentTo(new[] { "labs.api.listenbrainz.org", "musicbrainz.org" }));
        foreach (var request in rig.Network.Requests)
        {
            Assert.That(request.Uri.Query is var query && (request.Uri.Host == "musicbrainz.org"
                ? query == "?inc=artist-rels+aliases&fmt=json" : query == $"?artist_mbids={Mine}&algorithm={ListenBrainzClient.Algorithm}" || query == $"?artist_mbids={Second}&algorithm={ListenBrainzClient.Algorithm}"),
                Is.True, request.Uri.ToString());
        }

        Assert.That(rig.Library.Count("SELECT count(*) FROM artist_edge WHERE kind = 'lb_sim'"), Is.GreaterThanOrEqualTo(2));
        Assert.That(rig.Library.Read(c => c.Scalar<string>("SELECT name FROM graph_artist WHERE mbid = @id", ("@id", Outside))), Is.EqualTo("Чужой"));
        var log = await rig.Journal.ReadAsync();
        Assert.That(log.Select(e => (e.Operation, e.Provider)), Is.EquivalentTo(new (OutboundOperation?, OutboundProvider?)[]
        {
            (OutboundOperation.ArtistSimilarity, OutboundProvider.ListenBrainz), (OutboundOperation.ArtistSimilarity, OutboundProvider.MusicBrainz),
        }), "one line for a service, without the content of the requests");

        var count = rig.Network.Requests.Count;
        Assert.That(await RunAsync(rig), Is.EqualTo(GraphRefreshOutcome.Done));
        Assert.That(rig.Network.Requests, Has.Count.EqualTo(count), "the saved answers are fresh for 30 days");
    }

    [Test]
    public async Task TheSwitchedOffOperationAsksNothing()
    {
        await using var rig = await RigAsync();
        rig.Services.SetNewReleasesEnabled(false);

        Assert.That(await RunAsync(rig), Is.EqualTo(GraphRefreshOutcome.Disabled));
        Assert.That(rig.Network.Requests, Is.Empty);
        Assert.That(await rig.Journal.ReadAsync(), Is.Empty);
    }

    [Test]
    public async Task WithoutWifiTheUpdateWaits()
    {
        await using var rig = await RigAsync();
        rig.Wifi = false;

        Assert.That(await RunAsync(rig), Is.EqualTo(GraphRefreshOutcome.Deferred));
        Assert.That(rig.Network.Requests, Is.Empty);
    }

    [TestCase(HttpStatusCode.TooManyRequests)]
    [TestCase(HttpStatusCode.ServiceUnavailable)]
    public async Task ALimitOfListenBrainzIsKeptAndTheSavedEdgesStay(HttpStatusCode status)
    {
        await using var rig = await RigAsync();
        await rig.Library.Writer.ExecuteAsync(c => ArtistGraphStore.Write(c, [new(ArtistGraph.Node(Mine), ArtistGraph.Node(Second), ArtistEdgeKind.Similar, 1)], 1));
        rig.Network.Route(IsSimilar, _ =>
        {
            var answer = new HttpResponseMessage(status);
            answer.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(20));
            return answer;
        });
        rig.Network.Json(IsRelations, NoRelations);

        Assert.That(await RunAsync(rig), Is.EqualTo(GraphRefreshOutcome.Done));

        var asked = rig.Network.Requests.Where(r => IsSimilar(r.Uri)).ToArray();
        Assert.That(asked, Has.Length.EqualTo(2), "one more try after the pause, then the service is left for the next run");
        Assert.That(asked[1].At - asked[0].At, Is.GreaterThanOrEqualTo(TimeSpan.FromSeconds(20)));
        Assert.That(rig.Network.Requests.Count(r => IsRelations(r.Uri)), Is.EqualTo(2), "MusicBrainz goes on");
        Assert.That(rig.Library.Count("SELECT count(*) FROM artist_edge WHERE kind = 'lb_sim'"), Is.EqualTo(1));
    }

    [Test]
    public async Task MusicDefersTheUpdate()
    {
        await using var rig = await RigAsync();
        rig.Playing.Play(1);

        Assert.That(await RunAsync(rig), Is.EqualTo(GraphRefreshOutcome.Deferred));
        Assert.That(rig.Network.Requests, Is.Empty);
    }

    [Test]
    public async Task ARadioMakesNoRequests()
    {
        await using var rig = await RigAsync();
        var affinities = new PocketMusic.Core.Recommendations.Taste.AffinityStore(rig.Library.Writer, rig.Library.Time, NullLogger<PocketMusic.Core.Recommendations.Taste.AffinityStore>.Instance);
        var recommender = new RecommendationService(rig.Library.Writer, affinities, new ArtistGraphStore(rig.Library.Writer, rig.Services, rig.Library.Time),
            new Settings.TestSettingsStore(), rig.Library.Time, NullLogger<RecommendationService>.Instance);

        var result = await recommender.RecommendAsync(new RecommendationRequest(RecommendationSurfaces.MyRadio, 10));

        Assert.That(result.Tracks, Is.Not.Empty);
        Assert.That(rig.Network.Requests, Is.Empty);
        Assert.That(await rig.Journal.ReadAsync(), Is.Empty);
    }

    private static bool IsSimilar(Uri uri) => uri is { Host: "labs.api.listenbrainz.org", AbsolutePath: ListenBrainzClient.Path };

    private static bool IsRelations(Uri uri) => uri.Host == "musicbrainz.org" && uri.AbsolutePath.StartsWith("/ws/2/artist/", StringComparison.Ordinal);

    private static async Task<MetadataRig> RigAsync(int artists = 2)
    {
        var rig = await MetadataRig.CreateAsync();
        await rig.Library.Writer.ExecuteAsync(c =>
        {
            for (var i = 1; i <= artists; i++)
            {
                c.Execute(
                    """
                    INSERT INTO artist (id, mbid, name, name_norm, sort_name) VALUES (@i, @mbid, @name, @name, @name);
                    INSERT INTO recording (id, title, duration_ms) VALUES (@i, 'Песня', 200000);
                    INSERT INTO recording_artist (recording_id, artist_id) VALUES (@i, @i);
                    INSERT INTO track (id, recording_id, title_norm, added_at) VALUES (@i, @i, 'песня', 1);
                    INSERT INTO file (id, path, size, mtime, container, codec, tags_read_at) VALUES (@i, @path, 1, 1, 'mp3', 'mp3', 1);
                    INSERT INTO track_file (track_id, file_id, is_primary) VALUES (@i, @i, 1);
                    """,
                    ("@i", i), ("@mbid", ArtistGraphTests.Mbid(i)), ("@name", "Исполнитель " + i), ("@path", $"/x/{i}.mp3"));
            }

            // An artist without a MusicBrainz ID is never asked about: the name would be the only thing to send.
            c.Execute("INSERT INTO artist (id, name, name_norm, sort_name) VALUES (1000, 'Без ID', 'без id', 'Без ID')");
        });
        return rig;
    }

    private static async Task<GraphRefreshOutcome> RunAsync(MetadataRig rig, CancellationToken cancellationToken = default)
    {
        var client = new ListenBrainzClient(rig.Http, rig.Cache, rig.Agent, rig.Library.Time, NullLogger<ListenBrainzClient>.Instance);
        var refresh = new ArtistGraphRefresh(rig.Library.Writer, client, rig.Client, rig.Services, rig.Library.Time, NullLogger<ArtistGraphRefresh>.Instance, rig.Playing);
        var run = refresh.RunAsync(cancellationToken);
        for (var i = 0; i < 1500 && !run.IsCompleted; i++)
        {
            await Task.Delay(10);
            rig.Library.Time.Advance(TimeSpan.FromSeconds(1));
        }

        return await run;
    }

    [Test]
    public async Task AServiceThatIsDownDoesNotKeepTheOtherAtTheFirstArtists()
    {
        await using var rig = await RigAsync(ArtistGraphRefresh.Portion + 1);
        rig.Network.Status(IsSimilar, HttpStatusCode.InternalServerError);
        rig.Network.Json(IsRelations, NoRelations);

        Assert.That(await RunAsync(rig), Is.EqualTo(GraphRefreshOutcome.Done));
        Assert.That(Asked(), Is.EqualTo(ArtistGraphRefresh.Portion));
        rig.Library.Time.Advance(TimeSpan.FromDays(1));
        Assert.That(await RunAsync(rig), Is.EqualTo(GraphRefreshOutcome.Done));
        Assert.That(Asked(), Is.EqualTo(ArtistGraphRefresh.Portion + 1), "the last artist is reached though ListenBrainz never answered");
        Assert.That(rig.Network.Requests.Count(r => IsSimilar(r.Uri)), Is.EqualTo(2), "one question in every run");

        int Asked() => rig.Network.Requests.Where(r => IsRelations(r.Uri)).Select(r => r.Uri.AbsolutePath).Distinct().Count();
    }

    [Test]
    public async Task AnAnswerIsFreshOnlyTogetherWithItsEdges()
    {
        await using var rig = await RigAsync();
        rig.Network.Json(IsSimilar, $$"""[{"artist_mbid":"{{Outside}}","name":"Чужой","score":10}]""");
        rig.Network.Json(IsRelations, NoRelations);

        // The run ends between the answer and its edges: first by an error of the write, then by the system.
        await rig.Library.Writer.ExecuteAsync(c => c.Execute("CREATE TRIGGER stop BEFORE INSERT ON artist_edge BEGIN SELECT RAISE(ABORT, 'stopped'); END"));
        Assert.That(async () => await RunAsync(rig), Throws.Exception);
        Assert.That(rig.Library.Count("SELECT count(*) FROM metadata_cache WHERE provider = 'lb-similar'"), Is.Zero);
        await rig.Library.Writer.ExecuteAsync(c => c.Execute("DROP TRIGGER stop"));

        using var stop = new CancellationTokenSource();
        rig.Network.Route(uri => IsSimilar(uri) && !stop.IsCancellationRequested, _ =>
        {
            stop.Cancel();
            return FakeWeb.JsonAnswer($$"""[{"artist_mbid":"{{Outside}}","name":"Чужой","score":10}]""");
        });
        Assert.That(async () => await RunAsync(rig, stop.Token), Throws.InstanceOf<OperationCanceledException>());
        Assert.That(rig.Library.Count("SELECT count(*) FROM metadata_cache WHERE provider = 'lb-similar'"), Is.EqualTo(rig.Library.Count("SELECT count(DISTINCT a) FROM artist_edge")));

        await RunAsync(rig);
        Assert.That(rig.Library.Count("SELECT count(*) FROM metadata_cache WHERE provider = 'lb-similar'"), Is.EqualTo(2));
        Assert.That(rig.Library.Count("SELECT count(*) FROM artist_edge WHERE kind = 'lb_sim'"), Is.EqualTo(2));
    }

    [TestCase("X-RateLimit-Reset-In")]
    [TestCase("X-RateLimit-Reset")]
    public async Task APauseOfListenBrainzOutlivesTheProcess(string header)
    {
        await using var rig = await RigAsync();
        var limited = true;
        rig.Network.Route(IsSimilar, _ =>
        {
            if (!limited)
            {
                return FakeWeb.JsonAnswer("[]");
            }

            var answer = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            var seconds = header == "X-RateLimit-Reset" ? rig.Library.Time.GetUtcNow().ToUnixTimeSeconds() + 3600 : 3600;
            answer.Headers.Add(header, seconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return answer;
        });
        rig.Network.Json(IsRelations, NoRelations);

        await RunAsync(rig);
        Assert.That(Asked(), Is.EqualTo(1), "an hour is longer than the run waits");
        limited = false;

        // Every run has a client of its own, like a process that was started again.
        rig.Library.Time.Advance(TimeSpan.FromMinutes(30));
        await RunAsync(rig);
        Assert.That(Asked(), Is.EqualTo(1));
        rig.Library.Time.Advance(TimeSpan.FromMinutes(31));
        await RunAsync(rig);
        Assert.That(Asked(), Is.EqualTo(3));

        int Asked() => rig.Network.Requests.Count(r => IsSimilar(r.Uri));
    }
}
