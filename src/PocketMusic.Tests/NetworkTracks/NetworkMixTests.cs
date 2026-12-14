using PocketMusic.Core.Recommendations;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Recommendations.Control;
using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.Core.Recommendations.Evaluation;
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

    [TestCase(10, 5, 3)]
    [TestCase(30, 15, 8)]
    [TestCase(50, 25, 13)]
    [TestCase(100, 50, 25)]
    public async Task InTheFirstWeeksTheSliderDecidesTheSame(int slider, int fresh, int network)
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

        Assert.That((mix.Rows.Count, mix.ColdStart), Is.EqualTo((50, true)));
        Assert.That(mix.Rows.Count(r => r.NetworkId is not null), Is.InRange(network, fresh));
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
            await rig.ArtistAsync("Рок " + i, i < 8 ? 10 : 6, i < 8 ? 1 : 0, "рок");
        }

        for (var i = 0; i < 20; i++)
        {
            await rig.Taste.NetworkTrackAsync("Из сети " + i, "Сеть " + i % 10, ["рок"]);
        }

        rig.At(3, 2, 12);
        return rig;
    }
}
