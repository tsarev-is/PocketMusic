using PocketMusic.Core.Recommendations;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Recommendations.Control;
using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.Core.Recommendations.Evaluation;
using PocketMusic.Core.Recommendations.Graph;
using PocketMusic.Tests.Recommendations;

namespace PocketMusic.Tests.NetworkTracks;

/// <summary>
/// The mixes with tracks outside the collection.
/// </summary>
public sealed class NetworkMixTests
{
    [Test]
    public async Task OfFiftyTracksAboutFifteenAreNewAndEightOfThemAreFromTheNetwork()
    {
        await using var rig = await CreateAsync();

        var mix = (await rig.MakeAsync(EditionCatalog.Mix, 1))!;

        Assert.That(mix.Rows, Has.Count.EqualTo(50));
        var network = mix.Rows.Where(r => r.NetworkId is not null).ToArray();
        var fresh = network.Length + mix.Rows.Count(r => r.NetworkId is null && IsRare(r.Artist));
        Assert.That(fresh, Is.InRange(13, 17));
        Assert.That(network, Has.Length.InRange(8, fresh));
        Assert.That(network, Is.All.Matches<EditionRow>(r => r is { Playable: true, TrackId: < 0, DurationMs: 200_000, Reason: not null } && r.Title.StartsWith("Из сети", StringComparison.Ordinal)));
        Assert.That(mix.Rows.Zip(mix.Rows.Skip(1)), Has.None.Matches<(EditionRow A, EditionRow B)>(p => p.A.Artist == p.B.Artist));
        var stored = rig.Taste.Library.Read(c => c.Query("SELECT network_json FROM generated_issue_item WHERE network_track_id IS NOT NULL", r => r.GetString(0)));
        Assert.That(stored, Is.All.Not.Contains("http"), "no address is stored");
    }

    [TestCase(10)]
    [TestCase(30)]
    [TestCase(50)]
    [TestCase(100)]
    public async Task InTheFirstWeeksTheSliderDecidesTheSame(int slider)
    {
        await using var rig = await EditionRig.CreateAsync();
        for (var i = 0; i < 12; i++)
        {
            await rig.ArtistAsync("Рок " + i, 10, i < 3 ? 1 : 0, "рок");
        }

        for (var i = 0; i < 40; i++)
        {
            await rig.Taste.NetworkTrackAsync("Из сети " + i, "Сеть " + i % 10, ["рок"]);
        }

        await rig.Taste.Settings.SetAsync(RecommendationSettings.Novelty, slider);
        rig.At(3, 2, 12);

        var mix = (await rig.MakeAsync(EditionCatalog.Mix, 1))!;

        // A third of the hundred and twenty tracks and of the forty from the network.
        Assert.That((mix.Rows.Count, mix.ColdStart), Is.EqualTo((50, true)));
        Assert.That(mix.Rows.Count(r => r.NetworkId is not null), Is.InRange((slider + 3) / 4, slider / 2));
    }

    [Test]
    public async Task WhenSwitchedOffOrAtZeroPercentTheMixIsOfTheCollection()
    {
        await using var rig = await CreateAsync();
        rig.Taste.Network.Set(NetworkTrackRefusal.Off);
        var mix = (await rig.MakeAsync(EditionCatalog.Mix, 1))!;
        Assert.That(mix.Rows, Is.All.Matches<EditionRow>(r => r.NetworkId is null));
        Assert.That(mix.Rows.Count(r => IsRare(r.Artist)), Is.InRange(13, 17), "what is played less takes the whole share");

        rig.Taste.Network.Set(NetworkTrackRefusal.None);
        await rig.Taste.Settings.SetAsync(RecommendationSettings.Novelty, 0);
        Assert.That((await rig.ShownAsync(EditionCatalog.Mix, 1))!.Id, Is.EqualTo(mix.Id), "the edition of today does not change");
        rig.At(3, 3, 12);
        Assert.That((await rig.MakeAsync(EditionCatalog.Mix, 1))!.Rows, Is.All.Matches<EditionRow>(r => r.NetworkId is null));
    }

    [Test]
    public async Task AMixMadeAtNightWithoutANetworkStillHoldsItsTracks()
    {
        await using var rig = await CreateAsync();
        rig.Taste.Network.Set(NetworkTrackRefusal.NoNetwork);

        Assert.That((await rig.MakeAsync(EditionCatalog.Mix, 1))!.Rows.Count(r => r.NetworkId is not null), Is.GreaterThanOrEqualTo(8), "it is played by day");
    }

    [Test]
    public async Task TheJournalOfRecommendationsKnowsTheRowsOfTheNetwork()
    {
        await using var rig = await CreateAsync();
        var mix = (await rig.MakeAsync(EditionCatalog.Mix, 1))!;
        var row = mix.Rows.First(r => r.NetworkId is not null);
        var tracks = EditionRig.Tracks(mix);

        var places = (await rig.Taste.Exposures.EditionAsync(mix.PlaylistId!.Value, tracks))!.Value;
        Assert.That(places.Rows, Is.EqualTo(mix.Rows.Select(r => r.Position)));
        await rig.Taste.Exposures.ShownAsync(mix.PlaylistId.Value, tracks);

        Assert.That(rig.Count("SELECT count(*) FROM exposure"), Is.EqualTo(50));
        Assert.That(rig.Count("SELECT count(*) FROM exposure WHERE track_id = @id AND recording_id = @id AND position = @row AND candidate_source = 'network'",
            ("@id", row.TrackId), ("@row", row.Position)), Is.EqualTo(1));
        Assert.That((await rig.Taste.Exposures.WhyAsync(null, mix.PlaylistId, row.TrackId!.Value))!.Value.Reason, Is.EqualTo(row.Reason));

        // The queue names the edition, not its playlist.
        var issue = EditionCatalog.IssueOf(EditionCatalog.Source(mix));
        Assert.That(await rig.Taste.Exposures.WhyAsync(null, null, row.TrackId!.Value, issue), Is.EqualTo((row.Reason, RecommendationSurfaces.Mix)));
        var own = mix.Rows.First(r => r is { NetworkId: null, TrackId: not null });
        Assert.That(await rig.Taste.Exposures.WhyAsync(null, null, own.TrackId!.Value, issue), Is.EqualTo((own.Reason, RecommendationSurfaces.Mix)));
    }

    [Test]
    public async Task ATrackWeaklyConnectedWithAnotherMixOfItsKindStaysWithItsOwn()
    {
        // Shoegaze and dream pop of five artists each, two mixes of rock by the sound. Ten artists outside the collection are neighbours of all the
        // shoegaze artists and of one of dream pop, a fifth of that; five more are neighbours of two of dream pop as well, two fifths.
        await using var rig = await EditionRig.CreateAsync();
        await rig.WarmUpAsync();
        var own = await SoundTastesAsync(rig, ("Туман", 0, "Rock---Shoegaze", 1), ("Мечта", 6, "Rock---Dream Pop", 10));
        foreach (var (name, dream, from) in new[] { ("Слабая", 1, 100), ("Сильная", 2, 200) })
        {
            for (var i = 0; i < (dream == 1 ? 10 : 5); i++)
            {
                var mbid = ArtistGraphTests.Mbid(from + i);
                await ArtistGraphTests.EdgeAsync(rig.Taste, [.. own["Туман"].Concat(own["Мечта"].Take(dream))
                    .Select(a => new ArtistEdge(ArtistGraph.Node(a), ArtistGraph.Node(mbid), ArtistEdgeKind.Similar, 1))]);
                for (var j = 0; j < 2; j++)
                {
                    await rig.Taste.NetworkTrackAsync($"Из сети {name} {i} {j}", $"{name} {i}", mbid: mbid);
                }
            }
        }

        // The better connected ones come first; the others have their turn within the week.
        var network = new Dictionary<string, List<string>> { ["Мечта"] = [], ["Туман"] = [] };
        for (var day = 2; day <= 5; day++)
        {
            rig.At(3, day, 12);
            await rig.Service.RunDueAsync(ahead: true);
            foreach (var (kind, artists) in await NetworkByKindAsync(rig))
            {
                network[kind].AddRange(artists);
            }
        }

        Assert.That(network["Мечта"], Has.Some.StartsWith("Сильная"), "two fifths of the connection share the tracks");
        Assert.That(network["Мечта"], Has.None.StartsWith("Слабая"), "a fifth admits nothing, also within one kind of music");
        Assert.That(network["Туман"], Has.Some.StartsWith("Слабая"));
    }

    [Test]
    public async Task ATrackOutsideTheCollectionComesOnlyIntoAMixOfItsKind()
    {
        // Eight rappers and four dubstep artists; twenty artists outside the collection are neighbours of all the rappers and of two of the others. Their
        // connection with the dubstep mix is a quarter of that with rap, enough to share them, but their neighbours play rap.
        await using var rig = await EditionRig.CreateAsync();
        await rig.WarmUpAsync();
        var own = new Dictionary<string, string[]>();
        foreach (var (tag, count, from) in new[] { ("рэп", 8, 1), ("дабстеп", 4, 20) })
        {
            own[tag] = [.. Enumerable.Range(from, count).Select(ArtistGraphTests.Mbid)];
            for (var i = 0; i < count; i++)
            {
                await rig.Taste.ArtistAsync($"{tag} {i}", own[tag][i]);
                await rig.ArtistAsync($"{tag} {i}", 10, 1, tag);
            }
        }

        for (var i = 0; i < 20; i++)
        {
            var mbid = ArtistGraphTests.Mbid(100 + i);
            await ArtistGraphTests.EdgeAsync(rig.Taste, [.. own["рэп"].Concat(own["дабстеп"].Take(2)).Select(a => new ArtistEdge(ArtistGraph.Node(a), ArtistGraph.Node(mbid), ArtistEdgeKind.Similar, 1))]);
            for (var j = 0; j < 2; j++)
            {
                await rig.Taste.NetworkTrackAsync($"Из сети {i} {j}", $"Сеть {i}", mbid: mbid);
            }
        }

        rig.At(3, 2, 12);
        await rig.Service.RunDueAsync(ahead: true);

        var network = new Dictionary<string, int>();
        foreach (var state in (await rig.Store.StatesAsync()).Where(s => s.List == EditionCatalog.Mix && s.IssueId is not null))
        {
            var mix = (await rig.Store.OpenAsync(state.IssueId!.Value))!;
            network[mix.Rows.Where(r => r.NetworkId is null).Select(r => r.Artist.Split(' ')[0]).Distinct().Single()] = mix.Rows.Count(r => r.NetworkId is not null);
        }

        Assert.That(network.GetValueOrDefault("рэп"), Is.GreaterThanOrEqualTo(8));
        Assert.That(network, Does.ContainKey("дабстеп").WithValue(0));
    }

    [Test]
    public async Task ATrackOutsideTheCollectionThatSoundsLikeRapButIsDubstepStaysOutOfTheRap()
    {
        // Rap and dubstep by the sound models; ten artists outside the collection are neighbours of the dubstep artists, and their tracks were heard
        // sounding exactly like the rap.
        await using var rig = await EditionRig.CreateAsync();
        await rig.WarmUpAsync();
        var own = await SoundTastesAsync(rig, ("Рэп", 0, "Hip Hop---Trap", 1), ("Дабстеп", 3, "Electronic---Dubstep", 10));
        for (var i = 0; i < 10; i++)
        {
            var mbid = ArtistGraphTests.Mbid(100 + i);
            await ArtistGraphTests.EdgeAsync(rig.Taste, [.. own["Дабстеп"].Select(a => new ArtistEdge(ArtistGraph.Node(a), ArtistGraph.Node(mbid), ArtistEdgeKind.Similar, 1))]);
            for (var j = 0; j < 2; j++)
            {
                await HeardAsync(rig, await rig.Taste.NetworkTrackAsync($"Из сети {i} {j}", $"Сеть {i}", mbid: mbid), TasteRig.Near(0, 100 + i * 2 + j));
            }
        }

        rig.At(3, 2, 12);
        await rig.Service.RunDueAsync(ahead: true);

        var network = await NetworkByKindAsync(rig);
        Assert.That(network["Рэп"], Is.Empty, "the sound is that of rap, the kind of music is not");
        Assert.That(network["Дабстеп"], Is.Not.Empty, "they come into the dubstep instead");
    }

    [Test]
    public async Task ATrackOutsideTheCollectionIsOfTheKindHeardInItBeforeThatOfItsArtistsNeighbours()
    {
        // Ten artists outside the collection are neighbours of the rappers. One track of each was heard: it sounds like rap, the model heard dubstep in it.
        await using var rig = await EditionRig.CreateAsync();
        await rig.WarmUpAsync();
        var own = await SoundTastesAsync(rig, ("Рэп", 0, "Hip Hop---Trap", 1), ("Дабстеп", 3, "Electronic---Dubstep", 10));
        for (var i = 0; i < 10; i++)
        {
            var mbid = ArtistGraphTests.Mbid(100 + i);
            await ArtistGraphTests.EdgeAsync(rig.Taste, [.. own["Рэп"].Select(a => new ArtistEdge(ArtistGraph.Node(a), ArtistGraph.Node(mbid), ArtistEdgeKind.Similar, 1))]);
            await HeardAsync(rig, await rig.Taste.NetworkTrackAsync($"Слышанная {i}", $"Сеть {i}", mbid: mbid), TasteRig.Near(0, 100 + i),
                """[["Electronic---Dubstep",0.7],["Hip Hop---Trap",0.1]]""");
            await rig.Taste.NetworkTrackAsync($"Неслышанная {i}", $"Сеть {i}", mbid: mbid);
        }

        rig.At(3, 2, 12);
        await rig.Service.RunDueAsync(ahead: true);

        var network = await NetworkByKindAsync(rig, title: true);
        Assert.That(network["Рэп"], Is.Not.Empty.And.All.StartsWith("Неслышанная"), "what was not heard is of the kind its artist's neighbours play");
        Assert.That(network["Дабстеп"], Is.Not.Empty.And.All.StartsWith("Слышанная"));
    }

    // Tastes of five artists each by the sound models: twenty liked tracks and thirty more of every taste in its direction. Returns the MBIDs of the
    // artists of each.
    private static async Task<Dictionary<string, string[]>> SoundTastesAsync(EditionRig rig, params (string Artist, int Direction, string Style, int From)[] tastes)
    {
        var own = new Dictionary<string, string[]>();
        foreach (var (artist, direction, style, from) in tastes)
        {
            own[artist] = [.. Enumerable.Range(from, 5).Select(ArtistGraphTests.Mbid)];
            for (var i = 0; i < 5; i++)
            {
                await rig.Taste.ArtistAsync($"{artist} {i}", own[artist][i]);
            }

            await rig.Taste.LikedAsync(artist, direction, 20, style);
            for (var i = 20; i < 50; i++)
            {
                var track = await rig.Taste.TrackAsync($"{artist} {i}", $"{artist} {i % 5}");
                await rig.Taste.SoundAsync(track, TasteRig.Near(direction, i), style);
            }
        }

        return own;
    }

    // A fragment of a track outside the collection was heard.
    private static Task HeardAsync(EditionRig rig, long track, float[] vector, string? styles = null) => rig.Writer.ExecuteAsync(c => c.Execute(
        "UPDATE network_track SET sound_model = 'test', sound_vec = @vector, sound_styles = @styles WHERE num = -@id",
        ("@vector", PocketMusic.Core.Analysis.Sound.SoundMath.Pack(vector)), ("@styles", styles), ("@id", track)));

    // The tracks outside the collection in the mixes of the day by the first word of the artists of their own tracks: the artists or the titles.
    private static async Task<Dictionary<string, List<string>>> NetworkByKindAsync(EditionRig rig, bool title = false)
    {
        var result = new Dictionary<string, List<string>>();
        foreach (var state in (await rig.Store.StatesAsync()).Where(s => s.List == EditionCatalog.Mix && s.IssueId is not null))
        {
            var mix = (await rig.Store.OpenAsync(state.IssueId!.Value))!;
            var kind = mix.Rows.Where(r => r.NetworkId is null).Select(r => r.Artist.Split(' ')[0]).Distinct().Single();
            var network = result.TryGetValue(kind, out var known) ? known : result[kind] = [];
            network.AddRange(mix.Rows.Where(r => r.NetworkId is not null).Select(r => title ? r.Title : r.Artist));
        }

        return result;
    }

    private static bool IsRare(string artist) => artist.StartsWith("Рок", StringComparison.Ordinal) && int.Parse(artist.Split(' ')[1]) >= 8;

    /// <summary>
    /// One taste of twelve artists, four of them never played, and twenty tracks of its neighbours in the pool.
    /// </summary>
    private static async Task<EditionRig> CreateAsync()
    {
        var rig = await EditionRig.CreateAsync();
        await rig.WarmUpAsync();
        for (var i = 0; i < 12; i++)
        {
            await rig.ArtistAsync("Рок " + i, i < 8 ? 14 : 10, i < 8 ? 1 : 0, "рок");
        }

        for (var i = 0; i < 20; i++)
        {
            await rig.Taste.NetworkTrackAsync("Из сети " + i, "Сеть " + i % 10, ["рок"]);
        }

        rig.At(3, 2, 12);
        return rig;
    }
}
