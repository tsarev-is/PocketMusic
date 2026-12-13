using PocketMusic.Core.Library.Data;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Recommendations;
using PocketMusic.Core.Recommendations.Control;
using PocketMusic.Core.Recommendations.Endless;
using PocketMusic.Core.Recommendations.Graph;
using PocketMusic.Core.Recommendations.Signals;
using PocketMusic.Tests.Recommendations;

namespace PocketMusic.Tests.NetworkTracks;

/// <summary>
/// The radio with tracks outside the collection: their share, the network that goes and comes back, the reactions.
/// </summary>
public sealed class NetworkRadioTests
{
    [TestCase(30, 25, 35)]
    [TestCase(60, 55, 65)]
    public async Task OfAHundredTracksTheSliderDecidesHowManyAreNewAndHalfOfThemAreFromTheNetwork(int slider, int least, int most)
    {
        await using var rig = await CreateAsync();
        await rig.Taste.Settings.SetAsync(RecommendationSettings.Novelty, slider);

        var played = await PlayAsync(rig, 100);

        var fresh = played.Where(id => id < 0 || !rig.Rock.Contains(id)).ToArray();
        Assert.That(fresh, Has.Length.InRange(least, most));
        Assert.That(fresh.Count(NetworkTrackIds.IsNetwork), Is.GreaterThanOrEqualTo(fresh.Length / 2));
        Assert.That(played[0], Is.Positive, "a radio starts without waiting for a network");
        Assert.That(played.Where(NetworkTrackIds.IsNetwork), Is.Unique);
    }

    [TestCase(30, 3)]
    [TestCase(60, 6)]
    public async Task ACollectionNobodyHasHeardLeavesTheNetworkItsHalf(int slider, int least)
    {
        await using var rig = await EndlessQueueTests.Rig.CreateAsync(rock: 0, opera: 0);
        for (var i = 0; i < 60; i++)
        {
            await rig.Taste.TrackAsync("Не слушал " + i, "Рок " + i % 20, ["рок"]);
        }

        for (var i = 0; i < 40; i++)
        {
            await rig.Taste.NetworkTrackAsync("Из сети " + i, "Сеть " + i % 20, ["рок"]);
        }

        await rig.Taste.Settings.SetAsync(RecommendationSettings.Novelty, slider);

        var network = (await PlayAsync(rig, 20)).Count(NetworkTrackIds.IsNetwork);

        Assert.That(network, Is.InRange(least, 20 * slider / 100), "the share of the network does not depend on how much of the collection is new");
    }

    [Test]
    public async Task TracksThatAreHereGoBeforeTheOthersAndTheShareStays()
    {
        await using var rig = await CreateAsync();
        var ready = (await rig.Taste.Recommender.NetworkFavoritesAsync(12, 2, default)).ToDictionary(t => t.TrackId, t => t.NetworkId!);
        Assert.That(ready, Has.Count.EqualTo(12));
        foreach (var id in ready.Values)
        {
            rig.Taste.Streams.Tracks[id] = (new byte[1], 1);
        }

        var network = (await PlayAsync(rig, 60)).Where(NetworkTrackIds.IsNetwork).ToArray();

        Assert.That(network, Has.Length.InRange(8, 20), "as many as without them");
        Assert.That(network.Take(8), Is.SubsetOf(ready.Keys));
    }

    [Test]
    public async Task WithoutANetworkTheRadioPlaysTheNewTracksThatAreHere()
    {
        await using var rig = await CreateAsync();
        foreach (var track in await rig.Taste.Recommender.NetworkFavoritesAsync(5, 2, default))
        {
            rig.Taste.Streams.Tracks[track.NetworkId!] = (new byte[1], 1);
        }

        rig.Taste.Network.Set(NetworkTrackRefusal.NoNetwork);
        var ids = (await rig.Taste.AskAsync(20)).Tracks.Where(t => t.Track.Network).Select(t => t.Track.NetworkId!).ToArray();
        Assert.That(ids, Is.Not.Empty.And.SubsetOf(rig.Taste.Streams.Tracks.Keys));

        rig.Taste.Network.Set(NetworkTrackRefusal.Off);
        Assert.That((await rig.Taste.AskAsync(20)).Tracks.Any(t => t.Track.Network), Is.False);
    }

    [Test]
    public async Task ATrackOfAnArtistTheOwnerHardlyKnowsIsNewAlsoWhenItWasHeard()
    {
        await using var rig = await EndlessQueueTests.Rig.CreateAsync(rock: 0, opera: 0);
        long known = 0, rare = 0, loved = 0;
        for (var i = 0; i < 3; i++)
        {
            known = await rig.Taste.TrackAsync("Знакомая " + i, "Знакомый", ["рок"]);
            await rig.Taste.ListenAsync(known, ago: TimeSpan.FromDays(10 + i));
        }

        rare = await rig.Taste.TrackAsync("Редкая", "Редкий", ["рок"]);
        await rig.Taste.ListenAsync(rare, ago: TimeSpan.FromDays(10));
        loved = await rig.Taste.TrackAsync("Любимая", "Любимый", ["рок"]);
        await rig.Taste.ListenAsync(loved, ago: TimeSpan.FromDays(10));
        await rig.Taste.LikeAsync(loved);

        var tracks = (await rig.Taste.AskAsync(10)).Tracks.ToDictionary(t => t.Track.TrackId);
        Assert.That((tracks[known].Track.IsNew, tracks[rare].Track.IsNew, tracks[loved].Track.IsNew), Is.EqualTo((false, true, false)));
        Assert.That((tracks[known].Parts.Novelty, tracks[rare].Parts.Novelty), Is.EqualTo((0, 0.5)), "the journal of what was shown counts it as new too");

        await rig.Taste.Settings.SetAsync(RecommendationSettings.Novelty, 100);
        Assert.That((await rig.Taste.AskAsync(1)).Tracks.Single().Track.TrackId, Is.EqualTo(rare));
        await rig.Taste.Settings.SetAsync(RecommendationSettings.Novelty, 0);
        Assert.That((await rig.Taste.AskAsync(1)).Tracks.Single().Track.TrackId, Is.Not.EqualTo(rare));
    }

    [Test]
    public async Task ACollectionOfTheSeedAloneKnowsItsNeighboursOutside()
    {
        await using var rig = await EndlessQueueTests.Rig.CreateAsync(rock: 0, opera: 0);
        await rig.Taste.ArtistAsync("Одиночка", ArtistGraphTests.Mbid(1));
        var seed = await rig.Taste.TrackAsync("Одна", "Одиночка", ["полька"]);
        var radio = new RadioSeed(RadioSeedKind.Track, seed);
        rig.Taste.Network.Set(NetworkTrackRefusal.NoNetwork);
        Assert.That(await rig.Endless.PlayAsync(radio, "Радио"), Is.EqualTo(RecommendationOutcome.NothingSimilar), "nothing anywhere");

        await rig.Taste.NetworkTrackAsync("Соседняя", "Сосед", mbid: ArtistGraphTests.Mbid(100));
        await ArtistGraphTests.EdgeAsync(rig.Taste, new ArtistEdge(ArtistGraph.Node(ArtistGraphTests.Mbid(1)), ArtistGraph.Node(ArtistGraphTests.Mbid(100)), ArtistEdgeKind.Similar, 0.9));
        Assert.That(await rig.Endless.PlayAsync(radio, "Радио"), Is.EqualTo(RecommendationOutcome.SimilarOnlyInNetwork));
        rig.Taste.Network.Set(NetworkTrackRefusal.None);
        Assert.That(await rig.Endless.PlayAsync(radio, "Радио"), Is.EqualTo(RecommendationOutcome.Ready));
    }

    [Test]
    public async Task TwoTracksOfANetworkArtistDoNotStandSideBySide()
    {
        await using var rig = await CreateAsync();
        await rig.Taste.Settings.SetAsync(RecommendationSettings.Novelty, 100);

        var artists = (await PlayAsync(rig, 30)).Select(id => id < 0
            ? -rig.Taste.Library.Read(c => c.Scalar<long>("SELECT artist_num FROM network_track WHERE num = -@id", ("@id", id))) : rig.ArtistOf(id)).ToArray();

        Assert.That(artists.Zip(artists.Skip(1)), Has.None.Matches<(long A, long B)>(p => p.A == p.B));
    }

    [Test]
    public async Task AtZeroPercentAndWhenSwitchedOffNoTrackComesFromTheNetwork()
    {
        await using var rig = await CreateAsync();
        await rig.Taste.Settings.SetAsync(RecommendationSettings.Novelty, 0);
        Assert.That(await PlayAsync(rig, 40), Is.All.Positive);

        await rig.Taste.Settings.SetAsync(RecommendationSettings.Novelty, 50);
        rig.Taste.Network.Set(NetworkTrackRefusal.Off);
        Assert.That(await PlayAsync(rig, 40), Is.All.Positive);
    }

    [Test]
    public async Task StartingARadioAsksTheNetworkForNothing()
    {
        await using var rig = await CreateAsync();

        await rig.Endless.PlayAsync(RadioSeed.MyRadio, "Моё радио");
        await rig.SettleAsync();
        await rig.Endless.PlayAsync(new RadioSeed(RadioSeedKind.Track, rig.Rock[0]), "Радио");
        await rig.SettleAsync();

        Assert.That(rig.Queue.Upcoming, Is.Not.Empty);
        Assert.That(rig.Count("SELECT count(*) FROM outbound_log"), Is.Zero);
    }

    [Test]
    public async Task WhatIsSimilarOnlyInTheNetworkMakesARadioWhileTheNetworkIsThere()
    {
        await using var rig = await EndlessQueueTests.Rig.CreateAsync(rock: 5, opera: 0);
        await rig.Taste.ArtistAsync("Одиночка", ArtistGraphTests.Mbid(1));
        var seed = await rig.Taste.TrackAsync("Одна", "Одиночка", ["полька"]);
        for (var i = 0; i < 12; i++)
        {
            var mbid = ArtistGraphTests.Mbid(100 + i % 4);
            await rig.Taste.NetworkTrackAsync("Сосед " + i, "Сосед " + i % 4, mbid: mbid);
            await ArtistGraphTests.EdgeAsync(rig.Taste, new ArtistEdge(ArtistGraph.Node(ArtistGraphTests.Mbid(1)), ArtistGraph.Node(mbid), ArtistEdgeKind.Similar, 0.9));
        }

        rig.Taste.Network.Set(NetworkTrackRefusal.NoNetwork);
        Assert.That(await rig.Endless.PlayAsync(new RadioSeed(RadioSeedKind.Track, seed), "Радио"), Is.EqualTo(RecommendationOutcome.SimilarOnlyInNetwork));
        rig.Taste.Network.Set(NetworkTrackRefusal.None);
        Assert.That(await rig.Endless.PlayAsync(new RadioSeed(RadioSeedKind.Track, seed), "Радио"), Is.EqualTo(RecommendationOutcome.Ready));
        await rig.SettleAsync();

        Assert.That(rig.Queue.Current!.TrackId, Is.EqualTo(seed));
        Assert.That(rig.Queue.Upcoming.Select(e => e.TrackId), Has.Exactly(3).Items.And.All.Negative);
    }

    [Test]
    public async Task TheLostNetworkLeavesTheCollectionAndTheReturnedOneBringsTheTracksBack()
    {
        await using var rig = await CreateAsync();
        await rig.Taste.Settings.SetAsync(RecommendationSettings.Novelty, 100);
        var messages = new List<PlaybackMessageKind>();
        rig.Playback.Message += (_, message) => messages.Add(message.Kind);
        await rig.Endless.PlayAsync(RadioSeed.MyRadio, "Моё радио");
        await rig.SettleAsync();
        Assert.That(rig.Queue.Upcoming.Any(e => e.IsNetwork), Is.True);
        var current = rig.Queue.Current!.TrackId;

        rig.Taste.Network.Set(NetworkTrackRefusal.NoNetwork);
        await rig.SettleAsync();
        Assert.That(rig.Queue.Upcoming.Select(e => e.TrackId), Has.Exactly(3).Items.And.All.Positive);
        Assert.That(rig.Queue.Current!.TrackId, Is.EqualTo(current), "what plays goes on");
        rig.Finish();
        await rig.SettleAsync();
        Assert.That((rig.Queue.Current!.TrackId, rig.Playback.Player.IsPlaying), Is.EqualTo((rig.Playback.Player.Items[rig.Playback.Player.CurrentIndex].Entry.TrackId, true)));
        Assert.That(messages.Count(m => m == PlaybackMessageKind.NetworkTracksOffline), Is.EqualTo(1));

        rig.Taste.Network.Set(NetworkTrackRefusal.None);
        await rig.SettleAsync();
        Assert.That(rig.Queue.Upcoming.Any(e => e.IsNetwork), Is.True);
        Assert.That(messages.Count(m => m == PlaybackMessageKind.NetworkTracksOffline), Is.EqualTo(1));
    }

    [Test]
    public async Task AnEarlySkipPutsTheArtistOfTheNetworkLower()
    {
        await using var rig = await CreateAsync();
        await rig.Taste.Settings.SetAsync(RecommendationSettings.Novelty, 100);
        async Task<double[]> ScoresAsync(string artist)
        {
            var found = await rig.Taste.AskAsync(200);
            var numbers = rig.Taste.Library.Read(c => c.Query("SELECT -num FROM network_track WHERE artist = @a", r => r.GetInt64(0), ("@a", artist)));
            return [.. found.Tracks.Where(t => numbers.Contains(t.Track.TrackId)).Select(t => t.Score)];
        }

        var skipped = rig.Taste.Library.Read(c => c.Scalar<long>("SELECT -min(num) FROM network_track WHERE artist = 'Сеть 3'"));
        var before = (await ScoresAsync("Сеть 3")).Max();
        for (var i = 0; i < 2; i++)
        {
            await rig.Taste.SkipAsync(skipped, second: 8, ago: TimeSpan.FromHours(5 + i));
        }

        Assert.That((await ScoresAsync("Сеть 3")).DefaultIfEmpty(0).Max(), Is.LessThan(before));
    }

    [Test]
    public async Task NeverTakesATrackAndAnArtistOutOfTheRadio()
    {
        await using var rig = await CreateAsync();
        await rig.Taste.Settings.SetAsync(RecommendationSettings.Novelty, 100);
        var track = rig.Taste.Library.Read(c => c.Scalar<long>("SELECT -min(num) FROM network_track WHERE artist = 'Сеть 1'"));
        var targets = (await rig.Taste.Reactions.TargetsAsync(rig.Taste.Library.Read(c =>
            c.Scalar<long>("SELECT -min(num) FROM network_track WHERE artist = 'Сеть 2'"))))!;

        await rig.Taste.Reactions.NeverAsync(new(FeedbackTargetType.Recording, track, "Песня"), "my_radio");
        await rig.Taste.Reactions.NeverAsync(targets.Artists.Single(), "my_radio");
        var offered = (await rig.Taste.AskAsync(300)).Tracks.Where(t => t.Track.Network).Select(t => t.Track.TrackId).ToArray();

        Assert.That(offered, Is.Not.Empty.And.None.EqualTo(track));
        Assert.That(rig.Taste.Library.Read(c => c.Query("SELECT -num FROM network_track WHERE artist = 'Сеть 2'", r => r.GetInt64(0))).Intersect(offered), Is.Empty);
    }

    /// <summary>
    /// A hundred heard tracks, thirty unheard ones and a pool of eighty, all of one style.
    /// </summary>
    private static async Task<EndlessQueueTests.Rig> CreateAsync()
    {
        var rig = await EndlessQueueTests.Rig.CreateAsync(rock: 0, opera: 0);
        for (var i = 0; i < 120; i++)
        {
            var track = await rig.Taste.TrackAsync("Рок-песня " + i, "Рок " + i % 20, ["рок"]);
            rig.Rock.Add(track);
            await rig.Taste.ListenAsync(track, ago: TimeSpan.FromDays(20 + i % 10));
        }

        for (var i = 0; i < 40; i++)
        {
            rig.Opera.Add(await rig.Taste.TrackAsync("Не слушал " + i, "Рок " + i % 20, ["рок"]));
        }

        for (var i = 0; i < 80; i++)
        {
            await rig.Taste.NetworkTrackAsync("Из сети " + i, "Сеть " + i % 20, ["рок"]);
        }

        return rig;
    }

    private static async Task<List<long>> PlayAsync(EndlessQueueTests.Rig rig, int count)
    {
        Assert.That(await rig.Endless.PlayAsync(RadioSeed.MyRadio, "Моё радио"), Is.EqualTo(RecommendationOutcome.Ready));
        await rig.SettleAsync();
        var played = new List<long>();
        while (played.Count < count)
        {
            played.Add(rig.Queue.Current!.TrackId);
            await rig.ListenAsync();
            await rig.SettleAsync();
        }

        return played;
    }
}
