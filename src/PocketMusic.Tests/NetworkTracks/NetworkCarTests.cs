using PocketMusic.Core.Library.Data;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Playback.Car;
using PocketMusic.Core.Recommendations.Control;
using PocketMusic.Tests.Car;

namespace PocketMusic.Tests.NetworkTracks;

/// <summary>
/// Tracks outside the collection in Android Auto.
/// </summary>
public sealed class NetworkCarTests
{
    [Test]
    public async Task AMixOfNothingElseIsThereOnlyWithANetwork()
    {
        await using var rig = await CarRig.CreateAsync();
        var network = await rig.Taste.NetworkTrackAsync("Песня", "Чужой", id: "abc");
        await MixAsync(rig, null, 15);

        Assert.That(await rig.TitlesAsync("home"), Does.Contain("Микс 1"));
        var row = (await rig.Tree.ChildrenAsync("mix:1"))!.First(n => n.Id.Action == CarAction.Track);
        Assert.That((row.Title, row.Subtitle), Is.EqualTo(("Песня", "Из сети")));
        Assert.That((await rig.Tree.ItemAsync(row.Id.ToString()))!.Title, Is.EqualTo("Песня"));
        Assert.That(await rig.Catalogue.CoverAsync(row.Artwork!), Is.Not.Null, "a placeholder");

        await rig.TouchAsync(row.Id.ToString());
        Assert.That(rig.Queue.Current!.TrackId, Is.EqualTo(network));

        rig.Taste.Network.Set(NetworkTrackRefusal.NoNetwork);
        Assert.That(await rig.TitlesAsync("home"), Does.Not.Contain("Микс 1"));
        Assert.That((await rig.Player.ResolveAsync(row.Id.ToString())).Error, Is.EqualTo(CarTexts.Unavailable));
    }

    [Test]
    public async Task AMixWithTracksOfTheCollectionPlaysThemWithoutANetwork()
    {
        await using var rig = await CarRig.CreateAsync();
        await rig.Taste.NetworkTrackAsync("Песня", "Чужой", id: "abc");
        var own = await rig.Taste.TrackAsync("Своя", "Группа");
        await MixAsync(rig, own);
        Assert.That(await rig.TitlesAsync("mix:1"), Is.EqualTo(new[] { "Играть", "Перемешать", "Песня", "Своя" }));

        rig.Taste.Network.Set(NetworkTrackRefusal.NoNetwork);

        Assert.That(await rig.TitlesAsync("mix:1"), Is.EqualTo(new[] { "Играть", "Перемешать", "Своя" }));
        var request = await rig.TouchAsync("play:mix:1");
        Assert.That((request.Error, rig.Queue.Entries.Single().TrackId), Is.EqualTo(((string?)null, own)));
    }

    [Test]
    public async Task WhatTheOwnerRefusedIsNotInTheCar()
    {
        await using var rig = await CarRig.CreateAsync();
        var network = await rig.Taste.NetworkTrackAsync("Песня", "Чужой", id: "abc");
        await MixAsync(rig, null, 15);
        Assert.That(await rig.TitlesAsync("home"), Does.Contain("Микс 1"));

        await rig.NeverAsync(Core.Recommendations.Signals.FeedbackTargetType.Artist, -1, "Чужой");

        Assert.That(network, Is.EqualTo(-1));
        Assert.That(await rig.TitlesAsync("home"), Does.Not.Contain("Микс 1"));
    }

    [Test]
    public async Task TheRadioInTheCarMixesTheNetworkInAndPlaysTheCollectionWithoutIt()
    {
        await using var rig = await CarRig.CreateAsync();
        for (var i = 0; i < 20; i++)
        {
            await rig.Taste.ListenAsync(await rig.Taste.TrackAsync("Своя " + i, "Рок " + i % 5, ["рок"]), ago: TimeSpan.FromDays(9));
            await rig.Taste.NetworkTrackAsync("Из сети " + i, "Сеть " + i % 5, ["рок"]);
        }

        await rig.Taste.Settings.SetAsync(RecommendationSettings.Novelty, 100);
        var queue = (await rig.Player.ResolveAsync("home/radio")).Queue!;
        Assert.That(queue.TrackIds[0], Is.Positive);
        Assert.That(queue.TrackIds.Skip(1), Has.Some.Negative);

        rig.Taste.Network.Set(NetworkTrackRefusal.NoNetwork);
        var offline = await rig.TouchAsync("home/radio");
        Assert.That(offline.Error, Is.Null);
        Assert.That(rig.Queue.Entries.Select(e => e.TrackId), Is.All.Positive);
    }

    // A mix of less than fifteen tracks is shown nowhere.
    private static Task MixAsync(CarRig rig, long? own, int rows = 1) => rig.ExecuteAsync(
        """
        INSERT INTO playlist (id, name, name_norm, kind, source, created_at, modified_at) VALUES (9, 'Микс 1', 'микс 1', 'generated', 'mix', 5, 5);
        INSERT INTO generated_issue (id, generator, slot, issue_date, visible_from, visible_utc, state, playlist_id, created_at)
            VALUES (1, 'mix', 1, '2026-03-01', '2026-03-01T04:00', 0, 'ready', 9, 5);
        INSERT INTO generated_issue_item (issue_id, pos, network_track_id, recording_id, network_json) VALUES (1, 0, 'YouTubeMusic:abc', -1, '{"Artist":"Чужой","Title":"Песня","DurationMs":200000}');
        INSERT INTO generated_issue_item (issue_id, pos, track_id, recording_id) SELECT 1, 1, id, recording_id FROM track WHERE id = @own;
        INSERT INTO playlist_item (playlist_id, pos, track_id, added_at) SELECT 9, 1, id, 5 FROM track WHERE id = @own;
        WITH RECURSIVE more (pos) AS (SELECT 2 UNION ALL SELECT pos + 1 FROM more WHERE pos < @rows)
        INSERT INTO generated_issue_item (issue_id, pos, network_track_id, recording_id, network_json)
            SELECT 1, more.pos, network_track_id, recording_id, network_json FROM more JOIN generated_issue_item i ON i.issue_id = 1 AND i.pos = 0 WHERE @rows > 1;
        """, ("@own", own), ("@rows", rows));
}
